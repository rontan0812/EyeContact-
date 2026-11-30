using GazeTrainingCore;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 視線で課題を操作するときの、視線の点のならし(GazeSmoother)の検証。
    /// 揺れをならすこと・瞬きの間は直前の点を保つこと・長く途切れたら null を返すことを固める。
    /// </summary>
    public class GazeSmootherTests
    {
        [Fact]
        public void Get_NoSamples_ReturnsNull()
        {
            var s = new GazeSmoother();
            Assert.Null(s.Get(0));
        }

        [Fact]
        public void Get_AveragesSamplesWithinWindow()
        {
            var s = new GazeSmoother(windowSec: 0.1, holdSec: 0.25);
            s.Add(0.00, 0.40, 0.50);
            s.Add(0.03, 0.50, 0.50);
            s.Add(0.06, 0.60, 0.50);

            var p = s.Get(0.06);

            Assert.NotNull(p);
            Assert.Equal(0.50, p!.Value.X, 6);
            Assert.Equal(0.50, p.Value.Y, 6);
        }

        [Fact]
        public void Get_DropsSamplesOlderThanWindow()
        {
            var s = new GazeSmoother(windowSec: 0.1, holdSec: 0.25);
            s.Add(0.00, 0.10, 0.10);   // 窓の外になる
            s.Add(0.20, 0.50, 0.50);
            s.Add(0.25, 0.70, 0.50);

            var p = s.Get(0.25);

            Assert.Equal(0.60, p!.Value.X, 6);
        }

        [Fact]
        public void Get_DuringShortGap_HoldsLastPoint()
        {
            // 瞬き(0.2 秒)のあいだも直前の点を返す。ドウェルが切れないため。
            var s = new GazeSmoother(windowSec: 0.1, holdSec: 0.25);
            s.Add(0.00, 0.30, 0.40);
            s.Add(0.03, 0.30, 0.40);

            var p = s.Get(0.03 + 0.20);

            Assert.NotNull(p);
            Assert.Equal(0.30, p!.Value.X, 6);
            Assert.Equal(0.40, p.Value.Y, 6);
        }

        [Fact]
        public void Get_AfterLongGap_ReturnsNull()
        {
            var s = new GazeSmoother(windowSec: 0.1, holdSec: 0.25);
            s.Add(0.00, 0.30, 0.40);

            Assert.Null(s.Get(0.26));
        }

        [Fact]
        public void Add_IgnoresNaN()
        {
            var s = new GazeSmoother();
            s.Add(0.00, double.NaN, 0.5);
            Assert.Null(s.Get(0.0));
        }

        [Fact]
        public void Add_WhenTimeGoesBack_DropsOldSamples()
        {
            var s = new GazeSmoother(windowSec: 0.1, holdSec: 0.25);
            s.Add(5.00, 0.90, 0.90);
            s.Add(1.00, 0.10, 0.10);   // 時計が戻った

            var p = s.Get(1.00);

            Assert.Equal(0.10, p!.Value.X, 6);
        }

        [Fact]
        public void Reset_ForgetsEverything()
        {
            var s = new GazeSmoother();
            s.Add(0.00, 0.5, 0.5);
            s.Reset();
            Assert.Null(s.Get(0.0));
            Assert.Null(s.SecondsSinceLastValid(0.0));
        }

        [Fact]
        public void SecondsSinceLastValid_ReportsGap()
        {
            var s = new GazeSmoother();
            s.Add(1.00, 0.5, 0.5);
            Assert.Equal(0.5, s.SecondsSinceLastValid(1.5)!.Value, 6);
        }
    }
}
