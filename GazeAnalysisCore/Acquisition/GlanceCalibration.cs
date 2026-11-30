using System;
using System.Collections.Generic;
using System.Linq;
using tobiiEyetrackerAnalysis;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>どの止まりを「印を見た」とみなすか。</summary>
    public enum GlancePick
    {
        /// <summary>印が出てから最初に、印の近く(<see cref="GlanceOptions.MaxGlanceDistanceFractionOfHeight"/> 以内)で止まった所。</summary>
        First,
        /// <summary>印の近くで止まった所のうち、印にいちばん近い所。</summary>
        Closest,
    }

    /// <summary>
    /// 一瞬の目の止まりを集める較正の判定の値。長さ・距離は画面の高さに対する割合(1° ≒ 0.035H、60 cm から)。
    /// </summary>
    /// <param name="WindowStartSec">印が出てから、目の止まりを探し始めるまで(秒)。これより前は、前の所を見ている。</param>
    /// <param name="WindowEndSec">印が出てから、目の止まりを探し終えるまで(秒)。</param>
    /// <param name="FixationDispersionFractionOfHeight">止まりとみなす広がり(横の幅 + 縦の幅)の上限。</param>
    /// <param name="MinFixationSamples">止まりとみなす最少の点の数(33 Hz で 3 点 ≒ 0.09 秒)。</param>
    /// <param name="MaxGlanceDistanceFractionOfHeight">印からこれより遠い止まりは、印を見たとはみなさない(別の人の較正のずれも入る広さ)。</param>
    /// <param name="OutlierFractionOfHeight">回ごとのずれの中央値からこれより離れた回は、よそを見たとして除く。</param>
    /// <param name="MinGlances">補正に要る、使える回の最少。</param>
    /// <param name="Pick">どの止まりを使うか。模擬では Closest の方が良かった(First は目が印の手前に止まる一瞬を拾う)。</param>
    /// <param name="CompareWithNoCorrection">1 回ずつ抜いて確かめ(抜いた回を残りの回の補正で当てる)、補正しない方が合えば補正しない。</param>
    public sealed record GlanceOptions(
        double WindowStartSec = 0.12,
        double WindowEndSec = 1.8,
        double FixationDispersionFractionOfHeight = 0.035,
        int MinFixationSamples = 3,
        double MaxGlanceDistanceFractionOfHeight = 0.2,
        double OutlierFractionOfHeight = 0.05,
        int MinGlances = 3,
        GlancePick Pick = GlancePick.Closest,
        bool CompareWithNoCorrection = true)
    {
        public static GlanceOptions Default { get; } = new();
    }

    /// <summary>
    /// 一瞬の目の止まりを集める較正(見続けられない人向け)。
    ///
    /// 目を引く印を、場所を変えて短く何度も出す。人は新しく出たものに反射的に目を向けるので、印が出てから
    /// 0.12〜1.8 秒の間に、印の近くで目が 0.1 秒ほど止まった所(いちばん印に近いもの)を、その回の「印を見た所」とする
    /// (見続けてもらう必要がない)。止まりが見つかったら 0.15 秒後に次の印へ進む(<see cref="EarlyEndSec"/>)。
    /// 回ごとのずれ(印 − 止まった所)の中央値から大きく外れる回(よそ見)を除いて平均し、平行移動だけを直す。
    /// 確かめの点の代わりに、1 回ずつ抜いて残りで当て直し、抜いた回にどれだけ合うかで精度を見積もる。
    /// 補正しない方がそれで合っていれば補正しない(機器の較正が本人に合っている人に、ずれを足さない)。
    ///
    /// 結果は <see cref="MultiPointCalibrationResult"/>(点 = 回)で返し、記録・補正の当て方は多点の較正と同じにする。
    /// </summary>
    public static class GlanceCalibration
    {
        /// <summary>
        /// 1 回ぶんの視線(時刻は印が出てからの秒)から、印を見た一瞬の止まりを探す。見つからなければ FailureReason に理由。
        /// SpreadPx は止まりの広がり、UsedSamples は止まりの点の数。
        /// </summary>
        public static CalibrationPointResult MeasureGlance(IReadOnlyList<GazePointData> samples, double targetX, double targetY,
                                                           int widthPx, int heightPx, GlanceOptions? options = null)
        {
            options ??= GlanceOptions.Default;
            var win = samples.Where(s => s.TimeSec >= options.WindowStartSec && s.TimeSec <= options.WindowEndSec
                                         && !double.IsNaN(s.X) && !double.IsNaN(s.Y))
                             .OrderBy(s => s.TimeSec).ToList();
            if (win.Count < options.MinFixationSamples)
                return new(targetX, targetY, double.NaN, double.NaN, double.NaN, 0, win.Count,
                           "視線が届いていませんでした(目が画面に向いていないか、瞬き)");

            var fixations = Fixations(win, widthPx, heightPx, options);
            double maxD = options.MaxGlanceDistanceFractionOfHeight * heightPx;
            var near = fixations.Select(f => (f, d: Dist(f.X, f.Y, targetX, targetY, widthPx, heightPx)))
                                .Where(v => v.d <= maxD).ToList();
            if (near.Count == 0)
                return new(targetX, targetY, double.NaN, double.NaN, double.NaN, 0, win.Count,
                           fixations.Count == 0 ? "目が止まりませんでした(ずっと動いていた)" : "印の近くで目が止まりませんでした(別の所を見ていた)");

            var pick = options.Pick == GlancePick.First ? near.OrderBy(v => v.f.Start).First() : near.OrderBy(v => v.d).First();
            return new(targetX, targetY, pick.f.X, pick.f.Y, pick.f.SpreadPx, pick.f.Count, win.Count, null);
        }

        /// <summary>
        /// その回を早めに切り上げてよい時刻(印が出てからの秒)。印の近くで目が止まったのが分かってから
        /// <paramref name="graceSec"/> 秒後(ただし <paramref name="minSec"/> より前には切らない)。見つからなければ maxSec。
        /// アプリは表示中にこれを繰り返し確かめ、反応の早い人では次の印へ早く進む(反応の遅い人には maxSec まで待つ)。
        /// </summary>
        public static double EarlyEndSec(IReadOnlyList<GazePointData> samples, double targetX, double targetY, int widthPx, int heightPx,
                                         GlanceOptions options, double maxSec, double graceSec = 0.15, double minSec = 0.5)
        {
            var sorted = samples.OrderBy(s => s.TimeSec).ToList();
            for (int k = options.MinFixationSamples; k <= sorted.Count; k++)
            {
                double now = sorted[k - 1].TimeSec;
                if (now < options.WindowStartSec) continue;
                var g = MeasureGlance(sorted.Take(k).ToList(), targetX, targetY, widthPx, heightPx, options);
                if (g.Ok) return Math.Min(maxSec, Math.Max(minSec, now + graceSec));
            }
            return maxSec;
        }

        /// <summary>
        /// 回ごとの止まりから、平行移動の補正を求める。使える回が <see cref="GlanceOptions.MinGlances"/> に足りなければ失敗
        /// (補正しない)。確かめは 1 回ずつ抜いての当て直し(<see cref="MultiPointCalibrationResult.LooResidualPx"/>)。
        /// </summary>
        public static MultiPointCalibrationResult Fit(IReadOnlyList<CalibrationPointResult> glances, int widthPx, int heightPx,
                                                      GlanceOptions? options = null)
        {
            options ??= GlanceOptions.Default;
            var ok = glances.Where(g => g.Ok).ToList();
            MultiPointCalibrationResult Fail(string why) =>
                new(false, why, GazeCorrection.Identity, CalibrationModel.Offset, glances.ToList(), widthPx, heightPx)
                { Method = CalibrationMethod.Glance };
            if (ok.Count < options.MinGlances)
                return Fail($"印を見た所が {ok.Count} 回しか取れませんでした({glances.Count} 回中。{options.MinGlances} 回要ります)。");

            // よそ見の回を除く: ずれの中央値から離れた回
            double mx = Median(ok.Select(g => g.TargetX - g.MeasuredX)), my = Median(ok.Select(g => g.TargetY - g.MeasuredY));
            double lim = options.OutlierFractionOfHeight * heightPx;
            var keep = ok.Where(g => Math.Sqrt(Math.Pow((g.TargetX - g.MeasuredX - mx) * widthPx, 2) + Math.Pow((g.TargetY - g.MeasuredY - my) * heightPx, 2)) <= lim).ToList();
            if (keep.Count < Math.Min(options.MinGlances, 2) || keep.Count * 2 < ok.Count)
                return Fail($"回ごとの見た所がばらばらでした(そろった回 {keep.Count} / {ok.Count})。");

            GazeCorrection corr = OffsetOf(keep);

            // 1 回ずつ抜いて確かめる: 抜いた回を、残りの回の補正で当てたずれ / 補正しないときのずれ
            double loo = double.NaN, looNone = double.NaN;
            if (keep.Count >= 2)
            {
                var withC = new List<double>(); var none = new List<double>();
                for (int i = 0; i < keep.Count; i++)
                {
                    var rest = keep.Where((_, j) => j != i).ToList();
                    withC.Add(Residual(keep[i], OffsetOf(rest), widthPx, heightPx));
                    none.Add(Residual(keep[i], GazeCorrection.Identity, widthPx, heightPx));
                }
                loo = Median(withC); looNone = Median(none);
            }

            CalibrationModel model = CalibrationModel.Offset;
            string? note = null;
            if (options.CompareWithNoCorrection && !double.IsNaN(loo) && looNone <= loo)
            {
                corr = GazeCorrection.Identity; model = CalibrationModel.None;
                note = $"補正しない方が合っていたため(抜いて確かめたずれ: 補正なし {looNone:F0} px・補正 {loo:F0} px)、補正しません(機器の視線をそのまま使います)。";
                loo = looNone;
            }
            if (ok.Count > keep.Count)
                note = (note != null ? note + " " : "") + $"よそを見ていた {ok.Count - keep.Count} 回は除きました。";

            var outPts = glances.Select(g => g.Ok
                ? g with { ResidualPx = Residual(g, corr, widthPx, heightPx), UsedInFit = model != CalibrationModel.None && keep.Contains(g) }
                : g).ToList();
            return new MultiPointCalibrationResult(true, null, corr, model, outPts, widthPx, heightPx, note)
            {
                Method = CalibrationMethod.Glance, LooResidualPx = loo,
            };
        }

        private static GazeCorrection OffsetOf(IReadOnlyList<CalibrationPointResult> g) =>
            GazeCorrection.Offset(g.Average(p => p.TargetX - p.MeasuredX), g.Average(p => p.TargetY - p.MeasuredY));

        /// <summary>目の止まり(広がりの上限以内に続いた点のかたまり。I-DT)。位置は平均、Start は始めの時刻。</summary>
        internal static List<(double X, double Y, double Start, double SpreadPx, int Count)> Fixations(
            List<GazePointData> s, int w, int h, GlanceOptions o)
        {
            var res = new List<(double, double, double, double, int)>();
            double maxDisp = o.FixationDispersionFractionOfHeight * h;
            int i = 0;
            while (i + o.MinFixationSamples <= s.Count)
            {
                int j = i + o.MinFixationSamples;   // [i, j)
                if (Disp(s, i, j, w, h) > maxDisp) { i++; continue; }
                while (j < s.Count && Disp(s, i, j + 1, w, h) <= maxDisp) j++;
                var seg = s.Skip(i).Take(j - i).ToList();
                res.Add((seg.Average(p => p.X), seg.Average(p => p.Y), seg[0].TimeSec, Disp(s, i, j, w, h), seg.Count));
                i = j;
            }
            return res;
        }

        private static double Disp(List<GazePointData> s, int a, int b, int w, int h)
        {
            double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
            for (int k = a; k < b; k++)
            {
                minX = Math.Min(minX, s[k].X); maxX = Math.Max(maxX, s[k].X);
                minY = Math.Min(minY, s[k].Y); maxY = Math.Max(maxY, s[k].Y);
            }
            return (maxX - minX) * w + (maxY - minY) * h;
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
}
