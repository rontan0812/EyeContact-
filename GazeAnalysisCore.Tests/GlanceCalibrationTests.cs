using System;
using System.Collections.Generic;
using System.Linq;
using TobiiEyetrackerAnalysis.Acquisition;
using tobiiEyetrackerAnalysis;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 一瞬の目の止まりを集める較正(見続けられない人向け)。印が出てから一瞬だけ目が止まる視線から、
    /// 平行のずれを戻せるか。よそ見の回・止まらない回・足りないとき・機器がもともと合っているときの扱いを確かめる。
    /// </summary>
    public class GlanceCalibrationTests
    {
        private const int W = 1920, H = 1080;
        private const double Hz = 30;

        /// <summary>
        /// 1 回ぶんの視線(印が出てからの秒)。fixes: (始め秒, 長さ秒, x px, y px) の止まり。止まりの外は
        /// 毎回大きく跳ぶ(止まりにならない)。jitter: 止まりの中の小さな決まった模様(±2 px)。
        /// </summary>
        private static List<GazePointData> Glance(double lengthSec, params (double start, double len, double x, double y)[] fixes)
        {
            var list = new List<GazePointData>();
            for (int i = 0; i < (int)(lengthSec * Hz); i++)
            {
                double t = i / Hz;
                var f = fixes.FirstOrDefault(v => t >= v.start && t < v.start + v.len);
                double x, y;
                if (f != default) { x = f.x + ((i % 5) - 2); y = f.y + ((i % 3) - 1) * 2; }
                else { x = (i * 397 % 17) / 17.0 * W; y = (i * 211 % 13) / 13.0 * H; }   // 跳び回る
                list.Add(new GazePointData { TimeSec = t, X = x / W, Y = y / H });
            }
            return list;
        }

        private static readonly (double X, double Y)[] Six =
            { (0.5, 0.5), (0.25, 0.3), (0.75, 0.7), (0.75, 0.3), (0.25, 0.7), (0.5, 0.5) };

        [Fact]
        public void BriefFixationNearTarget_IsFound()
        {
            // 0.3 秒後に印の右 30 px・上 20 px で 0.2 秒だけ止まる(その前後は跳び回る)
            var s = Glance(1.2, (0.3, 0.2, 0.5 * W + 30, 0.5 * H - 20));
            var g = GlanceCalibration.MeasureGlance(s, 0.5, 0.5, W, H);
            Assert.True(g.Ok, g.FailureReason);
            Assert.InRange(g.MeasuredX * W, 0.5 * W + 28, 0.5 * W + 32);
            Assert.InRange(g.MeasuredY * H, 0.5 * H - 22, 0.5 * H - 18);
        }

        [Fact]
        public void NoFixation_Fails()
        {
            var g = GlanceCalibration.MeasureGlance(Glance(1.2), 0.5, 0.5, W, H);
            Assert.False(g.Ok);
            Assert.Contains("目が止まりませんでした", g.FailureReason);
        }

        [Fact]
        public void FixationOnlyFarAway_Fails()
        {
            var g = GlanceCalibration.MeasureGlance(Glance(1.2, (0.3, 0.4, 0.1 * W, 0.9 * H)), 0.5, 0.5, W, H);
            Assert.False(g.Ok);
            Assert.Contains("印の近く", g.FailureReason);
        }

        [Fact]
        public void Closest_SkipsTheUndershootStop()
        {
            // 目が印の手前(80 px 手前)で一瞬止まってから、印の 10 px 右に止まる → 近い方を使う
            var s = Glance(1.2, (0.25, 0.12, 0.5 * W - 80, 0.5 * H), (0.4, 0.2, 0.5 * W + 10, 0.5 * H));
            var g = GlanceCalibration.MeasureGlance(s, 0.5, 0.5, W, H);
            Assert.True(g.Ok);
            Assert.InRange(g.MeasuredX * W, 0.5 * W + 8, 0.5 * W + 12);
        }

        private static List<CalibrationPointResult> SixGlances(double ox, double oy, int lookAwayAt = -1)
            => Six.Select((t, i) =>
            {
                double x = t.X * W + ox, y = t.Y * H + oy;
                if (i == lookAwayAt) { x = t.X * W + ox + 150; y = t.Y * H + oy + 60; }   // 印の近くの別の所(半径の中)を見た
                return GlanceCalibration.MeasureGlance(Glance(1.2, (0.3, 0.2, x, y)), t.X, t.Y, W, H);
            }).ToList();

        [Fact]
        public void Fit_RecoversOffset_AndDropsTheLookAwayGlance()
        {
            var r = GlanceCalibration.Fit(SixGlances(40, -25, lookAwayAt: 2), W, H);
            Assert.True(r.Succeeded, r.FailureReason);
            Assert.Equal(CalibrationMethod.Glance, r.Method);
            Assert.Equal(CalibrationModel.Offset, r.Model);
            Assert.Equal(5, r.UsedPoints);
            Assert.False(r.Points[2].UsedInFit);
            Assert.Contains("よそを見ていた 1 回", r.Note);
            var (cx, cy) = r.Correction.Apply(0.5 + 40.0 / W, 0.5 - 25.0 / H);
            Assert.InRange((cx - 0.5) * W, -3, 3);
            Assert.InRange((cy - 0.5) * H, -3, 3);
            Assert.False(double.IsNaN(r.LooResidualPx));
        }

        [Fact]
        public void TooFewGlances_Fails_AndDoesNotCorrect()
        {
            var g = SixGlances(40, -25).Take(2).ToList();
            g.Add(GlanceCalibration.MeasureGlance(Glance(1.2), 0.75, 0.3, W, H));
            var r = GlanceCalibration.Fit(g, W, H);
            Assert.False(r.Succeeded);
            Assert.Contains("2 回しか", r.FailureReason);
            Assert.Equal(GazeCorrection.Identity, r.Correction);
        }

        [Fact]
        public void DeviceAlreadyAccurate_NoCorrectionWins()
        {
            // 機器の較正が本人に合っている: 回ごとの止まりは印のまわりに ±6 px でばらつくだけ → 補正しない方が合う
            var offs = new[] { (6.0, -4.0), (-5.0, 3.0), (2.0, 6.0), (-6.0, -5.0), (4.0, 2.0), (-1.0, -6.0) };
            var g = Six.Select((t, i) => GlanceCalibration.MeasureGlance(
                Glance(1.2, (0.3, 0.2, t.X * W + offs[i].Item1, t.Y * H + offs[i].Item2)), t.X, t.Y, W, H)).ToList();
            var r = GlanceCalibration.Fit(g, W, H);
            Assert.True(r.Succeeded, r.FailureReason);
            Assert.Equal(CalibrationModel.None, r.Model);
            Assert.Equal(GazeCorrection.Identity, r.Correction);
        }

        [Fact]
        public void EarlyEnd_AfterTheStopIsSeen_OtherwiseWaitsToMax()
        {
            var s = Glance(1.8, (0.3, 0.2, 0.5 * W, 0.5 * H));
            double end = GlanceCalibration.EarlyEndSec(s, 0.5, 0.5, W, H, GlanceOptions.Default, 1.8);
            Assert.InRange(end, 0.5, 0.6);   // 止まりが分かる 0.37 秒ごろ + 0.15 秒(0.5 秒より前には切らない)
            Assert.Equal(1.8, GlanceCalibration.EarlyEndSec(Glance(1.8), 0.5, 0.5, W, H, GlanceOptions.Default, 1.8));
        }

        [Fact]
        public void Record_SaysGlanceAndLoo()
        {
            var r = GlanceCalibration.Fit(SixGlances(40, -25), W, H);
            string rec = MultiPointCalibration.BuildRecord(r, new DateTime(2026, 11, 17, 10, 0, 0), "DISPLAY2", Array.Empty<string>(),
                                                           null, GlanceOptions.Default);
            Assert.Contains("# method\tGlance", rec);
            Assert.Contains("# loo_residual_px", rec);
            Assert.Contains("# glance_rules\t", rec);
        }
    }
}
