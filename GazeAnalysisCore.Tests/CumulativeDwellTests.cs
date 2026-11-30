using GazeTrainingCore;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 累積注視(DwellTracker.Cumulative)の検証。外れてもリセットしないこと・猶予を過ぎたら減ること・
    /// 選ばれたら貯まりを全部 0 に戻すこと・持続注視(既定)の動きが変わらないことを固める。
    /// </summary>
    public class CumulativeDwellTests
    {
        private const double Dt = 1.0 / 60;

        /// <summary>from 秒から to 秒まで、1/60 秒ごとに candidate を渡す。発火したら (番号, 時刻) を返す。</summary>
        private static (int? Fired, double At) Run(DwellTracker d, int? candidate, double from, double to, double dwell)
        {
            for (double t = from; t < to - 1e-9; t += Dt)
            {
                var f = d.Update(candidate, t, dwell);
                if (f != null) return (f, t);
            }
            return (null, to);
        }

        private static DwellTracker Cumulative() => new DwellTracker { Cumulative = true, GraceSec = 0.6, DecayPerSec = 2.0 };

        [Fact]
        public void Continuous_Default_ResetsWhenLeaving()
        {
            var d = new DwellTracker();
            Run(d, 0, 0.0, 0.4, 0.5);
            Run(d, null, 0.4, 0.6, 0.5);              // 外れる → リセット
            var (fired, _) = Run(d, 0, 0.6, 1.0, 0.5); // 戻って 0.4 秒では足りない
            Assert.Null(fired);
        }

        [Fact]
        public void Cumulative_KeepsProgressAcrossShortLookAway()
        {
            var d = Cumulative();
            Run(d, 0, 0.0, 0.4, 0.8);                  // 0.4 秒貯める
            Run(d, null, 0.4, 0.8, 0.8);               // 0.4 秒よそ見(猶予 0.6 秒以内)
            var (fired, at) = Run(d, 0, 0.8, 2.0, 0.8);
            Assert.Equal(0, fired);
            Assert.InRange(at, 1.15, 1.25);            // 残り 0.4 秒で選ばれる
        }

        [Fact]
        public void Cumulative_DecaysAfterGrace()
        {
            var d = Cumulative();
            Run(d, 0, 0.0, 0.4, 0.8);
            Run(d, null, 0.4, 1.2, 0.8);               // 0.8 秒よそ見: 猶予 0.6 秒 + 0.2 秒 × 2 = 0.4 秒減って 0
            Assert.Equal(0, d.AccumulatedSec(0), 2);
        }

        [Fact]
        public void Cumulative_AccumulatesPerTarget_AndClearsAllOnFire()
        {
            var d = Cumulative();
            Run(d, 1, 0.0, 0.3, 0.8);                  // 的 1 に 0.3 秒
            var (fired, _) = Run(d, 0, 0.3, 1.5, 0.8); // 的 0 を見続けて選ぶ
            Assert.Equal(0, fired);
            Assert.Equal(0, d.AccumulatedSec(1), 6);   // 的 1 の貯まりも消える
        }

        [Fact]
        public void Cumulative_DoesNotRefireUntilLeaving()
        {
            var d = Cumulative();
            var (first, at) = Run(d, 0, 0.0, 1.0, 0.5);
            Assert.Equal(0, first);
            var (again, _) = Run(d, 0, at + Dt, at + 1.5, 0.5);
            Assert.Null(again);
            Run(d, null, at + 1.5, at + 1.6, 0.5);
            var (third, _) = Run(d, 0, at + 1.6, at + 2.5, 0.5);
            Assert.Equal(0, third);
        }

        [Fact]
        public void Cumulative_GapInUpdates_IsNotAccumulated()
        {
            var d = Cumulative();
            d.Update(0, 0.0, 0.8);
            d.Update(0, 1.0, 0.8);                     // 1 秒呼ばれなかった(めくり戻し中など)
            Assert.True(d.AccumulatedSec(0) < 0.05);
        }

        [Fact]
        public void Cumulative_CurrentFraction_ShowsRemainingAfterLeaving()
        {
            var d = Cumulative();
            Run(d, 0, 0.0, 0.4, 0.8);
            Run(d, null, 0.4, 0.5, 0.8);
            Assert.False(d.IsOnTarget);
            Assert.Equal(0, d.CurrentIndex);
            Assert.InRange(d.CurrentFraction(0.8) ?? 0, 0.45, 0.55);
        }

        [Fact]
        public void Cumulative_LookingAtAnotherTarget_DecaysWithoutGrace()
        {
            var d = Cumulative();
            Run(d, 0, 0.0, 0.4, 0.8);                  // 的 0 に 0.4 秒
            Run(d, 1, 0.4, 0.45, 0.8);                 // 的 1 に乗り換えて 0.05 秒: 的 0 はすぐ 4 秒/秒で 0.2 秒減る
            Assert.InRange(d.AccumulatedSec(0), 0.17, 0.23);
        }

        [Fact]
        public void Cumulative_PassingThrough_IsNotShownAfterLeaving()
        {
            var d = Cumulative();
            Run(d, 2, 0.0, 0.05, 0.8);                 // 横切っただけ(0.05 秒)
            Run(d, null, 0.05, 0.1, 0.8);
            Assert.Null(d.CurrentIndex);
        }
    }
}
