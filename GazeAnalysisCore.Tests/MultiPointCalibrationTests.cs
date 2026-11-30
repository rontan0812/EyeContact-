using System;
using System.Collections.Generic;
using System.Linq;
using TobiiEyetrackerAnalysis.Acquisition;
using tobiiEyetrackerAnalysis;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 多点の較正(第6ラウンド)。手で決めたずれ(平行・拡大・傾き)を、式で戻せるか。
    /// よそ見した点・合わない点・式がおかしいときの扱い、補正の当て方を確かめる。
    /// </summary>
    public class MultiPointCalibrationTests
    {
        private const int W = 1920, H = 1080;

        private static readonly (double X, double Y)[] Five =
            { (0.5, 0.5), (0.15, 0.15), (0.85, 0.15), (0.85, 0.85), (0.15, 0.85) };

        /// <summary>目が (tx, ty) を見ているときの視線(機器のずれ: 平行 (ox, oy) px、横 sx・縦 sy 倍、傾き r)。</summary>
        private static (double X, double Y) Distort(double tx, double ty, double ox, double oy, double sx, double sy, double r)
        {
            double dx = (tx - 0.5) * W, dy = (ty - 0.5) * H;
            double gx = W / 2 + ox + sx * dx + r * dy, gy = H / 2 + oy + sy * dy - r * dx;
            return (gx / W, gy / H);
        }

        private static List<GazePointData> Samples((double X, double Y) g, int n = 48, Func<int, (double, double)?>? lapse = null) =>
            Enumerable.Range(0, n).Select(i =>
            {
                var l = lapse?.Invoke(i);
                // 揺れの代わりに、決まった小さな模様(±2 px)を足す
                double jx = ((i % 5) - 2) * 1.0 / W, jy = ((i % 3) - 1) * 2.0 / H;
                return new GazePointData { TimeSec = i / 30.0, X = (l?.Item1 ?? g.X) + jx, Y = (l?.Item2 ?? g.Y) + jy };
            }).ToList();

        private static MultiPointCalibrationResult Run(CalibrationModel model, double ox, double oy, double sx, double sy, double r,
                                                      int lapsePoint = -1)
        {
            var pts = Five.Select((t, i) =>
            {
                var g = Distort(t.X, t.Y, ox, oy, sx, sy, r);
                // lapsePoint の点では、記録の後半 6 割をよそ見(画面の別の所)。かたまりはよそ見の方になり、
                // 注視した位置がずれて測られる
                Func<int, (double, double)?>? lapse = i == lapsePoint ? k => k > 18 ? (0.3, 0.7) : null : null;
                return MultiPointCalibration.MeasurePoint(Samples(g, lapse: lapse), t.X, t.Y, W, H);
            }).ToList();
            return MultiPointCalibration.Fit(pts, model, W, H);
        }

        private static double ErrPx(GazeCorrection c, double tx, double ty, double ox, double oy, double sx, double sy, double r)
        {
            var g = Distort(tx, ty, ox, oy, sx, sy, r);
            var (x, y) = c.Apply(g.X, g.Y);
            return Math.Sqrt(Math.Pow((x - tx) * W, 2) + Math.Pow((y - ty) * H, 2));
        }

        [Fact]
        public void Affine_RemovesOffsetScaleAndTilt_AcrossTheScreen()
        {
            var res = Run(CalibrationModel.Affine, 30, -20, 1.05, 0.96, 0.01);
            Assert.True(res.Succeeded, res.FailureReason);
            Assert.Equal(CalibrationModel.Affine, res.Model);
            foreach (var p in new[] { (0.1, 0.1), (0.9, 0.1), (0.5, 0.5), (0.1, 0.9), (0.9, 0.9) })
                Assert.InRange(ErrPx(res.Correction, p.Item1, p.Item2, 30, -20, 1.05, 0.96, 0.01), 0, 4);
        }

        [Fact]
        public void OffsetOnly_LeavesEdgeErrorThatAffineFixes()
        {
            // 平行移動だけだと、拡大のずれが端に残る(1点較正の弱いところ)。
            var off = MultiPointCalibration.Fit(new[] { MultiPointCalibration.MeasurePoint(Samples(Distort(0.5, 0.5, 30, -20, 1.05, 0.96, 0)), 0.5, 0.5, W, H) },
                                                CalibrationModel.Offset, W, H);
            Assert.True(off.Succeeded);
            Assert.InRange(ErrPx(off.Correction, 0.5, 0.5, 30, -20, 1.05, 0.96, 0), 0, 3);
            Assert.True(ErrPx(off.Correction, 0.9, 0.9, 30, -20, 1.05, 0.96, 0) > 30);
        }

        [Fact]
        public void LookingAwayAtOnePoint_DropsThatPoint_AndStillFits()
        {
            var res = Run(CalibrationModel.Affine, 30, -20, 1.05, 0.96, 0.01, lapsePoint: 2);
            Assert.True(res.Succeeded, res.FailureReason);
            Assert.False(res.Points[2].UsedInFit);              // 式に合わない点(よそ見の方を測った)は外して当て直す
            Assert.Equal(4, res.UsedPoints);
            Assert.InRange(ErrPx(res.Correction, 0.5, 0.5, 30, -20, 1.05, 0.96, 0.01), 0, 4);
        }

        /// <summary>中央の点で視線が大きく揺れる(1 か所にまとまらない)ときの 5 点。</summary>
        private static List<CalibrationPointResult> CenterShaky() => Five.Select((t, i) =>
        {
            var g = Distort(t.X, t.Y, 30, -20, 1, 1, 0);
            var s = Samples(g);
            if (i == 0) s = s.Select((p, k) => new GazePointData { TimeSec = p.TimeSec, X = p.X + ((k * 37) % 11 - 5) * 0.02, Y = p.Y + ((k * 53) % 13 - 6) * 0.02 }).ToList();
            return MultiPointCalibration.MeasurePoint(s, t.X, t.Y, W, H);
        }).ToList();

        [Fact]
        public void CenterFails_ContinuesWithOtherPoints_OffsetOnly()
        {
            // 中央の点が使えなくても、ほかの点で平行移動を直す(注視が続きにくい人で、全部やり直しにしない)。
            var res = MultiPointCalibration.Fit(CenterShaky(), CalibrationModel.Affine, W, H);
            Assert.True(res.Succeeded, res.FailureReason);
            Assert.Equal(CalibrationModel.Offset, res.Model);
            Assert.Contains("中央の点は使えなかった", res.Note);
            Assert.InRange(ErrPx(res.Correction, 0.5, 0.5, 30, -20, 1, 1, 0), 0, 3);
        }

        [Fact]
        public void CenterFails_WholeCalibrationFails_WhenNotContinuing()
        {
            var res = MultiPointCalibration.Fit(CenterShaky(), CalibrationModel.Affine, W, H,
                                                MultiPointCalibrationOptions.Default with { ContinueWithoutCenter = false });
            Assert.False(res.Succeeded);
            Assert.Contains("中央の点", res.FailureReason);
            Assert.Equal(GazeCorrection.Identity, res.Correction);
        }

        [Fact]
        public void OffsetFromAllPoints_AveragesOutOneMismeasuredPoint()
        {
            // 平行のずれ (30, -20) px。中央の点だけ 15 px 右に測りそこねる。中央 1 点なら 15 px 残るが、全点の平均なら小さい。
            var pts = Five.Select((t, i) =>
            {
                var g = Distort(t.X, t.Y, 30, -20, 1, 1, 0);
                if (i == 0) g = (g.X + 15.0 / W, g.Y);
                return MultiPointCalibration.MeasurePoint(Samples(g), t.X, t.Y, W, H);
            }).ToList();
            var all = MultiPointCalibration.Fit(pts, CalibrationModel.Offset, W, H);
            var centerOnly = MultiPointCalibration.Fit(pts, CalibrationModel.Offset, W, H,
                                                       MultiPointCalibrationOptions.Default with { OffsetFromAllPoints = false });
            Assert.InRange(ErrPx(all.Correction, 0.5, 0.5, 30, -20, 1, 1, 0), 0, 5);
            Assert.InRange(ErrPx(centerOnly.Correction, 0.5, 0.5, 30, -20, 1, 1, 0), 12, 18);
            Assert.Equal(5, all.UsedPoints);
        }

        [Fact]
        public void HugeScale_FallsBackToCenterOffset()
        {
            // 拡大が 30% ずれる(式がおかしい)→ 中央の点だけで平行移動にする。
            var res = Run(CalibrationModel.Affine, 10, 10, 1.3, 1.3, 0);
            Assert.True(res.Succeeded);
            Assert.Equal(CalibrationModel.Offset, res.Model);
            Assert.NotNull(res.Note);
            Assert.True(res.Correction.IsOffsetOnly);
        }

        [Fact]
        public void TooLargeOffset_Fails()
        {
            var res = Run(CalibrationModel.Affine, 400, 0, 1, 1, 0);
            Assert.False(res.Succeeded);
            Assert.Contains("ずれが大きすぎます", res.FailureReason);
        }

        [Fact]
        public void ScaleOffset_FromThreePoints()
        {
            var three = new[] { (0.5, 0.5), (0.15, 0.15), (0.85, 0.85) };
            var pts = three.Select(t => MultiPointCalibration.MeasurePoint(
                Samples(Distort(t.Item1, t.Item2, -25, 15, 0.95, 1.04, 0)), t.Item1, t.Item2, W, H)).ToList();
            var res = MultiPointCalibration.Fit(pts, CalibrationModel.ScaleOffset, W, H);
            Assert.True(res.Succeeded, res.FailureReason);
            Assert.Equal(CalibrationModel.ScaleOffset, res.Model);
            Assert.InRange(ErrPx(res.Correction, 0.9, 0.1, -25, 15, 0.95, 1.04, 0), 0, 4);
        }

        [Fact]
        public void CheckPoint_MeasuresAccuracyAtAPointNotUsedInTheFit()
        {
            var res = Run(CalibrationModel.Affine, 30, -20, 1.05, 0.96, 0.01);
            var g = Distort(0.5, 0.15, 30, -20, 1.05, 0.96, 0.01);
            var checkedRes = MultiPointCalibration.Check(res, MultiPointCalibration.MeasurePoint(Samples(g), 0.5, 0.15, W, H));
            Assert.True(checkedRes.Succeeded, checkedRes.FailureReason);
            Assert.InRange(checkedRes.CheckResidualPx, 0, 4);
        }

        [Fact]
        public void CheckPoint_FarOff_FailsTheCalibration()
        {
            // 確かめの点のときだけ頭が動いた(60 px ずれた)→ 補正は使わない。
            var res = Run(CalibrationModel.Affine, 30, -20, 1.05, 0.96, 0.01);
            var g = Distort(0.5, 0.15, 90, -20, 1.05, 0.96, 0.01);
            var c = MultiPointCalibration.Check(res, MultiPointCalibration.MeasurePoint(Samples(g), 0.5, 0.15, W, H));
            Assert.False(c.Succeeded);
            Assert.Contains("確かめの点で", c.FailureReason);
            Assert.Equal(GazeCorrection.Identity, c.Correction);
        }

        [Fact]
        public void CheckPoint_NotSeen_KeepsCalibration_AndSaysSo()
        {
            var res = Run(CalibrationModel.Affine, 30, -20, 1.05, 0.96, 0.01);
            var c = MultiPointCalibration.Check(res, MultiPointCalibration.MeasurePoint(new List<GazePointData>(), 0.5, 0.15, W, H));
            Assert.True(c.Succeeded);
            Assert.True(double.IsNaN(c.CheckResidualPx));
            Assert.Contains("確かめられませんでした", c.Note);
            // 確かめられない拡大縮小は使わない(中央の点だけの平行移動に戻す)
            Assert.Equal(CalibrationModel.Offset, c.Model);
            Assert.True(c.Correction.IsOffsetOnly);
        }

        private static readonly (double X, double Y)[] Three = { (0.5, 0.5), (0.15, 0.15), (0.85, 0.85) };

        /// <summary>3 点で ScaleOffset を求め、右上 (0.85, 0.15) で確かめる(アプリの手順と同じ)。cornerErrX: 右下の点の測りそこね(px)。</summary>
        private static MultiPointCalibrationResult RunThree(double ox, double oy, double sx, double sy, double cornerErrX)
        {
            var pts = Three.Select((t, i) =>
            {
                var g = Distort(t.X, t.Y, ox, oy, sx, sy, 0);
                if (i == 2) g = (g.X + cornerErrX / W, g.Y);
                return MultiPointCalibration.MeasurePoint(Samples(g), t.X, t.Y, W, H);
            }).ToList();
            var res = MultiPointCalibration.Fit(pts, CalibrationModel.ScaleOffset, W, H);
            var ck = Distort(0.85, 0.15, ox, oy, sx, sy, 0);
            return MultiPointCalibration.Check(res, MultiPointCalibration.MeasurePoint(Samples(ck), 0.85, 0.15, W, H));
        }

        [Fact]
        public void MismeasuredCorner_SkewsScale_SoCheckFallsBackToOffset()
        {
            // 機器のずれは平行移動だけ。右下の点だけ 50 px 右に測りそこねる → 横の拡大率が狂い、右へ行くほどずれる式になる。
            // 確かめの点(右上)で平行移動の方が合うので、平行移動に戻す(測りそこねた点は平均から外れる)。
            var c = RunThree(30, -20, 1, 1, cornerErrX: 50);
            Assert.True(c.Succeeded, c.FailureReason);
            Assert.Equal(CalibrationModel.Offset, c.Model);
            Assert.Contains("良くならなかった", c.Note);
            Assert.InRange(ErrPx(c.Correction, 0.95, 0.5, 30, -20, 1, 1, 0), 0, 3);   // 右端でもずれない
            Assert.True(c.Points[0].UsedInFit);
            Assert.False(c.Points[2].UsedInFit);
        }

        [Fact]
        public void DeviceAlreadyAccurate_NoCorrectionWins()
        {
            // 機器の較正が本人に合っている(ずれ 0)。中央の点だけ 25 px 測りそこねる → 平行移動の補正は数 px ずれを足すだけ。
            // 確かめの点で補正しない方が合うので、補正しない。
            var pts = Three.Select((t, i) =>
            {
                var g = Distort(t.X, t.Y, 0, 0, 1, 1, 0);
                if (i == 0) g = (g.X + 25.0 / W, g.Y);
                return MultiPointCalibration.MeasurePoint(Samples(g), t.X, t.Y, W, H);
            }).ToList();
            var res = MultiPointCalibration.Fit(pts, CalibrationModel.ScaleOffset, W, H);
            var c = MultiPointCalibration.Check(res, MultiPointCalibration.MeasurePoint(Samples(Distort(0.85, 0.15, 0, 0, 1, 1, 0)), 0.85, 0.15, W, H));
            Assert.True(c.Succeeded, c.FailureReason);
            Assert.Equal(CalibrationModel.None, c.Model);
            Assert.Equal(GazeCorrection.Identity, c.Correction);
            Assert.Contains("補正しません", c.Note);
        }

        [Fact]
        public void OtherPersonsProfile_OffsetIsUsed_NotNoCorrection()
        {
            // 別の人の較正のまま(平行のずれ 60 px)→ 補正しないより平行移動の方がずっと合うので、補正する。
            var c = RunThree(60, 40, 1, 1, cornerErrX: 0);
            Assert.True(c.Succeeded, c.FailureReason);
            Assert.NotEqual(CalibrationModel.None, c.Model);
            Assert.InRange(c.CheckResidualPx, 0, 4);
        }

        [Fact]
        public void RealScale_ClearlyBetterAtCheck_KeepsScaleOffset()
        {
            // 機器のずれに横 5% の拡大がある → 平行移動だけだと右上で 30 px 以上残る。式の方がはっきり良いので使う。
            var c = RunThree(30, -20, 1.05, 1.0, cornerErrX: 0);
            Assert.True(c.Succeeded, c.FailureReason);
            Assert.Equal(CalibrationModel.ScaleOffset, c.Model);
            Assert.InRange(c.CheckResidualPx, 0, 4);
        }

        [Fact]
        public void ScaleBeyondSixPercent_IsNotTrusted()
        {
            var c = RunThree(10, 10, 1.10, 1.0, cornerErrX: 0);
            Assert.NotEqual(CalibrationModel.ScaleOffset, c.Model);
        }

        [Fact]
        public void Apply_UsesTheFormula_AndKeepsInvalidRows()
        {
            var c = new GazeCorrection(1.1, 0, -0.05, 0, 0.9, 0.05);
            var lines = new[] { "human_time\ttobii_timestamp_us\tx\ty", "1\t100\t0.5\t0.5", "2\t200\tnan\t0.5", "3\t300\t0.2\t0.8" };
            var r = MultiPointCalibration.Apply(lines, c);
            Assert.Equal(2, r.CorrectedRows);
            Assert.Equal(1, r.UntouchedRows);
            Assert.Equal("1\t100\t0.500000\t0.500000", r.Lines[1]);
            Assert.Equal("2\t200\tnan\t0.5", r.Lines[2]);
            Assert.Equal("3\t300\t0.170000\t0.770000", r.Lines[3]);
        }

        [Fact]
        public void Record_HasFormulaAndEveryPoint()
        {
            var res = Run(CalibrationModel.Affine, 30, -20, 1.05, 0.96, 0.01, lapsePoint: 2);
            string rec = MultiPointCalibration.BuildRecord(res, new DateTime(2026, 11, 12, 10, 30, 0), "DISPLAY1", new[] { "0.000\t0.5\t0.5\t1" });
            Assert.Contains("# correction (normalized)\tx' = ", rec);
            Assert.Contains("# coefficients\t", rec);
            for (int i = 1; i <= 5; i++) Assert.Contains($"# {i}\t", rec);
            Assert.Contains("\t0\t", rec.Split('\n').First(l => l.StartsWith("# 3\t")));   // 式に使わなかった点も、印つきで残る
            Assert.EndsWith("0.000\t0.5\t0.5\t1" + Environment.NewLine, rec);
        }
    }
}
