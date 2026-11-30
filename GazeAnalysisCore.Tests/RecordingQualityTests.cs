using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TobiiEyetrackerAnalysis.Acquisition;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>計測した視線データの取れ方(取れなかった点 -1 が瞬きでは説明できないほどなら測り直しをすすめる)。</summary>
    public class RecordingQualityTests
    {
        /// <summary>33 Hz の視線データ(4 列)。invalid(i) が真の行は -1。</summary>
        private static IEnumerable<string> Data(int n, System.Func<int, bool> invalid)
        {
            yield return "human_time\ttobii_timestamp_us\tx\ty";
            for (int i = 0; i < n; i++)
            {
                long us = 5_000_000 + i * 30_000L;
                string xy = invalid(i) ? "-1\t-1" : "0.500000\t0.400000";
                yield return $"{(i * 0.03).ToString("F3", CultureInfo.InvariantCulture)}\t{us}\t{xy}";
            }
        }

        [Fact]
        public void BlinksOnly_IsGood()
        {
            // 60 秒(2000 点)、3 秒ごとに 0.2 秒(7 点)の瞬き → 取れない割合 約 7%、最長 0.2 秒
            var q = RecordingQualityCheck.Assess(Data(2000, i => i % 100 < 7));
            Assert.False(q.RetakeRecommended);
            Assert.InRange(q.InvalidFraction, 0.06, 0.08);
            Assert.InRange(q.LongestInvalidSec, 0.15, 0.25);
            Assert.InRange(q.SampleIntervalSec, 0.029, 0.031);
        }

        [Fact]
        public void TooManyInvalid_RecommendsRetake()
        {
            // 3 点に 1 点が取れない(短く何度も外れる)→ 割合で引っかかる
            var q = RecordingQualityCheck.Assess(Data(2000, i => i % 3 == 0));
            Assert.True(q.RetakeRecommended);
            Assert.Contains(q.Reasons, r => r.Contains("取れなかった点が 33"));
        }

        [Fact]
        public void LongGap_RecommendsRetake_EvenIfFractionIsLow()
        {
            // 60 秒のうち、途中で 3 秒(100 点)続けて取れない → 割合は 5% でも長さで引っかかる
            var q = RecordingQualityCheck.Assess(Data(2000, i => i >= 800 && i < 900));
            Assert.True(q.RetakeRecommended);
            Assert.InRange(q.LongestInvalidSec, 2.9, 3.1);
            Assert.Contains(q.Reasons, r => r.Contains("続けて 3.0 秒"));
        }

        [Fact]
        public void GapAtTheEnd_IsCounted()
        {
            var q = RecordingQualityCheck.Assess(Data(1000, i => i >= 900));
            Assert.True(q.RetakeRecommended);
            Assert.InRange(q.LongestInvalidSec, 2.9, 3.1);
        }

        [Fact]
        public void NothingValid_SaysSo()
        {
            var q = RecordingQualityCheck.Assess(Data(300, _ => true));
            Assert.True(q.RetakeRecommended);
            Assert.Contains(q.Reasons, r => r.Contains("1 点も取れていません"));
            Assert.True(RecordingQualityCheck.Assess(new[] { "human_time\ttobii_timestamp_us\tx\ty" }).RetakeRecommended);
        }

        [Fact]
        public void DeviceClockJumpAtStart_DoesNotBreakTheInterval()
        {
            // 出だしで機器の時計が数日ぶん跳んでも、間隔は中央値で 30 ms のまま
            var lines = Data(500, _ => false).ToList();
            lines[1] = "0.000\t99\t0.5\t0.4";
            var q = RecordingQualityCheck.Assess(lines);
            Assert.InRange(q.SampleIntervalSec, 0.029, 0.031);
            Assert.False(q.RetakeRecommended);
        }

        [Fact]
        public void OutOfScreenAndNaN_CountAsNotCaptured()
        {
            var lines = new[] { "h\tt\tx\ty", "0\t0\t1.2\t0.5", "0\t30000\tnan\t0.5", "0\t60000\t0.5\t0.5", "0\t90000\t0.5\t0.5" };
            var q = RecordingQualityCheck.Assess(lines.Skip(1));
            Assert.Equal(4, q.Rows);
            Assert.Equal(2, q.Invalid);
        }
    }
}
