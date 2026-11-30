using System;
using GazeTrainingCore;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 記号抹消: 記号の数が少ないグリッドでも、記号は標準(10 × 6)より大きくしない(間隔だけ広がる)。
    /// </summary>
    public class SymbolCancellationSizeTests
    {
        private sealed class NoPointer : IPointerSource
        {
            public (double X, double Y)? GetCurrent() => null;
        }

        private static double HitRadius(int cols, int rows, int capCols = 10, int capRows = 6)
        {
            var def = new SymbolCancellationTaskDefinition
            {
                Columns = cols, Rows = rows, SizeCapColumns = capCols, SizeCapRows = capRows, RandomSeed = 1,
            };
            var task = new SymbolCancellationTask(def, new NoPointer());
            task.Start(DateTime.Now);
            return task.HitRadiusNorm;
        }

        [Fact]
        public void FewerSymbols_DoNotGetBigger()
        {
            Assert.Equal(HitRadius(10, 6), HitRadius(8, 5), 9);
        }

        [Fact]
        public void MoreSymbols_StillShrinkToFit()
        {
            Assert.True(HitRadius(12, 7) < HitRadius(10, 6));
        }

        [Fact]
        public void NoCap_KeepsOldBehavior()
        {
            Assert.True(HitRadius(8, 5, 0, 0) > HitRadius(10, 6, 0, 0));
        }
    }
}
