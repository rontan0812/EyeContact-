using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using TobiiEyetrackerAnalysis.Acquisition;

namespace EyeContact
{
    /// <summary>
    /// Eye Tracker 5 の視線の較正(旧システムの MainWindow.OnePointCalibration から画面を外して移した物)。
    /// 計算は GazeAnalysisCore/Acquisition(DwellCalibration・GlanceCalibration・MultiPointCalibration)。
    ///
    /// 既定は 5 点(中央・四隅)。一瞬(6 点)・1 点・9 点・13 点は「ほかの方法」で選ぶ。
    /// 較正は次の 1 回の計測にだけ使う(人が替わったり座り直したりすると合わなくなるため。旧システムと同じ)。
    /// トレーニングを視線で操作するときにも使う(こちらは使っても消えない)。患者を替えたら消す。
    /// </summary>
    public sealed class CalibrationService
    {
        public static CalibrationService Shared { get; } = new();

        /// <summary>1 回ぶんの較正。</summary>
        private sealed record Et5Calibration(
            MultiPointCalibrationResult Result, DateTime At, ScreenMonitor Monitor, IReadOnlyList<string> RawLines, double? WidthMm);

        private Et5Calibration? _current;
        private Et5Calibration? _session;
        private GazeCheckWindow? _gazeCheck;

        /// <summary>較正の方法の選択肢(Tag, 表示名)。先頭が既定。</summary>
        public static IReadOnlyList<(string Tag, string Label)> Modes { get; } = new[]
        {
            ("5", "5 点(中央・四隅)"),
            ("glance", "一瞬(6 点・見続けなくてよい)"),
            ("1", "1 点(中央だけ)"),
            ("9", "9 点"),
            ("13", "13 点"),
        };

        /// <summary>いま選んでいる方法("5" など)。</summary>
        public string Mode
        {
            get => Modes.Any(m => m.Tag == AppSettingsStore.Current.CalibrationMode) ? AppSettingsStore.Current.CalibrationMode : "5";
            set { AppSettingsStore.Current.CalibrationMode = value; AppSettingsStore.Save(); }
        }

        private bool UseGlance => Mode == "glance";
        private int DwellCount => int.TryParse(Mode, out int n) && CalibrationPlans.DwellCounts.Contains(n) ? n : 0;

        public bool IsRunning { get; private set; }

        /// <summary>次の計測に使える較正があるか。</summary>
        public bool HasCalibration => _current != null && _current.Result.Succeeded;

        /// <summary>較正したモニタ(無ければ null)。</summary>
        public ScreenMonitor? CalibratedMonitor => _current?.Monitor;

        /// <summary>いまの状態の文と、注意(橙)か。</summary>
        public string StatusText { get; private set; } = "較正: まだです";
        public bool StatusWarn { get; private set; }

        /// <summary>状態が変わったとき(画面の表示を直すため)。</summary>
        public event Action? Changed;

        private void SetStatus(string text, bool warn = false)
        {
            StatusText = text;
            StatusWarn = warn;
            Changed?.Invoke();
        }

        /// <summary>患者を替えたとき・モニタを替えたとき。前の人の較正が黙って次の人に使われないようにする。</summary>
        public void Forget(string? why = null)
        {
            _current = null;
            _session = null;
            SetStatus(why ?? "較正: まだです");
        }

        // ---- 較正の実行 ----

        /// <summary>較正を 1 回行う。owner は較正の窓を閉じた後に前に戻す窓。成功したら true。</summary>
        public async Task<bool> RunAsync(ScreenMonitor monitor, Window owner)
        {
            if (IsRunning) return false;
            IsRunning = true;
            SetStatus(DwellCount > 0
                ? "較正中… 画面に出る印を順に見てもらってください(1 か所 最長 5 秒。よそ見をしても、また見れば大丈夫です)。"
                : UseGlance
                    ? "較正中… 画面に次々出る印を見てもらってください(見続けなくて大丈夫です)。"
                    : "較正中…");

            var stream = Et5GazeStream.Shared;
            stream.Acquire();
            try
            {
                await RunCoreAsync(monitor, stream, owner);
            }
            catch (Exception ex)
            {
                _current = null;
                SetStatus($"⚠ 較正でエラーが起きました: {ex.Message}\n較正なし(視線データは補正しません)の状態です。", warn: true);
            }
            finally
            {
                stream.StopCapture();
                stream.Release();
                IsRunning = false;
                Changed?.Invoke();
            }
            return HasCalibration;
        }

        private async Task RunCoreAsync(ScreenMonitor monitor, Et5GazeStream stream, Window owner)
        {
            // 視線が届くのを少し待つ(受信を始めてすぐは点が来ない)。
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(3) && stream.ValidPointsPerSecond < 10) await Task.Delay(100);
            if (stream.ValidPointsPerSecond < 10)
            {
                _current = null;
                SetStatus("⚠ 較正できません: Eye Tracker 5 から視線が届いていません" +
                          (stream.LastError != null ? $"({stream.LastError})" : "") + "。\n" +
                          "USB の接続と Tobii Experience を確かめ、患者さんが画面の正面 50〜90 cm に座っているかを見てから、もう一度押してください。", warn: true);
                return;
            }
            if (UseGlance) await RunGlanceAsync(monitor, stream, owner);
            else await RunDwellAsync(monitor, stream, owner, CalibrationPlans.Dwell(DwellCount > 0 ? DwellCount : 5));
        }

        /// <summary>
        /// 一瞬の目の止まりを集める較正(<see cref="GlanceCalibration"/>)。印を場所を変えて次々出し、
        /// 印の近くで目が一瞬止まったら次へ進む。使える回が足りなければ印を足す。
        /// </summary>
        private async Task RunGlanceAsync(ScreenMonitor monitor, Et5GazeStream stream, Window owner)
        {
            GlancePlan plan = CalibrationPlans.Glance;
            GlanceOptions o = plan.Options;
            var raw = new List<string>();
            var ci = CultureInfo.InvariantCulture;
            var window = new OnePointCalibrationWindow(monitor) { Owner = owner };
            int baseCount = plan.Positions.Count;
            var glances = new List<CalibrationPointResult>();
            MultiPointCalibrationResult? result = null;

            async Task GlanceAsync(CalibrationTarget t, int index, string counter, string label)
            {
                window.ShowTarget(index, baseCount, t.X, t.Y, TimeSpan.FromSeconds(0.35), "出てきた印を見てください", counter);
                double start = stream.NowSec;
                stream.StartCapture();
                double end = plan.ShowSec;
                List<GazePointData> ToPoints(List<(double T, double X, double Y)> got) =>
                    got.Select(g => new GazePointData { TimeSec = g.T - start, X = g.X, Y = g.Y }).ToList();
                while (!window.Cancelled && stream.NowSec - start < end)
                {
                    await Task.Delay(50);
                    end = GlanceCalibration.EarlyEndSec(ToPoints(stream.PeekCapture()), t.X, t.Y, monitor.WidthPx, monitor.HeightPx, o, plan.ShowSec);
                }
                var pts = ToPoints(stream.StopCapture());
                foreach (var p in pts)
                    raw.Add($"{p.TimeSec.ToString("F3", ci)}\t{p.X.ToString("F6", ci)}\t{p.Y.ToString("F6", ci)}\t{label}");
                glances.Add(GlanceCalibration.MeasureGlance(pts, t.X, t.Y, monitor.WidthPx, monitor.HeightPx, o));
            }

            try
            {
                window.Show();
                window.Activate();   // Esc を受け取れるように
                for (int i = 0; i < baseCount && !window.Cancelled; i++)
                    await GlanceAsync(plan.Positions[i], i, $"{i + 1} / {baseCount}", $"{i + 1}");
                for (int k = 0; k < plan.Extra.Count && !window.Cancelled && glances.Count(g => g.Ok) < o.MinGlances + 1; k++)
                    await GlanceAsync(plan.Extra[k], baseCount + k, $"もう少し({k + 1})", $"x{k + 1}");
                if (!window.Cancelled)
                    result = GlanceCalibration.Fit(glances, monitor.WidthPx, monitor.HeightPx, o);
            }
            finally
            {
                window.CloseByOwner();
                owner.Activate();
            }
            Finish(window.Cancelled, result, monitor, raw);
        }

        /// <summary>
        /// 見た時間を足し合わせる較正(<see cref="DwellCalibration"/>)。選んだ数の点に順に印を出し、1 か所ごとに、
        /// 印の近くを見た時間の合計が決めた時間に達したら次へ進む(最長 5 秒)。4 点以上なら位置で変わる補正も試す。
        /// </summary>
        private async Task RunDwellAsync(ScreenMonitor monitor, Et5GazeStream stream, Window owner, DwellPlan plan)
        {
            var raw = new List<string>();
            var ci = CultureInfo.InvariantCulture;
            var window = new OnePointCalibrationWindow(monitor) { Owner = owner };
            var points = new List<CalibrationPointResult>();
            MultiPointCalibrationResult? result = null;
            int n = plan.Positions.Count;
            DwellOptions o = plan.Options;
            try
            {
                window.Show();
                window.Activate();
                for (int i = 0; i < n && !window.Cancelled; i++)
                {
                    var t = plan.Positions[i];
                    window.ShowTarget(i, n, t.X, t.Y, TimeSpan.FromSeconds(0.35), "印を見てください(よそ見をしても、また見れば大丈夫です)", $"{i + 1} / {n}");
                    double start = stream.NowSec;
                    stream.StartCapture();
                    List<GazePointData> ToPoints(List<(double T, double X, double Y)> got) =>
                        got.Select(g => new GazePointData { TimeSec = g.T - start, X = g.X, Y = g.Y }).ToList();
                    while (!window.Cancelled && stream.NowSec - start < o.MaxSec)
                    {
                        await Task.Delay(100);
                        if (stream.NowSec - start >= 0.5 &&
                            DwellCalibration.DwellSec(ToPoints(stream.PeekCapture()), t.X, t.Y, monitor.WidthPx, monitor.HeightPx, o) >= o.TargetDwellSec)
                            break;
                    }
                    var pts = ToPoints(stream.StopCapture());
                    foreach (var p in pts)
                        raw.Add($"{p.TimeSec.ToString("F3", ci)}\t{p.X.ToString("F6", ci)}\t{p.Y.ToString("F6", ci)}\t{i + 1}");
                    points.Add(DwellCalibration.MeasurePoint(pts, t.X, t.Y, monitor.WidthPx, monitor.HeightPx, o));
                }
                if (!window.Cancelled)
                    result = DwellCalibration.Fit(points, monitor.WidthPx, monitor.HeightPx, o);
            }
            finally
            {
                window.CloseByOwner();
                owner.Activate();
            }
            Finish(window.Cancelled, result, monitor, raw);
        }

        private void Finish(bool cancelled, MultiPointCalibrationResult? result, ScreenMonitor monitor, List<string> raw)
        {
            if (cancelled || result == null)
            {
                SetStatus(Describe("較正をやめました。"));
                return;
            }
            if (!result.Succeeded)
            {
                // 失敗したら前の較正も使わない(やり直したつもりで、合っていない補正が掛からないように)。
                _current = null;
                SetStatus(DescribeFailure(result), warn: true);
                return;
            }
            _current = new Et5Calibration(result, DateTime.Now, monitor, raw, ScreenMonitors.PhysicalWidthMm(monitor));
            SetStatus(Describe(null), warn: Judge(_current) >= 30);
        }

        // ---- 視線を確かめる(見ている所に輪) ----

        /// <summary>視線の確認を出しているか。</summary>
        public bool GazeCheckShown => _gazeCheck != null;

        /// <summary>
        /// 視線の確認(見ている所に輪)を出す・止める。出したら true。
        /// 較正したモニタと同じなら、その補正を当てて出す。
        /// </summary>
        public bool ToggleGazeCheck(ScreenMonitor monitor, Window owner)
        {
            if (_gazeCheck != null)
            {
                _gazeCheck.Close();
                return false;
            }
            var w = new GazeCheckWindow(monitor, () =>
                _current is { } cal && cal.Result.Succeeded && cal.Monitor == monitor ? cal.Result.Correction : null)
            { Owner = owner };
            w.Closed += (_, _) => { _gazeCheck = null; Changed?.Invoke(); };
            _gazeCheck = w;
            w.Show();
            Changed?.Invoke();
            return true;
        }

        public void CloseGazeCheck() => _gazeCheck?.Close();

        // ---- 計測との受け渡し ----

        /// <summary>計測を始めるときに呼ぶ。次の計測用の較正を「この計測で使う較正」に移す。使う較正の一言を返す。</summary>
        public string BeginSession(ScreenMonitor? monitor)
        {
            Et5Calibration? cal = _current;
            _current = null;
            _session = null;
            if (cal == null)
            {
                SetStatus("較正: なし(この計測の視線データは補正しません)");
                return "なし";
            }
            if (monitor == null || monitor != cal.Monitor)
            {
                SetStatus("⚠ 較正したモニタと今のモニタが違うため、この計測には較正を使いません。", warn: true);
                return "なし(モニタが違う)";
            }
            _session = cal;
            SetStatus($"この計測に較正({cal.At:HH:mm})を使います。保存するときに視線データを補正します。");
            return $"{NameOf(cal.Result)} {cal.At:HH:mm}";
        }

        /// <summary>
        /// 計測の視線データを移した後に呼ぶ。この計測用の較正があれば視線データを補正する。
        /// 補正前は *_raw.tsv、較正の結果と較正中の視線は *_calibration.tsv に残す(旧システムと同じ)。
        /// </summary>
        public void ApplyToRecording(string gazePath, StringBuilder report)
        {
            Et5Calibration? cal = _session;
            if (cal == null) return;
            if (!File.Exists(gazePath))
            {
                report.AppendLine("⚠ 視線データが無いため、較正は使いませんでした。");
                return;
            }

            string rawPath = OnePointCalibration.RawGazePathFor(gazePath);
            string calPath = OnePointCalibration.CalibrationPathFor(gazePath);
            string tempPath = gazePath + ".calibrating";
            string record = MultiPointCalibration.BuildRecord(cal.Result, cal.At, cal.Monitor.DeviceName, cal.RawLines,
                CalibrationPlans.Current.Options, CalibrationPlans.Glance.Options);
            try
            {
                if (cal.Result.Model == CalibrationModel.None)
                {
                    File.WriteAllText(calPath, record, new UTF8Encoding(false));
                    report.AppendLine("較正: 補正しない方が合っていたため、視線データは機器のままです。");
                    return;
                }

                string[] lines = File.ReadAllLines(gazePath);
                // 先に補正前を残す。残せなければ補正もしない(元に戻せなくなるため)。
                File.Copy(gazePath, rawPath, overwrite: false);
                OnePointCalibrationApplyResult applied = MultiPointCalibration.Apply(lines, cal.Result.Correction);
                File.WriteAllLines(tempPath, applied.Lines, new UTF8Encoding(false));
                File.Move(tempPath, gazePath, overwrite: true);
                File.WriteAllText(calPath, record, new UTF8Encoding(false));
                report.AppendLine($"較正: 補正しました({applied.CorrectedRows} 行)。");
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                report.AppendLine($"⚠ 較正を使えませんでした(視線データは補正前のままです): {ex.Message}");
            }
        }

        /// <summary>計測の保存が済んだら呼ぶ。</summary>
        public void EndSession()
        {
            bool used = _session != null;
            _session = null;
            if (used) SetStatus("較正: 前回の計測に使いました。次の計測の前に、もう一度較正してください。");
        }

        // ---- トレーニング ----

        /// <summary>トレーニングを視線で操作するときに渡す較正(使っても消えない)。</summary>
        public (GazeCorrection, ScreenMonitor, string)? ForTraining() =>
            _current is { } cal && cal.Result.Succeeded
                ? (cal.Result.Correction, cal.Monitor, $"{cal.At:HH:mm} の{NameOf(cal.Result)}。{AccuracyPhrase(cal)}")
                : null;

        /// <summary>成績の Excel に残す、使った較正の一言(無ければ「なし」)。</summary>
        public string RecordText() =>
            _current is { } cal && cal.Result.Succeeded ? $"{NameOf(cal.Result)} {cal.At:yyyy/MM/dd HH:mm}" : "なし";

        // ---- 文 ----

        private static string NameOf(MultiPointCalibrationResult r) => r.Method switch
        {
            CalibrationMethod.Glance => "較正(一瞬)",
            CalibrationMethod.Dwell => $"較正({r.Points.Count}点)",
            _ => r.Points.Count == 1 ? "1点較正" : $"較正({r.Points.Count}点)",
        };

        /// <summary>ずれの目安(px)。</summary>
        private static double Judge(Et5Calibration cal)
        {
            var r = cal.Result;
            if (r.Method == CalibrationMethod.Glance) return GlanceJudgePx(r);
            if (r.Method == CalibrationMethod.Dwell) return double.IsNaN(r.LooResidualPx) ? 0 : r.LooResidualPx;
            return !double.IsNaN(r.CheckResidualPx) ? r.CheckResidualPx : r.MeanResidualPx;
        }

        private static double GlanceJudgePx(MultiPointCalibrationResult r)
        {
            int k = Math.Max(1, r.Points.Count(p => p.Ok));
            return double.IsNaN(r.LooResidualPx) ? double.NaN : r.LooResidualPx / Math.Sqrt(k);
        }

        private static string Verdict(double px) =>
            px < 15 ? "良好" : px < 30 ? "まずまず" : "大きめ。やり直しをおすすめします";

        private static string AccuracyPhrase(Et5Calibration cal)
        {
            var r = cal.Result;
            if (r.Method == CalibrationMethod.Glance)
            {
                double est = GlanceJudgePx(r);
                return double.IsNaN(est) ? "合い具合は確かめていません" : $"ずれの目安 約 {est:F0} px({Verdict(est)})";
            }
            if (r.Method == CalibrationMethod.Dwell)
            {
                int k = r.Points.Count(p => p.Ok);
                if (double.IsNaN(r.LooResidualPx))
                    return $"見た所が取れた点 {k} / {r.Points.Count}。点が少ないため、合い具合は確かめていません";
                return $"見た所が取れた点 {k} / {r.Points.Count}。ずれの目安 約 {r.LooResidualPx:F0} px({Verdict(r.LooResidualPx)})";
            }
            return $"中央で視線は {r.DescribeCenterDeviation()} ずれていました";
        }

        private string Describe(string? lead)
        {
            string prefix = lead != null ? lead + "\n" : "";
            if (_current is not { } cal) return prefix + "較正: まだです(このまま進むと、視線データは補正しません)";
            var sb = new StringBuilder(prefix);
            sb.Append($"✅ {NameOf(cal.Result)} 済み({cal.At:HH:mm}): {AccuracyPhrase(cal)}。");
            if (cal.Result.Note != null) sb.Append("\n※ " + cal.Result.Note);
            if (Judge(cal) >= 30) sb.Append("\nずれが大きめです。座り直してから、もう一度較正することをおすすめします。");
            else sb.Append("\n「視線を確かめる」で、見ている所に輪が出るかを見られます。");
            return sb.ToString();
        }

        private static string DescribeFailure(MultiPointCalibrationResult result)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"⚠ {NameOf(result)}に失敗しました: {result.FailureReason}");
            if (result.Method == CalibrationMethod.Glance)
            {
                foreach (var g in result.Points.Where(p => !p.Ok).GroupBy(p => p.FailureReason))
                    sb.AppendLine($"・{g.Key}: {g.Count()} 回");
            }
            else
            {
                foreach (var p in result.Points.Where(p => !p.Ok))
                    sb.AppendLine($"・{PositionName(p.TargetX, p.TargetY)}の点: {p.FailureReason}");
            }
            sb.AppendLine("較正なし(視線データは補正しません)の状態です。もう一度「較正する」を押してください。");
            sb.Append("何度も失敗するときは、「ほかの方法」で「一瞬」か「1 点」を選ぶか、座る位置(画面の正面 50〜90 cm)を確かめてください。");
            return sb.ToString();
        }

        private static string PositionName(double x, double y)
        {
            string h = x < 0.34 ? "左" : x > 0.66 ? "右" : "";
            string v = y < 0.34 ? "上" : y > 0.66 ? "下" : "";
            if (h == "" && v == "") return "中央";
            if (h == "") return v == "上" ? "上の真ん中" : "下の真ん中";
            if (v == "") return h == "左" ? "左の真ん中" : "右の真ん中";
            return h + v;
        }
    }
}
