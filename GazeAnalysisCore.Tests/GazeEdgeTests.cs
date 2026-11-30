using System;
using System.Linq;
using GazeTrainingCore;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 視線のときの画面の端の扱い(画面の端ほど較正のずれが大きいため):
    /// 標的の外側を画面の端から離す・端に面した側だけ当たりを広げる(隣どうしの間は広げない)。
    /// </summary>
    public class GazeEdgeTests
    {
        private sealed class FixedPointer : IPointerSource
        {
            public (double X, double Y)? Point { get; set; }
            public (double X, double Y)? GetCurrent() => Point;
        }

        private const double Eps = 1e-6;

        private static SymbolCancellationTask Symbol(FixedPointer p, double margin, double expand)
        {
            var def = new SymbolCancellationTaskDefinition { RandomSeed = 1 };
            var task = new SymbolCancellationTask(def, p)
            {
                GazeCumulativeDwell = true,
                GazeEdgeMarginNorm = margin,
                GazeEdgeHitExpandNorm = expand,
            };
            task.Start(DateTime.Now);
            return task;
        }

        [Fact]
        public void Symbol_OuterEdgeOfSymbols_StaysInsideMargin()
        {
            var def = new SymbolCancellationTaskDefinition();
            var task = Symbol(new FixedPointer(), 0.10, 0);
            double half = task.HitRadiusNorm * def.GazeSymbolScale;
            Assert.True(task.HitRadiusNorm > 0);
            foreach (var c in task.Cells)
            {
                Assert.InRange(c.CenterX - half, 0.10 - Eps, 1);
                Assert.InRange(c.CenterX + half, 0, 0.90 + Eps);
                Assert.InRange(c.CenterY - half, 0.10 - Eps, 1);
                Assert.InRange(c.CenterY + half, 0, 0.90 + Eps);
            }
        }

        [Fact]
        public void Symbol_NoMargin_KeepsOldLayout()
        {
            var def = new SymbolCancellationTaskDefinition();
            var task = Symbol(new FixedPointer(), 0, 0);
            Assert.Equal(def.EdgeMarginNorm, task.Cells[0].CenterX, 9);
            Assert.Equal(def.EdgeMarginNorm, task.Cells[0].CenterY, 9);
        }

        [Fact]
        public void Symbol_OuterSide_HitIsWidened()
        {
            var p = new FixedPointer();
            var wide = Symbol(p, 0.10, 0.04);
            var c0 = wide.Cells[0];   // 左上の記号
            p.Point = (c0.CenterX - wide.HitRadiusNorm - 0.02, c0.CenterY);   // 記号の当たりより少し左(画面の端の側)
            wide.Tick(0);
            Assert.True(wide.IsOnDwellTarget);

            var p2 = new FixedPointer();
            var narrow = Symbol(p2, 0.10, 0);
            p2.Point = (narrow.Cells[0].CenterX - narrow.HitRadiusNorm - 0.02, narrow.Cells[0].CenterY);
            narrow.Tick(0);
            Assert.False(narrow.IsOnDwellTarget);
        }

        [Fact]
        public void Symbol_InnerSide_HitIsNotWidened()
        {
            var p = new FixedPointer();
            var task = Symbol(p, 0.10, 0.04);
            var c0 = task.Cells[0];
            var c1 = task.Cells[1];   // 右隣
            double gapMid = (c0.CenterX + c1.CenterX) / 2;
            Assert.True(gapMid - c0.CenterX > task.HitRadiusNorm);   // 真ん中はどちらの当たりにも入らない
            p.Point = (gapMid, c0.CenterY);
            task.Tick(0);
            Assert.False(task.IsOnDwellTarget);
        }

        private static MemoryMatchTask Memory(FixedPointer p, double margin, double expand)
        {
            var task = new MemoryMatchTask(new MemoryMatchTaskDefinition { RandomSeed = 1 }, p)
            {
                GazeCumulativeDwell = true,
                GazeEdgeMarginNorm = margin,
                GazeEdgeHitExpandNorm = expand,
            };
            task.Start(DateTime.Now);
            return task;
        }

        [Fact]
        public void Memory_CardsStayInsideMargin_AndOuterSideIsWidened()
        {
            var p = new FixedPointer();
            var task = Memory(p, 0.10, 0.04);
            foreach (var c in task.Cards)
            {
                Assert.InRange(c.X, 0.10 - Eps, 1);
                Assert.InRange(c.X + c.W, 0, 0.90 + Eps);
                Assert.InRange(c.Y, 0.10 - Eps, 1);
                Assert.InRange(c.Y + c.H, 0, 0.90 + Eps);
            }
            var first = task.Cards[0];
            p.Point = (first.X - 0.02, first.Y + first.H / 2);   // 左端のカードの左(画面の端の側)
            task.Tick(0);
            Assert.True(task.IsOnDwellTarget);

            var p2 = new FixedPointer();
            var narrow = Memory(p2, 0.10, 0);
            var f2 = narrow.Cards[0];
            p2.Point = (f2.X - 0.02, f2.Y + f2.H / 2);
            narrow.Tick(0);
            Assert.False(narrow.IsOnDwellTarget);
        }

        [Fact]
        public void Cpt_StimuliStayInsideMargin()
        {
            var def = new TaskDefinition { DurationSec = 120, RandomSeed = 3 };
            var task = new SustainedAttentionTask(def, new FixedPointer())
            {
                GazeCumulativeDwell = true,
                GazeEdgeMarginNorm = 0.15,
            };
            task.Start(DateTime.Now);
            for (double t = 0; t < 100; t += 0.1) task.Tick(t);
            Assert.True(task.Trials.Count > 20);
            foreach (var tr in task.Trials)
            {
                double half = tr.SizeNorm / 2;
                Assert.InRange(tr.StimulusX - half, 0.15 - Eps, 1);
                Assert.InRange(tr.StimulusX + half, 0, 0.85 + Eps);
                Assert.InRange(tr.StimulusY - half, 0.15 - Eps, 1);
                Assert.InRange(tr.StimulusY + half, 0, 0.85 + Eps);
            }
        }
    }
}
