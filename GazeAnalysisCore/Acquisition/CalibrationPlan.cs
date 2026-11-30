using System;
using System.Collections.Generic;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>較正で見てもらう点(正規化 0〜1)。</summary>
    public sealed record CalibrationTarget(double X, double Y);

    /// <summary>
    /// 較正の手順: どの点を、どの順に、何秒ずつ見てもらうか。補正の式の形と判定の値。
    /// 先頭の点は画面の中央にすること(式がおかしいときは中央の点だけで平行移動に戻す)。
    /// </summary>
    /// <param name="FirstAttractSec">最初の点に目を向けてもらう時間(記録しない)。</param>
    /// <param name="AttractSec">2 点目からの、点に目を向けてもらう時間(記録しない)。</param>
    /// <param name="MeasureSec">各点で記録する時間。</param>
    /// <param name="Check">確かめの点(式には使わず、式を当てた後のずれを測る)。無ければ null。</param>
    /// <param name="RetryFailedPoints">使えなかった点を、最後にもう一度だけ見てもらうか。</param>
    public sealed record CalibrationPlan(
        string Name, IReadOnlyList<CalibrationTarget> Targets, double FirstAttractSec, double AttractSec, double MeasureSec,
        CalibrationModel Model, MultiPointCalibrationOptions Options,
        CalibrationTarget? Check = null, bool RetryFailedPoints = false)
    {
        /// <summary>全体でかかる時間(秒。やり直しの点を除く)。</summary>
        public double TotalSec => FirstAttractSec + AttractSec * (Targets.Count - 1) + MeasureSec * Targets.Count
                                  + (Check != null ? AttractSec + MeasureSec : 0);
    }

    /// <summary>
    /// 一瞬の目の止まりを集める較正の手順: 目を引く印を、どこに、何秒ずつ出すか。
    /// 使える回が足りなければ、Extra の場所に印を足して出す(失敗にしない)。
    /// </summary>
    /// <param name="ShowSec">1 回に印を出しておく時間(秒)。</param>
    public sealed record GlancePlan(
        string Name, IReadOnlyList<CalibrationTarget> Positions, IReadOnlyList<CalibrationTarget> Extra, double ShowSec,
        GlanceOptions Options)
    {
        /// <summary>足しの回を出さないときの時間(秒)。</summary>
        public double BaseSec => ShowSec * Positions.Count;
    }

    /// <summary>見た時間を足し合わせる較正の手順: どこに点を出すか(順番どおり)。</summary>
    public sealed record DwellPlan(string Name, IReadOnlyList<CalibrationTarget> Positions, DwellOptions Options)
    {
        /// <summary>全部の点で最長まで待ったときの時間(秒)。</summary>
        public double MaxTotalSec => Options.MaxSec * Positions.Count;
    }

    /// <summary>このアプリで使う較正の手順(第6ラウンドの改良ループで決める)。</summary>
    public static class CalibrationPlans
    {
        /// <summary>今の手順。</summary>
        public static CalibrationPlan Current { get; } = new(
            "3 点(中央・左上・右下)",
            new[] { new CalibrationTarget(0.5, 0.5), new CalibrationTarget(0.15, 0.15), new CalibrationTarget(0.85, 0.85) },
            FirstAttractSec: 1.2, AttractSec: 0.9, MeasureSec: 1.6,
            CalibrationModel.ScaleOffset, MultiPointCalibrationOptions.Default,
            // 確かめの点: 式に使った 3 点のどれとも違い、左右・上下とも中央から離れた所(右上)。
            // 拡大縮小の式は、ここで平行移動だけよりはっきり良いときだけ使う(MultiPointCalibration.Check)。
            // 以前の (0.5, 0.15) は左右が中央のため、横の拡大率の狂い(右へ行くほどずれる)を見逃していた。
            Check: new CalibrationTarget(0.85, 0.15),
            RetryFailedPoints: true);

        /// <summary>見た時間を足し合わせる較正で選べる点の数。</summary>
        public static IReadOnlyList<int> DwellCounts { get; } = new[] { 1, 5, 9, 13 };

        /// <summary>
        /// 見た時間を足し合わせる較正(2026-11-19)。点の数は 1・5・9・13 から選ぶ。
        /// 1 = 中央、5 = 中央と四隅、9 = 縦横 3 × 3(縁から 10%)、13 = 9 に内側の 4 点を足す。
        /// 端まで測るので、位置で変わる補正(4 点以上)で端のずれも直せる。順番は、目の移動が短くなるよう中央から回る。
        /// </summary>
        public static DwellPlan Dwell(int count)
        {
            CalibrationTarget T(double x, double y) => new(x, y);
            var c = T(0.5, 0.5);
            var corners = new[] { T(0.1, 0.1), T(0.9, 0.1), T(0.9, 0.9), T(0.1, 0.9) };
            var sides = new[] { T(0.5, 0.1), T(0.9, 0.5), T(0.5, 0.9), T(0.1, 0.5) };
            var inner = new[] { T(0.3, 0.3), T(0.7, 0.3), T(0.7, 0.7), T(0.3, 0.7) };
            IReadOnlyList<CalibrationTarget> pos = count switch
            {
                1 => new[] { c },
                5 => new[] { c, corners[0], corners[1], corners[2], corners[3] },
                9 => new[] { c, corners[0], sides[0], corners[1], sides[1], corners[2], sides[2], corners[3], sides[3] },
                13 => new[] { c, inner[0], corners[0], sides[0], corners[1], inner[1], sides[1], corners[2], inner[2], sides[2], corners[3], inner[3], sides[3] },
                _ => throw new ArgumentOutOfRangeException(nameof(count), "点の数は 1・5・9・13 のどれか"),
            };
            return new DwellPlan($"{count} 点(各点 最長 5 秒)", pos, DwellOptions.Default);
        }

        /// <summary>
        /// 精度テストの点: どの較正にも使っていない 9 か所(端の 8 か所 + 中央寄り 1 か所)。測る数を変えた較正どうしを、同じ点で比べる。
        /// </summary>
        public static IReadOnlyList<CalibrationTarget> Validation { get; } = new[]
        {
            new CalibrationTarget(0.45, 0.6),
            new CalibrationTarget(0.3, 0.1), new CalibrationTarget(0.7, 0.1), new CalibrationTarget(0.9, 0.3), new CalibrationTarget(0.9, 0.7),
            new CalibrationTarget(0.7, 0.9), new CalibrationTarget(0.3, 0.9), new CalibrationTarget(0.1, 0.7), new CalibrationTarget(0.1, 0.3),
        };

        /// <summary>
        /// 一瞬の目の止まりを集める較正(見続けられない人向け。2026-11-17)。中央を挟んで向かい合う場所に順に出し、
        /// 回ごとのずれの平均で拡大縮小の分が打ち消し合うようにする。
        /// </summary>
        public static GlancePlan Glance { get; } = new(
            "一瞬の目の止まり(6 回)",
            new[]
            {
                new CalibrationTarget(0.5, 0.5), new CalibrationTarget(0.25, 0.3), new CalibrationTarget(0.75, 0.7),
                new CalibrationTarget(0.75, 0.3), new CalibrationTarget(0.25, 0.7), new CalibrationTarget(0.5, 0.5),
            },
            new[]
            {
                new CalibrationTarget(0.5, 0.25), new CalibrationTarget(0.5, 0.75),
                new CalibrationTarget(0.3, 0.5), new CalibrationTarget(0.7, 0.5),
            },
            // 1 回に印を出しておく最長の時間。印の近くで目が止まったら 0.15 秒後に次へ進む(反応の早い人は 1 回 0.5〜0.8 秒)。
            // 模擬(2026-11-17): 最長 1.0 秒だと反応の遅い人が 6 割失敗、1.8 秒なら 3% で、早く進めるので時間は約 7 秒。
            ShowSec: 1.8,
            GlanceOptions.Default);
    }
}
