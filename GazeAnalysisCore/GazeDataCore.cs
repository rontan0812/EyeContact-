using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace tobiiEyetrackerAnalysis
{
    // ============================================================
    // 視線データ・コア層
    //  - パース(タイムスタンプ保持・無効値除外・機器依存吸収)
    //  - 正規化座標 → キャンバス座標(レターボックス対応)
    //  - 時間のギャップを考慮した平滑化フィルタ
    //
    // 入力仕様(機器依存吸収):
    //   4列: human_time \t tobii_timestamp_us \t x \t y
    //   3列: time \t x \t y   (timeの単位は自動判定: us/ms/s)
    //   x, y は基盤(画面/フレーム)に対する 0〜1 の正規化座標。
    //   範囲外の行は無効サンプルとして除外し、件数を記録する。
    //   ※各機器でのデータ取得はその機器のライセンス条項に従うこと。
    // ============================================================

    /// <summary>時刻をどの列から取ったか。</summary>
    public enum GazeTimeSource
    {
        /// <summary>点が無いなど、時刻を決めていない。</summary>
        None,
        /// <summary>記録側の時刻(1列目 human_time)。一定間隔で刻まれるので記録長と一致する。</summary>
        RecorderClock,
        /// <summary>機器の時計(2列目 tobii_timestamp_us)。1列目が使えないときの代わり。</summary>
        DeviceClock,
        /// <summary>時刻の列が無く、代表周期で並べた近似。</summary>
        Nominal,
    }

    /// <summary>視線1サンプル。TimeSecは記録開始からの相対秒。</summary>
    public class GazePointData
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double TimeSec { get; set; }   // 追加: 相対時刻[秒]。時刻情報が無いデータでは連番×代表周期で近似
    }

    /// <summary>読み込み結果。有効点列と除外統計をセットで返す(データ品質の可視化用)。</summary>
    public class GazeLoadResult
    {
        public List<GazePointData> Points { get; } = new List<GazePointData>();
        public int TotalRows { get; set; }          // パース対象になった行数(ヘッダー・空行除く)
        public int ExcludedOutOfRange { get; set; } // 0〜1範囲外で除外
        public int ExcludedUnparsable { get; set; } // 数値として読めず除外
        public double DurationSec => Points.Count > 1 ? Points[Points.Count - 1].TimeSec - Points[0].TimeSec : 0;
        public double MedianIntervalSec { get; set; }

        /// <summary>
        /// 時刻をどの列から取ったか。
        /// 機器の時計(tobii_timestamp_us)は記録の出だしで数秒〜数日ぶん跳ぶことがあり、
        /// そのまま使うと記録長も区間指定も壊れる。どちらを使ったかを残して確認できるようにする。
        /// </summary>
        public GazeTimeSource TimeSource { get; set; } = GazeTimeSource.None;

        /// <summary>5列目以降の見出し(キーの列名)。ヘッダー行が無いデータでは空。</summary>
        public List<string> KeyNames { get; } = new List<string>();

        /// <summary>
        /// 記録中にキーを押した瞬間。押しっぱなしの間は最初の1回だけ数える。
        /// 時刻は <see cref="GazePointData.TimeSec"/> と同じ基準なので、そのまま範囲に使える。
        /// </summary>
        public List<GazeKeyMark> KeyMarks { get; } = new List<GazeKeyMark>();

        public string QualitySummary =>
            $"有効 {Points.Count}/{TotalRows} 点" +
            (ExcludedOutOfRange > 0 ? $"(範囲外 {ExcludedOutOfRange} 点除外)" : "") +
            (ExcludedUnparsable > 0 ? $"(解析不能 {ExcludedUnparsable} 行)" : "");
    }

    public static class GazeDataLoader
    {
        /// <summary>
        /// TSV視線データを読み込む。タイムスタンプを保持し、無効サンプルを除外する。
        /// 旧 LoadGazeDataFromFile の置き換え。
        /// </summary>
        public static GazeLoadResult Load(string filePath)
        {
            var result = new GazeLoadResult();
            var rawTimes = new List<double>();        // 機器の時計(2列目)。1列目が使えないときの代わり
            var recorderTimes = new List<double>();   // 記録側の時刻(1列目 human_time)
            var ci = CultureInfo.InvariantCulture;

            // キーの押し下がり(0→1)だけを覚える。押しっぱなしの行をすべて持つ必要はない。
            var keyPresses = new List<KeyPress>();
            uint prevKeyMask = 0;

            foreach (string line in File.ReadLines(filePath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (line.Contains("human_time") || line.Contains("x_position"))
                {
                    ReadKeyNames(result, line.Split('\t'));
                    continue;   // ヘッダー
                }

                string[] parts = line.Split('\t');

                // キーの列は視線が無効な行にも書かれている。押した瞬間を取りこぼさないよう、
                // 範囲外・読めない行を捨てる前に見る。
                uint keyMask = ReadKeyMask(parts, ci);
                uint pressed = keyMask & ~prevKeyMask;
                prevKeyMask = keyMask;
                if (pressed != 0) keyPresses.Add(new KeyPress(parts, pressed, ci));

                double x, y;
                double t = double.NaN;
                double tRecorder = double.NaN;
                bool parsed = false;

                if (parts.Length >= 4)
                {
                    // human_time \t tobii_timestamp_us \t x \t y
                    parsed = double.TryParse(parts[2], NumberStyles.Float, ci, out x)
                           & double.TryParse(parts[3], NumberStyles.Float, ci, out y);
                    if (parsed && double.TryParse(parts[1], NumberStyles.Float, ci, out double us))
                        t = us; // 単位はusだが後で相対秒へ変換
                    if (parsed && double.TryParse(parts[0], NumberStyles.Float, ci, out double human))
                        tRecorder = human; // 単位は後で中央値から判定
                }
                else if (parts.Length == 3)
                {
                    // time \t x \t y
                    parsed = double.TryParse(parts[1], NumberStyles.Float, ci, out x)
                           & double.TryParse(parts[2], NumberStyles.Float, ci, out y);
                    if (parsed && double.TryParse(parts[0], NumberStyles.Float, ci, out double tv))
                        t = tv; // 単位不明、後で自動判定
                }
                else { x = 0; y = 0; }

                result.TotalRows++;

                if (!parsed) { result.ExcludedUnparsable++; continue; }

                // 無効サンプル除外: 正規化座標の範囲外(画面外視線・トラッキング異常)
                if (x < 0 || x > 1 || y < 0 || y > 1 ||
                    double.IsNaN(x) || double.IsNaN(y))
                {
                    result.ExcludedOutOfRange++;
                    continue;
                }

                result.Points.Add(new GazePointData { X = x, Y = y });
                rawTimes.Add(t);
                recorderTimes.Add(tRecorder);
            }

            AssignRelativeTime(result, rawTimes, recorderTimes, keyPresses);
            return result;
        }

        /// <summary>キーの列は何列目からか(human_time, tobii_timestamp_us, x, y の後ろ)。</summary>
        private const int FirstKeyColumn = 4;

        /// <summary>見るキーの列数の上限。これを越える列は見ない(押し下がりをビット列1つで持つため)。</summary>
        private const int MaxKeyColumns = 24;

        /// <summary>押し下がった瞬間の、まだ秒に直していない時刻とキーの位置。</summary>
        private readonly struct KeyPress
        {
            public KeyPress(string[] parts, uint pressed, CultureInfo ci)
            {
                Pressed = pressed;
                RecorderRaw = parts.Length > 0 && double.TryParse(parts[0], NumberStyles.Float, ci, out double r) ? r : double.NaN;
                DeviceRaw = parts.Length > 1 && double.TryParse(parts[1], NumberStyles.Float, ci, out double d) ? d : double.NaN;
            }

            public uint Pressed { get; }
            public double RecorderRaw { get; }
            public double DeviceRaw { get; }
        }

        /// <summary>ヘッダー行の5列目以降を、キーの名前として覚える。</summary>
        private static void ReadKeyNames(GazeLoadResult result, string[] header)
        {
            if (result.KeyNames.Count > 0) return;   // ヘッダーが複数あっても最初のものに従う

            for (int c = FirstKeyColumn; c < header.Length && c - FirstKeyColumn < MaxKeyColumns; c++)
                result.KeyNames.Add(header[c].Trim());
        }

        /// <summary>その行で押されているキーをビット列にする。0以外の数字を「押している」とみなす。</summary>
        private static uint ReadKeyMask(string[] parts, CultureInfo ci)
        {
            uint mask = 0;

            for (int c = FirstKeyColumn; c < parts.Length && c - FirstKeyColumn < MaxKeyColumns; c++)
            {
                if (double.TryParse(parts[c], NumberStyles.Float, ci, out double v) && v != 0)
                    mask |= 1u << (c - FirstKeyColumn);
            }

            return mask;
        }

        /// <summary>
        /// 生タイムスタンプを相対秒に正規化。単位(us/ms/s)は区間中央値から自動判定。
        ///
        /// 時刻は<b>記録側の時刻(1列目 human_time)を優先する</b>。
        /// 機器の時計(2列目)は記録の出だしで信用できず、隣り合う30ms間隔の行の間で
        /// 数秒〜数日ぶん跳ぶ実データがある(実測: 記録10秒のファイルが384,795秒と出た)。
        /// この時間軸は記録長・固視時間・滞在時間・時間範囲の指定すべてに効くため、
        /// 一定間隔で刻まれる1列目を基準にする。1列目が使えないときだけ2列目に戻す。
        /// </summary>
        private static void AssignRelativeTime(
            GazeLoadResult result, List<double> rawTimes, List<double> recorderTimes, List<KeyPress> keyPresses)
        {
            var pts = result.Points;
            if (pts.Count == 0) return;

            // 記録側の時刻は、全行読めて、かつ逆行しないときだけ使う
            // (逆行しているなら、その列は時刻として当てにならない)。
            bool hasRecorderTime = recorderTimes.Count == pts.Count
                                && recorderTimes.All(t => !double.IsNaN(t))
                                && IsNonDecreasing(recorderTimes);

            if (hasRecorderTime)
            {
                rawTimes = recorderTimes;
                result.TimeSource = GazeTimeSource.RecorderClock;
            }

            bool hasTime = rawTimes.Count == pts.Count && rawTimes.All(t => !double.IsNaN(t));
            if (hasTime && !hasRecorderTime) result.TimeSource = GazeTimeSource.DeviceClock;

            if (hasTime && pts.Count > 1)
            {
                var intervals = new List<double>(pts.Count - 1);
                for (int i = 1; i < rawTimes.Count; i++) intervals.Add(rawTimes[i] - rawTimes[i - 1]);
                intervals.Sort();
                double med = intervals[intervals.Count / 2];

                // 33〜120Hz程の機器を想定: 中央値間隔で
                //   >1000 → マイクロ秒 / >1 → ミリ秒 / それ以下 → 秒
                double scale = med > 1000 ? 1e-6 : (med > 1 ? 1e-3 : 1.0);

                double t0 = rawTimes[0];
                for (int i = 0; i < pts.Count; i++) pts[i].TimeSec = (rawTimes[i] - t0) * scale;
                result.MedianIntervalSec = med * scale;

                AssignKeyMarks(result, keyPresses, t0, scale, hasRecorderTime);
            }
            else
            {
                // 時刻情報なし: 代表周期(既定33Hz相当)で近似する。呼び出し側が判断できるようにする。
                const double nominal = 1.0 / 33.0;
                for (int i = 0; i < pts.Count; i++) pts[i].TimeSec = i * nominal;
                result.MedianIntervalSec = nominal;
                result.TimeSource = GazeTimeSource.Nominal;

                // 時刻の列が無い場合、キーの行だけを別の基準で並べると視線とずれる。
                // ずれた目印で区間を切ると気付けないため、ここでは目印を作らない。
            }
        }

        /// <summary>
        /// 押し下がりを、視線と同じ基準の相対秒にする。
        ///
        /// 視線の時刻に使ったのと同じ起点・同じ単位で換算する。こうすると、キーの目印は
        /// 視線データの時刻とそのまま揃う(どちらも同じ行に書かれているので、本来一致する)。
        /// 最初の有効サンプルより前に押された分は、対応する視線が無いので捨てる。
        /// </summary>
        private static void AssignKeyMarks(
            GazeLoadResult result, List<KeyPress> keyPresses, double t0, double scale, bool useRecorderClock)
        {
            foreach (KeyPress press in keyPresses)
            {
                double raw = useRecorderClock ? press.RecorderRaw : press.DeviceRaw;
                if (double.IsNaN(raw)) continue;

                double timeSec = (raw - t0) * scale;
                if (timeSec < 0) continue;

                for (int bit = 0; bit < MaxKeyColumns; bit++)
                {
                    if ((press.Pressed & (1u << bit)) == 0) continue;

                    string name = bit < result.KeyNames.Count && result.KeyNames[bit].Length > 0
                        ? result.KeyNames[bit]
                        : $"キー{bit + 1}";

                    result.KeyMarks.Add(new GazeKeyMark { TimeSec = timeSec, KeyName = name });
                }
            }
        }

        /// <summary>時刻の列として使えるか(逆行していないか)。</summary>
        private static bool IsNonDecreasing(List<double> values)
        {
            for (int i = 1; i < values.Count; i++)
                if (values[i] < values[i - 1]) return false;
            return true;
        }
    }

    /// <summary>
    /// 正規化視線座標(0〜1, 基盤基準) → キャンバス座標(800×600, レターボックス込み)の変換。
    /// AOI判定・ヒートマップ描画の座標系をAOIエディタの表示と一致させる。
    /// </summary>
    public class GazeCanvasMapper
    {
        public double CanvasWidth  { get; }
        public double CanvasHeight { get; }
        public double MediaWidth   { get; private set; }
        public double MediaHeight  { get; private set; }
        public double Scale   { get; private set; }
        public double OffsetX { get; private set; }
        public double OffsetY { get; private set; }
        public bool HasMedia => MediaWidth > 0 && MediaHeight > 0;
        private bool _warnedNoMedia;

        public GazeCanvasMapper(double canvasWidth = 800, double canvasHeight = 600)
        {
            CanvasWidth = canvasWidth;
            CanvasHeight = canvasHeight;
            SetMediaSize(0, 0);
        }

        /// <summary>背景メディア(画像/動画)のピクセル寸法を設定。メディア読込時に必ず呼ぶこと。</summary>
        public void SetMediaSize(double mediaWidth, double mediaHeight)
        {
            MediaWidth = mediaWidth;
            MediaHeight = mediaHeight;
            if (HasMedia)
            {
                _warnedNoMedia = false;
                Scale   = Math.Min(CanvasWidth / mediaWidth, CanvasHeight / mediaHeight);
                OffsetX = (CanvasWidth  - mediaWidth  * Scale) / 2.0;
                OffsetY = (CanvasHeight - mediaHeight * Scale) / 2.0;
            }
            else
            {
                // メディア未設定時のフォールバック: 従来互換(キャンバス全面に正規化)
                Scale = 1.0; OffsetX = 0; OffsetY = 0;
            }
        }

        /// <summary>正規化視線座標 → キャンバス座標。</summary>
        public void ToCanvas(double normX, double normY, out double cx, out double cy)
        {
            if (!HasMedia && !_warnedNoMedia)
            {
                _warnedNoMedia = true;
                System.Diagnostics.Debug.WriteLine(
                    "[WARN] GazeCanvasMapper.ToCanvas() が SetMediaSize() 前に呼ばれました。" +
                    "キャンバス全面へのフォールバック中 — 背景メディアの寸法が反映されていません。");
            }
            if (HasMedia)
            {
                cx = OffsetX + normX * MediaWidth  * Scale;
                cy = OffsetY + normY * MediaHeight * Scale;
            }
            else
            {
                cx = normX * CanvasWidth;
                cy = normY * CanvasHeight;
            }
        }

        /// <summary>キャンバス座標 → 正規化座標(ToCanvasの逆変換)。AOIの保存(正規化座標での書き出し)に使う。</summary>
        public void ToNormalized(double cx, double cy, out double normX, out double normY)
        {
            if (HasMedia)
            {
                normX = (cx - OffsetX) / (MediaWidth  * Scale);
                normY = (cy - OffsetY) / (MediaHeight * Scale);
            }
            else
            {
                normX = cx / CanvasWidth;
                normY = cy / CanvasHeight;
            }
        }
    }

    /// <summary>
    /// 時間のギャップ(欠測)を考慮した平滑化フィルタ。
    /// まばたき等で120ms以上空いた区間をまたいで平均しない。
    /// </summary>
    public static class GazeFilters
    {
        /// <summary>ギャップ判定閾値: 中央値間隔の3倍(最低100ms)。</summary>
        public static double GapThreshold(double medianIntervalSec) =>
            Math.Max(medianIntervalSec * 3.0, 0.1);

        public static List<GazePointData> MovingAverage(List<GazePointData> pts, int window, double gapThresholdSec)
        {
            int half = window / 2;
            var outPts = new List<GazePointData>(pts.Count);
            for (int i = 0; i < pts.Count; i++)
            {
                double ax = 0, ay = 0; int n = 0;
                foreach (int j in NeighborsWithinGap(pts, i, half, gapThresholdSec))
                { ax += pts[j].X; ay += pts[j].Y; n++; }
                outPts.Add(new GazePointData { X = ax / n, Y = ay / n, TimeSec = pts[i].TimeSec });
            }
            return outPts;
        }

        public static List<GazePointData> Gaussian(List<GazePointData> pts, int window, double gapThresholdSec)
        {
            int half = window / 2;
            double sigma = Math.Max(half / 2.0, 0.5);
            var outPts = new List<GazePointData>(pts.Count);
            for (int i = 0; i < pts.Count; i++)
            {
                double sumW = 0, ax = 0, ay = 0;
                foreach (int j in NeighborsWithinGap(pts, i, half, gapThresholdSec))
                {
                    int k = j - i;
                    double wk = Math.Exp(-k * k / (2 * sigma * sigma));
                    sumW += wk; ax += wk * pts[j].X; ay += wk * pts[j].Y;
                }
                outPts.Add(new GazePointData { X = ax / sumW, Y = ay / sumW, TimeSec = pts[i].TimeSec });
            }
            return outPts;
        }

        /// <summary>i を中心に±half の近傍のうち、時間のギャップを超えない範囲だけを収集(iは常に含む)。</summary>
        private static IEnumerable<int> NeighborsWithinGap(List<GazePointData> pts, int i, int half, double gapSec)
        {
            // 左方向: ギャップに当たったら打ち切り
            int lo = i;
            while (lo > 0 && i - (lo - 1) <= half &&
                   pts[lo].TimeSec - pts[lo - 1].TimeSec <= gapSec) lo--;
            // 右方向
            int hi = i;
            while (hi < pts.Count - 1 && (hi + 1) - i <= half &&
                   pts[hi + 1].TimeSec - pts[hi].TimeSec <= gapSec) hi++;
            for (int j = lo; j <= hi; j++) yield return j;
        }
    }

    /// <summary>固視1つ。</summary>
    public class Fixation
    {
        public double CentroidX { get; set; }   // 重心(正規化座標)
        public double CentroidY { get; set; }
        public double StartTimeSec { get; set; }
        public double EndTimeSec { get; set; }
        public double DurationSec => EndTimeSec - StartTimeSec;
        public int PointCount { get; set; }      // この固視に含まれる視線点数
        public int Order { get; set; }           // 時系列順の通し番号(スキャンパス用)
    }

    /// <summary>
    /// I-VT(Velocity-Threshold Identification)による固視/サッケード分離(UI非依存)。
    ///
    /// 限界1: ここでの「速度」は正規化座標上の座標変化量/時間であり、厳密な角速度(°/秒)ではない。
    /// 角速度の算出には目から刺激までの距離が必要だが、G3(グラス型)のシーン映像は一人称視点で
    /// 視距離が一定でなく、正規化座標(0〜1)は物理的な角度に直接対応しないため、
    /// 「視距離一定」を仮定した近似として扱う。厳密な角速度が必要な研究では、
    /// 視距離の測定・補正を別途行う必要がある。
    ///
    /// 限界2: サンプリングレートが粗い(G3で約50Hz、ET5で約33Hz)ため、
    /// 数十msで完了する短いサッケード・短い固視を取りこぼす可能性がある。
    /// 最小固視時間はサンプリング周期に対して十分な余裕(2〜3倍以上)を持たせること。
    /// </summary>
    public static class FixationDetector
    {
        /// <summary>
        /// 視線点列を固視に分離する。
        /// </summary>
        /// <param name="velocityThreshold">
        /// 速度閾値(正規化座標/秒)。これ未満を固視とみなす。
        /// 見かけの速度であり厳密な角速度ではない(視距離一定の仮定)。
        /// </param>
        /// <param name="minFixationSec">最小固視時間[秒]。これ未満の固視候補は除外。</param>
        /// <param name="gapThresholdSec">この時間以上の欠測を跨いで固視を連結しない。</param>
        public static List<Fixation> Detect(
            List<GazePointData> pts,
            double velocityThreshold,
            double minFixationSec,
            double gapThresholdSec)
        {
            var fixations = new List<Fixation>();
            if (pts.Count == 0) return fixations;

            int order = 1;
            int segStart = 0;

            for (int i = 1; i <= pts.Count; i++)
            {
                bool breakHere;
                if (i == pts.Count)
                {
                    breakHere = true; // 末尾: 現在の区間を締める
                }
                else
                {
                    double dt = pts[i].TimeSec - pts[i - 1].TimeSec;
                    if (dt > gapThresholdSec)
                    {
                        breakHere = true; // 欠測を跨ぐ: ここで区切り、固視を連結しない
                    }
                    else if (dt <= 0)
                    {
                        breakHere = false; // 同時刻/逆行データはノイズとみなし速度0扱い(継続)
                    }
                    else
                    {
                        double dx = pts[i].X - pts[i - 1].X;
                        double dy = pts[i].Y - pts[i - 1].Y;
                        double v = Math.Sqrt(dx * dx + dy * dy) / dt;
                        breakHere = v >= velocityThreshold;
                    }
                }

                if (breakHere)
                {
                    int segEnd = i - 1;
                    if (segEnd >= segStart)
                    {
                        double duration = pts[segEnd].TimeSec - pts[segStart].TimeSec;
                        if (duration >= minFixationSec)
                        {
                            double sumX = 0, sumY = 0;
                            for (int k = segStart; k <= segEnd; k++) { sumX += pts[k].X; sumY += pts[k].Y; }
                            int count = segEnd - segStart + 1;
                            fixations.Add(new Fixation
                            {
                                CentroidX = sumX / count,
                                CentroidY = sumY / count,
                                StartTimeSec = pts[segStart].TimeSec,
                                EndTimeSec = pts[segEnd].TimeSec,
                                PointCount = count,
                                Order = order++
                            });
                        }
                    }
                    segStart = i;
                }
            }

            return fixations;
        }

        /// <summary>速度閾値の推奨初期値を、データのサンプリング間隔から見積もる(調整の出発点)。</summary>
        /// <remarks>
        /// 静止時でもトラッキングノイズにより視線点は正規化座標上で数%程度揺れ動く。
        /// この揺れを"速度"に換算すると 1/medianIntervalSec に比例して大きくなる
        /// (同じ物理的な揺れでもサンプリング間隔が短いほど見かけの速度が高く出るため)。
        /// そのため閾値もサンプリング間隔に反比例させ、想定ノイズ幅(既定1.5%)を
        /// 「静止」とみなせる速度として基準化する。あくまで出発点であり、UIで調整すること。
        /// </remarks>
        public static double SuggestVelocityThreshold(double medianIntervalSec)
        {
            const double assumedJitterNorm = 0.015; // 静止時に許容するノイズ幅(正規化座標)
            return assumedJitterNorm / Math.Max(medianIntervalSec, 1e-6);
        }

        /// <summary>持続時間フィルタの既定値(Kaufmann et al., Front Neurosci, 2020 に合わせる)。</summary>
        public const double DefaultMinFilteredDurationSec = 0.1;
        public const double DefaultMaxFilteredDurationSec = 2.0;

        /// <summary>
        /// 固視の持続時間フィルタ(Kaufmann et al., 2020)。I-VTの最小固視時間(ノイズ除去のための
        /// 検出閾値)とは別の、検出後の品質フィルタ。短すぎる固視(トラッキングノイズの誤検出の疑い)と
        /// 長すぎる固視(トラッキングロスト中の停留等、実際の注視ではない疑い)を除外する。
        /// 除外率(ExcludedCount/TotalCount)は、I-VTパラメータの妥当性を監視する指標として
        /// 呼び出し側で必ず確認すること(先行研究では7.89%程度)。
        /// </summary>
        public static FixationFilterResult ApplyDurationFilter(
            List<Fixation> fixations,
            double minDurationSec = DefaultMinFilteredDurationSec,
            double maxDurationSec = DefaultMaxFilteredDurationSec)
        {
            var kept = fixations.Where(f => f.DurationSec >= minDurationSec && f.DurationSec <= maxDurationSec).ToList();
            return new FixationFilterResult
            {
                Fixations = kept,
                ExcludedCount = fixations.Count - kept.Count,
                TotalCount = fixations.Count
            };
        }
    }

    /// <summary>FixationDetector.ApplyDurationFilter の結果。除外率を呼び出し側が必ず参照できるようにする。</summary>
    public readonly struct FixationFilterResult
    {
        public List<Fixation> Fixations { get; init; }
        public int ExcludedCount { get; init; }
        public int TotalCount { get; init; }

        /// <summary>除外率(0〜1)。全0件のときは0を返す。</summary>
        public double ExcludedRate => TotalCount > 0 ? ExcludedCount / (double)TotalCount : 0;
    }

    /// <summary>サッカード1つ(固視と固視の間の高速移動)。振幅・方向・速度は固視検出と同じく
    /// 正規化座標ベースの「見かけの値」であり、視距離一定を仮定した近似(厳密な視角ではない)。
    /// サンプリングが粗い(G3約50Hz/ET5約33Hz)ため、特にピーク速度は参考値扱いとすること。</summary>
    public class Saccade
    {
        public double StartX { get; set; }      // 始点(正規化座標。直前固視の重心)
        public double StartY { get; set; }
        public double EndX { get; set; }        // 終点(直後固視の重心)
        public double EndY { get; set; }
        public double StartTimeSec { get; set; }
        public double EndTimeSec { get; set; }
        public double DurationSec => EndTimeSec - StartTimeSec;

        /// <summary>振幅(始点→終点の正規化座標上の距離)。見かけの振幅であり視角ではない。</summary>
        public double Amplitude { get; set; }

        /// <summary>方向(始点→終点の角度、度)。0=右(+X方向)、90=上(-Y方向。画面/正規化座標は
        /// Y軸が下向きに正のため、「上」は-Y)、180/-180=左、-90=下。Math.Atan2ベースで(-180, 180]の範囲。</summary>
        public double DirectionDeg { get; set; }

        /// <summary>ピーク速度(正規化座標/秒)。区間内の生サンプル間速度の最大値。サンプリングが粗いため
        /// サッカード区間に含まれるサンプル数が少なく、信頼度は低い(参考値)。</summary>
        public double PeakVelocity { get; set; }

        public int Order { get; set; }          // 時系列順
    }

    /// <summary>誤差楕円の半長軸・半短軸・回転角(度)。呼び出し側が渡した座標系のまま返す
    /// (正規化座標の分散を渡せば正規化座標系の値、キャンバス座標へスケール変換した分散を渡せば
    /// キャンバス座標系の値になる)。</summary>
    public readonly struct EllipseAxes
    {
        public double SemiMajor { get; init; }
        public double SemiMinor { get; init; }
        public double AngleDeg { get; init; }
    }

    /// <summary>
    /// 視線の分散・共分散から誤差楕円(1σ/2σ等)を導出する(UI非依存)。
    /// 共分散行列 [[varX, covXY], [covXY, varY]] の固有値分解により、散らばりが最も大きい方向
    /// (固有ベクトル)を長軸方向、その標準偏差(固有値の平方根)をσ倍したものを半径とする。
    ///
    /// 限界: 視線分布が単峰性(1つの塊)であることを暗に仮定する。複数箇所を交互に見た
    /// 分布(例: 2つの対象を交互注視)では、楕円の中心がその中間に来るなど、実態を
    /// 表さないことがある(固視検出・サッカード検出と同種の「単純化による限界」)。
    /// </summary>
    public static class VarianceEllipseCalculator
    {
        /// <param name="varX">X方向の分散(呼び出し側の座標系で)。</param>
        /// <param name="varY">Y方向の分散(同上)。</param>
        /// <param name="covXY">X-Y共分散(同上)。</param>
        /// <param name="sigma">標準偏差の倍率(1=1σ楕円、2=2σ楕円)。</param>
        public static EllipseAxes Compute(double varX, double varY, double covXY, double sigma)
        {
            double trace = varX + varY;
            double diff = (varX - varY) / 2.0;
            double disc = Math.Sqrt(diff * diff + covXY * covXY);
            double lambda1 = Math.Max(0, trace / 2.0 + disc); // 大きい方の固有値(長軸)
            double lambda2 = Math.Max(0, trace / 2.0 - disc); // 小さい方の固有値(短軸)

            double angleRad;
            if (Math.Abs(covXY) < 1e-12)
            {
                // 無相関: 軸はX/Yに一致する(分散が大きい方が長軸)
                angleRad = varX >= varY ? 0.0 : Math.PI / 2.0;
            }
            else
            {
                // (a-λ)vx + b*vy = 0 を満たす固有ベクトル(b, λ-a) の角度(標準的な2x2対称行列の公式)
                angleRad = Math.Atan2(lambda1 - varX, covXY);
            }

            return new EllipseAxes
            {
                SemiMajor = sigma * Math.Sqrt(lambda1),
                SemiMinor = sigma * Math.Sqrt(lambda2),
                AngleDeg = angleRad * 180.0 / Math.PI
            };
        }
    }

    /// <summary>
    /// I-VTの固視判定の裏返しとして、固視と固視の間をサッカードとして導出する(UI非依存)。
    /// 新たな検出アルゴリズムは持たず、FixationDetector.Detect の結果(既に欠測で区切り済み)を
    /// そのまま使う。隣接する固視ペアの時間差だけで「欠測を跨ぐか」を判定するため、
    /// 固視検出の欠測処理を暗黙に再利用する形になり、重複したロジックを増やさない。
    /// 限界はFixationDetectorと同種(正規化座標ベースの見かけの値、粗いサンプリング)。
    /// </summary>
    public static class SaccadeDetector
    {
        /// <summary>固視列からサッカードを導出する。固視 n 個なら、欠測を跨ぐ区間を除いて最大 n-1 個。</summary>
        /// <param name="fixations">FixationDetector.Detect の結果(時系列順)。</param>
        /// <param name="pts">ピーク速度算出用の生サンプル列(時系列順、固視検出に使ったものと同じ点列)。</param>
        /// <param name="gapThresholdSec">この時間を超える固視間はサッカードとしない(欠測扱い)。
        /// GazeFilters.GapThreshold(medianIntervalSec) を渡すこと(固視検出と同じ基準にする)。</param>
        public static List<Saccade> FromFixations(
            List<Fixation> fixations,
            List<GazePointData> pts,
            double gapThresholdSec)
        {
            var saccades = new List<Saccade>();
            if (fixations.Count < 2) return saccades;

            int order = 1;
            for (int i = 0; i < fixations.Count - 1; i++)
            {
                var a = fixations[i];
                var b = fixations[i + 1];
                if (b.StartTimeSec - a.EndTimeSec > gapThresholdSec) continue; // 欠測を跨ぐ: サッカードとしない

                double dx = b.CentroidX - a.CentroidX;
                double dy = b.CentroidY - a.CentroidY;

                // ピーク速度: 固視aの終端〜固視bの始端に含まれる生サンプル間の速度の最大値。
                double peakVelocity = 0;
                var between = pts.Where(p => p.TimeSec >= a.EndTimeSec && p.TimeSec <= b.StartTimeSec).ToList();
                for (int k = 1; k < between.Count; k++)
                {
                    double dt = between[k].TimeSec - between[k - 1].TimeSec;
                    if (dt <= 0) continue;
                    double sx = between[k].X - between[k - 1].X;
                    double sy = between[k].Y - between[k - 1].Y;
                    double v = Math.Sqrt(sx * sx + sy * sy) / dt;
                    if (v > peakVelocity) peakVelocity = v;
                }
                if (between.Count < 2)
                {
                    // 区間内のサンプルが少なすぎてピーク速度を直接算出できない場合、
                    // 始点→終点の平均速度で近似する(それでも参考値であることに変わりはない)。
                    double duration = b.StartTimeSec - a.EndTimeSec;
                    if (duration > 0) peakVelocity = Math.Sqrt(dx * dx + dy * dy) / duration;
                }

                saccades.Add(new Saccade
                {
                    StartX = a.CentroidX,
                    StartY = a.CentroidY,
                    EndX = b.CentroidX,
                    EndY = b.CentroidY,
                    StartTimeSec = a.EndTimeSec,
                    EndTimeSec = b.StartTimeSec,
                    Amplitude = Math.Sqrt(dx * dx + dy * dy),
                    DirectionDeg = Math.Atan2(-dy, dx) * 180.0 / Math.PI,
                    PeakVelocity = peakVelocity,
                    Order = order++
                });
            }
            return saccades;
        }
    }
}
