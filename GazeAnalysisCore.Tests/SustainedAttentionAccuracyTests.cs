using System;
using System.Linq;
using GazeTrainingCore;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 持続性注意課題: 正答率に誤反応(青を選んだ)を入れる・次の刺激を見ている所の近くに出さない。
    /// </summary>
    public class SustainedAttentionAccuracyTests
    {
        private sealed class FixedPointer : IPointerSource
        {
            public (double X, double Y)? Point { get; set; }
            public (double X, double Y)? GetCurrent() => Point;
        }

        [Fact]
        public void Accuracy_FallsWithFalseAlarm_EvenIfAllTargetsHit()
        {
            var r = new SessionResult();
            r.Trials.Add(new TrialResult { IsTarget = true, Outcome = TrialOutcome.Hit });
            r.Trials.Add(new TrialResult { IsTarget = true, Outcome = TrialOutcome.Hit });
            r.Trials.Add(new TrialResult { IsTarget = false, Outcome = TrialOutcome.FalseAlarm });
            r.Trials.Add(new TrialResult { IsTarget = false, Outcome = TrialOutcome.CorrectRejection });

            Assert.Equal(0.75, r.Accuracy, 9);
            var bin = r.ComputeTimeBins(60).Single();
            Assert.Equal(1.0, bin.HitRate!.Value, 9);     // 緑は全部選べた
            Assert.Equal(0.75, bin.Accuracy!.Value, 9);   // 青を 1 回選んだので 100% にならない
        }

        [Fact]
        public void NextStimulus_IsNotPlacedWhereThePointerIs()
        {
            var p = new FixedPointer { Point = (0.5, 0.5) };
            var def = new TaskDefinition { RandomSeed = 7, DurationSec = 400, StimulusIntervalSec = 2.0 };
            var task = new SustainedAttentionTask(def, p);
            task.Start(DateTime.Now);
            for (double t = 0; t < 400; t += 0.5) task.Tick(t);

            double avoid = Math.Max(def.PointerAvoidRadiusNorm, def.StimulusSizeNorm * 2);
            var trials = task.BuildResult().Trials;
            Assert.True(trials.Count > 100);
            foreach (var tr in trials)
            {
                double d = Math.Sqrt(Math.Pow(tr.StimulusX - 0.5, 2) + Math.Pow(tr.StimulusY - 0.5, 2));
                Assert.True(d >= avoid, $"trial {tr.Index}: distance {d:F3} < {avoid:F3}");
            }
        }

        [Fact]
        public void Practice_FixedSequence_TargetThenNonTarget()
        {
            var def = new TaskDefinition { RandomSeed = 3, StimulusIntervalSec = 2.0, TargetProbability = 0.0 }.Clone();
            def.FixedTargetSequence = new[] { true, false };
            def.DurationSec = 2 * def.StimulusIntervalSec;
            var task = new SustainedAttentionTask(def, new FixedPointer());
            task.Start(DateTime.Now);
            for (double t = 0; t <= 5; t += 0.1) task.Tick(t);

            var trials = task.BuildResult().Trials;
            Assert.True(task.IsFinished);
            Assert.Equal(2, trials.Count);
            Assert.True(trials[0].IsTarget);
            Assert.False(trials[1].IsTarget);
        }

        [Fact]
        public void NoPointer_PlacesAnywhere()
        {
            var def = new TaskDefinition { RandomSeed = 7, DurationSec = 400 };
            var task = new SustainedAttentionTask(def, new FixedPointer());
            task.Start(DateTime.Now);
            for (double t = 0; t < 400; t += 0.5) task.Tick(t);
            var trials = task.BuildResult().Trials;
            // 避けないときは、中央付近(0.2 以内)にも出る。
            Assert.Contains(trials, tr => Math.Sqrt(Math.Pow(tr.StimulusX - 0.5, 2) + Math.Pow(tr.StimulusY - 0.5, 2)) < 0.2);
        }
    }
}
