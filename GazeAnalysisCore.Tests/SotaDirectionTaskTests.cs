using GazeAnalysisCore.Sota;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>右・左を向く課題: 上げる手・出す順番・1 回分の判定・CSV。</summary>
    public class SotaDirectionTaskTests
    {
        [Fact]
        public void SotaHandFor_Mirror_UsesOppositeHand()
        {
            Assert.Equal(SotaLookDirection.Left, SotaDirectionTask.SotaHandFor(SotaLookDirection.Right, mirror: true));
            Assert.Equal(SotaLookDirection.Right, SotaDirectionTask.SotaHandFor(SotaLookDirection.Left, mirror: true));
            Assert.Equal(SotaLookDirection.Right, SotaDirectionTask.SotaHandFor(SotaLookDirection.Right, mirror: false));
        }

        [Theory]
        [InlineData(6)]
        [InlineData(7)]
        [InlineData(10)]
        public void MakeOrder_BalancedAndNoThreeInARow(int n)
        {
            for (int seed = 0; seed < 30; seed++)
            {
                var order = SotaDirectionTask.MakeOrder(n, new System.Random(seed));
                Assert.Equal(n, order.Count);
                int right = order.Count(d => d == SotaLookDirection.Right);
                Assert.InRange(right, n / 2, (n + 1) / 2);
                for (int i = 2; i < n; i++)
                    Assert.False(order[i] == order[i - 1] && order[i] == order[i - 2]);
            }
        }

        [Fact]
        public void TrialJudge_HoldTarget_Succeeds_WithReaction()
        {
            var j = new SotaDirectionTrialJudge(SotaLookDirection.Right, holdSec: 0.5);
            Assert.False(j.Add(0.0, SotaLookDirection.Center));
            Assert.False(j.Add(1.2, SotaLookDirection.Right));
            Assert.False(j.Add(1.5, SotaLookDirection.Right));
            Assert.True(j.Add(1.8, SotaLookDirection.Right));
            Assert.Equal(1.2, j.ReactionSec!.Value, 6);
            Assert.Equal(SotaLookDirection.Right, j.FirstTurn);
        }

        [Fact]
        public void TrialJudge_WrongFirst_ThenBrokenHold()
        {
            var j = new SotaDirectionTrialJudge(SotaLookDirection.Right, holdSec: 0.5);
            j.Add(0.5, SotaLookDirection.Left);
            j.Add(1.0, SotaLookDirection.Right);
            j.Add(1.3, SotaLookDirection.Center);   // 途中で戻ったので数え直し
            j.Add(1.4, SotaLookDirection.Right);
            Assert.False(j.Add(1.8, SotaLookDirection.Right));
            Assert.True(j.Add(2.0, SotaLookDirection.Right));
            Assert.Equal(SotaLookDirection.Left, j.FirstTurn);
            Assert.Equal(1.0, j.ReactionSec!.Value, 6);
        }

        [Fact]
        public void ToCsv_WritesOneRowPerTrial()
        {
            var r = new SotaDirectionTrialResult(1, SotaLookDirection.Left, SotaCueMode.HandOnly, SotaLookDirection.Right,
                false, SotaLookDirection.Right, null, new System.DateTime(2026, 11, 23, 10, 0, 0));
            string csv = SotaDirectionTask.ToCsv(new[] { r });
            var lines = csv.TrimEnd('\n').Split('\n');
            Assert.Equal(2, lines.Length);
            Assert.Equal("1,2026-11-23 10:00:00.000,left,hand,right,0,right,1,", lines[1]);
        }

        [Fact]
        public void Summary_CountsAndMeanReactionOfSuccessesOnly()
        {
            var t = new System.DateTime(2026, 11, 24);
            var rs = new[]
            {
                new SotaDirectionTrialResult(1, SotaLookDirection.Right, SotaCueMode.HandOnly, SotaLookDirection.Left, true, SotaLookDirection.Right, 1.0, t),
                new SotaDirectionTrialResult(2, SotaLookDirection.Left, SotaCueMode.HandOnly, SotaLookDirection.Right, true, SotaLookDirection.Right, 3.0, t),
                new SotaDirectionTrialResult(3, SotaLookDirection.Left, SotaCueMode.HandOnly, SotaLookDirection.Right, false, SotaLookDirection.None, null, t),
            };
            var s = SotaDirectionSummary.From(rs);
            Assert.Equal(3, s.Trials);
            Assert.Equal(2, s.Successes);
            Assert.Equal(1, s.WrongFirst);
            Assert.Equal(2.0, s.MeanReactionSec!.Value, 6);
            Assert.Equal((1, 1, 1, 2), (s.RightSuccesses, s.RightTrials, s.LeftSuccesses, s.LeftTrials));
            Assert.Equal(2.0 / 3, s.SuccessRate, 6);
        }

        [Fact]
        public void Summary_Empty_NoMean()
        {
            var s = SotaDirectionSummary.From(System.Array.Empty<SotaDirectionTrialResult>());
            Assert.Equal(0, s.Trials);
            Assert.Null(s.MeanReactionSec);
            Assert.Equal(0, s.SuccessRate);
        }
    }
}
