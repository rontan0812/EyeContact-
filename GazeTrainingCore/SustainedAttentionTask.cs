using System;
using System.Collections.Generic;
using System.Linq;

namespace GazeTrainingCore
{
    // ============================================================
    //  持続性注意課題(CPT形式) — 1ゲーム1ファイル
    //  設定(TaskDefinition) / 1試行(TrialResult) / セッション結果(SessionResult) /
    //  ロジック本体(SustainedAttentionTask) をこのファイルにまとめる。
    //  すべて UI 非依存(WPF 型に一切依存しない)。入力は IPointerSource 経由。
    // ============================================================

    #region 設定 (TaskDefinition とその周辺型)

    /// <summary>刺激の形状。見た目の定義に留め、描画はView側の責務とする(UI非依存を保つため)。</summary>
    public enum StimulusShape
    {
        Circle,
        Square,
        Triangle
    }

    /// <summary>刺激1種類分の見た目定義。WPFの型(Brush等)には依存しない。</summary>
    public class StimulusAppearance
    {
        public StimulusShape Shape { get; set; } = StimulusShape.Circle;

        /// <summary>色(例: "#4CAF50")。Viewが好きな方法でBrush化してよい。</summary>
        public string ColorHex { get; set; } = "#FFFFFF";
    }

    /// <summary>反応の判定方法。クリック(離散イベント)と注視(連続的な滞留)は判定の性質が異なるため、
    /// どちらを使うかを明示的に切り替える。</summary>
    public enum ResponseMode
    {
        /// <summary>クリック等の離散イベントで反応を判定する(マウス版の既定)。</summary>
        Click,

        /// <summary>刺激の位置に一定時間(GazeDwellSec)注視し続けたら反応とみなす(視線版向け)。
        /// マウスのホバーでも動作するため、視線デバイス導入前の動作確認にも使える。</summary>
        GazeDwell
    }

    /// <summary>刺激の見た目の種類。目標/非目標をどう区別させるか。</summary>
    public enum StimulusKind
    {
        /// <summary>色と形で区別する(既定・従来動作)。TargetAppearance / NonTargetAppearance を使う。</summary>
        ShapeColor,

        /// <summary>KRXM の文字が1つずつ提示され、X が目標(いわゆる X課題 / X-CPT)。
        /// TargetLetter / NonTargetLetters を使う。</summary>
        LettersXTask
    }

    /// <summary>刺激の提示位置の決め方。</summary>
    public enum StimulusPositionMode
    {
        /// <summary>毎回ランダムな位置(既定・従来動作)。</summary>
        Random,

        /// <summary>常に画面中央。サイズも CenterStimulusSizeNorm に拡大される。</summary>
        CenterFixed
    }

    /// <summary>
    /// 持続性注意課題(CPT形式)の設定一式。時間・出現率・見た目など、課題内容を左右するパラメータを集約する。
    /// </summary>
    public class TaskDefinition
    {
        /// <summary>課題の継続時間[秒]。既定300秒(5分)。</summary>
        public double DurationSec { get; set; } = 300;

        /// <summary>
        /// 試行ごとの「目標か」を決めて出す(練習用。例: { true, false } で 目標 → 非目標)。
        /// 決めてある分を出し終えた後は、TargetProbability で決める。null なら最初から TargetProbability。
        /// </summary>
        public bool[]? FixedTargetSequence { get; set; }

        /// <summary>同じ設定の写し(練習で、設定の欄とは別に少しだけ変えて使うため)。</summary>
        public TaskDefinition Clone() => (TaskDefinition)MemberwiseClone();


        /// <summary>刺激の提示間隔(SOA)[秒]。次の刺激が出るまでの間隔で、反応の受付窓もこの間隔ぶん開く。</summary>
        public double StimulusIntervalSec { get; set; } = 2.0;

        /// <summary>刺激が画面上に見えている時間[秒]。反応の受付自体は次の刺激提示まで続く。</summary>
        public double StimulusOnDurationSec { get; set; } = 1.5;

        public bool ShowScore { get; set; } = true;

        /// <summary>目標刺激の出現率(0〜1)。既定0.2(20%)。</summary>
        public double TargetProbability { get; set; } = 0.2;

        /// <summary>刺激の大きさ(正規化座標系での直径)。Random 位置モードでの当たり判定の大きさにも使う。</summary>
        public double StimulusSizeNorm { get; set; } = 0.08;

        /// <summary>刺激の出現位置を画面端から離すマージン(正規化座標)。Random 位置モードでのみ使う。</summary>
        public double EdgeMarginNorm { get; set; } = 0.1;

        /// <summary>
        /// 次の刺激を、いま見ている(カーソルのある)所の近くに出さない距離(正規化座標、刺激の中心からの距離)。
        /// 青(非目標)から目をそらした先に新しい青が出て、見たまま選ばれてしまうのを防ぐ。Random 位置モードでのみ使う。
        /// 実際の距離は、これと「刺激の直径 × 2」の大きい方。0 以下なら避けない(以前の動き)。
        /// </summary>
        public double PointerAvoidRadiusNorm { get; set; } = 0.2;

        /// <summary>刺激の見た目の種類。既定は色つき図形(従来動作)。</summary>
        public StimulusKind StimulusKind { get; set; } = StimulusKind.ShapeColor;

        /// <summary>刺激の出現位置の決め方。既定はランダム(従来動作)。</summary>
        public StimulusPositionMode PositionMode { get; set; } = StimulusPositionMode.Random;

        /// <summary>PositionMode=CenterFixed のときの刺激サイズ(正規化直径)。当たり判定にも使う。</summary>
        public double CenterStimulusSizeNorm { get; set; } = 0.28;

        /// <summary>LettersXTask の目標文字。</summary>
        public string TargetLetter { get; set; } = "X";

        /// <summary>LettersXTask の非目標文字(この中から毎試行ランダムに1つ選ぶ)。</summary>
        public string[] NonTargetLetters { get; set; } = { "K", "R", "M" };

        /// <summary>反応の判定方法。既定はClick(マウス版)。</summary>
        public ResponseMode ResponseMode { get; set; } = ResponseMode.Click;

        /// <summary>GazeDwellモード時、刺激位置への連続注視をもって反応とみなすまでの時間[秒]。</summary>
        public double GazeDwellSec { get; set; } = 0.3;

        public StimulusAppearance TargetAppearance { get; set; } = new StimulusAppearance
        {
            Shape = StimulusShape.Circle,
            ColorHex = "#4CAF50" // 緑
        };

        public StimulusAppearance NonTargetAppearance { get; set; } = new StimulusAppearance
        {
            Shape = StimulusShape.Circle,
            ColorHex = "#2196F3" // 青
        };

        /// <summary>乱数シード。指定すると同じ試行列を再現できる(検証ランナー向け)。未指定なら毎回ランダム。</summary>
        public int? RandomSeed { get; set; }
    }

    #endregion

    #region 1試行の結果 (TrialResult)

    /// <summary>1試行の判定結果。見逃し(Miss)と誤反応(FalseAlarm)は意味が異なるため区別する
    /// (Missは注意の低下、FalseAlarmは抑制の失敗を表す)。</summary>
    public enum TrialOutcome
    {
        /// <summary>反応窓がまだ閉じておらず未確定。</summary>
        Pending,

        /// <summary>正反応: 目標刺激に反応した。</summary>
        Hit,

        /// <summary>見逃し: 目標刺激に反応しなかった。</summary>
        Miss,

        /// <summary>誤反応: 非目標刺激に反応した。</summary>
        FalseAlarm,

        /// <summary>正棄却: 非目標刺激に反応しなかった。</summary>
        CorrectRejection
    }

    /// <summary>1試行の結果。</summary>
    public class TrialResult
    {
        public int Index { get; set; }
        public bool IsTarget { get; set; }
        public double StimulusX { get; set; }      // 正規化座標
        public double StimulusY { get; set; }
        public double SizeNorm { get; set; }       // この試行の刺激サイズ(正規化直径)。位置モードで変わるため試行ごとに保持
        public string? Label { get; set; }         // 文字課題(LettersXTask)で表示する文字。図形課題では null
        public double OnsetTimeSec { get; set; }   // セッション開始からの相対秒
        public double? ResponseTimeSec { get; set; }  // 反応がなければ null
        public double? ReactionTimeSec => ResponseTimeSec - OnsetTimeSec;
        public TrialOutcome Outcome { get; set; } = TrialOutcome.Pending;
    }

    #endregion

    #region セッション結果 (SessionResult / TimeBinSummary)

    /// <summary>セッションを一定区間に区切った時間帯ごとの成績。持続性注意では時間経過に伴う
    /// 成績低下(注意の持続性)を見ることが重要な指標になるため、区間ごとに集計する。</summary>
    public class TimeBinSummary
    {
        public int BinIndex { get; set; }
        public double StartSec { get; set; }
        public double EndSec { get; set; }
        public int TrialCount { get; set; }
        public int TargetCount { get; set; }
        public int HitCount { get; set; }
        public int MissCount { get; set; }
        public int FalseAlarmCount { get; set; }
        public int CorrectRejectionCount { get; set; }

        /// <summary>この区間内の目標刺激に対する正反応率(Hit / TargetCount)。目標刺激が0件ならnull。
        /// 誤反応(非目標を選んだ)は入らないので、全体の出来は <see cref="Accuracy"/> を見ること。</summary>
        public double? HitRate { get; set; }

        /// <summary>
        /// この区間の正答率: (正反応 + 正棄却) / 試行数。目標を選べた・非目標を選ばなかった試行の割合で、
        /// 誤反応(非目標を選んだ)も見逃しも下がる。試行が0件ならnull。
        /// </summary>
        public double? Accuracy { get; set; }

        /// <summary>この区間内のHit試行の平均反応時間[秒]。Hitが0件ならnull。</summary>
        public double? MeanReactionTimeSec { get; set; }
    }

    /// <summary>セッション全体の結果。</summary>
    public class SessionResult : IGazeLossRecord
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

        public DateTime StartedAt { get; set; }       // 絶対時刻(視線データとの照合用)
        public TaskDefinition Task { get; set; } = new TaskDefinition();
        public List<TrialResult> Trials { get; set; } = new List<TrialResult>();

        // 集計値
        public int TargetCount => Trials.Count(t => t.IsTarget);
        public int NonTargetCount => Trials.Count(t => !t.IsTarget);
        public int HitCount => Trials.Count(t => t.Outcome == TrialOutcome.Hit);
        public int MissCount => Trials.Count(t => t.Outcome == TrialOutcome.Miss);
        public int FalseAlarmCount => Trials.Count(t => t.Outcome == TrialOutcome.FalseAlarm);
        public int CorrectRejectionCount => Trials.Count(t => t.Outcome == TrialOutcome.CorrectRejection);

        /// <summary>
        /// 正答率: (正反応 + 正棄却) / 試行数(0〜1)。目標を選べた・非目標を選ばなかった試行の割合。
        /// 目標をすべて選べていても、非目標を選んでいれば(誤反応)100% にはならない。試行が0件なら 0。
        /// </summary>
        public double Accuracy => Trials.Count > 0 ? (double)(HitCount + CorrectRejectionCount) / Trials.Count : 0;
        public int Score => HitCount - FalseAlarmCount;

        public double MeanReactionTimeSec
        {
            get
            {
                var rts = HitReactionTimes();
                return rts.Count > 0 ? rts.Average() : 0;
            }
        }

        public double ReactionTimeSd
        {
            get
            {
                var rts = HitReactionTimes();
                if (rts.Count < 2) return 0;
                double mean = rts.Average();
                double sumSq = rts.Sum(rt => (rt - mean) * (rt - mean));
                return Math.Sqrt(sumSq / (rts.Count - 1));
            }
        }

        private List<double> HitReactionTimes() =>
            Trials.Where(t => t.Outcome == TrialOutcome.Hit && t.ReactionTimeSec.HasValue)
                  .Select(t => t.ReactionTimeSec!.Value)
                  .ToList();

        /// <summary>試行ごとの明細をCSVテキストにする(§31)。OnsetAbsTimeは StartedAt(絶対時刻)＋
        /// OnsetTimeSec(相対秒)で、視線データ(タイムスタンプ)との時刻突き合わせに使える。</summary>
        public string ToTrialCsv()
        {
            var header = new[]
            {
                "TrialIndex", "IsTarget", "Label", "StimulusX", "StimulusY", "SizeNorm",
                "OnsetTimeSec", "OnsetAbsTime", "ResponseTimeSec", "ReactionTimeSec", "Outcome", "InputMethod", "GazeLossCount", "GazeLossSec", "TrialGazeLossCount", "TrialGazeLossSec", "GazeShortGapCount", "GazeLossEvents"
            };
            var rows = Trials.Select((t, k) =>
            {
                // この試行の出題から次の試行の出題までに始まった見失い(最初の試行は課題の始めから)。
                var (lc, ls) = GazeLossCsv.Between(GazeLossEvents, k == 0 ? 0 : t.OnsetTimeSec,
                    k + 1 < Trials.Count ? Trials[k + 1].OnsetTimeSec : double.MaxValue);
                return new[]
            {
                t.Index.ToString(GameResultCsv.Ci),
                t.IsTarget ? "1" : "0",
                t.Label ?? "",
                t.StimulusX.ToString("F4", GameResultCsv.Ci),
                t.StimulusY.ToString("F4", GameResultCsv.Ci),
                t.SizeNorm.ToString("F4", GameResultCsv.Ci),
                t.OnsetTimeSec.ToString("F3", GameResultCsv.Ci),
                GameResultCsv.AbsTime(StartedAt, t.OnsetTimeSec),
                t.ResponseTimeSec?.ToString("F3", GameResultCsv.Ci) ?? "",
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

        /// <summary>セッションを binDurationSec ごとの区間に分割し、区間ごとの正答率・平均反応時間を算出する。</summary>
        public List<TimeBinSummary> ComputeTimeBins(double binDurationSec = 60)
        {
            var bins = new List<TimeBinSummary>();
            if (Trials.Count == 0 || binDurationSec <= 0) return bins;

            double sessionEnd = Math.Max(Task.DurationSec, Trials.Max(t => t.OnsetTimeSec));
            int binCount = (int)Math.Ceiling(sessionEnd / binDurationSec);

            for (int i = 0; i < binCount; i++)
            {
                double start = i * binDurationSec;
                double end = start + binDurationSec;
                var binTrials = Trials.Where(t => t.OnsetTimeSec >= start && t.OnsetTimeSec < end).ToList();
                if (binTrials.Count == 0) continue;

                int targetCount = binTrials.Count(t => t.IsTarget);
                int hitCount = binTrials.Count(t => t.Outcome == TrialOutcome.Hit);
                var hitRts = binTrials.Where(t => t.Outcome == TrialOutcome.Hit && t.ReactionTimeSec.HasValue)
                                      .Select(t => t.ReactionTimeSec!.Value).ToList();

                bins.Add(new TimeBinSummary
                {
                    BinIndex = i,
                    StartSec = start,
                    EndSec = end,
                    TrialCount = binTrials.Count,
                    TargetCount = targetCount,
                    HitCount = hitCount,
                    MissCount = binTrials.Count(t => t.Outcome == TrialOutcome.Miss),
                    FalseAlarmCount = binTrials.Count(t => t.Outcome == TrialOutcome.FalseAlarm),
                    CorrectRejectionCount = binTrials.Count(t => t.Outcome == TrialOutcome.CorrectRejection),
                    HitRate = targetCount > 0 ? (double)hitCount / targetCount : (double?)null,
                    Accuracy = binTrials.Count > 0
                        ? (double)(hitCount + binTrials.Count(t => t.Outcome == TrialOutcome.CorrectRejection)) / binTrials.Count
                        : (double?)null,
                    MeanReactionTimeSec = hitRts.Count > 0 ? hitRts.Average() : (double?)null
                });
            }

            return bins;
        }
    }

    #endregion

    #region ロジック本体 (SustainedAttentionTask)

    /// <summary>
    /// 持続性注意課題(CPT形式)のロジック本体。UI非依存(WPF型に一切依存しない)。
    ///
    /// 刺激はStimulusIntervalSec間隔で一つずつ順番に提示され(同時に複数出ることはない)、
    /// 各試行の反応受付窓は刺激提示時刻(OnsetTimeSec)から次の刺激提示時刻まで開く
    /// (刺激自体はStimulusOnDurationSec経過後に見た目上消えるが、反応受付は続く)。
    ///
    /// 呼び出し側(View)の役割は2つだけ:
    ///   - 定期的にTick(sessionTimeSec)を呼ぶ(刺激の生成・反応窓の確定を進める)
    ///   - ResponseMode.Clickのときはクリック時にNotifyClick(sessionTimeSec)を呼ぶ
    /// 座標はすべてIPointerSource経由で取得するため、マウス/視線の切り替えはIPointerSourceの
    /// 実装を差し替えるだけでよく、このクラスのコードは変更不要。
    /// </summary>
    public class SustainedAttentionTask
    {
        private readonly TaskDefinition _task;
        private readonly IPointerSource _pointerSource;
        private readonly Random _rng;
        private readonly List<TrialResult> _trials = new List<TrialResult>();

        private TrialResult? _activeTrial;
        private int _nextIndex;
        private double? _dwellStartSec;
        private double _lastTickSec;
        private bool _started;

        public DateTime StartedAt { get; private set; }
        public bool IsFinished { get; private set; }
        public IReadOnlyList<TrialResult> Trials => _trials;

        /// <summary>ResponseMode.GazeDwell のとき、いま刺激上に乗り続けているドウェルの進捗(0〜1)。
        /// Clickモード、乗っていない、または刺激が無いときは null。Viewが「入力中に大きくなる」
        /// 演出の強さを決めるのに使う。</summary>
        /// <summary>
        /// 視線で操作するときのドウェルの長さ(秒)。GazePipeline.Attach が視線のときだけ入れる。
        /// null ならいつもの長さ(マウスのときは null のまま。動きは変わらない)。
        /// </summary>
        public double? GazeDwellSecOverride { get; set; }

        private double GazeDwellSec => GazeDwellSecOverride ?? _task.GazeDwellSec;

        /// <summary>
        /// 視線のときは「累積注視」にする: 刺激から外れてもリセットせず、刺激を見ていた時間を足していく。
        /// 見ていない間は <see cref="CumulativeDecayPerSec"/> の速さで減る。試行が変わったら 0 から。
        /// GazePipeline.Attach が視線のときだけ true にする(マウスは持続注視のまま)。
        /// </summary>
        public bool GazeCumulativeDwell { get; set; }

        /// <summary>累積注視のとき、見ていない間に貯まりが減る速さ(秒/秒)。</summary>
        public double CumulativeDecayPerSec { get; set; } = GazePipeline.CumulativeDecayPerSec;

        /// <summary>累積注視のとき、外れてもこの時間(秒)までは貯まりを減らさない。</summary>
        public double CumulativeGraceSec { get; set; } = GazePipeline.CumulativeGraceSec;

        /// <summary>累積注視(視線)のとき、刺激を見つめ始める当たりの半径の倍率。</summary>
        public double GazeEntryScale { get; set; } = 1.2;

        /// <summary>累積注視(視線)のとき、刺激の大きさの倍率(結果の SizeNorm にも入る)。</summary>
        public double GazeSizeScale { get; set; } = 1.5;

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

        private double _dwellAcc, _dwellAwaySec;
        private bool _onStimulus;

        /// <summary>いま視線(ポインタ)が刺激の上にあるか(表示用)。</summary>
        public bool IsOnDwellTarget => _onStimulus && _activeTrial != null;
        private double? _dwellPrevTick;

        public double? CurrentDwellFraction
        {
            get
            {
                if (_task.ResponseMode != ResponseMode.GazeDwell) return null;
                if (GazeCumulativeDwell)
                {
                    if (_dwellAcc <= 0 || _activeTrial == null) return null;
                    return Math.Min(_dwellAcc / GazeDwellSec, 1);
                }
                if (_dwellStartSec == null) return null;
                double f = (_lastTickSec - _dwellStartSec.Value) / GazeDwellSec;
                return f < 0 ? 0 : f > 1 ? 1 : f;
            }
        }

        /// <summary>貯まった(見続けた)秒数。計測していなければ null(「見ているかの輪」を出すか決めるのに使う)。</summary>
        public double? CurrentDwellSec => CurrentDwellFraction is double f ? f * GazeDwellSec : null;

        public SustainedAttentionTask(TaskDefinition task, IPointerSource pointerSource)
        {
            _task = task;
            _pointerSource = pointerSource;
            _rng = task.RandomSeed.HasValue ? new Random(task.RandomSeed.Value) : new Random();
        }

        /// <summary>セッションを開始する。startedAtは絶対時刻(将来の視線データとの突き合わせ用)。</summary>
        public void Start(DateTime startedAt)
        {
            StartedAt = startedAt;
            _trials.Clear();
            _activeTrial = null;
            _nextIndex = 0;
            _dwellStartSec = null; _dwellAcc = 0; _dwellPrevTick = null;
            IsFinished = false;
            _started = true;

            SpawnTrial(0);
        }

        /// <summary>毎フレーム(または一定周期)呼ぶ。sessionTimeSecはセッション開始からの相対秒。</summary>
        public void Tick(double sessionTimeSec)
        {
            if (!_started || IsFinished) return;
            _lastTickSec = sessionTimeSec;

            if (sessionTimeSec >= _task.DurationSec)
            {
                CloseActiveTrial();
                IsFinished = true;
                return;
            }

            if (_activeTrial != null && _activeTrial.Outcome == TrialOutcome.Pending &&
                _task.ResponseMode == ResponseMode.GazeDwell)
            {
                CheckDwellResponse(sessionTimeSec);
            }

            double nextOnset = _nextIndex * _task.StimulusIntervalSec;
            if (sessionTimeSec >= nextOnset)
            {
                CloseActiveTrial();
                if (nextOnset < _task.DurationSec)
                {
                    SpawnTrial(_nextIndex);
                }
            }
        }

        /// <summary>クリック時にViewから呼ぶ。ResponseMode.Clickのときのみ反応として扱う。</summary>
        public void NotifyClick(double sessionTimeSec)
        {
            if (!_started || IsFinished) return;
            if (_task.ResponseMode != ResponseMode.Click) return;
            if (_activeTrial == null || _activeTrial.Outcome != TrialOutcome.Pending) return;
            if (!ReferenceEquals(VisibleStimulus(sessionTimeSec), _activeTrial)) return;

            var p = _pointerSource.GetCurrent();
            if (p.HasValue && IsWithinStimulus(p.Value.X, p.Value.Y, _activeTrial))
            {
                RegisterResponse(_activeTrial, sessionTimeSec);
            }
        }

        /// <summary>sessionTimeSec時点で画面に表示すべき刺激。刺激の提示時間(StimulusOnDurationSec)を
        /// 過ぎていればnull(反応受付自体はまだ続いていることがある)。</summary>
        public TrialResult? VisibleStimulus(double sessionTimeSec)
        {
            if (_activeTrial == null) return null;
            if (_activeTrial.ResponseTimeSec.HasValue) return null;
            double elapsed = sessionTimeSec - _activeTrial.OnsetTimeSec;
            return elapsed >= 0 && elapsed < _task.StimulusOnDurationSec ? _activeTrial : null;
        }

        /// <summary>終了後、これまでの試行からSessionResultを組み立てる。</summary>
        public SessionResult BuildResult()
        {
            return new SessionResult
            {
                StartedAt = StartedAt,
                Task = _task,
                Trials = new List<TrialResult>(_trials)
            };
        }

        private void SpawnTrial(int index)
        {
            double onset = index * _task.StimulusIntervalSec;
            bool isTarget = _task.FixedTargetSequence is { } seq && index < seq.Length
                ? seq[index]
                : _rng.NextDouble() < _task.TargetProbability;

            double x, y, size;
            if (_task.PositionMode == StimulusPositionMode.CenterFixed)
            {
                x = 0.5;
                y = 0.5;
                size = _task.CenterStimulusSizeNorm;
            }
            else
            {
                size = _task.StimulusSizeNorm;
                if (GazeCumulativeDwell) size *= GazeSizeScale;
                double margin = _task.EdgeMarginNorm;
                // 視線のときは、刺激の外側が画面の端から GazeEdgeMarginNorm より内側に来るようにする。
                if (GazeEdgeMarginNorm > 0) margin = Math.Min(Math.Max(margin, GazeEdgeMarginNorm + size / 2), 0.45);
                double span = Math.Max(1.0 - 2 * margin, 0.0);
                (x, y) = PickPosition(margin, span, size);
            }

            // 視線のときは刺激を大きくする(視線のずれ 20〜40 px に対して、刺激の半径 27 px は小さすぎる)。
            // ランダム位置ではすでに大きくしてある(避ける距離を決めるため)。
            if (GazeCumulativeDwell && _task.PositionMode == StimulusPositionMode.CenterFixed) size *= GazeSizeScale;

            string? label = null;
            if (_task.StimulusKind == StimulusKind.LettersXTask)
            {
                label = isTarget || _task.NonTargetLetters.Length == 0
                    ? _task.TargetLetter
                    : _task.NonTargetLetters[_rng.Next(_task.NonTargetLetters.Length)];
            }

            var trial = new TrialResult
            {
                Index = index,
                IsTarget = isTarget,
                StimulusX = x,
                StimulusY = y,
                SizeNorm = size,
                Label = label,
                OnsetTimeSec = onset
            };

            _trials.Add(trial);
            _activeTrial = trial;
            _nextIndex = index + 1;
            _dwellStartSec = null; _dwellAcc = 0; _dwellPrevTick = null;
        }

        private void CheckDwellResponse(double sessionTimeSec)
        {
            var p = _pointerSource.GetCurrent();
            if (_activeTrial == null) return;

            if (GazeCumulativeDwell)
            {
                double dt = _dwellPrevTick is double pt ? sessionTimeSec - pt : 0;
                if (dt < 0 || dt > DwellTracker.MaxStepSec) dt = 0;
                _dwellPrevTick = sessionTimeSec;
                // 離れにくさ: 0.15 秒以上(累積で)見たら、半径の 1.8 倍までは見ていることにする。
                // 刺激は小さいので、視線のときは見つめ始めの当たりも半径の 1.4 倍にする。
                double scale = _dwellAcc >= 0.15 ? 1.8 : GazeEntryScale;
                double expand = _task.PositionMode == StimulusPositionMode.CenterFixed ? 0 : GazeEdgeHitExpandNorm;
                _onStimulus = p.HasValue && IsWithinStimulus(p.Value.X, p.Value.Y, _activeTrial, scale, expand);
                if (_onStimulus)
                {
                    _dwellAcc += dt;
                    _dwellAwaySec = 0;
                    if (_dwellAcc >= GazeDwellSec) RegisterResponse(_activeTrial, sessionTimeSec);
                }
                else
                {
                    _dwellAwaySec += dt;
                    if (_dwellAwaySec > CumulativeGraceSec)
                        _dwellAcc = Math.Max(_dwellAcc - CumulativeDecayPerSec * Math.Min(dt, _dwellAwaySec - CumulativeGraceSec), 0);
                }
                return;
            }

            if (p.HasValue && IsWithinStimulus(p.Value.X, p.Value.Y, _activeTrial))
            {
                if (_dwellStartSec == null)
                {
                    _dwellStartSec = sessionTimeSec;
                }
                else if (sessionTimeSec - _dwellStartSec.Value >= GazeDwellSec)
                {
                    RegisterResponse(_activeTrial, sessionTimeSec);
                }
            }
            else
            {
                _dwellStartSec = null; _dwellAcc = 0; _dwellPrevTick = null;
            }
        }

        private void RegisterResponse(TrialResult trial, double sessionTimeSec)
        {
            trial.ResponseTimeSec = sessionTimeSec;
            trial.Outcome = trial.IsTarget ? TrialOutcome.Hit : TrialOutcome.FalseAlarm;
            _dwellStartSec = null; _dwellAcc = 0; // 確定直後は CurrentDwellFraction も即座に null に戻す
        }

        /// <summary>現在の試行が未確定(Pending)なら、反応がなかったものとして確定させる
        /// (目標刺激ならMiss、非目標刺激ならCorrectRejection)。</summary>
        private void CloseActiveTrial()
        {
            if (_activeTrial != null && _activeTrial.Outcome == TrialOutcome.Pending)
            {
                _activeTrial.Outcome = _activeTrial.IsTarget ? TrialOutcome.Miss : TrialOutcome.CorrectRejection;
            }
            _activeTrial = null;
            _dwellStartSec = null; _dwellAcc = 0; _dwellPrevTick = null;
        }

        /// <summary>
        /// ランダム位置で、次の刺激の中心を決める。いま見ている(カーソルのある)所から
        /// max(PointerAvoidRadiusNorm, 直径 × 2) 以内には出さない(見ていた所に出て、見たまま選ばれるのを防ぐ)。
        /// 30 回引いても条件を満たす所が無ければ、引いた中でいちばん遠い所にする。視線・カーソルが無いときは避けない。
        /// </summary>
        private (double X, double Y) PickPosition(double margin, double span, double size)
        {
            var p = _task.PointerAvoidRadiusNorm > 0 ? _pointerSource.GetCurrent() : null;
            double nx = margin + _rng.NextDouble() * span;
            double ny = margin + _rng.NextDouble() * span;
            if (p == null) return (nx, ny);

            double avoid = Math.Max(_task.PointerAvoidRadiusNorm, size * 2);
            double Dist(double ax, double ay) => Math.Sqrt((ax - p.Value.X) * (ax - p.Value.X) + (ay - p.Value.Y) * (ay - p.Value.Y));
            (double X, double Y) best = (nx, ny);
            double bestDist = Dist(nx, ny);
            for (int i = 0; i < 30 && bestDist < avoid; i++)
            {
                double cx = margin + _rng.NextDouble() * span;
                double cy = margin + _rng.NextDouble() * span;
                double d = Dist(cx, cy);
                if (d > bestDist) { best = (cx, cy); bestDist = d; }
            }
            return best;
        }

        /// <summary>正規化座標上のユークリッド距離による簡易円判定。画面アスペクト比の厳密な補正はしない
        /// (GazeAnalysisCoreのFixationDetector等と同じく、正規化座標ベースの近似として扱う)。</summary>
        /// <summary>
        /// (x, y) が刺激の当たりの中か。edgeExpand が 0 より大きいときは、近い方の画面の端に面した側
        /// (左半分にある刺激なら左、上半分なら上)だけ、当たりをその幅だけ広げる(端ほど較正のずれが大きいため)。
        /// </summary>
        private bool IsWithinStimulus(double x, double y, TrialResult trial, double scale = 1.0, double edgeExpand = 0)
        {
            double dx = x - trial.StimulusX;
            double dy = y - trial.StimulusY;
            double sizeNorm = trial.SizeNorm > 0 ? trial.SizeNorm : _task.StimulusSizeNorm;
            double r = sizeNorm / 2.0 * scale;
            if (edgeExpand > 0)
            {
                double rx = r + ((dx < 0) == (trial.StimulusX < 0.5) ? edgeExpand : 0);
                double ry = r + ((dy < 0) == (trial.StimulusY < 0.5) ? edgeExpand : 0);
                return (dx / rx) * (dx / rx) + (dy / ry) * (dy / ry) < 1;
            }
            return Math.Sqrt(dx * dx + dy * dy) < r;
        }
    }

    #endregion
}
