using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using tobiiEyetrackerAnalysis;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>
    /// 視線の補正の式(正規化座標 0〜1)。x' = Ax·x + Bx·y + Cx、y' = Ay·x + By·y + Cy。
    /// 平行移動だけなら Ax = By = 1、Bx = Ay = 0。
    /// </summary>
    public sealed record GazeCorrection(double Ax, double Bx, double Cx, double Ay, double By, double Cy)
    {
        public static GazeCorrection Identity { get; } = new(1, 0, 0, 0, 1, 0);

        /// <summary>平行移動だけの補正(1点較正と同じ)。</summary>
        public static GazeCorrection Offset(double dx, double dy) => new(1, 0, dx, 0, 1, dy);

        /// <summary>
        /// 位置で変わる補正(無ければ null)。式を当てた後に、測った点の近くほど、その点に残ったずれを足す
        /// (<see cref="LocalCorrection"/>)。画面の端で、ずれ方が中央と違う人のため。
        /// </summary>
        public LocalCorrection? Local { get; init; }

        public (double X, double Y) Apply(double x, double y)
        {
            double ax = Ax * x + Bx * y + Cx, ay = Ay * x + By * y + Cy;
            if (Local == null) return (ax, ay);
            var (dx, dy) = Local.ResidualAt(x, y);
            return (ax + dx, ay + dy);
        }

        /// <summary>平行移動だけか(拡大縮小・傾き・位置で変わる補正を含まないか)。</summary>
        public bool IsOffsetOnly => Ax == 1 && Bx == 0 && Ay == 0 && By == 1 && Local == null;

        /// <summary>記録用の 1 行(6 つの係数。位置で変わる補正があれば、その点の数)。</summary>
        public string Describe()
        {
            var ci = CultureInfo.InvariantCulture;
            return $"x' = {Ax.ToString("F6", ci)}·x {Sign(Bx)}·y {Sign(Cx)}, y' = {Ay.ToString("F6", ci)}·x {Sign(By)}·y {Sign(Cy)}" +
                   (Local != null ? $" + 位置で変わる補正({Local.Points.Count} 点)" : "");
            static string Sign(double v) => (v < 0 ? "- " : "+ ") + Math.Abs(v).ToString("F6", CultureInfo.InvariantCulture);
        }

        public bool Equals(GazeCorrection? o) => o is not null && Ax == o.Ax && Bx == o.Bx && Cx == o.Cx && Ay == o.Ay && By == o.By && Cy == o.Cy
                                                 && ReferenceEquals(Local, o.Local);
        public override int GetHashCode() => HashCode.Combine(Ax, Bx, Cx, Ay, By, Cy, Local);
    }

    /// <summary>
    /// 位置で変わる補正: 測った点(機器の視線の位置 X, Y)ごとに、式を当てた後に残ったずれ(Dx, Dy)を持ち、
    /// 画面のある位置では、近い点ほど重く(ガウスの重み、幅 Sigma。画面の高さに対する割合)混ぜて足す。
    /// 重みの合計に Lambda を足して割るので、近くに測った点が無い所では 0(式だけ)に近づく(1 点の測りそこねで暴れない)。
    /// </summary>
    /// <param name="Aspect">画面の横 ÷ 縦(距離を画面の高さの単位で測るため)。</param>
    public sealed record LocalCorrection(IReadOnlyList<(double X, double Y, double Dx, double Dy)> Points, double Sigma, double Lambda, double Aspect)
    {
        public (double Dx, double Dy) ResidualAt(double x, double y)
        {
            double sw = 0, sx = 0, sy = 0;
            foreach (var p in Points)
            {
                double ddx = (x - p.X) * Aspect, ddy = y - p.Y;
                double w = Math.Exp(-(ddx * ddx + ddy * ddy) / (2 * Sigma * Sigma));
                sw += w; sx += w * p.Dx; sy += w * p.Dy;
            }
            double d = sw + Lambda;
            return d <= 0 ? (0, 0) : (sx / d, sy / d);
        }
    }

    /// <summary>較正の方法。</summary>
    public enum CalibrationMethod
    {
        /// <summary>点を順に見続けてもらう(<see cref="MultiPointCalibration"/>)。</summary>
        Points,
        /// <summary>目を引く印を短く何度も出し、一瞬の目の止まりを集める(<see cref="GlanceCalibration"/>)。見続けられない人向け。</summary>
        Glance,
        /// <summary>選んだ数の点に最長 5 秒ずつ印を出し、途切れ途切れでも印の近くを見た時間を足し合わせる(<see cref="DwellCalibration"/>)。</summary>
        Dwell,
    }

    /// <summary>補正の式の形。点の数で決まる。</summary>
    public enum CalibrationModel
    {
        /// <summary>平行移動だけ(1 点以上)。</summary>
        Offset,
        /// <summary>縦横それぞれの拡大縮小と平行移動(3 点以上。傾きは直さない)。</summary>
        ScaleOffset,
        /// <summary>拡大縮小・傾き・平行移動(4 点以上)。</summary>
        Affine,
        /// <summary>補正しない(機器の視線をそのまま使う)。確かめの点で、補正しない方が合っていたとき。</summary>
        None,
        /// <summary>平行移動 + 位置で変わる補正(<see cref="LocalCorrection"/>)。</summary>
        Local,
    }

    /// <summary>多点の較正の判定に使う値。</summary>
    /// <param name="TrimStartSec">各点の記録の始めから捨てる秒数(目が向くのを待つ)。</param>
    /// <param name="MinSamples">各点で使う点の最小数。</param>
    /// <param name="ClusterRadiusFractionOfHeight">注視のかたまりとみなす半径(モニタの高さに対する割合)。よそ見・跳びを除く。</param>
    /// <param name="MinClusterFraction">かたまりに入る点の割合の下限。これより少なければ、その点は見続けていなかったとみなす。</param>
    /// <param name="MaxSpreadFractionOfHeight">かたまりのばらつき(中央値からの距離の中央値)の上限。</param>
    /// <param name="MaxOffsetFractionOfHeight">中央のずれの上限。超えたら機器側の較正が合っていないか、別の所を見ていた。</param>
    /// <param name="MaxScaleError">拡大縮小の許す範囲(1 ± この値)。超えたら式がおかしいとみなし、平行移動だけにする。
    /// 実機(Tobii 本体の較正の後)のずれはほぼ平行移動で、拡大縮小はあっても数 % なので狭くしてある。</param>
    /// <param name="MinCheckGainPx">確かめの点で、拡大縮小の式が平行移動だけより何 px 以上良くないといけないか(これと 2 割の小さくなり方の両方)。</param>
    /// <param name="OffsetFromAllPoints">平行移動の量を、使えた点すべてから求めるか(false なら中央の点だけ。以前の 1 点較正と同じ)。
    /// 点ごとのずれの中央値から大きく外れる点(測りそこね)は除いて平均する。</param>
    /// <param name="ContinueWithoutCenter">中央の点が使えなくても、ほかに使える点があれば平行移動で較正を続けるか。
    /// 注視が続きにくい人で、中央の 1 点のために全部やり直しにならないように。</param>
    /// <param name="CompareWithNoCorrection">確かめの点で「補正しない」とも比べ、補正しない方が合っていれば補正しないか。
    /// 機器の較正(Tobii 本体)がもともと合っている人に、測りそこねの分のずれを足さないように。</param>
    /// <param name="MinGainOverNoCorrectionPx">補正を使うには、確かめの点で補正しないより何 px 以上良くないといけないか。</param>
    /// <param name="MaxPointResidualFractionOfHeight">式を当てた後の各点の残りの上限。超えた点は外して当て直す。</param>
    /// <param name="MaxCheckResidualFractionOfHeight">確かめの点に残るずれの上限。超えたら較正を失敗にする(合っていない補正を使わない)。</param>
    public sealed record MultiPointCalibrationOptions(
        double TrimStartSec = 0.25,
        int MinSamples = 15,
        double ClusterRadiusFractionOfHeight = 0.04,
        double MinClusterFraction = 0.5,
        double MaxSpreadFractionOfHeight = 0.05,
        double MaxOffsetFractionOfHeight = 0.25,
        double MaxScaleError = 0.06,
        double MaxPointResidualFractionOfHeight = 0.035,
        double MaxCheckResidualFractionOfHeight = 0.035,
        double MinCheckGainPx = 5,
        bool OffsetFromAllPoints = true,
        bool ContinueWithoutCenter = true,
        bool CompareWithNoCorrection = true,
        double MinGainOverNoCorrectionPx = 0)
    {
        public static MultiPointCalibrationOptions Default { get; } = new();
    }

    /// <summary>1 点ぶんの計測。</summary>
    /// <param name="TargetX">点の位置(正規化)。</param>
    /// <param name="MeasuredX">注視のかたまりの中央値(正規化)。取れなければ NaN。</param>
    /// <param name="SpreadPx">かたまりのばらつき(物理px)。</param>
    /// <param name="UsedSamples">かたまりに入った点の数。</param>
    /// <param name="ValidSamples">記録された有効な点の数。</param>
    /// <param name="FailureReason">この点を使えない理由。使えれば null。</param>
    /// <param name="ResidualPx">式を当てた後に、この点に残るずれ(物理px)。式に使わなかった点も測る。</param>
    /// <param name="UsedInFit">式を求めるのに使ったか。</param>
    public sealed record CalibrationPointResult(
        double TargetX, double TargetY, double MeasuredX, double MeasuredY, double SpreadPx,
        int UsedSamples, int ValidSamples, string? FailureReason, double ResidualPx = double.NaN, bool UsedInFit = false)
    {
        public bool Ok => FailureReason == null;
    }

    /// <summary>較正の結果。</summary>
    public sealed record MultiPointCalibrationResult(
        bool Succeeded,
        string? FailureReason,
        GazeCorrection Correction,
        CalibrationModel Model,
        IReadOnlyList<CalibrationPointResult> Points,
        int WidthPx,
        int HeightPx,
        string? Note = null,
        CalibrationPointResult? Check = null)
    {
        /// <summary>確かめの点(式に使っていない点)に残るずれ(物理px)。確かめていない・確かめの点を見ていなければ NaN。</summary>
        public double CheckResidualPx => Check is { Ok: true } c ? c.ResidualPx : double.NaN;

        /// <summary>どの方法の較正か(点を見続ける / 一瞬の目の止まりを集める)。</summary>
        public CalibrationMethod Method { get; init; } = CalibrationMethod.Points;

        /// <summary>一瞬の目の止まりを集める較正で、1 回ずつ抜いて残りの回の補正で当てたときのずれ(物理px、中央値)。それ以外は NaN。</summary>
        public double LooResidualPx { get; init; } = double.NaN;

        /// <summary>式を当てた後に点に残るずれの平均(物理px)。使った点だけ。1 点なら 0 になる(確かめられない)。</summary>
        public double MeanResidualPx => Points.Where(p => p.UsedInFit && !double.IsNaN(p.ResidualPx)).Select(p => p.ResidualPx).DefaultIfEmpty(double.NaN).Average();

        /// <summary>中央での補正量(物理px)。右・下が正。</summary>
        public (double X, double Y) CenterShiftPx
        {
            get
            {
                var (x, y) = Correction.Apply(0.5, 0.5);
                return ((x - 0.5) * WidthPx, (y - 0.5) * HeightPx);
            }
        }

        /// <summary>使った点の数。</summary>
        public int UsedPoints => Points.Count(p => p.UsedInFit);

        /// <summary>視線がどちらにずれていたか(画面の中央で。補正はその逆向き)。例: 「左に 23 px・上に 10 px」。</summary>
        public string DescribeCenterDeviation()
        {
            var (sx, sy) = CenterShiftPx;
            double dx = -sx, dy = -sy;
            string h = Math.Abs(dx) < 0.5 ? "左右 0 px" : (dx < 0 ? "左に " : "右に ") + $"{Math.Abs(dx):F0} px";
            string v = Math.Abs(dy) < 0.5 ? "上下 0 px" : (dy < 0 ? "上に " : "下に ") + $"{Math.Abs(dy):F0} px";
            return $"{h}・{v}";
        }
    }

    /// <summary>
    /// 画面の何点かを順に見てもらって、視線のずれを直す較正。
    ///
    /// 各点では、記録の始め(目が向くまで)を捨て、残りの視線から「注視のかたまり」を探す
    /// (中央値のまわり半径 r に入る点の中央値を 3 回とり直す)。よそ見・瞬きの前後・跳びはかたまりに入らない。
    /// かたまりが小さすぎる・ばらつきが大きすぎる点は使わない。
    ///
    /// 点がそろえば、点の数に合わせて補正の式を最小二乗で求める(1 点: 平行移動、3 点: 縦横の拡大縮小も、
    /// 4 点以上: 傾きも)。式を当てても大きくずれが残る点は外して当て直す。拡大縮小が ±15% を超えるなど
    /// 式がおかしいときは、中央の点だけで平行移動にする(1点較正と同じ)。
    /// </summary>
    public static class MultiPointCalibration
    {
        /// <summary>1 点ぶんの視線(時刻はその点の記録の始めからの秒)から、注視した位置を求める。</summary>
        public static CalibrationPointResult MeasurePoint(
            IReadOnlyList<GazePointData> samples, double targetX, double targetY, int widthPx, int heightPx,
            MultiPointCalibrationOptions? options = null)
        {
            options ??= MultiPointCalibrationOptions.Default;
            CalibrationPointResult Fail(string why, double mx = double.NaN, double my = double.NaN, double sp = double.NaN, int used = 0) =>
                new(targetX, targetY, mx, my, sp, used, samples.Count, why);

            var pts = samples.Where(p => p.TimeSec >= options.TrimStartSec && !double.IsNaN(p.X) && !double.IsNaN(p.Y)).ToList();
            if (pts.Count < options.MinSamples)
                return Fail($"使える視線が {pts.Count} 点しかありません(最低 {options.MinSamples} 点)。瞬きが多いか、目を捉えられていません。", used: pts.Count);

            double r = options.ClusterRadiusFractionOfHeight * heightPx;
            double cx = Median(pts.Select(p => p.X)), cy = Median(pts.Select(p => p.Y));
            List<GazePointData> cluster = pts;
            for (int i = 0; i < 3; i++)
            {
                double ax = cx, ay = cy;
                cluster = pts.Where(p => Dist(p.X, p.Y, ax, ay, widthPx, heightPx) <= r).ToList();
                if (cluster.Count == 0) break;
                cx = Median(cluster.Select(p => p.X));
                cy = Median(cluster.Select(p => p.Y));
            }
            if (cluster.Count < Math.Max(options.MinSamples, options.MinClusterFraction * pts.Count))
                return Fail($"点を見続けていませんでした(1 か所に {cluster.Count}/{pts.Count} 点)。", cx, cy, double.NaN, cluster.Count);

            double spread = Median(cluster.Select(p => Dist(p.X, p.Y, cx, cy, widthPx, heightPx)));
            double maxSpread = options.MaxSpreadFractionOfHeight * heightPx;
            if (spread > maxSpread)
                return Fail($"視線が安定していません(ばらつき {spread:F0} px、上限 {maxSpread:F0} px)。", cx, cy, spread, cluster.Count);

            return new CalibrationPointResult(targetX, targetY, cx, cy, spread, cluster.Count, samples.Count, null);
        }

        /// <summary>点ごとの計測から補正の式を求める。points の先頭は画面の中央の点にすること(平行移動に戻すときに使う)。</summary>
        public static MultiPointCalibrationResult Fit(
            IReadOnlyList<CalibrationPointResult> points, CalibrationModel model, int widthPx, int heightPx,
            MultiPointCalibrationOptions? options = null)
        {
            options ??= MultiPointCalibrationOptions.Default;
            if (points.Count == 0) throw new ArgumentException("点がありません。", nameof(points));

            MultiPointCalibrationResult FailAll(string why) =>
                new(false, why, GazeCorrection.Identity, model, points.ToList(), widthPx, heightPx);

            var center = points[0];
            var okPoints = points.Where(p => p.Ok).ToList();
            string? note = null;
            if (!center.Ok)
            {
                if (!options.ContinueWithoutCenter || okPoints.Count == 0)
                    return FailAll($"中央の点: {center.FailureReason} 点を見続けてもらってからやり直してください。");
                note = $"中央の点は使えなかったため({center.FailureReason})、ほかの {okPoints.Count} 点で平行移動だけ直しました。";
            }

            // ずれの大きさ: 中央の点(使えなければ、使えた点のずれの中央値)で見る。
            double maxOff = options.MaxOffsetFractionOfHeight * heightPx;
            var (odx, ody) = center.Ok ? (center.TargetX - center.MeasuredX, center.TargetY - center.MeasuredY) : MedianShift(okPoints);
            double offPx = Math.Sqrt(Math.Pow(odx * widthPx, 2) + Math.Pow(ody * heightPx, 2));
            if (offPx > maxOff)
                return FailAll($"ずれが大きすぎます({(center.Ok ? "中央で" : "点のずれの中央値が")} {offPx:F0} px、上限 {maxOff:F0} px)。別の所を見ていたか、" +
                               "アイトラッカー本体の較正(Tobii Experience)が合っていない可能性があります。");

            int need = Need(model);
            var use = okPoints.ToList();
            CalibrationModel m = model;
            if (!center.Ok)
            {
                // 中央の点が無いときは平行移動だけ(式がおかしいときに戻る先が無いため)。
                var (oc, ou) = OffsetFrom(okPoints, null, widthPx, heightPx, options);
                return Result(oc, CalibrationModel.Offset, ou);
            }
            if (use.Count < need)
            {
                m = CalibrationModel.Offset;
                if (model != CalibrationModel.Offset) note = $"使える点が {use.Count} 点しかないため、平行移動だけで直しました。";
            }

            GazeCorrection corr = m == CalibrationModel.Offset ? OffsetFrom(use, center, widthPx, heightPx, options).Correction : Solve(use, m);
            // 大きく外れる点を 1 つずつ外して当て直す(式に必要な数は残す)。
            double maxRes = options.MaxPointResidualFractionOfHeight * heightPx;
            while (m != CalibrationModel.Offset)
            {
                var worst = use.OrderByDescending(p => Residual(p, corr, widthPx, heightPx)).First();
                if (Residual(worst, corr, widthPx, heightPx) <= maxRes) break;
                if (use.Count - 1 < Need(m)) { m = CalibrationModel.Offset; note = "点どうしが合わないため、平行移動だけで直しました。"; break; }
                use.Remove(worst);
                corr = Solve(use, m);
            }
            if (m != CalibrationModel.Offset && !Sane(corr, options))
            {
                m = CalibrationModel.Offset;
                note = "拡大縮小・傾きが大きすぎるため、平行移動だけで直しました。";
            }
            if (m == CalibrationModel.Offset)
            {
                var (oc, ou) = OffsetFrom(okPoints, center, widthPx, heightPx, options);
                return Result(oc, m, ou);
            }
            return Result(corr, m, use);

            MultiPointCalibrationResult Result(GazeCorrection c, CalibrationModel mm, IReadOnlyList<CalibrationPointResult> used)
            {
                var outPts = points.Select(p => p.Ok
                    ? p with { ResidualPx = Residual(p, c, widthPx, heightPx), UsedInFit = used.Contains(p) }
                    : p).ToList();
                return new MultiPointCalibrationResult(true, null, c, mm, outPts, widthPx, heightPx, note);
            }
        }

        /// <summary>
        /// 平行移動の補正を求める。<see cref="MultiPointCalibrationOptions.OffsetFromAllPoints"/> なら、使えた点ごとのずれの
        /// 中央値から <see cref="MultiPointCalibrationOptions.MaxPointResidualFractionOfHeight"/> より離れた点を除いて平均する
        /// (除くと 1 点も残らなければ、中央の点、無ければ全部の平均)。そうでなければ中央の点だけ。
        /// </summary>
        private static (GazeCorrection Correction, IReadOnlyList<CalibrationPointResult> Used) OffsetFrom(
            IReadOnlyList<CalibrationPointResult> ok, CalibrationPointResult? center, int w, int h, MultiPointCalibrationOptions o)
        {
            if (!o.OffsetFromAllPoints && center is { Ok: true })
                return (Solve(new[] { center }, CalibrationModel.Offset), new[] { center });
            var (mx, my) = MedianShift(ok);
            double lim = o.MaxPointResidualFractionOfHeight * h;
            var keep = ok.Where(p => Math.Sqrt(Math.Pow((p.TargetX - p.MeasuredX - mx) * w, 2) + Math.Pow((p.TargetY - p.MeasuredY - my) * h, 2)) <= lim).ToList();
            if (keep.Count == 0) keep = center is { Ok: true } ? new List<CalibrationPointResult> { center } : ok.ToList();
            return (Solve(keep, CalibrationModel.Offset), keep);
        }

        /// <summary>使えた点ごとのずれ(点の位置 − 注視した位置)の、縦横それぞれの中央値(正規化)。</summary>
        private static (double X, double Y) MedianShift(IReadOnlyList<CalibrationPointResult> ok) =>
            (Median(ok.Select(p => p.TargetX - p.MeasuredX)), Median(ok.Select(p => p.TargetY - p.MeasuredY)));

        /// <summary>
        /// 確かめの点(式に使っていない点)で、式を当てた後のずれを測り、使う補正を決める。
        ///
        /// 1. 拡大縮小・傾きの式は、確かめの点で平行移動だけよりはっきり良いとき
        ///    (2 割以上かつ <see cref="MultiPointCalibrationOptions.MinCheckGainPx"/> 以上小さい)だけ使う。
        ///    点 3 つで求めた拡大率は、1 点の測りそこね(数十 px)で数 % 狂い、画面の端ほど大きくずらす(実機で 95 px)。
        /// 2. <see cref="MultiPointCalibrationOptions.CompareWithNoCorrection"/> なら「補正しない」とも比べ、補正の方が
        ///    <see cref="MultiPointCalibrationOptions.MinGainOverNoCorrectionPx"/> 以上良くなければ補正しない。
        ///    機器の較正が本人に合っているときに、測りそこねの分のずれを足さないため(実機で、補正なしの方が正確だった)。
        /// 確かめの点を見ていなかったときは、確かめられない拡大縮小は使わず平行移動にする(補正しないとの比較もしない)。
        /// 選んだ補正でも確かめの点のずれが上限を超えたら較正を失敗にする。
        /// </summary>
        public static MultiPointCalibrationResult Check(MultiPointCalibrationResult r, CalibrationPointResult check,
                                                        MultiPointCalibrationOptions? options = null)
        {
            options ??= MultiPointCalibrationOptions.Default;
            if (!r.Succeeded) return r;
            string Join(string? a, string b) => (a != null ? a + " " : "") + b;

            if (!check.Ok)
            {
                if (r.Model != CalibrationModel.Offset)
                    return ToOffset(r, options, "確かめの点は見続けていなかったため、拡大縮小は使わず平行移動だけで直しました(確かめられませんでした)。")
                           with { Check = check };
                return r with { Check = check, Note = Join(r.Note, "確かめの点は見続けていなかったため、確かめられませんでした。") };
            }

            double res = Residual(check, r.Correction, r.WidthPx, r.HeightPx);
            if (r.Model != CalibrationModel.Offset)
            {
                var off = ToOffset(r, options, "");
                double resOff = Residual(check, off.Correction, r.WidthPx, r.HeightPx);
                bool clearlyBetter = res <= resOff * 0.8 && resOff - res >= options.MinCheckGainPx;
                if (!clearlyBetter)
                {
                    r = ToOffset(r, options, $"拡大縮小を入れても確かめの点で良くならなかったため(式 {res:F0} px・平行移動 {resOff:F0} px)、" +
                                             "平行移動だけで直しました。");
                    res = resOff;
                }
            }

            if (options.CompareWithNoCorrection)
            {
                double resNone = Residual(check, GazeCorrection.Identity, r.WidthPx, r.HeightPx);
                if (res > resNone - options.MinGainOverNoCorrectionPx)
                {
                    r = r with
                    {
                        Correction = GazeCorrection.Identity, Model = CalibrationModel.None,
                        Points = r.Points.Select(p => p.Ok ? p with { ResidualPx = Residual(p, GazeCorrection.Identity, r.WidthPx, r.HeightPx), UsedInFit = false } : p).ToList(),
                        Note = Join(r.Note, $"補正しない方が確かめの点で合っていたため(補正なし {resNone:F0} px・補正 {res:F0} px)、" +
                                            "補正しません(機器の視線をそのまま使います)。"),
                    };
                    res = resNone;
                }
            }

            var c = check with { ResidualPx = res };
            double max = options.MaxCheckResidualFractionOfHeight * r.HeightPx;
            if (res > max)
                return r with
                {
                    Succeeded = false, Check = c, Correction = GazeCorrection.Identity,
                    FailureReason = $"確かめの点で {res:F0} px ずれました(上限 {max:F0} px)。途中で頭が動いたか、点を見ていなかった可能性があります。",
                };
            return r with { Check = c };
        }

        /// <summary>平行移動だけの補正(<see cref="OffsetFrom"/>)に置き換える。点ごとの残りも測り直す。</summary>
        private static MultiPointCalibrationResult ToOffset(MultiPointCalibrationResult r, MultiPointCalibrationOptions o, string note)
        {
            var ok = r.Points.Where(p => p.Ok).ToList();
            var (corr, used) = OffsetFrom(ok, r.Points[0], r.WidthPx, r.HeightPx, o);
            var pts = r.Points.Select(p => p.Ok
                ? p with { ResidualPx = Residual(p, corr, r.WidthPx, r.HeightPx), UsedInFit = used.Contains(p) }
                : p).ToList();
            return r with { Correction = corr, Model = CalibrationModel.Offset, Points = pts, Note = note.Length == 0 ? r.Note : note };
        }

        public static int Need(CalibrationModel m) => m switch { CalibrationModel.Affine => 4, CalibrationModel.ScaleOffset => 3, _ => 1 };

        private static bool Sane(GazeCorrection c, MultiPointCalibrationOptions o) =>
            Math.Abs(c.Ax - 1) <= o.MaxScaleError && Math.Abs(c.By - 1) <= o.MaxScaleError &&
            Math.Abs(c.Bx) <= o.MaxScaleError && Math.Abs(c.Ay) <= o.MaxScaleError;

        private static double Residual(CalibrationPointResult p, GazeCorrection c, int w, int h)
        {
            var (x, y) = c.Apply(p.MeasuredX, p.MeasuredY);
            return Dist(x, y, p.TargetX, p.TargetY, w, h);
        }

        /// <summary>最小二乗で式を求める(x と y を別々に)。</summary>
        private static GazeCorrection Solve(IReadOnlyList<CalibrationPointResult> pts, CalibrationModel m)
        {
            if (m == CalibrationModel.Offset)
            {
                double dx = pts.Average(p => p.TargetX - p.MeasuredX), dy = pts.Average(p => p.TargetY - p.MeasuredY);
                return GazeCorrection.Offset(dx, dy);
            }
            if (m == CalibrationModel.ScaleOffset)
            {
                var (ax, cx) = Line(pts.Select(p => (p.MeasuredX, p.TargetX)).ToList());
                var (by, cy) = Line(pts.Select(p => (p.MeasuredY, p.TargetY)).ToList());
                return new GazeCorrection(ax, 0, cx, 0, by, cy);
            }
            var x3 = Plane(pts.Select(p => (p.MeasuredX, p.MeasuredY, p.TargetX)).ToList());
            var y3 = Plane(pts.Select(p => (p.MeasuredX, p.MeasuredY, p.TargetY)).ToList());
            return new GazeCorrection(x3[0], x3[1], x3[2], y3[0], y3[1], y3[2]);
        }

        private static (double a, double c) Line(List<(double m, double t)> v)
        {
            double mm = v.Average(q => q.m), mt = v.Average(q => q.t);
            double sxx = v.Sum(q => (q.m - mm) * (q.m - mm)), sxy = v.Sum(q => (q.m - mm) * (q.t - mt));
            if (sxx < 1e-12) return (1, mt - mm);
            double a = sxy / sxx;
            return (a, mt - a * mm);
        }

        private static double[] Plane(List<(double x, double y, double t)> v)
        {
            var A = new double[3, 4];
            foreach (var q in v)
            {
                double[] r = { q.x, q.y, 1 };
                for (int i = 0; i < 3; i++) { A[i, 3] += r[i] * q.t; for (int j = 0; j < 3; j++) A[i, j] += r[i] * r[j]; }
            }
            for (int c = 0; c < 3; c++)
            {
                int piv = c;
                for (int i = c + 1; i < 3; i++) if (Math.Abs(A[i, c]) > Math.Abs(A[piv, c])) piv = i;
                for (int j = 0; j < 4; j++) (A[c, j], A[piv, j]) = (A[piv, j], A[c, j]);
                if (Math.Abs(A[c, c]) < 1e-12) return new double[] { 1, 0, 0 };
                for (int i = 0; i < 3; i++)
                {
                    if (i == c) continue;
                    double f = A[i, c] / A[c, c];
                    for (int j = c; j < 4; j++) A[i, j] -= f * A[c, j];
                }
            }
            return new[] { A[0, 3] / A[0, 0], A[1, 3] / A[1, 1], A[2, 3] / A[2, 2] };
        }

        private static double Dist(double x1, double y1, double x2, double y2, int w, int h)
        {
            double dx = (x1 - x2) * w, dy = (y1 - y2) * h;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static double Median(IEnumerable<double> values)
        {
            var s = values.OrderBy(v => v).ToList();
            if (s.Count == 0) return double.NaN;
            int mid = s.Count / 2;
            return s.Count % 2 == 1 ? s[mid] : (s[mid - 1] + s[mid]) / 2.0;
        }

        /// <summary>視線データの行に補正の式を当てる(列の読み方・無効な行の扱いは <see cref="OnePointCalibration.Apply"/> と同じ)。</summary>
        public static OnePointCalibrationApplyResult Apply(IEnumerable<string> lines, GazeCorrection c)
        {
            if (lines == null) throw new ArgumentNullException(nameof(lines));
            var ci = CultureInfo.InvariantCulture;
            var output = new List<string>();
            int corrected = 0, untouched = 0, pushedOut = 0;
            foreach (string line in lines)
            {
                if (string.IsNullOrWhiteSpace(line) || line.Contains("human_time") || line.Contains("x_position")
                    || line.StartsWith("#", StringComparison.Ordinal)) { output.Add(line); continue; }
                string[] parts = line.Split('\t');
                int xi, yi;
                if (parts.Length >= 4) { xi = 2; yi = 3; }
                else if (parts.Length == 3) { xi = 1; yi = 2; }
                else { output.Add(line); untouched++; continue; }
                bool ok = double.TryParse(parts[xi], NumberStyles.Float, ci, out double x)
                        & double.TryParse(parts[yi], NumberStyles.Float, ci, out double y);
                if (!ok || double.IsNaN(x) || double.IsNaN(y) || x < 0 || x > 1 || y < 0 || y > 1) { output.Add(line); untouched++; continue; }
                var (nx, ny) = c.Apply(x, y);
                if (nx < 0 || nx > 1 || ny < 0 || ny > 1) pushedOut++;
                parts[xi] = nx.ToString("F6", ci);
                parts[yi] = ny.ToString("F6", ci);
                output.Add(string.Join("\t", parts));
                corrected++;
            }
            return new OnePointCalibrationApplyResult(output, corrected, untouched, pushedOut);
        }

        /// <summary>
        /// 較正の記録を作る。先頭の「#」行が結果(式・点ごとの値・判定の値)、その後ろが較正中に取った視線
        /// (時刻・x・y・何点目か)。後から式を確かめ直したり、別の方法で計算し直したりできるようにする。
        /// </summary>
        public static string BuildRecord(MultiPointCalibrationResult r, DateTime at, string monitorName, IEnumerable<string> rawLines,
                                         MultiPointCalibrationOptions? options = null, GlanceOptions? glanceOptions = null)
        {
            MultiPointCalibrationOptions o(MultiPointCalibrationResult _) => options ?? MultiPointCalibrationOptions.Default;
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            bool glance = r.Method == CalibrationMethod.Glance;
            sb.AppendLine(glance
                ? $"# 視線の較正(一瞬の目の止まり。印を {r.Points.Count} 回出し、印の近くで目が止まった所を集めて平行移動を直す。点 = 回)"
                : r.Method == CalibrationMethod.Dwell
                    ? $"# 視線の較正({r.Points.Count} 点。各点に最長 5 秒印を出し、印の近くを見た時間を足し合わせて、見た所を決める)"
                    : $"# 視線の較正({r.Points.Count} 点。点を順に見てもらい、視線のずれを直す)");
            sb.AppendLine($"# method\t{r.Method}");
            sb.AppendLine($"# calibrated_at\t{at.ToString("yyyy-MM-dd HH:mm:ss", ci)}");
            sb.AppendLine($"# monitor\t{monitorName}\t{r.WidthPx}x{r.HeightPx}");
            sb.AppendLine($"# model\t{r.Model}\t{r.Note ?? ""}");
            sb.AppendLine($"# correction (normalized)\t{r.Correction.Describe()}");
            sb.AppendLine($"# coefficients\t{string.Join("\t", new[] { r.Correction.Ax, r.Correction.Bx, r.Correction.Cx, r.Correction.Ay, r.Correction.By, r.Correction.Cy }.Select(v => v.ToString("F6", ci)))}");
            if (r.Correction.Local is { } lc)
            {
                sb.AppendLine($"# local (position-dependent)\tsigma={lc.Sigma.ToString(ci)}H\tlambda={lc.Lambda.ToString(ci)}\taspect={lc.Aspect.ToString("F4", ci)}\tpoints={lc.Points.Count}");
                foreach (var lp in lc.Points)
                    sb.AppendLine($"# local_point\t{lp.X.ToString("F6", ci)}\t{lp.Y.ToString("F6", ci)}\t{lp.Dx.ToString("F6", ci)}\t{lp.Dy.ToString("F6", ci)}");
            }
            sb.AppendLine($"# mean_residual_px (points used)\t{(r.UsedPoints >= 2 ? r.MeanResidualPx.ToString("F1", ci) : "not_checked (1 point)")}");
            sb.AppendLine($"# check_point\t{(r.Check is { } ck ? $"{ck.TargetX.ToString("F4", ci)}\t{ck.TargetY.ToString("F4", ci)}\t{(ck.Ok ? ck.ResidualPx.ToString("F1", ci) + " px" : "not_seen: " + ck.FailureReason)}" : "none")}");
            if (glance || r.Method == CalibrationMethod.Dwell)
                sb.AppendLine($"# loo_residual_px (leave one out)\t{(double.IsNaN(r.LooResidualPx) ? "na" : r.LooResidualPx.ToString("F1", ci))}");
            if (glance)
            {
                var g = glanceOptions ?? GlanceOptions.Default;
                sb.AppendLine($"# glance_rules\twindow={g.WindowStartSec}-{g.WindowEndSec}s\tfixation_dispersion={g.FixationDispersionFractionOfHeight}H\tmin_fixation_samples={g.MinFixationSamples}\tmax_glance_distance={g.MaxGlanceDistanceFractionOfHeight}H\toutlier={g.OutlierFractionOfHeight}H\tmin_glances={g.MinGlances}\tpick={g.Pick}");
            }
            else
            sb.AppendLine($"# point_rules\tcluster_radius={o(r).ClusterRadiusFractionOfHeight}H\tmin_cluster={o(r).MinClusterFraction}\tmax_spread={o(r).MaxSpreadFractionOfHeight}H\tmax_point_residual={o(r).MaxPointResidualFractionOfHeight}H\tmax_check_residual={o(r).MaxCheckResidualFractionOfHeight}H");
            sb.AppendLine("# point\ttarget_x\ttarget_y\tmeasured_x\tmeasured_y\tspread_px\tcluster_used/valid\tresidual_px\tused_in_fit\tfailure");
            for (int i = 0; i < r.Points.Count; i++)
            {
                var p = r.Points[i];
                sb.AppendLine($"# {i + 1}\t{p.TargetX.ToString("F4", ci)}\t{p.TargetY.ToString("F4", ci)}\t{p.MeasuredX.ToString("F6", ci)}\t{p.MeasuredY.ToString("F6", ci)}\t" +
                              $"{p.SpreadPx.ToString("F1", ci)}\t{p.UsedSamples}/{p.ValidSamples}\t{p.ResidualPx.ToString("F1", ci)}\t{(p.UsedInFit ? 1 : 0)}\t{p.FailureReason ?? ""}");
            }
            sb.AppendLine("# time_sec\tx\ty\tpoint");
            foreach (string line in rawLines) sb.AppendLine(line);
            return sb.ToString();
        }
    }
}
