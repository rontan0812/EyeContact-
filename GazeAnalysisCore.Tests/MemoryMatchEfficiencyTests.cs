using GazeTrainingCore;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 神経衰弱の効率(そろえたペア数 / 手数)。途中でやめても 100% を超えないこと(SPEC §9-1)。
    /// </summary>
    public class MemoryMatchEfficiencyTests
    {
        [Fact]
        public void Aborted_WithNoPairs_IsZero_NotOver100Percent()
        {
            var r = new MemoryMatchResult { PairTotal = 8, MatchedPairs = 0, TurnCount = 3 };
            Assert.Equal(0.0, r.Efficiency);
        }

        [Fact]
        public void Aborted_NeverExceedsOne()
        {
            for (int turns = 1; turns <= 20; turns++)
                for (int matched = 0; matched <= System.Math.Min(turns, 8); matched++)
                {
                    var r = new MemoryMatchResult { PairTotal = 8, MatchedPairs = matched, TurnCount = turns };
                    Assert.InRange(r.Efficiency, 0.0, 1.0);
                }
        }

        [Fact]
        public void Completed_IsUnchangedFromOldDefinition()
        {
            // 完走時は そろえたペア数 = ペア総数 なので、以前の定義(ペア総数 / 手数)と同じ値になる。
            var r = new MemoryMatchResult { PairTotal = 8, MatchedPairs = 8, TurnCount = 12, Completed = true };
            Assert.Equal(8.0 / 12.0, r.Efficiency, 12);
        }

        [Fact]
        public void NoTurns_IsZero()
        {
            Assert.Equal(0.0, new MemoryMatchResult { PairTotal = 8 }.Efficiency);
        }
    }
}
