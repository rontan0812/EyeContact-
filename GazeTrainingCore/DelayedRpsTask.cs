using System;
using System.Collections.Generic;
using System.Linq;

namespace GazeTrainingCore
{
    // ============================================================
    //  後出しじゃんけん(Delayed Rock-Paper-Scissors) — 1ゲーム1ファイル
    //  設定(DelayedRpsTaskDefinition) / 1試行(DelayedRpsTrial) / 判定ヘルパ(RpsRules) /
    //  ロジック本体(DelayedRpsTask) / セッション結果(DelayedRpsResult) をこのファイルにまとめる。
    //  すべて UI 非依存。入力は IPointerSource 経由(画面下部の3つの選択エリアへのドウェル)。
    //
    //  コンピュータの手が毎試行提示され、指示(勝て/負けろ/あいこ)どおりの結果になる手の上に
    //  一定時間カーソルを留めると「出す」。回答すると即次の試行へ(自分のペースで進む)。
    // ============================================================

    #region 型

    /// <summary>じゃんけんの手。グー / チョキ / パー。</summary>
    public enum RpsHand { Rock, Scissors, Paper }

    /// <summary>その試行で「どういう結果にすれば正解か」の指示。</summary>
    public enum RpsGoal { Win, Lose, Draw }

    /// <summary>出題に使う指示の組。説明画面で選択する。</summary>
    public enum RpsGoalSet { WinOnly, WinLose, WinLoseDraw }

    public enum RpsTrialOutcome { Pending, Correct, Incorrect }

    /// <summary>画面下部の選択エリア1つ。座標は正規化(0〜1)の矩形。View が実寸を掛けて描画する。</summary>
    public class DelayedRpsZone
    {
        public RpsHand Hand { get; init; }
        public double X { get; init; }
        public double Y { get; init; }
        public double W { get; init; }
        public double H { get; init; }
        public bool Contains(double x, double y) => x >= X && x <= X + W && y >= Y && y <= Y + H;
    }

    /// <summary>1試行の結果。</summary>
    public class DelayedRpsTrial
    {
        public int Index { get; set; }
        public RpsHand ComputerHand { get; set; }
        public RpsGoal Goal { get; set; }
        public double OnsetTimeSec { get; set; }        // その試行が現在の試行になった相対秒
        public RpsHand? ResponseHand { get; set; }
        public double? ResponseAtSec { get; set; }
        public double? ReactionTimeSec => ResponseAtSec - OnsetTimeSec;
        public RpsTrialOutcome Outcome { get; set; } = RpsTrialOutcome.Pending;
    }

    /// <summary>後出しじゃんけんの設定一式。</summary>
    public class DelayedRpsTaskDefinition
    {
        /// <summary>出題する試行数。回答すると即次へ進み、この数を終えると終了。</summary>
        public int TrialCount { get; set; } = 30;

        /// <summary>同じ設定の写し(練習で、設定の欄とは別に少しだけ変えて使うため)。</summary>
        public DelayedRpsTaskDefinition Clone() => (DelayedRpsTaskDefinition)MemberwiseClone();


        /// <summary>選択エリアの上にカーソルを連続で留めると「出す」までの時間[秒]。</summary>
        public double DwellSec { get; set; } = 0.5;

        /// <summary>出題に使う指示の組。既定は 勝て・負けろ の2種。</summary>
        public RpsGoalSet GoalSet { get; set; } = RpsGoalSet.WinLose;

        /// <summary>乱数シード。指定すると (コンピュータの手 × 指示) の列を再現できる。</summary>
        public int? RandomSeed { get; set; }

        // ---- 選択エリアの配置(正規化)。UI には出さないが調整はできる。 ----
        public double EdgeMarginNorm { get; set; } = 0.06;
        public double ZoneGapNorm { get; set; } = 0.025;
        public double ZoneTopNorm { get; set; } = 0.78;
        public double ZoneHeightNorm { get; set; } = 0.18;
    }

    /// <summary>直近の回答のフィードバック(画面隅の表示用)。</summary>
    public class RpsFeedback
    {
        public int TrialIndex { get; init; }
        public RpsHand Computer { get; init; }
        public RpsHand Player { get; init; }
        public RpsGoal Goal { get; init; }
        public bool Correct { get; init; }
        public double AtSec { get; init; }
    }

    /// <summary>指示(勝て/負けろ/あいこ)ごとの成績。</summary>
    public class RpsGoalStat
    {
        public RpsGoal Goal { get; set; }
        public int Count { get; set; }
        public int CorrectCount { get; set; }
        public double Accuracy => Count > 0 ? (double)CorrectCount / Count : 0;
        public double? MeanReactionTimeSec { get; set; }
    }

    /// <summary>セッション全体の結果。</summary>
    public class DelayedRpsResult : IGazeLossRecord
    {
        /// <summary>操作に使った入力方式("mouse" = マウス、"gaze_et5" = Eye Tracker 5 の視線)。
        /// マウスと視線では反応時間の意味が違うので、CSV の各行に残す。</summary>
        public string InputMethod { get; set; } = "mouse";

        /// <summary>視線を見失った回数(0.3 秒以上続いたもの)。マウスのときは 0。</summary>
        public int GazeLossCount { get; set; }

        /// <summary>視線を見失っていた時間の合計(秒)。この間は課題を止めていた(課題の時間・反応時間に入らない)。</summary>
        public double GazeLossSec { get; set; }

        /// <summary>見失いの1回ずつ(課題の時刻と長さ)。マウスのときは空。</summary>
        public List<GazeLossEvent> GazeLossEvents { get; set; } = new();

        /// <summary>瞬きの保持より長いが見失いに数えない短い途切れの回数。マウスのときは 0。</summary>
        public int GazeShortGapCount { get; set; }

        public DateTime StartedAt { get; set; }
        public DelayedRpsTaskDefinition Task { get; set; } = new DelayedRpsTaskDefinition();
        public List<DelayedRpsTrial> Trials { get; set; } = new List<DelayedRpsTrial>();

        public int TrialTotal => Trials.Count;
        public int CorrectCount => Trials.Count(t => t.Outcome == RpsTrialOutcome.Correct);
        public int IncorrectCount => Trials.Count(t => t.Outcome == RpsTrialOutcome.Incorrect);
        public double Accuracy => TrialTotal > 0 ? (double)CorrectCount / TrialTotal : 0;

        public double MeanReactionTimeSec
        {
            get { var rts = CorrectRts(); return rts.Count > 0 ? rts.Average() : 0; }
        }

        public double ReactionTimeSd
        {
            get
            {
                var rts = CorrectRts();
                if (rts.Count < 2) return 0;
                double m = rts.Average();
                return Math.Sqrt(rts.Sum(r => (r - m) * (r - m)) / (rts.Count - 1));
            }
        }

        private List<double> CorrectRts() =>
            Trials.Where(t => t.Outcome == RpsTrialOutcome.Correct && t.ReactionTimeSec.HasValue)
                  .Select(t => t.ReactionTimeSec!.Value).ToList();

        /// <summary>指示ごとの正答率・平均反応時間。「負けろ」の正答率が抑制(衝動性のコントロール)の指標になる。</summary>
        public List<RpsGoalStat> GoalBreakdown()
        {
            var list = new List<RpsGoalStat>();
            foreach (RpsGoal g in Enum.GetValues<RpsGoal>())
            {
                var ts = Trials.Where(t => t.Goal == g).ToList();
                if (ts.Count == 0) continue;
                var rts = ts.Where(t => t.Outcome == RpsTrialOutcome.Correct && t.ReactionTimeSec.HasValue)
                            .Select(t => t.ReactionTimeSec!.Value).ToList();
                list.Add(new RpsGoalStat
                {
                    Goal = g,
                    Count = ts.Count,
                    CorrectCount = ts.Count(t => t.Outcome == RpsTrialOutcome.Correct),
                    MeanReactionTimeSec = rts.Count > 0 ? rts.Average() : (double?)null
                });
            }
            return list;
        }

        /// <summary>試行ごとの明細をCSVテキストにする(§31)。OnsetAbsTimeは StartedAt(絶対時刻)＋
        /// OnsetTimeSec(相対秒)で、視線データ(タイムスタンプ)との時刻突き合わせに使える。</summary>
        public string ToTrialCsv()
        {
            var header = new[]
            {
                "TrialIndex", "ComputerHand", "Goal", "OnsetTimeSec", "OnsetAbsTime",
                "ResponseHand", "ResponseAtSec", "ReactionTimeSec", "Outcome", "InputMethod", "GazeLossCount", "GazeLossSec", "TrialGazeLossCount", "TrialGazeLossSec", "GazeShortGapCount", "GazeLossEvents"
            };
            var rows = Trials.Select((t, k) =>
            {
                // この試行の出題から次の試行の出題までに始まった見失い(最初の試行は課題の始めから)。
                var (lc, ls) = GazeLossCsv.Between(GazeLossEvents, k == 0 ? 0 : t.OnsetTimeSec,
                    k + 1 < Trials.Count ? Trials[k + 1].OnsetTimeSec : double.MaxValue);
                return new[]
            {
                t.Index.ToString(GameResultCsv.Ci),
                t.ComputerHand.ToString(),
                t.Goal.ToString(),
                t.OnsetTimeSec.ToString("F3", GameResultCsv.Ci),
                GameResultCsv.AbsTime(StartedAt, t.OnsetTimeSec),
                t.ResponseHand?.ToString() ?? "",
                t.ResponseAtSec?.ToString("F3", GameResultCsv.Ci) ?? "",
                t.ReactionTimeSec?.ToString("F3", GameResultCsv.Ci) ?? "",
                t.Outcome.ToString(),
                InputMethod,
                GazeLossCount.ToString(GameResultCsv.Ci),
                GazeLossSec.ToString("F2", GameResultCsv.Ci),
                lc.ToString(GameResultCsv.Ci),
                ls.ToString("F2", GameResultCsv.Ci),
                GazeShortGapCount.ToString(GameResultCsv.Ci),
                GazeLossCsv.Events(GazeLossEvents)
                };
            });
            return GameResultCsv.Build(header, rows);
        }
    }

    #endregion

    #region 判定ヘルパ (RpsRules)

    public static class RpsRules
    {
        /// <summary>a が b に勝つか(グー&gt;チョキ&gt;パー&gt;グー)。</summary>
        public static bool Beats(RpsHand a, RpsHand b) =>
            (a == RpsHand.Rock && b == RpsHand.Scissors) ||
            (a == RpsHand.Scissors && b == RpsHand.Paper) ||
            (a == RpsHand.Paper && b == RpsHand.Rock);

        /// <summary>player を出したときの、computer に対する結果(勝ち/負け/あいこ)。</summary>
        public static RpsGoal Outcome(RpsHand computer, RpsHand player) =>
            player == computer ? RpsGoal.Draw :
            Beats(player, computer) ? RpsGoal.Win : RpsGoal.Lose;

        /// <summary>computer に対して goal(勝て/負けろ/あいこ)を達成する player の手。</summary>
        public static RpsHand HandFor(RpsHand computer, RpsGoal goal) => goal switch
        {
            RpsGoal.Draw => computer,
            RpsGoal.Win => computer switch
            {
                RpsHand.Rock => RpsHand.Paper,
                RpsHand.Scissors => RpsHand.Rock,
                _ => RpsHand.Scissors
            },
            _ /* Lose */ => computer switch
            {
                RpsHand.Rock => RpsHand.Scissors,
                RpsHand.Scissors => RpsHand.Paper,
                _ => RpsHand.Rock
            },
        };
    }

    #endregion

    #region ロジック本体 (DelayedRpsTask)

    /// <summary>
    /// 後出しじゃんけんのロジック本体。UI 非依存(WPF 型に一切依存しない)。
    ///
    /// 呼び出し側(View)の役割は1つだけ: 定期的に Tick(sessionTimeSec) を呼ぶこと。
    /// ポインタ座標は IPointerSource 経由で取得し、下部の選択エリア(Zones)への
    /// ドウェル(DwellSec)で「出す」。回答すると即次の試行へ。TrialCount 回で終了。
    /// </summary>
    public class DelayedRpsTask
    {
        private readonly DelayedRpsTaskDefinition _def;
        private readonly IPointerSource _pointerSource;
        private readonly Random _rng;
        private readonly List<DelayedRpsTrial> _trials = new List<DelayedRpsTrial>();
        private readonly List<DelayedRpsZone> _zones = new List<DelayedRpsZone>();

        private bool _started;
        private int _currentIndex;

        private readonly DwellTracker _dwell = new DwellTracker();

        public DateTime StartedAt { get; private set; }
        public bool IsFinished { get; private set; }
        public IReadOnlyList<DelayedRpsTrial> Trials => _trials;
        public IReadOnlyList<DelayedRpsZone> Zones => _zones;

        public int CurrentIndex => _currentIndex;
        public DelayedRpsTrial? CurrentTrial =>
            _currentIndex >= 0 && _currentIndex < _trials.Count ? _trials[_currentIndex] : null;

        public int TrialTotal => _trials.Count;
        public int AnsweredCount { get; private set; }
        public int CorrectCount { get; private set; }

        /// <summary>直近の回答結果(画面隅の表示用)。まだ無ければ null。</summary>
        public RpsFeedback? LastFeedback { get; private set; }

        /// <summary>いまドウェル中の選択エリア番号。発火済み/非接触なら null。</summary>
        /// <summary>
        /// 視線で操作するときのドウェルの長さ(秒)。GazePipeline.Attach が視線のときだけ入れる。
        /// null ならいつもの長さ(マウスのときは null のまま。動きは変わらない)。
        /// </summary>
        public double? GazeDwellSecOverride { get; set; }

        private double DwellSec => GazeDwellSecOverride ?? _def.DwellSec;

        /// <summary>
        /// 視線のときは「累積注視」にする(的から外れてもリセットせず、見ていた時間を足していく)。
        /// GazePipeline.Attach が視線のときだけ true にする(マウスは持続注視のまま)。詳しくは DwellTracker。
        /// </summary>
        public bool GazeCumulativeDwell
        {
            get => _dwell.Cumulative;
            set => _dwell.Cumulative = value;
        }

        /// <summary>
        /// 累積注視のときの「離れにくさ」: ある的を 0.15 秒以上(累積で)見たら、その的の少し外側
        /// (隣の的とのすき間の真ん中まで)も、その的を見ていることにする。視線のずれ・揺れで的の縁から
        /// はみ出しても貯まり続けるように。横切っただけ(貯まりが 0.15 秒未満)では広げない。
        /// </summary>
        public const double StickAfterSec = 0.15;

        /// <summary>
        /// 視線のとき、答えた後に結果を見せる時間(秒)。この間は次の指示を出さず、選んだ手と正誤をその試行の画面のまま見せる
        /// (すぐ次の指示に変わると、選んだ印が新しい指示への答えに見え、視線が残った手で続けて選ばれかねないため)。
        /// 次の試行の出題時刻(反応時間の起点)は、この間が終わったとき。マウスのときは 0(今までどおりすぐ次へ)。
        /// </summary>
        public const double GazeResultShowSec = 0.7;

        private double? _advanceAtSec;

        /// <summary>答えた後、結果を見せている間か(視線のときだけ。この間 CurrentTrial は答えた試行のまま)。</summary>
        public bool IsShowingResult => _advanceAtSec != null;

        private int? _stickIndex;

        /// <summary>
        /// 視線のとき、標的の外側を画面の端からどれだけ離すか(正規化座標。0 なら設定の配置のまま)。
        /// 画面の端ほど較正のずれが大きいため、標的を内側に寄せる。GazePipeline.Attach が視線のときだけ入れる。
        /// </summary>
        public double GazeEdgeMarginNorm { get; set; }

        /// <summary>
        /// 視線のとき、画面の端に面した側だけ当たりを広げる幅(正規化座標。0 なら広げない)。
        /// 隣の標的との間は広げない(見ていない標的が選ばれないように)。GazePipeline.Attach が視線のときだけ入れる。
        /// </summary>
        public double GazeEdgeHitExpandNorm { get; set; }


        /// <summary>いま視線(ポインタ)がどれかの的の上にあるか(表示用)。</summary>
        public bool IsOnDwellTarget => _dwell.IsOnTarget;

        /// <summary>累積注視のとき、対象ごとの貯まりの割合(0〜1、表示用)。</summary>
        public double AccumulatedDwellFraction(int index) => _dwell.AccumulatedFraction(index, DwellSec);

        public int? CurrentDwellZoneIndex => _dwell.CurrentIndex;

        /// <summary>いまのドウェル進捗(0〜1)。計測していない/発火済みなら null。</summary>
        public double? CurrentDwellFraction => _dwell.CurrentFraction(DwellSec);

        public DelayedRpsTask(DelayedRpsTaskDefinition def, IPointerSource pointerSource)
        {
            _def = def;
            _pointerSource = pointerSource;
            _rng = def.RandomSeed.HasValue ? new Random(def.RandomSeed.Value) : new Random();
        }

        /// <summary>セッションを開始する。startedAt は絶対時刻(将来の視線データとの突き合わせ用)。</summary>
        public void Start(DateTime startedAt)
        {
            StartedAt = startedAt;
            _trials.Clear();
            _zones.Clear();
            BuildZones();

            RpsGoal[] goals = _def.GoalSet switch
            {
                RpsGoalSet.WinOnly => new[] { RpsGoal.Win },
                RpsGoalSet.WinLose => new[] { RpsGoal.Win, RpsGoal.Lose },
                _ => new[] { RpsGoal.Win, RpsGoal.Lose, RpsGoal.Draw },
            };

            // 同じ問題(手×指示の組)が連続で出ないよう、直前の組を除いた候補から毎回選ぶ。
            int count = Math.Max(_def.TrialCount, 1);
            (RpsHand Hand, RpsGoal Goal)? previous = null;
            for (int i = 0; i < count; i++)
            {
                var (hand, goal) = PickNextCombo(goals, previous);
                _trials.Add(new DelayedRpsTrial { Index = i, ComputerHand = hand, Goal = goal });
                previous = (hand, goal);
            }

            _currentIndex = 0;
            _trials[0].OnsetTimeSec = 0;
            AnsweredCount = 0;
            CorrectCount = 0;
            LastFeedback = null;
            _advanceAtSec = null;
            _dwell.Reset();
            IsFinished = false;
            _started = true;
        }

        /// <summary>毎フレーム(または一定周期)呼ぶ。sessionTimeSec はセッション開始からの相対秒。</summary>
        public void Tick(double sessionTimeSec)
        {
            if (!_started || IsFinished) return;

            if (_advanceAtSec is double adv)
            {
                if (sessionTimeSec < adv) return;   // 結果を見せている間は、選ばない(貯めない)
                _advanceAtSec = null;
                Advance(sessionTimeSec);
                if (IsFinished) return;
            }

            var trial = CurrentTrial;
            if (trial == null) { IsFinished = true; return; }

            var p = _pointerSource.GetCurrent();
            int? zoneIndex = p.HasValue ? FindZoneAt(p.Value.X, p.Value.Y) : null;

            int? firedZone = _dwell.Update(zoneIndex, sessionTimeSec, DwellSec);
            if (firedZone.HasValue)
                CommitResponse(trial, _zones[firedZone.Value].Hand, sessionTimeSec);
        }

        /// <summary>終了後(または中断時)、これまでの回答済み試行から結果を組み立てる。</summary>
        public DelayedRpsResult BuildResult() => new DelayedRpsResult
        {
            StartedAt = StartedAt,
            Task = _def,
            Trials = _trials.Where(t => t.Outcome != RpsTrialOutcome.Pending).ToList()
        };

        private void CommitResponse(DelayedRpsTrial trial, RpsHand hand, double sessionTimeSec)
        {
            trial.ResponseHand = hand;
            trial.ResponseAtSec = sessionTimeSec;
            bool correct = RpsRules.Outcome(trial.ComputerHand, hand) == trial.Goal;
            trial.Outcome = correct ? RpsTrialOutcome.Correct : RpsTrialOutcome.Incorrect;

            AnsweredCount++;
            if (correct) CorrectCount++;
            LastFeedback = new RpsFeedback
            {
                TrialIndex = trial.Index,
                Computer = trial.ComputerHand,
                Player = hand,
                Goal = trial.Goal,
                Correct = correct,
                AtSec = sessionTimeSec
            };

            // 視線のときは、結果を少し見せてから次の試行へ(GazeResultShowSec)。
            if (GazeCumulativeDwell) { _advanceAtSec = sessionTimeSec + GazeResultShowSec; return; }
            Advance(sessionTimeSec);
        }

        private void Advance(double sessionTimeSec)
        {
            // 次の試行へ。ドウェルは消費済みのままなので、
            // 同じエリアに置きっぱなしでは次の回答は入らない(一度エリア外に出て入り直す必要がある)。
            _currentIndex++;
            if (_currentIndex >= _trials.Count)
            {
                IsFinished = true;
                return;
            }
            _trials[_currentIndex].OnsetTimeSec = sessionTimeSec;
        }

        /// <summary>出題する(手, 指示)の組を1つ選ぶ。直前の組と完全に同じ(同じ手かつ同じ指示)には
        /// ならないよう、全組み合わせから直前の組だけを除いた候補の中からランダムに選ぶ。
        /// 手は常に3種類あるため候補が空になることはない(1通りしかない設定は現状存在しない)。</summary>
        private (RpsHand Hand, RpsGoal Goal) PickNextCombo(RpsGoal[] goals, (RpsHand Hand, RpsGoal Goal)? previous)
        {
            var candidates = new List<(RpsHand Hand, RpsGoal Goal)>();
            foreach (RpsHand hand in Enum.GetValues<RpsHand>())
            {
                foreach (var goal in goals)
                {
                    if (previous.HasValue && hand == previous.Value.Hand && goal == previous.Value.Goal) continue;
                    candidates.Add((hand, goal));
                }
            }
            if (candidates.Count == 0)
                candidates.Add(((RpsHand)_rng.Next(3), goals[_rng.Next(goals.Length)])); // 保険(現状の設定では起こらない)

            return candidates[_rng.Next(candidates.Count)];
        }

        private int? FindZoneAt(double x, double y)
        {
            for (int i = 0; i < _zones.Count; i++)
                if (HitZone(i, x, y)) { _stickIndex = i; return i; }
            if (GazeCumulativeDwell && _stickIndex is int k && _dwell.AccumulatedSec(k) >= StickAfterSec)
            {
                // 離れにくさ: 見ていた手の、横はすき間の半分・上は画面の 8% までなら、見続けていることにする。
                var z = _zones[k];
                double mx = _def.ZoneGapNorm / 2 + 0.002;
                if (x >= z.X - mx && x <= z.X + z.W + mx && y >= z.Y - 0.08 && y <= z.Y + z.H + 0.02) return k;
            }
            _stickIndex = null;
            return null;
        }

        /// <summary>
        /// 手の枠の当たり。視線のときは、画面の端に面した側(左端の手の左・右端の手の右・すべての手の下)だけ広げる。
        /// 上(相手の手と指示の側)と、隣の手との間は広げない。
        /// </summary>
        private bool HitZone(int i, double x, double y)
        {
            var z = _zones[i];
            double e = GazeEdgeHitExpandNorm;
            if (e <= 0) return z.Contains(x, y);
            double l = i == 0 ? e : 0, r = i == _zones.Count - 1 ? e : 0;
            return x >= z.X - l && x <= z.X + z.W + r && y >= z.Y && y <= z.Y + z.H + e;
        }

        private void BuildZones()
        {
            // 視線のときは左右を画面の端から離す(上下は相手の手・指示の置き場所があるので変えない。下は当たりを広げて補う)。
            double edge = Math.Max(_def.EdgeMarginNorm, GazeEdgeMarginNorm);
            double gap = _def.ZoneGapNorm;
            double w = (1.0 - 2 * edge - 2 * gap) / 3.0;
            double top = _def.ZoneTopNorm;
            double h = _def.ZoneHeightNorm;
            RpsHand[] order = { RpsHand.Rock, RpsHand.Scissors, RpsHand.Paper };
            for (int k = 0; k < 3; k++)
            {
                _zones.Add(new DelayedRpsZone
                {
                    Hand = order[k],
                    X = edge + k * (w + gap),
                    Y = top,
                    W = w,
                    H = h
                });
            }
        }
    }

    #endregion
}
