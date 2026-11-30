using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace GazeTrainingCore
{
    /// <summary>視線を見失った記録を持つ結果(4 課題の結果クラス)。</summary>
    public interface IGazeLossRecord
    {
        int GazeLossCount { get; set; }
        double GazeLossSec { get; set; }

        /// <summary>見失いの1回ずつ(課題の時刻で、いつ・何秒)。試行ごとの見失いを出すのに使う。</summary>
        List<GazeLossEvent> GazeLossEvents { get; set; }

        /// <summary>瞬きの保持(0.25 秒)より長いが、見失いに数えるほどではない途切れ(合わせて 0.55 秒未満)の回数。
        /// 0.25 秒以下の途切れ(ふつうの瞬き)は保持でつながるので、ここにも入らない。</summary>
        int GazeShortGapCount { get; set; }
    }

    /// <summary>見失い 1 回。AtSec は課題の時刻(秒、見失い始め)、Sec は長さ(秒)。この間、課題の時計は止まっている。</summary>
    public readonly record struct GazeLossEvent(double AtSec, double Sec);

    /// <summary>見失いを CSV に書くための補助。</summary>
    public static class GazeLossCsv
    {
        /// <summary>"12.30:2.02;45.10:0.80" の形(課題の時刻:長さ)。無ければ空。</summary>
        public static string Events(IReadOnlyList<GazeLossEvent>? ev) =>
            ev == null || ev.Count == 0 ? "" :
            string.Join(";", ev.Select(e => e.AtSec.ToString("F2", CultureInfo.InvariantCulture) + ":" + e.Sec.ToString("F2", CultureInfo.InvariantCulture)));

        /// <summary>課題の時刻 [from, to) に始まった見失いの回数と秒数(試行ごとの列に使う)。</summary>
        public static (int Count, double Sec) Between(IReadOnlyList<GazeLossEvent>? ev, double from, double to)
        {
            if (ev == null) return (0, 0);
            var hit = ev.Where(e => e.AtSec >= from && e.AtSec < to).ToList();
            return (hit.Count, Math.Round(hit.Sum(e => e.Sec), 2));
        }
    }

    // ============================================================
    //  GazePipeline — 視線の点を課題に渡すまでの処理の、ただ 1 つの置き場所。
    //
    //  アプリ(TrainingInputController / Et5GazeStream)と、評価用の模擬計測(eval/gazesim)の
    //  両方がここを通る。視線の扱いを変えるときは、ここか課題のロジックを変える。
    //  画面(View)だけで変えると、模擬計測に反映されない。
    //
    //  視線のときだけ、次の 3 つをする(マウスのときは何もしない)。
    //  1. ドウェルを長くする: 見て回るだけで選ばれる(ミダスタッチ)のを減らす。
    //     記号・カード・じゃんけんの手は 0.5 → 0.8 秒、持続性注意課題は 0.3 → 0.6 秒。
    //  2. 累積注視: 的から外れてもドウェルをリセットせず、見ていた時間を足していく(揺れ・瞬きで切れない)。
    //     どの的も見ていないときは、外れてから 0.6 秒までは貯まりを保ち、それを過ぎると 2 秒/秒で減る。
    //     別の的を見ているときは、すぐ 4 秒/秒で減る(見比べるうちに貯まって選ばれるのを防ぐ)。
    //     どれかが選ばれたら、すべての貯まりを 0 に戻す。後出しじゃんけんの手は 1.2 秒(手が大きく見比べが多いため)。
    //     0.15 秒以上見た的は、少し外側(すき間の真ん中まで)にはみ出しても見ていることにする(ずれ・揺れ対策)。
    //     後出しじゃんけんは、答えた後 0.7 秒は結果を見せてから次の指示を出す(選んだ印が次の指示への答えに見えないように)。
    //  3. 見失ったら課題を止める: 視線が届いていない間は課題の時計を進めない(刺激も出ない・時間切れにならない)。
    //     見失った回数と時間は結果(CSV・結果の画面)に残す。
    // ============================================================
    public static class GazePipeline
    {
        /// <summary>瞬きのあいだ直前の点を保つ長さ(秒)。これを超えると「見失い」。</summary>
        public const double HoldSec = 0.25;

        /// <summary>視線のときのドウェル(記号・カード・じゃんけんの手)。</summary>
        public const double GazeDwellSec = 0.8;

        /// <summary>視線のときのドウェル(後出しじゃんけんの手)。手は 3 つで大きく、見比べるうちに貯まりやすいので長め。</summary>
        public const double GazeRpsDwellSec = 1.2;

        /// <summary>視線のときのドウェル(持続性注意課題の刺激)。</summary>
        public const double GazeCptDwellSec = 0.6;

        /// <summary>累積注視: 的から外れても、この時間(秒)までは貯まりを減らさない(ちょっとしたよそ見なら続きから)。</summary>
        public const double CumulativeGraceSec = 0.6;

        /// <summary>累積注視: 猶予を過ぎたら、貯まりがこの速さ(秒/秒)で減る(見て回るだけで選ばれるのを抑える)。</summary>
        public const double CumulativeDecayPerSec = 2.0;

        /// <summary>累積注視: 別の的に乗り換えたとき、前の的の貯まりが減る速さ(秒/秒)。見比べで貯まるのを防ぐ。</summary>
        public const double CumulativeSwitchDecayPerSec = 4.0;

        /// <summary>視線の点のならしの設定(直近の平均の長さ・途切れを保つ長さ)。</summary>
        /// <summary>視線のとき、標的の外側を画面の端から離す既定の幅(正規化座標)。0.1 = 画面の内側 80% に置く。</summary>
        public const double DefaultEdgeMarginNorm = 0.10;

        /// <summary>視線のとき、画面の端に面した側の当たりを広げる既定の幅(正規化座標)。</summary>
        public const double DefaultEdgeHitExpandNorm = 0.04;

        /// <summary>
        /// 視線のとき、標的の外側を画面の端からどれだけ離すか(0 なら各課題の配置のまま)。
        /// 画面の端ほど較正のずれが大きいため(医療者の試用での指摘)。トレーニングの画面の設定から MainWindow が入れる。
        /// </summary>
        public static double EdgeMarginNorm { get; set; } = DefaultEdgeMarginNorm;

        /// <summary>視線のとき、画面の端に面した側だけ当たりを広げる幅(0 なら広げない)。MainWindow が設定から入れる。</summary>
        public static double EdgeHitExpandNorm { get; set; } = DefaultEdgeHitExpandNorm;

        public static GazeSmoother CreateSmoother() => new GazeSmoother(windowSec: 0.12, holdSec: HoldSec);

        /// <summary>ならした視線(課題の表示領域に対する 0〜1)を包む。一時停止と見失いの記録はこの中でする。</summary>
        public static IPointerSource Wrap(IPointerSource smoothed, DriftCorrection? drift = null) => new GazeInput(smoothed) { Drift = drift };

        /// <summary>課題を作った後に呼ぶ。視線の入力元なら、ドウェルを視線用の長さにし、累積注視にする。マウスなら何もしない。</summary>
        public static void Attach(IPointerSource source, object task)
        {
            if (source is not GazeInput) return;
            switch (task)
            {
                case SustainedAttentionTask c:
                    c.GazeDwellSecOverride = GazeCptDwellSec; c.GazeCumulativeDwell = true;
                    c.GazeEdgeMarginNorm = EdgeMarginNorm; c.GazeEdgeHitExpandNorm = EdgeHitExpandNorm;
                    break;
                case SymbolCancellationTask s:
                    s.GazeDwellSecOverride = GazeDwellSec; s.GazeCumulativeDwell = true;
                    s.Drift = ((GazeInput)source).Drift;   // 課題中のずれ直し(記号を消せたときに覚える)
                    s.GazeEdgeMarginNorm = EdgeMarginNorm; s.GazeEdgeHitExpandNorm = EdgeHitExpandNorm;
                    break;
                case MemoryMatchTask m:
                    m.GazeDwellSecOverride = GazeDwellSec; m.GazeCumulativeDwell = true;
                    m.GazeEdgeMarginNorm = EdgeMarginNorm; m.GazeEdgeHitExpandNorm = EdgeHitExpandNorm;
                    break;
                case DelayedRpsTask r:
                    r.GazeDwellSecOverride = GazeRpsDwellSec; r.GazeCumulativeDwell = true;
                    r.GazeEdgeMarginNorm = EdgeMarginNorm; r.GazeEdgeHitExpandNorm = EdgeHitExpandNorm;
                    break;
            }
        }

        /// <summary>課題に渡す時刻。視線を見失っている間は進めない(止めた時間を差し引く)。</summary>
        public static double SessionTime(IPointerSource source, double wallSec) =>
            source is GazeInput g ? g.SessionTime(wallSec) : wallSec;

        /// <summary>課題が終わったら、見失った回数と時間を結果に書く。</summary>
        public static void Finish(IPointerSource source, object result)
        {
            if (source is GazeInput g && result is IGazeLossRecord r)
            {
                g.CloseLoss();
                r.GazeLossCount = g.LossCount;
                r.GazeLossSec = Math.Round(g.LossSec, 2);
                r.GazeLossEvents = g.LossEvents.ToList();
                r.GazeShortGapCount = g.ShortGapCount;
            }
        }

        /// <summary>視線の入力元(Wrap が返す)。一時停止と見失いの記録を持つ。</summary>
        public sealed class GazeInput : IPointerSource
        {
            private readonly IPointerSource _inner;
            private double _pausedSec, _lastWall;
            private double? _lossStart;
            private double _lossStartSession;
            private double _catchUpSec;   // 見失いから戻った後、課題の時計を止めておく残り(気づく前の保持の分)
            private readonly List<GazeLossEvent> _events = new();

            public GazeInput(IPointerSource inner) { _inner = inner; }

            /// <summary>
            /// 課題中のずれ直し(無ければ null)。足すのは内側の入力元(視線を表示領域に直すところ。見ている所の輪にも同じ量が乗る)、
            /// 覚えるのは課題(記号抹消)。ここでは両方に同じものを渡すために持つ。
            /// </summary>
            public DriftCorrection? Drift { get; init; }

            /// <summary>視線を見失って課題を止めているか。</summary>
            public bool IsPaused => _lossStart != null;

            public int LossCount { get; private set; }
            public double LossSec { get; private set; }

            /// <summary>見失いの1回ずつ(課題の時刻と長さ)。</summary>
            public IReadOnlyList<GazeLossEvent> LossEvents => _events;

            /// <summary>瞬きの保持より長いが見失いに数えない途切れの回数(<see cref="IGazeLossRecord.GazeShortGapCount"/>)。</summary>
            public int ShortGapCount { get; private set; }

            public (double X, double Y)? GetCurrent() => _inner.GetCurrent();

            public double SessionTime(double wallSec)
            {
                double dt = Math.Max(wallSec - _lastWall, 0);
                _lastWall = wallSec;
                bool lost = _inner.GetCurrent() == null;
                if (lost)
                {
                    if (_lossStart == null)
                    {
                        _lossStart = wallSec - dt;
                        // 課題の時刻での見失い始め。気づく前の保持(HoldSec)の間も課題の時計は進んでいたので、その分さかのぼる。
                        _lossStartSession = Math.Max(_lossStart.Value - _pausedSec - HoldSec, 0);
                    }
                    _pausedSec += dt;
                }
                else if (_lossStart != null)
                {
                    EndLoss(wallSec);
                }
                else if (_catchUpSec > 0)
                {
                    // 見失いに気づくまでの保持(HoldSec)の間は、課題の時計が進んでいた。戻った後に同じ長さだけ時計を止めて、
                    // その分を取り返す(見失った試行の反応時間に、保持の分が入らないように。時計は戻さない)。
                    double take = Math.Min(dt, _catchUpSec);
                    _pausedSec += take;
                    _catchUpSec -= take;
                }
                return wallSec - _pausedSec;
            }

            internal void CloseLoss()
            {
                if (_lossStart != null) EndLoss(_lastWall);
            }

            private void EndLoss(double wallSec)
            {
                // 見失いに気づくのは、瞬きの保持(HoldSec)が切れてから。記録には、その分も足す
                // (課題を止めるのは気づいてからなので、保持の間は課題の時間に入っている)。
                double len = wallSec - _lossStart!.Value + HoldSec;
                if (len >= 0.3 + HoldSec)
                {
                    LossCount++;
                    LossSec += len;
                    _events.Add(new GazeLossEvent(Math.Round(_lossStartSession, 2), Math.Round(len, 2)));
                    _catchUpSec = HoldSec;
                }
                else ShortGapCount++;
                _lossStart = null;
            }
        }
    }
}
