using System;
using System.Collections.Generic;
using System.Linq;
using GazeTrainingCore;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 課題中のずれ直し: 記号を消せたときに、見ていた所と記号の中心の差で平行移動を少しずつ直す。
    /// 切っていれば何もしない・1 回と全部の量に上限がある・散らばった視線は使わない・記号抹消でずれが減る、を確かめる。
    /// </summary>
    public class DriftCorrectionTests
    {
        private const double R = 0.04;   // 当たりの半径(横・縦とも)

        private static List<(double X, double Y)> Around(double x, double y, int n = 20, double jitter = 0.002)
        {
            var rng = new Random(3);
            return Enumerable.Range(0, n).Select(_ => (x + (rng.NextDouble() - 0.5) * jitter, y + (rng.NextDouble() - 0.5) * jitter)).ToList();
        }

        [Fact]
        public void Disabled_DoesNothing()
        {
            var d = new DriftCorrection { Enabled = false };
            Assert.False(d.Learn(0.5, 0.5, Around(0.52, 0.5), R, R, 1));
            Assert.Equal((0.3, 0.4), d.Apply(0.3, 0.4));
            Assert.Equal(0, d.UpdateCount);
        }

        [Fact]
        public void Learn_MovesPartWayTowardTarget()
        {
            var d = new DriftCorrection();
            // 見ていた所が記号の中心より半径の 0.5 倍だけ右 → その Gain(0.2)倍だけ左へ直す。
            Assert.True(d.Learn(0.5, 0.5, Around(0.5 + 0.5 * R, 0.5), R, R, 1));
            Assert.InRange(d.OffsetX, -0.11 * R, -0.09 * R);
            Assert.InRange(Math.Abs(d.OffsetY), 0, 0.01 * R);
            var (x, _) = d.Apply(0.5 + 0.5 * R, 0.5);
            Assert.True(Math.Abs(x - 0.5) < 0.5 * R);
        }

        [Fact]
        public void Step_And_Total_AreLimited()
        {
            var d = new DriftCorrection();
            d.Learn(0.5, 0.5, Around(0.5 + 3 * R, 0.5), R, R, 1);   // 大きなずれ(隣の記号を見ていた等)
            Assert.InRange(-d.OffsetX, 0, d.Options.MaxStepOfRadius * R + 1e-9);
            for (int i = 0; i < 30; i++) d.Learn(0.5, 0.5, Around(0.5 + 3 * R, 0.5), R, R, 2 + i);
            Assert.InRange(-d.OffsetX, 0, d.Options.MaxTotalOfRadius * R + 1e-9);
        }

        [Fact]
        public void Scattered_Or_TooFew_Samples_AreSkipped()
        {
            var d = new DriftCorrection();
            Assert.False(d.Learn(0.5, 0.5, Around(0.52, 0.5, n: 3), R, R, 1));
            Assert.False(d.Learn(0.5, 0.5, Around(0.5, 0.5, n: 20, jitter: 6 * R), R, R, 2));
            Assert.Equal(2, d.SkippedCount);
            Assert.Equal(0, d.UpdateCount);
        }

        [Fact]
        public void Repeated_SameBias_Converges()
        {
            var d = new DriftCorrection();
            double bias = 0.5 * R;
            for (int i = 0; i < 20; i++)
            {
                var (ax, ay) = (0.5 + bias, 0.5);   // 機器の視線(ずれ直しの前)
                d.Learn(0.5, 0.5, Around(ax, ay), R, R, i);
            }
            Assert.InRange(d.OffsetX, -bias * 1.1, -bias * 0.9);
            Assert.Equal(20, d.History.Count);
        }

        /// <summary>機器の視線: 見ている記号の中心に決まったずれを足し、ずれ直しの分を足して返す(アプリの入力元と同じ順)。</summary>
        private sealed class BiasedGaze : IPointerSource
        {
            public DriftCorrection? Drift;
            public double Bx, By;
            public (double X, double Y)? Looking;
            public (double X, double Y)? GetCurrent()
            {
                if (Looking is not { } l) return null;
                var p = (l.X + Bx, l.Y + By);
                return Drift != null ? Drift.Apply(p.Item1, p.Item2) : p;
            }
        }

        private static (SymbolCancellationTask Task, BiasedGaze Gaze, DriftCorrection Drift) Run(bool enabled, double biasOfRadius)
        {
            var def = new SymbolCancellationTaskDefinition { RandomSeed = 7, DurationSec = 600 };
            var drift = new DriftCorrection { Enabled = enabled };
            var gaze = new BiasedGaze { Drift = drift };
            var src = GazePipeline.Wrap(gaze, drift);
            var task = new SymbolCancellationTask(def, src);
            task.Start(DateTime.Now);
            GazePipeline.Attach(src, task);
            gaze.Bx = biasOfRadius * task.HitRadiusNorm;
            double t = 0;
            foreach (var c in task.Cells.Where(c => c.IsTarget).ToList())
            {
                gaze.Looking = (c.CenterX, c.CenterY);
                for (int k = 0; k < 90 && c.State != CancellationCellState.Cancelled; k++) { t += 1.0 / 30; task.Tick(t); }
                gaze.Looking = null;
                for (int k = 0; k < 30; k++) { t += 1.0 / 30; task.Tick(t); }   // 次の記号へ(累積が抜けるまで)
            }
            return (task, gaze, drift);
        }

        [Fact]
        public void SymbolTask_LearnsTheBias_AndReducesError()
        {
            var (task, gaze, drift) = Run(enabled: true, biasOfRadius: 0.6);
            Assert.Same(drift, task.Drift);
            Assert.True(drift.UpdateCount >= 5);
            // 最後は、ずれの大半を直している(見ている所が記号の中心に近い)。
            double left = Math.Abs(gaze.Bx + drift.OffsetX);
            Assert.True(left < 0.25 * gaze.Bx, $"残り {left / gaze.Bx:P0}");
            var r = task.BuildResult();
            Assert.Equal("on", r.GazeDrift);
            Assert.Equal(drift.UpdateCount, r.GazeDriftUpdateCount);
            string csv = r.ToTrialCsv();
            Assert.Contains("GazeDrift,GazeDriftUpdateCount,GazeDriftSkippedCount,GazeDriftFinalX,GazeDriftFinalY,DriftXAtResolve,DriftYAtResolve", csv);
        }

        [Fact]
        public void SymbolTask_Off_KeepsGazeAsIs()
        {
            var (task, _, drift) = Run(enabled: false, biasOfRadius: 0.6);
            Assert.Equal(0, drift.UpdateCount);
            Assert.Equal(0.0, drift.OffsetX);
            var r = task.BuildResult();
            Assert.Equal("off", r.GazeDrift);
            Assert.True(task.Cells.Where(c => c.IsTarget).All(c => c.DriftXAtResolve == null));
        }

        [Fact]
        public void SymbolTask_DistractorSelection_IsNotLearned()
        {
            var def = new SymbolCancellationTaskDefinition { RandomSeed = 7, DurationSec = 600 };
            var drift = new DriftCorrection();
            var gaze = new BiasedGaze { Drift = drift, Bx = 0 };
            var src = GazePipeline.Wrap(gaze, drift);
            var task = new SymbolCancellationTask(def, src);
            task.Start(DateTime.Now);
            GazePipeline.Attach(src, task);
            var wrong = task.Cells.First(c => !c.IsTarget);
            gaze.Looking = (wrong.CenterX + 0.5 * task.HitRadiusNorm, wrong.CenterY);   // 誤って消す(中心から外れて見ている)
            double t = 0;
            for (int k = 0; k < 60; k++) { t += 1.0 / 30; task.Tick(t); }
            Assert.True(task.FalseCancellationCount >= 1);
            Assert.Equal(0, drift.UpdateCount);
        }

        [Fact]
        public void Mouse_HasNoDrift()
        {
            var def = new SymbolCancellationTaskDefinition { RandomSeed = 1 };
            var task = new SymbolCancellationTask(def, new BiasedGaze());
            task.Start(DateTime.Now);
            GazePipeline.Attach(new BiasedGaze(), task);   // マウス(GazeInput ではない)
            Assert.Null(task.Drift);
            Assert.Equal("", task.BuildResult().GazeDrift);
        }
    }
}
