using System;
using System.Collections.Generic;
using System.Linq;

namespace GazeTrainingCore
{
    // ============================================================
    //  神経衰弱(Concentration / Memory Match) — 1ゲーム1ファイル
    //  設定(MemoryMatchTaskDefinition) / カード(MemoryCard) /
    //  ロジック本体(MemoryMatchTask) / セッション結果(MemoryMatchResult) をまとめる。
    //  すべて UI 非依存。入力は IPointerSource 経由(裏向きカードへのドウェルでめくる)。
    //
    //  裏向きのカードが格子状に並ぶ。カードの上に一定時間カーソルを留めるとめくれる。
    //  2枚めくって数字(SymbolId)が同じならそのまま(Matched)、違えば少し見えてから裏に戻る。
    //  全ペアが揃ったら終了(自分のペースで進む。時間制限なし)。
    // ============================================================

    #region 型

    public enum MemoryCardState { FaceDown, Revealed, Matched }

    /// <summary>盤面のカード1枚。座標は正規化(0〜1)の矩形。View が実寸を掛けて描画する。</summary>
    public class MemoryCard
    {
        public int Index { get; init; }
        public int Row { get; init; }
        public int Column { get; init; }

        /// <summary>0〜(PairTotal-1)。2枚ずつ同じ値を持つ。</summary>
        public int SymbolId { get; init; }

        public double X { get; init; }
        public double Y { get; init; }
        public double W { get; init; }
        public double H { get; init; }
        public bool Contains(double x, double y) => x >= X && x <= X + W && y >= Y && y <= Y + H;

        public MemoryCardState State { get; internal set; } = MemoryCardState.FaceDown;

        /// <summary>これまでにめくって表になった回数。0より大きい=「一度はめくったカード」。</summary>
        public int SeenCount { get; internal set; }
        public bool HasBeenSeen => SeenCount > 0;
    }

    /// <summary>神経衰弱の設定一式。</summary>
    public class MemoryMatchTaskDefinition
    {
        /// <summary>同じ設定の写し(練習で、設定の欄とは別に少しだけ変えて使うため)。</summary>
        public MemoryMatchTaskDefinition Clone() => (MemoryMatchTaskDefinition)MemberwiseClone();

        /// <summary>格子の列数・行数。Columns*Rows は偶数であること(奇数なら端の1枚は使わない)。</summary>
        public int Columns { get; set; } = 4;
        public int Rows { get; set; } = 4;

        /// <summary>カードの上にカーソルを連続で留めるとめくれるまでの時間[秒]。</summary>
        public double DwellSec { get; set; } = 0.5;

        /// <summary>「めくったことがあるか」の印を裏向きカードに表示するか(記憶の補助。難易度設定)。</summary>
        public bool SeenHintEnabled { get; set; } = false;

        /// <summary>ペアが揃わなかったとき、裏に戻すまで表示し続ける時間[秒]。</summary>
        public double MismatchRevealSec { get; set; } = 0.9;

        /// <summary>乱数シード。指定するとカード配置を再現できる。</summary>
        public int? RandomSeed { get; set; }

        // 盤面配置(正規化)
        public double EdgeMarginNorm { get; set; } = 0.04;
        public double CardGapNorm { get; set; } = 0.02;
    }

    /// <summary>セッション全体の結果。</summary>
    public class MemoryMatchResult : IGazeLossRecord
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
        public MemoryMatchTaskDefinition Task { get; set; } = new MemoryMatchTaskDefinition();
        public List<MemoryCard> Cards { get; set; } = new List<MemoryCard>();

        public int PairTotal { get; set; }
        public int MatchedPairs { get; set; }
        public int TurnCount { get; set; }        // 2枚めくった回数
        public int MismatchCount { get; set; }
        public bool Completed { get; set; }
        public double? CompletionTimeSec { get; set; }
        public double ElapsedSec { get; set; }

        public int RemainingPairs => Math.Max(PairTotal - MatchedPairs, 0);

        /// <summary>効率 = そろえたペア数 / 手数。完璧なら 1.0、無駄な手が多いほど小さい。手数0なら0。
        /// 以前は「ペア総数 / 手数」で、途中でやめると 100% を超えていた(例: 0/8 ペア・3 手で 267%)。
        /// 最後までそろえた場合はそろえたペア数 = ペア総数なので、完走時の値は変わらない。</summary>
        public double Efficiency => TurnCount > 0 ? (double)MatchedPairs / TurnCount : 0;

        /// <summary>1ペア揃えるのにかかった平均時間[秒]。</summary>
        public double MeanSecPerPair => MatchedPairs > 0 ? ElapsedSec / MatchedPairs : 0;

        /// <summary>カードごとの終了時点の状態をCSVテキストにする(§31)。神経衰弱は他の3ゲームと違い
        /// めくり(ターン)ごとの発生時刻をログしていないため、盤面の最終状態のみを出力する
        /// (めくった回数SeenCountだけは保持している)。</summary>
        public string ToTrialCsv()
        {
            var header = new[] { "CardIndex", "Row", "Column", "SymbolId", "State", "SeenCount", "InputMethod", "GazeLossCount", "GazeLossSec", "GazeShortGapCount", "GazeLossEvents" };
            var rows = Cards.Select(c => new[]
            {
                c.Index.ToString(GameResultCsv.Ci),
                c.Row.ToString(GameResultCsv.Ci),
                c.Column.ToString(GameResultCsv.Ci),
                c.SymbolId.ToString(GameResultCsv.Ci),
                c.State.ToString(),
                c.SeenCount.ToString(GameResultCsv.Ci),
                InputMethod,
                GazeLossCount.ToString(GameResultCsv.Ci),
                GazeLossSec.ToString("F2", GameResultCsv.Ci),
                GazeShortGapCount.ToString(GameResultCsv.Ci),
                GazeLossCsv.Events(GazeLossEvents)
            });
            return GameResultCsv.Build(header, rows);
        }
    }

    #endregion

    #region ロジック本体

    /// <summary>
    /// 神経衰弱のロジック本体。UI 非依存(WPF 型に一切依存しない)。
    /// 呼び出し側(View)の役割は1つだけ: 定期的に Tick(sessionTimeSec) を呼ぶこと。
    /// ポインタ座標は IPointerSource 経由で取得し、裏向きカードへのドウェル(DwellSec)でめくる。
    /// </summary>
    public class MemoryMatchTask
    {
        private readonly MemoryMatchTaskDefinition _def;
        private readonly IPointerSource _pointerSource;
        private readonly Random _rng;
        private readonly List<MemoryCard> _cards = new List<MemoryCard>();

        private bool _started;
        private double _lastTickSec;       // BuildResult() の未完走時フォールバック用

        private int? _firstCardIndex;      // このターンで1枚目にめくったカード
        private double? _resolveUntilSec;  // ミスマッチ表示中はこの時刻まで、めくりを受け付けない

        private readonly DwellTracker _dwell = new DwellTracker();

        public DateTime StartedAt { get; private set; }
        public bool IsFinished { get; private set; }
        public double? CompletedAtSec { get; private set; }
        public double FinishedAtSec { get; private set; }

        public IReadOnlyList<MemoryCard> Cards => _cards;
        public int PairTotal { get; private set; }
        public int MatchedPairs { get; private set; }
        public int TurnCount { get; private set; }
        public int MismatchCount { get; private set; }

        /// <summary>ミスマッチを表示中で、次のめくりを受け付けない状態か。View の「揃わなかった」演出用。</summary>
        public bool IsResolving => _resolveUntilSec.HasValue;

        /// <summary>いま1枚だけめくっていて、2枚目を待っている状態か。</summary>
        public bool AwaitingSecond => _firstCardIndex.HasValue && !_resolveUntilSec.HasValue;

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

        private int _cols = 1, _rows = 1;

        /// <summary>いま視線(ポインタ)がどれかの的の上にあるか(表示用)。</summary>
        public bool IsOnDwellTarget => _dwell.IsOnTarget;

        /// <summary>累積注視のとき、対象ごとの貯まりの割合(0〜1、表示用)。</summary>
        public double AccumulatedDwellFraction(int index) => _dwell.AccumulatedFraction(index, DwellSec);

        public int? CurrentDwellCardIndex => _dwell.CurrentIndex;
        public double? CurrentDwellFraction => _dwell.CurrentFraction(DwellSec);

        public MemoryMatchTask(MemoryMatchTaskDefinition def, IPointerSource pointerSource)
        {
            _def = def;
            _pointerSource = pointerSource;
            _rng = def.RandomSeed.HasValue ? new Random(def.RandomSeed.Value) : new Random();
        }

        public void Start(DateTime startedAt)
        {
            StartedAt = startedAt;
            _cards.Clear();
            BuildBoard();

            PairTotal = _cards.Count / 2;
            MatchedPairs = 0;
            TurnCount = 0;
            MismatchCount = 0;
            _firstCardIndex = null;
            _resolveUntilSec = null;
            _dwell.Reset();
            IsFinished = false;
            CompletedAtSec = null;
            FinishedAtSec = 0;
            _started = true;
        }

        public void Tick(double sessionTimeSec)
        {
            if (!_started || IsFinished) return;
            _lastTickSec = sessionTimeSec;

            // ミスマッチ表示の解決(時間が来たら2枚とも裏に戻す)
            if (_resolveUntilSec.HasValue)
            {
                if (sessionTimeSec >= _resolveUntilSec.Value)
                {
                    foreach (var c in _cards)
                        if (c.State == MemoryCardState.Revealed) c.State = MemoryCardState.FaceDown;
                    _resolveUntilSec = null;
                    _firstCardIndex = null;
                }
                return; // 解決中はめくりを受け付けない
            }

            UpdateDwell(sessionTimeSec);
        }

        public MemoryMatchResult BuildResult()
        {
            double elapsed = CompletedAtSec ?? (FinishedAtSec > 0 ? FinishedAtSec : _lastTickSec);
            return new MemoryMatchResult
            {
                StartedAt = StartedAt,
                Task = _def,
                Cards = new List<MemoryCard>(_cards),
                PairTotal = PairTotal,
                MatchedPairs = MatchedPairs,
                TurnCount = TurnCount,
                MismatchCount = MismatchCount,
                Completed = CompletedAtSec.HasValue,
                CompletionTimeSec = CompletedAtSec,
                ElapsedSec = elapsed
            };
        }

        private void UpdateDwell(double sessionTimeSec)
        {
            var p = _pointerSource.GetCurrent();
            int? cardIndex = p.HasValue ? FindFaceDownCardAt(p.Value.X, p.Value.Y) : null;

            int? firedCard = _dwell.Update(cardIndex, sessionTimeSec, DwellSec);
            if (firedCard.HasValue)
                FlipCard(_cards[firedCard.Value], sessionTimeSec);
        }

        private void FlipCard(MemoryCard card, double sessionTimeSec)
        {
            card.State = MemoryCardState.Revealed;
            card.SeenCount++;

            if (_firstCardIndex == null)
            {
                _firstCardIndex = card.Index;
                return;
            }

            // 2枚目 → 判定
            var first = _cards[_firstCardIndex.Value];
            TurnCount++;

            if (first.SymbolId == card.SymbolId)
            {
                first.State = MemoryCardState.Matched;
                card.State = MemoryCardState.Matched;
                MatchedPairs++;
                _firstCardIndex = null;

                if (MatchedPairs >= PairTotal)
                {
                    CompletedAtSec = sessionTimeSec;
                    FinishedAtSec = sessionTimeSec;
                    IsFinished = true;
                }
            }
            else
            {
                MismatchCount++;
                _resolveUntilSec = sessionTimeSec + _def.MismatchRevealSec; // 2枚は解決時にまとめて裏返す
            }
        }

        private int? FindFaceDownCardAt(double x, double y)
        {
            foreach (var c in _cards)
            {
                if (c.State != MemoryCardState.FaceDown) continue;
                if (HitCard(c, x, y)) { _stickIndex = c.Index; return c.Index; }
            }
            if (GazeCumulativeDwell && _stickIndex is int k && _cards[k].State == MemoryCardState.FaceDown &&
                _dwell.AccumulatedSec(k) >= StickAfterSec)
            {
                // 離れにくさ: 見ていたカードの、すき間の半分までの外側なら、見続けていることにする。
                var c = _cards[k];
                double m = _def.CardGapNorm / 2 + 0.002;
                if (x >= c.X - m && x <= c.X + c.W + m && y >= c.Y - m && y <= c.Y + c.H + m) return k;
            }
            _stickIndex = null;
            return null;
        }

        /// <summary>カードの当たり。視線のときは、画面の端に面した側(外周のカードの外側)だけ広げる。</summary>
        private bool HitCard(MemoryCard c, double x, double y)
        {
            double e = GazeEdgeHitExpandNorm;
            if (e <= 0) return c.Contains(x, y);
            double l = c.Column == 0 ? e : 0, r = c.Column == _cols - 1 ? e : 0;
            double t = c.Row == 0 ? e : 0, b = c.Row == _rows - 1 ? e : 0;
            return x >= c.X - l && x <= c.X + c.W + r && y >= c.Y - t && y <= c.Y + c.H + b;
        }

        private void BuildBoard()
        {
            int cols = Math.Max(_def.Columns, 1);
            int rows = Math.Max(_def.Rows, 1);
            _cols = cols;
            _rows = rows;
            int n = cols * rows;
            int pairs = n / 2;
            int used = pairs * 2; // 奇数格子なら端の1枚は使わない

            var symbols = new List<int>(used);
            for (int s = 0; s < pairs; s++) { symbols.Add(s); symbols.Add(s); }
            Shuffle(symbols);

            double edge = Math.Max(_def.EdgeMarginNorm, GazeEdgeMarginNorm);   // 視線のときは画面の端から離す
            double gap = _def.CardGapNorm;
            double cellW = (1.0 - 2 * edge - (cols - 1) * gap) / cols;
            double cellH = (1.0 - 2 * edge - (rows - 1) * gap) / rows;

            for (int idx = 0; idx < used; idx++)
            {
                int r = idx / cols;
                int c = idx % cols;
                _cards.Add(new MemoryCard
                {
                    Index = idx,
                    Row = r,
                    Column = c,
                    SymbolId = symbols[idx],
                    X = edge + c * (cellW + gap),
                    Y = edge + r * (cellH + gap),
                    W = cellW,
                    H = cellH
                });
            }
        }

        private void Shuffle(IList<int> list)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
        }
    }

    #endregion
}
