using System;
using System.Linq;
using GazeTrainingCore;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// ループ4 の変更を固める: 見失いを 1 回ずつ記録して試行ごとに出すこと、
    /// 視線のときだけ後出しじゃんけんで答えた後に結果を見せてから次の試行へ進むこと(マウスは今までどおり)、
    /// 記号抹消を途中で止めたときの経過時間が 0 にならないこと。
    /// </summary>
    public class GazeLossAndRpsResultTests
    {
        private const double Dt = 1.0 / 60;

        private sealed class FakePointer : IPointerSource
        {
            public (double X, double Y)? Point { get; set; }
            public (double X, double Y)? GetCurrent() => Point;
        }

        [Fact]
        public void GazeInput_RecordsEachLoss_WithSessionTime()
        {
            var raw = new FakePointer { Point = (0.5, 0.5) };
            var src = GazePipeline.Wrap(raw);
            double session = 0;
            for (double t = 0; t < 2.0; t += Dt) session = GazePipeline.SessionTime(src, t);      // 2 秒見ている
            raw.Point = null;
            for (double t = 2.0; t < 3.0; t += Dt) GazePipeline.SessionTime(src, t);              // 1 秒見失う
            raw.Point = (0.5, 0.5);
            for (double t = 3.0; t < 3.5; t += Dt) GazePipeline.SessionTime(src, t);
            raw.Point = null;
            for (double t = 3.5; t < 3.6; t += Dt) GazePipeline.SessionTime(src, t);              // 短い途切れ(数えない)
            raw.Point = (0.5, 0.5);
            for (double t = 3.6; t < 4.0; t += Dt) GazePipeline.SessionTime(src, t);

            var r = new SessionResult();
            GazePipeline.Finish(src, r);
            Assert.Equal(1, r.GazeLossCount);
            Assert.Single(r.GazeLossEvents);
            Assert.InRange(r.GazeLossEvents[0].AtSec, 1.6, 2.1);    // 課題の時刻で、見失い始め(保持 0.25 秒ぶんさかのぼる)
            Assert.InRange(r.GazeLossEvents[0].Sec, 1.1, 1.35);
            Assert.Equal(1, r.GazeShortGapCount);
        }

        [Fact]
        public void GazeInput_AfterLoss_TakesBackTheHoldTime()
        {
            // 見失いに気づくまでの保持(0.25 秒)の間も課題の時計は進む。戻った後に同じだけ止めて取り返す。
            var raw = new FakePointer { Point = (0.5, 0.5) };
            var src = GazePipeline.Wrap(raw);
            double t = 0, session = 0;
            for (; t < 2.0; t += Dt) session = GazePipeline.SessionTime(src, t);
            raw.Point = null;                                   // 保持の後に気づかれる見失い(1 秒 + 保持)
            for (; t < 3.0; t += Dt) session = GazePipeline.SessionTime(src, t);
            raw.Point = (0.5, 0.5);
            for (; t < 4.0; t += Dt) session = GazePipeline.SessionTime(src, t);
            // 実時間 4 秒 − 見失い 1 秒 − 保持の分(戻った後に止める)= 2.75 秒。
            // (この試験はならしを通さないので、実際には保持の間も止まっているが、取り返す量は同じ。)
            Assert.InRange(session, 4.0 - 1.0 - GazePipeline.HoldSec - 0.03, 4.0 - 1.0 - GazePipeline.HoldSec + 0.03);
        }

        [Fact]
        public void TrialCsv_PutsLossOnTheTrialItHappenedIn()
        {
            var r = new SessionResult { InputMethod = "gaze_et5" };
            r.Trials.Add(new TrialResult { Index = 0, OnsetTimeSec = 0 });
            r.Trials.Add(new TrialResult { Index = 1, OnsetTimeSec = 2 });
            r.Trials.Add(new TrialResult { Index = 2, OnsetTimeSec = 4 });
            r.GazeLossEvents.Add(new GazeLossEvent(2.5, 1.2));
            r.GazeLossCount = 1;
            r.GazeLossSec = 1.2;
            var lines = r.ToTrialCsv().Split('\n').Select(x => x.TrimEnd('\r')).Where(x => x.Length > 0).ToArray();
            var header = lines[0].Split(',');
            int ic = Array.IndexOf(header, "TrialGazeLossCount"), isec = Array.IndexOf(header, "TrialGazeLossSec");
            Assert.True(ic >= 0 && isec >= 0);
            Assert.Equal("0", lines[1].Split(',')[ic]);
            Assert.Equal("1", lines[2].Split(',')[ic]);
            Assert.Equal("1.20", lines[2].Split(',')[isec]);
            Assert.Equal("0", lines[3].Split(',')[ic]);
            Assert.Contains("2.50:1.20", lines[1]);
        }

        private static (DelayedRpsTask Task, FakePointer P) Rps(bool gaze)
        {
            var p = new FakePointer();
            var t = new DelayedRpsTask(new DelayedRpsTaskDefinition { RandomSeed = 3, TrialCount = 5 }, p);
            if (gaze) { t.GazeDwellSecOverride = GazePipeline.GazeRpsDwellSec; t.GazeCumulativeDwell = true; }
            t.Start(DateTime.Now);
            var z = t.Zones[0];
            p.Point = (z.X + z.W / 2, z.Y + z.H / 2);
            return (t, p);
        }

        [Fact]
        public void Rps_Gaze_ShowsResultBeforeNextTrial()
        {
            var (task, p) = Rps(gaze: true);
            double t = 0, answeredAt = -1;
            for (; t < 3; t += Dt) { task.Tick(t); if (task.AnsweredCount == 1) { answeredAt = t; break; } }
            Assert.True(answeredAt > 0);
            Assert.True(task.IsShowingResult);
            Assert.Equal(0, task.CurrentIndex);                     // まだ答えた試行のまま
            p.Point = (0.5, 0.1);                                   // 目をそらす
            for (t += Dt; t < answeredAt + DelayedRpsTask.GazeResultShowSec - 0.05; t += Dt) task.Tick(t);
            Assert.Equal(0, task.CurrentIndex);
            for (; t < answeredAt + DelayedRpsTask.GazeResultShowSec + 0.1; t += Dt) task.Tick(t);
            Assert.False(task.IsShowingResult);
            Assert.Equal(1, task.CurrentIndex);
            Assert.InRange(task.CurrentTrial!.OnsetTimeSec, answeredAt + DelayedRpsTask.GazeResultShowSec - 0.01,
                answeredAt + DelayedRpsTask.GazeResultShowSec + 0.05);  // 反応時間は結果を見せた後から
        }

        [Fact]
        public void Rps_Mouse_AdvancesImmediately()
        {
            var (task, _) = Rps(gaze: false);
            for (double t = 0; t < 2; t += Dt) { task.Tick(t); if (task.AnsweredCount == 1) break; }
            Assert.False(task.IsShowingResult);
            Assert.Equal(1, task.CurrentIndex);
        }

        [Fact]
        public void Symbol_StoppedEarly_ElapsedIsNotZero()
        {
            var p = new FakePointer { Point = (0.5, 0.01) };
            var task = new SymbolCancellationTask(new SymbolCancellationTaskDefinition(), p);
            task.Start(DateTime.Now);
            for (double t = 0; t < 3; t += Dt) task.Tick(t);
            Assert.InRange(task.BuildResult().ElapsedSec, 2.9, 3.01);
        }
    }
}
