using System;
using System.Collections.Generic;
using System.Linq;
using tobiiEyetrackerAnalysis;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>
    /// 見た時間を足し合わせる較正の判定の値。長さ・距離は画面の高さに対する割合(1° ≒ 0.035H、60 cm から)。
    /// </summary>
    /// <param name="WindowStartSec">印が出てから、目の止まりを探し始めるまで(秒)。</param>
    /// <param name="MaxSec">1 点に印を出しておく最長の時間(秒)。</param>
    /// <param name="TargetDwellSec">印の近くを見た時間の合計がこれに達したら、次の点へ進む(秒)。</param>
    /// <param name="MinDwellSec">印の近くを見た時間の合計がこれに届かなければ、その点は使わない(秒)。</param>
    /// <param name="FixationDispersionFractionOfHeight">止まりとみなす広がり(横の幅 + 縦の幅)の上限。</param>
    /// <param name="MinFixationSamples">止まりとみなす最少の点の数(33 Hz で 3 点 ≒ 0.09 秒)。</param>
    /// <param name="MaxDistanceFractionOfHeight">印からこれより遠い止まりは、印を見たとはみなさない(別の人の較正のずれも入る広さ)。</param>
    /// <param name="ClusterRadiusFractionOfHeight">何度も戻ってきた止まりを「同じ所を見た」とまとめる半径。</param>
    /// <param name="OutlierFractionOfHeight">点ごとのずれの中央値からこれより離れた点は、よそを見たとして平行移動から除く。</param>
    /// <param name="TryLocal">位置で変わる補正を試し、1 点ずつ抜いて確かめたずれが平行移動より小さければ使う(4 点以上)。
    /// 2026-11-19: 以前は 15% 以上小さいときだけ使っていたが、実機 6 回の精度テストでは差が 10% 前後で、
    /// 端(左端・上端)の決まったずれを直せる補正を毎回捨てていた。実機のデータで、平行移動 82 → 位置で変わる補正 77 px(左端 90 → 67 px)。</param>
    /// <param name="LocalSigma">位置で変わる補正の、点の効く広さ(画面の高さに対する割合)。</param>
    /// <param name="LocalLambda">位置で変わる補正の、近くに点が無い所で式だけに戻す強さ。</param>
    /// <param name="CompareWithNoCorrection">1 点ずつ抜いて確かめ、補正しない方が合えば補正しない(3 点以上)。</param>
    public sealed record DwellOptions(
        double WindowStartSec = 0.12,
        double MaxSec = 5.0,
        double TargetDwellSec = 0.8,
        double MinDwellSec = 0.3,
        double FixationDispersionFractionOfHeight = 0.035,
        int MinFixationSamples = 3,
        double MaxDistanceFractionOfHeight = 0.2,
        double ClusterRadiusFractionOfHeight = 0.04,
        double OutlierFractionOfHeight = 0.08,
        bool TryLocal = true,
        double LocalSigma = 0.25,
        double LocalLambda = 0.3,
        bool CompareWithNoCorrection = true)
    {
        public static DwellOptions Default { get; } = new();
    }

    /// <summary>
    /// 見た時間を足し合わせる較正(1 点に数秒見られる人向け。点の数を選べる)。
    ///
    /// 1 点ごとに、最長 <see cref="DwellOptions.MaxSec"/> 秒印を出す。その間に印の近くで目が止まった所を全部集め、
    /// 何度も戻ってきた所(半径 <see cref="DwellOptions.ClusterRadiusFractionOfHeight"/> の中の止まりの時間の合計が
    /// いちばん長い所)を、その点の「見た所」とする。よそ見の止まりは入らない。合計が
    /// <see cref="DwellOptions.TargetDwellSec"/> 秒に達したら次の点へ進む(見られる人は早く終わる)。
    ///
    /// 補正は、平行移動(点ごとのずれの平均)を土台に、4 点以上あれば位置で変わる補正(<see cref="LocalCorrection"/>)も試す。
    /// どれを使うかは、1 点ずつ抜いて残りで当て直し、抜いた点にどれだけ合うかで決める(補正しないとも比べる)。
    /// </summary>
    public static class DwellCalibration
    {
        /// <summary>1 点ぶんの視線(時刻は印が出てからの秒)から、その点の「見た所」を決める。</summary>
        public static CalibrationPointResult MeasurePoint(IReadOnlyList<GazePointData> samples, double targetX, double targetY,
                                                          int widthPx, int heightPx, DwellOptions? options = null)
        {
            options ??= DwellOptions.Default;
            var (cluster, dwell, valid) = BestCluster(samples, targetX, targetY, widthPx, heightPx, options);
            if (valid < options.MinFixationSamples)
                return new(targetX, targetY, double.NaN, double.NaN, double.NaN, 0, valid,
                           "視線が届いていませんでした(目が画面に向いていないか、瞬き)");
            if (cluster == null || dwell < options.MinDwellSec)
                return new(targetX, targetY, double.NaN, double.NaN, double.NaN, 0, valid,
                           cluster == null ? "印の近くで目が止まりませんでした"
                                           : $"印の近くを見た時間が短すぎました({dwell:F1} 秒。{options.MinDwellSec:F1} 秒要ります)");
            double tw = cluster.Sum(f => f.Count);
            double mx = cluster.Sum(f => f.X * f.Count) / tw, my = cluster.Sum(f => f.Y * f.Count) / tw;
            double spread = cluster.Max(f => Math.Sqrt(Math.Pow((f.X - mx) * widthPx, 2) + Math.Pow((f.Y - my) * heightPx, 2)));
            return new(targetX, targetY, mx, my, spread, (int)tw, valid, null);
        }

        /// <summary>印の近くを見た時間の合計(秒)。アプリは表示中にこれを確かめ、<see cref="DwellOptions.TargetDwellSec"/> に達したら次へ進む。</summary>
        public static double DwellSec(IReadOnlyList<GazePointData> samples, double targetX, double targetY, int widthPx, int heightPx,
                                      DwellOptions? options = null) =>
            BestCluster(samples, targetX, targetY, widthPx, heightPx, options ?? DwellOptions.Default).Dwell;

        private static (List<(double X, double Y, double Start, double SpreadPx, int Count)>? Cluster, double Dwell, int Valid) BestCluster(
            IReadOnlyList<GazePointData> samples, double tx, double ty, int w, int h, DwellOptions o)
        {
            var win = samples.Where(s => s.TimeSec >= o.WindowStartSec && s.TimeSec <= o.MaxSec && !double.IsNaN(s.X) && !double.IsNaN(s.Y)
                                         && s.X >= -0.5 && s.X <= 1.5 && s.Y >= -0.5 && s.Y <= 1.5)
                             .OrderBy(s => s.TimeSec).ToList();
            if (win.Count < o.MinFixationSamples) return (null, 0, win.Count);
            var go = new GlanceOptions(FixationDispersionFractionOfHeight: o.FixationDispersionFractionOfHeight, MinFixationSamples: o.MinFixationSamples);
            double maxD = o.MaxDistanceFractionOfHeight * h, rad = o.ClusterRadiusFractionOfHeight * h;
            var near = GlanceCalibration.Fixations(win, w, h, go)
                .Where(f => Dist(f.X, f.Y, tx, ty, w, h) <= maxD).ToList();
            if (near.Count == 0) return (null, 0, win.Count);
            double dt = SampleInterval(win);
            List<(double, double, double, double, int)>? best = null;
            double bestDwell = -1;
            foreach (var c in near)
            {
                var members = near.Where(f => Dist(f.X, f.Y, c.X, c.Y, w, h) <= rad).ToList();
                double d = members.Sum(f => f.Count) * dt;
                if (d > bestDwell) { bestDwell = d; best = members; }
            }
            return (best, bestDwell, win.Count);
        }

        private static double SampleInterval(List<GazePointData> s)
        {
            var d = new List<double>();
            for (int i = 1; i < s.Count; i++) { double v = s[i].TimeSec - s[i - 1].TimeSec; if (v > 0 && v < 0.2) d.Add(v); }
            if (d.Count == 0) return 1.0 / 33;
            d.Sort();
            return d[d.Count / 2];
        }

        /// <summary>点ごとの「見た所」から補正を決める。使える点が無ければ失敗(補正しない)。</summary>
        public static MultiPointCalibrationResult Fit(IReadOnlyList<CalibrationPointResult> points, int widthPx, int heightPx,
                                                      DwellOptions? options = null)
        {
            options ??= DwellOptions.Default;
            var ok = points.Where(p => p.Ok).ToList();
            if (ok.Count == 0)
                return new MultiPointCalibrationResult(false, $"どの点も、印の近くを見た所が取れませんでした({points.Count} 点中 0 点)。",
                    GazeCorrection.Identity, CalibrationModel.Offset, points.ToList(), widthPx, heightPx) { Method = CalibrationMethod.Dwell };

            var keep = KeepConsistent(ok, widthPx, heightPx, options);
            GazeCorrection corr = OffsetOf(keep);
            CalibrationModel model = CalibrationModel.Offset;
            string? note = null;
            double loo = double.NaN;

            if (keep.Count >= 3)
            {
                double looOff = Loo(keep, k => OffsetOf(k), widthPx, heightPx);
                loo = looOff;
                if (options.TryLocal && keep.Count >= 4)
                {
                    double looLocal = Loo(keep, k => LocalOf(k, widthPx, heightPx, options), widthPx, heightPx);
                    if (looLocal < looOff)
                    {
                        corr = LocalOf(keep, widthPx, heightPx, options); model = CalibrationModel.Local; loo = looLocal;
                        note = $"位置で変わる補正を使います(1 点ずつ抜いて確かめたずれ: 位置で変わる補正 {looLocal:F0} px・平行移動だけ {looOff:F0} px)。";
                    }
                }
                if (options.CompareWithNoCorrection)
                {
                    double looNone = Median(keep.Select(p => Residual(p, GazeCorrection.Identity, widthPx, heightPx)));
                    if (looNone <= loo)
                    {
                        corr = GazeCorrection.Identity; model = CalibrationModel.None;
                        note = $"補正しない方が合っていたため(1 点ずつ抜いて確かめたずれ: 補正なし {looNone:F0} px・補正 {loo:F0} px)、補正しません(機器の視線をそのまま使います)。";
                        loo = looNone;
                    }
                }
            }
            if (ok.Count > keep.Count)
                note = (note != null ? note + " " : "") + $"ずれが他の点と合わない {ok.Count - keep.Count} 点(よそを見ていた)は除きました。";
            if (ok.Count < points.Count)
                note = (note != null ? note + " " : "") + $"{points.Count - ok.Count} 点は見た所が取れませんでした。";

            var outPts = points.Select(p => p.Ok
                ? p with { ResidualPx = Residual(p, corr, widthPx, heightPx), UsedInFit = model != CalibrationModel.None && keep.Contains(p) }
                : p).ToList();
            return new MultiPointCalibrationResult(true, null, corr, model, outPts, widthPx, heightPx, note)
            {
                Method = CalibrationMethod.Dwell, LooResidualPx = loo,
            };
        }

        /// <summary>点ごとのずれの中央値から離れた点(よそを見ていた)を除く。除くと半分未満になるなら除かない。</summary>
        private static List<CalibrationPointResult> KeepConsistent(List<CalibrationPointResult> ok, int w, int h, DwellOptions o)
        {
            double mx = Median(ok.Select(p => p.TargetX - p.MeasuredX)), my = Median(ok.Select(p => p.TargetY - p.MeasuredY));
            double lim = o.OutlierFractionOfHeight * h;
            var keep = ok.Where(p => Math.Sqrt(Math.Pow((p.TargetX - p.MeasuredX - mx) * w, 2) + Math.Pow((p.TargetY - p.MeasuredY - my) * h, 2)) <= lim).ToList();
            return keep.Count * 2 >= ok.Count && keep.Count > 0 ? keep : ok;
        }

        /// <summary>1 点ずつ抜いて、残りで作った補正で抜いた点を当てたときのずれの中央値(px)。</summary>
        private static double Loo(List<CalibrationPointResult> pts, Func<List<CalibrationPointResult>, GazeCorrection> fit, int w, int h)
        {
            var res = new List<double>();
            for (int i = 0; i < pts.Count; i++)
                res.Add(Residual(pts[i], fit(pts.Where((_, j) => j != i).ToList()), w, h));
            return Median(res);
        }

        private static GazeCorrection OffsetOf(IReadOnlyList<CalibrationPointResult> g) =>
            GazeCorrection.Offset(g.Average(p => p.TargetX - p.MeasuredX), g.Average(p => p.TargetY - p.MeasuredY));

        /// <summary>平行移動を土台に、点ごとに残ったずれを位置で混ぜて足す補正。</summary>
        internal static GazeCorrection LocalOf(IReadOnlyList<CalibrationPointResult> g, int w, int h, DwellOptions o)
        {
            var off = OffsetOf(g);
            var terms = g.Select(p =>
            {
                var (cx, cy) = off.Apply(p.MeasuredX, p.MeasuredY);
                return (p.MeasuredX, p.MeasuredY, p.TargetX - cx, p.TargetY - cy);
            }).ToList();
            return off with { Local = new LocalCorrection(terms, o.LocalSigma, o.LocalLambda, (double)w / h) };
        }

        private static double Residual(CalibrationPointResult p, GazeCorrection c, int w, int h)
        {
            var (x, y) = c.Apply(p.MeasuredX, p.MeasuredY);
            return Dist(x, y, p.TargetX, p.TargetY, w, h);
        }

        private static double Dist(double x1, double y1, double x2, double y2, int w, int h) =>
            Math.Sqrt(Math.Pow((x1 - x2) * w, 2) + Math.Pow((y1 - y2) * h, 2));

        private static double Median(IEnumerable<double> values)
        {
            var v = values.OrderBy(x => x).ToList();
            if (v.Count == 0) return double.NaN;
            return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
        }
    }

    /// <summary>精度テストの 1 点ぶん: 機器のままと補正の後の、印からのずれ(px)。</summary>
    public sealed record AccuracyPoint(double TargetX, double TargetY, bool Ok, double RawErrorPx, double CorrectedErrorPx, string? FailureReason);

    /// <summary>精度テストのまとめ(補正の後のずれの中央値・平均、端と中央の比較)。</summary>
    public sealed record AccuracySummary(IReadOnlyList<AccuracyPoint> Points, double MedianRawPx, double MedianCorrectedPx,
                                         double MeanCorrectedPx, double MaxCorrectedPx, double EdgeMedianCorrectedPx, double InnerMedianCorrectedPx)
    {
        public int Measured => Points.Count(p => p.Ok);
    }

    /// <summary>
    /// 精度テスト: 較正に使っていない場所に印を出し、見た所(<see cref="DwellCalibration.MeasurePoint"/>)と印のずれを、
    /// 機器のまま・今の補正の後で比べる。測る数を変えた較正どうしの精度を比べるため。
    /// </summary>
    public static class AccuracyTest
    {
        /// <summary>画面の端(縁から 20% 以内)の点とみなすか。</summary>
        public static bool IsEdge(double x, double y) => x <= 0.2 || x >= 0.8 || y <= 0.2 || y >= 0.8;

        public static AccuracySummary Evaluate(IReadOnlyList<CalibrationPointResult> measured, GazeCorrection correction, int widthPx, int heightPx)
        {
            var pts = measured.Select(m =>
            {
                if (!m.Ok) return new AccuracyPoint(m.TargetX, m.TargetY, false, double.NaN, double.NaN, m.FailureReason);
                var (cx, cy) = correction.Apply(m.MeasuredX, m.MeasuredY);
                double raw = Math.Sqrt(Math.Pow((m.MeasuredX - m.TargetX) * widthPx, 2) + Math.Pow((m.MeasuredY - m.TargetY) * heightPx, 2));
                double cor = Math.Sqrt(Math.Pow((cx - m.TargetX) * widthPx, 2) + Math.Pow((cy - m.TargetY) * heightPx, 2));
                return new AccuracyPoint(m.TargetX, m.TargetY, true, raw, cor, null);
            }).ToList();
            var ok = pts.Where(p => p.Ok).ToList();
            double Med(IEnumerable<double> v) { var l = v.OrderBy(x => x).ToList(); return l.Count == 0 ? double.NaN : l.Count % 2 == 1 ? l[l.Count / 2] : (l[l.Count / 2 - 1] + l[l.Count / 2]) / 2; }
            return new AccuracySummary(pts,
                Med(ok.Select(p => p.RawErrorPx)), Med(ok.Select(p => p.CorrectedErrorPx)),
                ok.Count == 0 ? double.NaN : ok.Average(p => p.CorrectedErrorPx),
                ok.Count == 0 ? double.NaN : ok.Max(p => p.CorrectedErrorPx),
                Med(ok.Where(p => IsEdge(p.TargetX, p.TargetY)).Select(p => p.CorrectedErrorPx)),
                Med(ok.Where(p => !IsEdge(p.TargetX, p.TargetY)).Select(p => p.CorrectedErrorPx)));
        }
    }
}
