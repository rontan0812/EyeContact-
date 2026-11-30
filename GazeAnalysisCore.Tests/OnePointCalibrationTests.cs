using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TobiiEyetrackerAnalysis.Acquisition;
using tobiiEyetrackerAnalysis;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 1点較正の検証。手計算できる小さな例で、ずれの向き・大きさ・失敗の判定を確かめる。
    /// </summary>
    public class OnePointCalibrationTests
    {
        private const int W = 1920, H = 1080;

        /// <summary>30Hz で n 点。x, y は関数で与える。</summary>
        private static List<GazePointData> Points(int n, Func<int, double> x, Func<int, double> y) =>
            Enumerable.Range(0, n)
                      .Select(i => new GazePointData { TimeSec = i / 30.0, X = x(i), Y = y(i) })
                      .ToList();

        [Fact]
        public void Compute_OffsetIsTargetMinusMedian()
        {
            // 視線が中央より右に 0.01、上に 0.02 ずれている。
            var pts = Points(90, _ => 0.51, _ => 0.48);

            var r = OnePointCalibration.Compute(pts, 90, 0.5, 0.5, W, H);

            Assert.True(r.Succeeded, r.FailureReason);
            Assert.Equal(-0.01, r.OffsetX, 9);
            Assert.Equal(0.02, r.OffsetY, 9);
            Assert.Equal(-19.2, r.OffsetXPx, 6);
            Assert.Equal(21.6, r.OffsetYPx, 6);
            Assert.Equal("右に 19 px・上に 22 px", r.DescribeDeviation());
        }

        [Fact]
        public void Compute_UsesMedianSoBriefGlancesDoNotPullTheResult()
        {
            // 90 点のうち 10 点だけ画面の端を見ている(一瞬目がそれた)。
            var pts = Points(90, i => i % 9 == 0 ? 0.95 : 0.52, _ => 0.5);

            var r = OnePointCalibration.Compute(pts, 90, 0.5, 0.5, W, H);

            Assert.True(r.Succeeded, r.FailureReason);
            Assert.Equal(0.52, r.MeasuredX, 9);
        }

        [Fact]
        public void Compute_TrimsTheStartAndEnd()
        {
            // 最初の 0.2 秒と最後の 0.1 秒は別の場所を見ている(点に目を移している途中・終わりを察した)。
            var pts = Points(90, i => i < 6 || i > 86 ? 0.9 : 0.5, i => i < 6 || i > 86 ? 0.9 : 0.5);

            var r = OnePointCalibration.Compute(pts, 90, 0.5, 0.5, W, H);

            Assert.True(r.Succeeded, r.FailureReason);
            Assert.Equal(0.5, r.MeasuredX, 9);
            Assert.Equal(0.5, r.MeasuredY, 9);
            Assert.True(r.UsedSamples < 90);
        }

        [Fact]
        public void Compute_FailsWithTooFewSamples()
        {
            var pts = Points(10, _ => 0.5, _ => 0.5);

            var r = OnePointCalibration.Compute(pts, 100, 0.5, 0.5, W, H);

            Assert.False(r.Succeeded);
            Assert.Equal(0.0, r.OffsetX);
            Assert.Equal(0.0, r.OffsetY);
        }

        [Fact]
        public void Compute_FailsWithNoSamples()
        {
            var r = OnePointCalibration.Compute(new List<GazePointData>(), 0, 0.5, 0.5, W, H);

            Assert.False(r.Succeeded);
            Assert.Equal("視線を取得できませんでした", r.DescribeDeviation());
        }

        [Fact]
        public void Compute_FailsWhenGazeWanders()
        {
            // 左右にふらついている(点を見続けていない)。x = 0.40, 0.45, 0.50, 0.55, 0.60 の繰り返しで、
            // 中央値 0.5 からの距離は 192, 96, 0, 96, 192 px → 中央値 96 px > 上限 64.8 px(高さの 6%)。
            var pts = Points(90, i => 0.5 + ((i % 5) - 2) * 0.05, _ => 0.5);

            var r = OnePointCalibration.Compute(pts, 90, 0.5, 0.5, W, H);

            Assert.False(r.Succeeded);
            Assert.Contains("安定していません", r.FailureReason);
        }

        [Fact]
        public void Compute_FailsWhenOffsetIsImplausiblyLarge()
        {
            // 高さの 25% (270 px) を超えるずれ。
            var pts = Points(90, _ => 0.5, _ => 0.8);

            var r = OnePointCalibration.Compute(pts, 90, 0.5, 0.5, W, H);

            Assert.False(r.Succeeded);
            Assert.Contains("大きすぎます", r.FailureReason);
        }

        [Fact]
        public void Apply_ShiftsValidRowsAndKeepsOtherColumns()
        {
            var lines = new[]
            {
                "human_time\ttobii_timestamp_us\tx_position\ty_position\tenter_key",
                "100.0\t5000000\t0.500000\t0.400000\t1",
                "100.033\t5033333\tnan\tnan\t0",
                "100.066\t5066666\t-1\t-1\t0",
                "",
            };

            var r = OnePointCalibration.Apply(lines, 0.01, -0.02);

            Assert.Equal(1, r.CorrectedRows);
            Assert.Equal(2, r.UntouchedRows);
            Assert.Equal(lines[0], r.Lines[0]);
            Assert.Equal("100.0\t5000000\t0.510000\t0.380000\t1", r.Lines[1]);
            Assert.Equal(lines[2], r.Lines[2]);
            Assert.Equal(lines[3], r.Lines[3]);   // 無効(-1)のまま。補正で有効にしない
            Assert.Equal(lines[4], r.Lines[4]);
        }

        [Fact]
        public void Apply_ThreeColumnFormat()
        {
            var r = OnePointCalibration.Apply(new[] { "0.0\t0.2\t0.3" }, 0.1, 0.1);

            Assert.Equal("0.0\t0.300000\t0.400000", r.Lines[0]);
        }

        [Fact]
        public void Apply_CountsRowsPushedOffScreen()
        {
            var r = OnePointCalibration.Apply(new[] { "0\t0\t0.995\t0.5" }, 0.01, 0);

            Assert.Equal(1, r.CorrectedRows);
            Assert.Equal(1, r.PushedOutOfRangeRows);
        }

        [Fact]
        public void Apply_ThenLoad_MovesTheMedianOntoTheTarget()
        {
            // 補正したファイルを読み込み直すと、注視中の視線の中央値が注視点に一致する。
            var pts = Points(90, _ => 0.53, _ => 0.46);
            var r = OnePointCalibration.Compute(pts, 90, 0.5, 0.5, W, H);

            var lines = pts.Select(p => string.Join("\t",
                p.TimeSec.ToString("F6", CultureInfo.InvariantCulture),
                ((long)(p.TimeSec * 1e6)).ToString(CultureInfo.InvariantCulture),
                p.X.ToString("F6", CultureInfo.InvariantCulture),
                p.Y.ToString("F6", CultureInfo.InvariantCulture)));
            var applied = OnePointCalibration.Apply(lines, r.OffsetX, r.OffsetY);

            string path = System.IO.Path.GetTempFileName();
            try
            {
                System.IO.File.WriteAllLines(path, applied.Lines);
                var loaded = GazeDataLoader.Load(path);
                Assert.All(loaded.Points, p => Assert.Equal(0.5, p.X, 6));
                Assert.All(loaded.Points, p => Assert.Equal(0.5, p.Y, 6));
            }
            finally
            {
                System.IO.File.Delete(path);
            }
        }

        [Fact]
        public void SiblingPaths_AreTsvSoTheyStayOutOfTheFileList()
        {
            string gaze = System.IO.Path.Combine("data", "被験者01", "gaze_data.txt");

            Assert.Equal(System.IO.Path.Combine("data", "被験者01", "gaze_data_raw.tsv"),
                         OnePointCalibration.RawGazePathFor(gaze));
            Assert.Equal(System.IO.Path.Combine("data", "被験者01", "gaze_data_calibration.tsv"),
                         OnePointCalibration.CalibrationPathFor(gaze));
        }
    }
}
