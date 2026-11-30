using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GazeAnalysisCore.Sota;
using OpenCvSharp;
using CvRect = OpenCvSharp.Rect;
using CvSize = OpenCvSharp.Size;

namespace EyeContact
{
    /// <summary>
    /// Sota の頭のカメラの映像(SotaServer の http://&lt;IP&gt;:8080/)を受け取り、画面に出し、mp4 に録画する。
    /// SotaServer は複数の受け手に配れるので、ブラウザで同時に見てもよい。
    ///
    /// 録画は一定の間隔(RecordFps)で「その時点の最新の 1 枚」を書く。カメラの届く間隔がばらついても、
    /// 動画の長さが実際の時間と一致する(同じ絵が続いたり飛んだりはする)。各コマの PC の時刻は、
    /// 同じ名前の _frames.csv に残す(視線データなどと時間を合わせるため)。
    ///
    /// 画面に出す映像には、顔が写っていれば緑の四角を描く(YuNet、FaceModels\face_detection_yunet_2023mar.onnx)。
    /// 四角は表示用だけで、録画する動画には描かない(あとで見直すときに元の映像のまま残すため)。
    ///
    /// いちばん大きい顔について「Sota を見ているか」をその場で判定する(<see cref="SotaLookJudge"/>: 顔の向き+黒目)。
    /// 見ていれば四角を緑、見ていなければ橙にし、黒目の位置に小さい点を描く。見ていないときは向き(右・左・上・下)も出す。
    /// 録画中は _frames.csv に判定(looking)と向き(direction)も残す。
    /// 顔の検出・黒目の検出は、縮める前の元の大きさの画像で行う(黒目は数ピクセルしかないため)。
    /// </summary>
    public sealed class SotaCameraRecorder : IDisposable
    {
        public const double RecordFps = 15;
        private const int PreviewWidth = 480;

        private readonly object _lock = new();
        private CancellationTokenSource? _cts;
        private Task? _readTask;
        private VideoCapture? _capture;
        private Mat? _latest;
        private long _latestSeq;
        private double _fps;

        // 表示用の顔検出(受け取りのスレッドだけで使う)。モデルが無ければ四角は出さない。
        private static readonly string YunetPath =
            Path.Combine(AppContext.BaseDirectory, "FaceModels", "face_detection_yunet_2023mar.onnx");
        private FaceDetectorYN? _faceDetector;
        private CvSize _faceDetectorSize;
        private bool _faceDetectorFailed;

        /// <summary>直近の 1 枚で見つかった顔の数(表示用)。</summary>
        public int LastFaceCount { get; private set; }

        // 見ているかの判定(受け取りのスレッドで使う。調整の開始・消去は _lookLock の中で)
        private readonly object _lookLock = new();
        private readonly SotaLookJudge _judge = new();
        private readonly SotaLookSmoother _smoother = new();
        private readonly SotaDirectionSmoother _dirSmoother = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private bool? _collectLooking;
        private double _collectUntil;
        private int _collectCount;

        /// <summary>いま(ならした後)Sota を見ているか。顔が無ければ false。</summary>
        public bool Looking { get; private set; }
        /// <summary>いま(ならした後)どちらを向いているか。顔が無ければ None。</summary>
        public SotaLookDirection Direction { get; private set; }
        /// <summary>見ている状態が続いている秒数。</summary>
        public double LookingSeconds { get; private set; }
        /// <summary>調整を集めている最中か。</summary>
        public bool IsCollecting { get { lock (_lookLock) return _collectLooking != null; } }
        /// <summary>調整を集め終わった(別スレッドから)。引数は集めたコマ数。</summary>
        public event Action<int>? CollectFinished;

        private CancellationTokenSource? _recCts;
        private Task? _recTask;

        /// <summary>画面に出す 1 枚(小さくした BGR)。別スレッドから。</summary>
        public event Action<byte[], int, int, double>? Preview;
        /// <summary>映像が止まった(別スレッドから)。</summary>
        public event Action<string>? Stopped;

        public bool IsRunning => _cts != null;
        public bool IsRecording => _recCts != null;
        public string? RecordingPath { get; private set; }
        public int RecordedFrames { get; private set; }

        /// <summary>配信につなぐ。うまくいけば null、だめなら理由。</summary>
        public async Task<string?> StartAsync(string url)
        {
            Stop();
            // Sota 側はカメラを開くのに少しかかるので、開けなければ少し待って試し直す(最大 3 回)
            VideoCapture? cap = null;
            for (int attempt = 0; attempt < 3 && cap == null; attempt++)
            {
                if (attempt > 0) await Task.Delay(1000);
                cap = await Task.Run(() =>
                {
                    try
                    {
                        var c = new VideoCapture(url);
                        if (!c.IsOpened()) { c.Dispose(); return null; }
                        return c;
                    }
                    catch { return null; }
                });
            }
            if (cap == null) return $"映像を受け取れませんでした({url})。SotaServer が動いているか、URL が合っているかを確かめてください";

            _capture = cap;
            var cts = new CancellationTokenSource();
            _cts = cts;
            _readTask = Task.Run(() => ReadLoop(cap, cts.Token));
            return null;
        }

        public void Stop()
        {
            StopRecording();
            var cts = _cts;
            if (cts == null) return;
            _cts = null;
            cts.Cancel();
            try { _readTask?.Wait(3000); } catch { }
            _capture?.Dispose();
            _capture = null;
            lock (_lock) { _latest?.Dispose(); _latest = null; }
            cts.Dispose();
        }

        /// <summary>録画を始める。path は .mp4。最初の 1 枚が届くまで待ってから書き始める。</summary>
        public string? StartRecording(string path)
        {
            if (!IsRunning) return "先に映像を表示してください";
            if (IsRecording) return null;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            RecordingPath = path;
            RecordedFrames = 0;
            var cts = new CancellationTokenSource();
            _recCts = cts;
            _recTask = Task.Run(() => RecordLoop(path, cts.Token));
            return null;
        }

        public void StopRecording()
        {
            var cts = _recCts;
            if (cts == null) return;
            _recCts = null;
            cts.Cancel();
            try { _recTask?.Wait(3000); } catch { }
            cts.Dispose();
        }

        private void ReadLoop(VideoCapture cap, CancellationToken ct)
        {
            int failures = 0;
            var sw = Stopwatch.StartNew();
            int count = 0;
            while (!ct.IsCancellationRequested)
            {
                var frame = new Mat();
                bool ok;
                try { ok = cap.Read(frame) && !frame.Empty(); }
                catch { ok = false; }
                if (!ok)
                {
                    frame.Dispose();
                    if (++failures >= 50) { Stopped?.Invoke("映像が届かなくなりました"); return; }
                    Thread.Sleep(100);
                    continue;
                }
                failures = 0;
                count++;
                if (sw.Elapsed.TotalSeconds >= 1) { _fps = count / sw.Elapsed.TotalSeconds; count = 0; sw.Restart(); }

                lock (_lock)
                {
                    _latest?.Dispose();
                    _latest = frame;
                    _latestSeq++;
                }
                Preview?.Invoke(MakePreview(frame, out int w, out int h), w, h, _fps);
            }
            _faceDetector?.Dispose();
            _faceDetector = null;
        }

        private void RecordLoop(string path, CancellationToken ct)
        {
            VideoWriter? writer = null;
            var csv = new StringBuilder("frame,pc_time,elapsed_sec,looking,direction\n");
            var ci = CultureInfo.InvariantCulture;
            var sw = Stopwatch.StartNew();
            double interval = 1.0 / RecordFps;
            long n = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // 決まった時刻(n / fps)ごとに 1 枚書く
                    double due = n * interval;
                    double wait = due - sw.Elapsed.TotalSeconds;
                    if (wait > 0) { Thread.Sleep(TimeSpan.FromSeconds(Math.Min(wait, 0.05))); continue; }

                    Mat? frame;
                    lock (_lock) frame = _latest?.Clone();
                    if (frame == null) { Thread.Sleep(20); sw.Restart(); n = 0; continue; }   // 最初の 1 枚を待つ
                    using (frame)
                    {
                        if (writer == null)
                        {
                            writer = new VideoWriter(path, FourCC.MP4V, RecordFps, new CvSize(frame.Width, frame.Height));
                            if (!writer.IsOpened())
                            {
                                Stopped?.Invoke("動画ファイルを作れませんでした: " + path);
                                return;
                            }
                        }
                        writer.Write(frame);
                    }
                    csv.Append(n).Append(',').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", ci)).Append(',')
                       .Append(sw.Elapsed.TotalSeconds.ToString("F3", ci)).Append(',')
                       .Append(Looking ? '1' : '0').Append(',')
                       .Append(Direction.ToString().ToLowerInvariant()).Append('\n');
                    n++;
                    RecordedFrames = (int)n;
                }
            }
            finally
            {
                writer?.Release();
                writer?.Dispose();
                try
                {
                    if (n > 0)
                        File.WriteAllText(Path.ChangeExtension(path, null) + "_frames.csv", csv.ToString(), new UTF8Encoding(true));
                }
                catch { }
            }
        }

        private byte[] MakePreview(Mat frame, out int w, out int h)
        {
            double scale = Math.Min(1.0, (double)PreviewWidth / frame.Width);
            w = Math.Max(1, (int)Math.Round(frame.Width * scale));
            h = Math.Max(1, (int)Math.Round(frame.Height * scale));
            using var small = new Mat();
            Cv2.Resize(frame, small, new CvSize(w, h));
            DetectAndJudge(frame, small, scale);
            var bytes = new byte[w * h * 3];
            System.Runtime.InteropServices.Marshal.Copy(small.Data, bytes, 0, bytes.Length);
            return bytes;
        }

        /// <summary>調整のデータを集め始める(looking: Sota を見ている/よそを見ている)。seconds 秒たつと止まり、判定を作り直す。</summary>
        public void StartCollect(bool looking, double seconds)
        {
            lock (_lookLock)
            {
                _collectLooking = looking;
                _collectUntil = _clock.Elapsed.TotalSeconds + seconds;
                _collectCount = 0;
            }
        }

        /// <summary>調整を消して、調整前(顔の向きだけ・仮の値)に戻す。</summary>
        public void ResetCalibration()
        {
            lock (_lookLock)
            {
                _collectLooking = null;
                _judge.Reset();
                _smoother.Reset();
                _dirSmoother.Reset();
            }
        }

        /// <summary>調整の状態の説明(表示用)。</summary>
        public string CalibrationSummary
        {
            get
            {
                lock (_lookLock)
                {
                    if (!_judge.IsCalibrated)
                        return _judge.LookSamples > 0
                            ? $"調整: 見る {_judge.LookSamples} コマ(足りません。{SotaLookJudge.MinLookSamples} コマ以上必要)"
                            : "調整前: 顔の向きだけで判定しています(仮の値)";
                    string eye = _judge.UsesEye ? "顔の向き+黒目" : "顔の向きだけ(黒目が見つからず)";
                    string acc = _judge.CalibrationAccuracy is double a
                        ? $"、調整データの正答率 {a * 100:0}%"
                        : "、「よそを見る」も集めるとしきい値を合わせます";
                    return $"調整済み({eye}): 見る {_judge.LookSamples} コマ・よそ {_judge.AwaySamples} コマ{acc}";
                }
            }
        }

        /// <summary>
        /// 元の大きさの画像で顔と黒目を探し、いちばん大きい顔で見ているかを判定する。
        /// 表示用の小さい画像(scale 倍)に四角と黒目の点を描く。軽いので毎コマでよい。
        /// </summary>
        private void DetectAndJudge(Mat full, Mat small, double scale)
        {
            LastFaceCount = 0;
            double now = _clock.Elapsed.TotalSeconds;
            bool rawLooking = false;
            var rawDir = SotaLookDirection.None;
            if (!_faceDetectorFailed && EnsureFaceDetector(new CvSize(full.Width, full.Height)))
            {
                try
                {
                    using var faces = new Mat();
                    _faceDetector!.Detect(full, faces);
                    LastFaceCount = faces.Rows;

                    int main = -1;
                    float mainArea = 0;
                    for (int i = 0; i < faces.Rows; i++)
                    {
                        float area = faces.At<float>(i, 2) * faces.At<float>(i, 3);
                        if (area > mainArea) { mainArea = area; main = i; }
                    }

                    using var gray = new Mat();
                    if (main >= 0) Cv2.CvtColor(full, gray, ColorConversionCodes.BGR2GRAY);

                    for (int i = 0; i < faces.Rows; i++)
                    {
                        var box = ScaleRect(faces, i, scale);
                        if (i != main)
                        {
                            Cv2.Rectangle(small, box, new Scalar(160, 160, 160), 1);
                            continue;
                        }
                        (double X, double Y) P(int k) => (faces.At<float>(i, k), faces.At<float>(i, k + 1));
                        var re = P(4); var le = P(6); var nose = P(8); var rm = P(10); var lm = P(12);
                        double d = Math.Sqrt((le.X - re.X) * (le.X - re.X) + (le.Y - re.Y) * (le.Y - re.Y));
                        var ri = FindIris(gray, re, d);
                        var li = FindIris(gray, le, d);
                        var f = SotaLookFeatures.FromLandmarks(re, le, nose, rm, lm, ri, li);

                        SotaLookResult r;
                        lock (_lookLock)
                        {
                            if (_collectLooking is bool want)
                            {
                                _judge.AddSample(f, want);
                                _collectCount++;
                            }
                            r = _judge.Judge(f);
                        }
                        rawLooking = r.Looking;
                        rawDir = r.Direction;

                        var color = r.Looking ? new Scalar(80, 220, 80) : new Scalar(40, 150, 255);
                        Cv2.Rectangle(small, box, color, 2);
                        foreach (var iris in new[] { ri, li })
                        {
                            if (!iris.HasValue) continue;
                            var c = new OpenCvSharp.Point((int)Math.Round(iris.Value.X * scale), (int)Math.Round(iris.Value.Y * scale));
                            Cv2.Circle(small, c, 2, new Scalar(0, 255, 255), -1);
                        }
                    }
                }
                catch
                {
                    _faceDetectorFailed = true;   // 一度失敗したら顔は諦める(映像の表示・録画は続ける)
                }
            }
            int finished = -1;
            lock (_lookLock)
            {
                Looking = _smoother.Add(now, rawLooking);
                LookingSeconds = _smoother.LookingSeconds(now);
                Direction = _dirSmoother.Add(now, rawDir);
                if (_collectLooking != null && now >= _collectUntil)
                {
                    _collectLooking = null;
                    _judge.Fit();
                    finished = _collectCount;
                }
            }
            if (finished >= 0) CollectFinished?.Invoke(finished);
        }

        private bool EnsureFaceDetector(CvSize size)
        {
            if (_faceDetector != null && _faceDetectorSize == size) return true;
            try
            {
                if (!File.Exists(YunetPath)) { _faceDetectorFailed = true; return false; }
                _faceDetector?.Dispose();
                _faceDetector = FaceDetectorYN.Create(YunetPath, "", size, scoreThreshold: 0.6f, nmsThreshold: 0.3f, topK: 20);
                _faceDetectorSize = size;
                return true;
            }
            catch
            {
                _faceDetectorFailed = true;
                return false;
            }
        }

        private static CvRect ScaleRect(Mat faces, int i, double scale) => new(
            (int)(faces.At<float>(i, 0) * scale), (int)(faces.At<float>(i, 1) * scale),
            (int)(faces.At<float>(i, 2) * scale), (int)(faces.At<float>(i, 3) * scale));

        /// <summary>
        /// 目の点(YuNet)のまわりで黒目の中心を探す。いちばん暗い 15% の画素の重心を黒目とする。
        /// 目が小さすぎる・画像の端で切れるときは null。
        /// </summary>
        private static (double X, double Y)? FindIris(Mat gray, (double X, double Y) eye, double eyeDist)
        {
            if (gray.Empty() || eyeDist < SotaLookFeatures.MinEyeDistancePx) return null;
            int hw = (int)Math.Round(eyeDist * 0.25), hh = (int)Math.Round(eyeDist * 0.14);
            var roi = new CvRect((int)Math.Round(eye.X) - hw, (int)Math.Round(eye.Y) - hh, hw * 2, hh * 2);
            if (roi.X < 0 || roi.Y < 0 || roi.Right > gray.Width || roi.Bottom > gray.Height || hw < 4 || hh < 3) return null;

            using var patch = new Mat(gray, roi);
            using var blur = new Mat();
            Cv2.GaussianBlur(patch, blur, new CvSize(3, 3), 0);
            var pix = new byte[blur.Rows * blur.Cols];
            using (var cont = blur.Clone())
                System.Runtime.InteropServices.Marshal.Copy(cont.Data, pix, 0, pix.Length);

            var sorted = (byte[])pix.Clone();
            Array.Sort(sorted);
            byte th = sorted[Math.Max(0, (int)(sorted.Length * 0.15) - 1)];
            if (sorted[^1] - sorted[0] < 15) return null;   // 明暗の差がない(目を閉じている・ぼけている)

            double sx = 0, sy = 0, sw = 0;
            for (int y = 0; y < blur.Rows; y++)
                for (int x = 0; x < blur.Cols; x++)
                {
                    byte v = pix[y * blur.Cols + x];
                    if (v > th) continue;
                    double wgt = th - v + 1;
                    sx += x * wgt; sy += y * wgt; sw += wgt;
                }
            if (sw <= 0) return null;
            return (roi.X + sx / sw, roi.Y + sy / sw);
        }

        public void Dispose() => Stop();
    }
}
