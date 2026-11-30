using System;
using System.Collections.Generic;
using System.Linq;
using TobiiEyetrackerAnalysis.Acquisition;
using tobiiEyetrackerAnalysis;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 見た時間を足し合わせる較正(点の数を選べる)と、位置で変わる補正・精度テスト。
    /// 途切れ途切れに印を見る視線から見た所を決められるか、端のずれを位置で変わる補正で直せるかを確かめる。
    /// </summary>
    public class DwellCalibrationTests
    {
        private const int W = 1920, H = 1080;
        private const double Hz = 30;

        /// <summary>1 点ぶんの視線(印が出てからの秒)。looks の区間は (x, y) px を見ている(±2 px の模様)、それ以外は跳び回る。</summary>
        private static List<GazePointData> Samples(double lengthSec, params (double start, double len, double x, double y)[] looks)
        {
            var list = new List<GazePointData>();
            for (int i = 0; i < (int)(lengthSec * Hz); i++)
            {
                double t = i / Hz;
                var f = looks.FirstOrDefault(v => t >= v.start && t < v.start + v.len);
                double x, y;
                if (f != default) { x = f.x + ((i % 5) - 2); y = f.y + ((i % 3) - 1) * 2; }
                else { x = (i * 397 % 17) / 17.0 * W; y = (i * 211 % 13) / 13.0 * H; }
                list.Add(new GazePointData { TimeSec = t, X = x / W, Y = y / H });
            }
            return list;
        }

        /// <summary>機器のずれ: 平行 (30, -20) px、横 4% の拡大、端の曲がり(横に、縦の位置の 2 乗で 40 px)。</summary>
        private static (double X, double Y) Device(double tx, double ty)
        {
            double nx = tx - 0.5, ny = ty - 0.5;
            return ((tx * W + 30 + 0.04 * nx * W + 40 * (ny * ny * 4 - 0.5)) / W, (ty * H - 20) / H);
        }

        /// <summary>印を 3 回(各 0.3 秒)見に戻る視線で、その点を測る。</summary>
        private static CalibrationPointResult Measure(double tx, double ty, Func<double, double, (double, double)>? device = null)
        {
            var (gx, gy) = (device ?? Device)(tx, ty);
            var s = Samples(5, (0.3, 0.3, gx * W, gy * H), (1.0, 0.3, gx * W, gy * H), (1.8, 0.3, gx * W, gy * H));
            return DwellCalibration.MeasurePoint(s, tx, ty, W, H);
        }

        [Fact]
        public void InterruptedLooks_AreAddedUp()
        {
            var s = Samples(5, (0.3, 0.3, 990, 520), (1.0, 0.3, 990, 520), (1.8, 0.3, 990, 520), (2.5, 0.4, 300, 900));
            var p = DwellCalibration.MeasurePoint(s, 0.5, 0.5, W, H);
            Assert.True(p.Ok, p.FailureReason);
            Assert.InRange(p.MeasuredX * W, 988, 992);
            Assert.InRange(p.MeasuredY * H, 518, 522);
            Assert.InRange(DwellCalibration.DwellSec(s, 0.5, 0.5, W, H), 0.8, 1.0);   // 0.3 秒 × 3(遠くの 0.4 秒は入らない)
        }

        [Fact]
        public void TooShortLook_Fails()
        {
            var p = DwellCalibration.MeasurePoint(Samples(5, (0.3, 0.15, 960, 540)), 0.5, 0.5, W, H);
            Assert.False(p.Ok);
            Assert.Contains("短すぎました", p.FailureReason);
        }

        [Fact]
        public void DwellGrowsWithTime_ForEarlyAdvance()
        {
            var s = Samples(5, (0.3, 0.3, 960, 540), (1.0, 0.3, 960, 540), (1.8, 0.3, 960, 540));
            double at1 = DwellCalibration.DwellSec(s.Where(p => p.TimeSec <= 1.0).ToList(), 0.5, 0.5, W, H);
            double at2 = DwellCalibration.DwellSec(s.Where(p => p.TimeSec <= 2.2).ToList(), 0.5, 0.5, W, H);
            Assert.True(at2 > at1 + 0.4);
        }

        [Fact]
        public void NinePoints_UseLocalCorrection_AndFixTheEdges()
        {
            var plan = CalibrationPlans.Dwell(9);
            var r = DwellCalibration.Fit(plan.Positions.Select(t => Measure(t.X, t.Y)).ToList(), W, H);
            Assert.True(r.Succeeded, r.FailureReason);
            Assert.Equal(CalibrationMethod.Dwell, r.Method);
            Assert.Equal(CalibrationModel.Local, r.Model);
            Assert.NotNull(r.Correction.Local);
            // 較正に使っていない端の点(精度テストの点)で、平行移動だけより合う
            var off = DwellCalibration.Fit(plan.Positions.Select(t => Measure(t.X, t.Y)).ToList(), W, H, DwellOptions.Default with { TryLocal = false });
            double Err(GazeCorrection c) => CalibrationPlans.Validation.Average(v =>
            {
                var (gx, gy) = Device(v.X, v.Y);
                var (x, y) = c.Apply(gx, gy);
                return Math.Sqrt(Math.Pow((x - v.X) * W, 2) + Math.Pow((y - v.Y) * H, 2));
            });
            Assert.True(Err(r.Correction) < Err(off.Correction) * 0.7, $"local {Err(r.Correction):F1} / offset {Err(off.Correction):F1}");
        }

        [Fact]
        public void OnePoint_IsOffset()
        {
            var r = DwellCalibration.Fit(new[] { Measure(0.5, 0.5, (x, y) => (x + 30.0 / W, y - 20.0 / H)) }, W, H);
            Assert.True(r.Succeeded);
            Assert.Equal(CalibrationModel.Offset, r.Model);
            Assert.True(double.IsNaN(r.LooResidualPx));
            var (cx, cy) = r.Correction.Apply(0.5 + 30.0 / W, 0.5 - 20.0 / H);
            Assert.InRange((cx - 0.5) * W, -2, 2);
            Assert.InRange((cy - 0.5) * H, -2, 2);
        }

        [Fact]
        public void DeviceAlreadyAccurate_NoCorrection()
        {
            var offs = new[] { (6.0, -4.0), (-5.0, 3.0), (2.0, 6.0), (-6.0, -5.0), (4.0, 2.0), (-1.0, -6.0), (5.0, 5.0), (-4.0, 1.0), (1.0, -3.0) };
            var plan = CalibrationPlans.Dwell(9);
            var pts = plan.Positions.Select((t, i) => Measure(t.X, t.Y, (x, y) => (x + offs[i].Item1 / W, y + offs[i].Item2 / H))).ToList();
            var r = DwellCalibration.Fit(pts, W, H);
            Assert.True(r.Succeeded);
            Assert.Equal(CalibrationModel.None, r.Model);
            Assert.Equal(GazeCorrection.Identity, r.Correction);
        }

        [Fact]
        public void NoPointCaptured_Fails()
        {
            var r = DwellCalibration.Fit(new[] { DwellCalibration.MeasurePoint(Samples(5), 0.5, 0.5, W, H) }, W, H);
            Assert.False(r.Succeeded);
            Assert.Equal(GazeCorrection.Identity, r.Correction);
        }

        [Fact]
        public void LocalCorrection_FadesToTheOffsetFarFromPoints()
        {
            var lc = new LocalCorrection(new[] { (0.1, 0.1, 0.02, 0.0) }, 0.25, 0.3, 16.0 / 9);
            var c = GazeCorrection.Offset(0.01, 0) with { Local = lc };
            var (nearX, _) = c.Apply(0.1, 0.1);
            var (farX, _) = c.Apply(0.9, 0.9);
            Assert.InRange(nearX - 0.1, 0.01 + 0.02 * 0.7, 0.01 + 0.02);   // 点の上: 足すずれの 1/(1+0.3) ≒ 77%
            Assert.InRange(farX - 0.9, 0.0099, 0.0101);                    // 遠く: 平行移動だけ
            Assert.False(c.IsOffsetOnly);
            Assert.NotEqual(GazeCorrection.Offset(0.01, 0), c);
            Assert.Equal(GazeCorrection.Identity, new GazeCorrection(1, 0, 0, 0, 1, 0));
        }

        [Fact]
        public void AccuracyTest_ComparesRawAndCorrected_EdgeAndInner()
        {
            var measured = new[]
            {
                new CalibrationPointResult(0.45, 0.6, 0.45 + 30.0 / W, 0.6, 5, 30, 40, null),
                new CalibrationPointResult(0.1, 0.3, 0.1 + 30.0 / W, 0.3 + 10.0 / H, 5, 30, 40, null),
                new CalibrationPointResult(0.9, 0.7, double.NaN, double.NaN, double.NaN, 0, 3, "印の近くで目が止まりませんでした"),
            };
            var s = AccuracyTest.Evaluate(measured, GazeCorrection.Offset(-30.0 / W, 0), W, H);
            Assert.Equal(2, s.Measured);
            Assert.InRange(s.MedianRawPx, 30, 32);
            Assert.InRange(s.InnerMedianCorrectedPx, 0, 0.5);
            Assert.InRange(s.EdgeMedianCorrectedPx, 9.5, 10.5);
            Assert.False(s.Points[2].Ok);
        }

        [Fact]
        public void Record_HasDwellHeaderAndLocalPoints()
        {
            var plan = CalibrationPlans.Dwell(9);
            var r = DwellCalibration.Fit(plan.Positions.Select(t => Measure(t.X, t.Y)).ToList(), W, H);
            string rec = MultiPointCalibration.BuildRecord(r, new DateTime(2026, 11, 19, 10, 0, 0), "DISPLAY2", Array.Empty<string>());
            Assert.Contains("# method\tDwell", rec);
            Assert.Contains("# local (position-dependent)", rec);
            Assert.Contains("# local_point\t", rec);
            Assert.Contains("位置で変わる補正(9 点)", rec);
        }

        [Fact]
        public void Plans_HaveTheChosenCounts_AndValidationIsSeparate()
        {
            foreach (int n in CalibrationPlans.DwellCounts)
            {
                var p = CalibrationPlans.Dwell(n);
                Assert.Equal(n, p.Positions.Count);
                Assert.Equal(n, p.Positions.Distinct().Count());
                Assert.DoesNotContain(p.Positions, t => CalibrationPlans.Validation.Contains(t));
            }
        }
    }
}
