using System;
using System.Collections.Generic;
using System.Linq;

namespace GazeTrainingCore
{
    // ============================================================
    //  記号抹消課題(選択性注意) — 1ゲーム1ファイル
    //  設定(SymbolCancellationTaskDefinition) / セル(CancellationCell) /
    //  ロジック本体(SymbolCancellationTask) / セッション結果(SymbolCancellationResult)
    //  をこのファイルにまとめる。すべて UI 非依存。入力は IPointerSource 経由。
    //  記号の「見た目」はここでは持たず、識別子(SymbolId: 0=ターゲット, 1以上=ディストラクタ)
    //  だけを扱う。実際に何を描くか(幾何図形/文字/ランドルト環など)は View の責務。
    // ============================================================

    #region 設定 (SymbolCancellationTaskDefinition)

    /// <summary>
    /// 記号抹消課題(選択性注意)の設定一式。グリッド寸法・記号の内訳・ドウェル時間・制限時間など。
    /// </summary>
    public class SymbolCancellationTaskDefinition
    {
        /// <summary>グリッドの列数。総セル数 = Columns * Rows。</summary>
        public int Columns { get; set; } = 10;

        /// <summary>グリッドの行数。</summary>
        public int Rows { get; set; } = 6;

        /// <summary>ディストラクタとして使う記号の種類数(ターゲットを除く)。
        /// SymbolId は 0 がターゲット、1〜DistractorKinds がディストラクタに割り当てられる。</summary>
        public int DistractorKinds { get; set; } = 3;

        /// <summary>全セルに占めるターゲットの割合(0〜1)。既定 0.25(25%)。
        /// セル数が1以上なら、丸めた結果が0でも最低1個はターゲットになるよう補正する。</summary>
        public double TargetRatio { get; set; } = 0.25;

        /// <summary>同じ設定の写し(練習で、設定の欄とは別に少しだけ変えて使うため)。</summary>
        public SymbolCancellationTaskDefinition Clone() => (SymbolCancellationTaskDefinition)MemberwiseClone();


        /// <summary>記号の上にポインタを連続で留めると抹消(ターゲット)/誤抹消(ディストラクタ)が
        /// 確定するまでの時間[秒]。既定 0.5 秒。</summary>
        public double DwellSec { get; set; } = 0.5;

        /// <summary>制限時間[秒]。全ターゲット抹消か、この時間の経過か、早い方で終了する。</summary>
        public double DurationSec { get; set; } = 120;

        /// <summary>グリッドを画面端から離すマージン(正規化座標)。外周のセル中心がこの位置に来る。</summary>
        public double EdgeMarginNorm { get; set; } = 0.08;

        /// <summary>当たり判定の半径を、隣接セル間隔(縦横の小さい方)に対する比で表した値(0〜0.5)。
        /// 既定 0.45 でセルにほぼ内接する円。</summary>
        public double HitRadiusRatio { get; set; } = 0.45;

        /// <summary>
        /// 視線で操作するときの記号の描く大きさ(当たりの直径に対する倍率。当たりの広さは変えない)。
        /// 小さく描くと記号の中心を見るようになり、課題中のずれ直しが確かになる。既定 0.7(以前は 1.3)。
        /// </summary>
        public double GazeSymbolScale { get; set; } = 0.7;

        /// <summary>
        /// 記号の大きさの上限を決めるグリッド(列 × 行。既定は標準の 10 × 6)。記号の数が少ない(間隔が広い)グリッドでも、
        /// 記号はこのグリッドのときより大きくしない(大きさはそのままで、間隔だけが広がる)。
        /// 間隔がこれより狭いグリッド(12 × 7 など)では、今までどおり間隔に合わせて小さくなる。0 以下なら上限なし。
        /// </summary>
        public int SizeCapColumns { get; set; } = 10;

        /// <summary><see cref="SizeCapColumns"/> の行の数。</summary>
        public int SizeCapRows { get; set; } = 6;

        /// <summary>
        /// 記号の描く大きさの倍率(難しさの調整。1.0 = ふつう)。当たりの広さは変えない(選びやすさは同じで、見つけやすさが変わる)。
        /// </summary>
        public double SymbolSizeScale { get; set; } = 1.0;

        /// <summary>
        /// 配置のばらつき(難しさの調整)。各記号の中心を、記号の間隔に対するこの割合まで、上下左右にでたらめにずらす(0 = 格子どおり、上限 0.3)。
        /// 当たりは、ずらした中心のまわり(いちばん近い記号を選ぶので、隣と重なっても迷わない)。
        /// </summary>
        public double PositionJitter { get; set; } = 0.0;

        /// <summary>乱数シード。指定するとグリッド配置(記号の並び)を再現できる。未指定なら毎回ランダム。</summary>
        public int? RandomSeed { get; set; }
    }

    #endregion

    #region グリッドのセル (CancellationCell / CancellationCellState)

    /// <summary>グリッド上の記号1個(セル)の状態。</summary>
    public enum CancellationCellState
    {
        /// <summary>未処理。まだ抹消も誤抹消もされていない。</summary>
        Present,

        /// <summary>正しく抹消された(ターゲットにドウェルした)。盤面から消える。</summary>
        Cancelled,

        /// <summary>誤抹消された(ディストラクタにドウェルした)。赤く残り、再度ドウェルすれば誤抹消がまた計上される。</summary>
        ErrorMarked
    }

    /// <summary>グリッド上の記号1個。座標はすべて正規化(0〜1)で、View が描画領域の実寸を掛けて配置する。</summary>
    public class CancellationCell
    {
        public int Index { get; init; }        // 0..(N-1)、行優先(row-major)
        public int Row { get; init; }
        public int Column { get; init; }

        /// <summary>記号の識別子。0 = ターゲット、1以上 = ディストラクタの種類。</summary>
        public int SymbolId { get; init; }
        public bool IsTarget => SymbolId == 0;

        /// <summary>セル中心の正規化座標(0〜1)。</summary>
        public double CenterX { get; init; }
        public double CenterY { get; init; }

        public CancellationCellState State { get; internal set; } = CancellationCellState.Present;

        /// <summary>抹消(ターゲット)または最初の誤抹消(ディストラクタ)が確定した相対秒。未確定なら null。</summary>
        public double? ResolvedAtSec { get; internal set; }

        /// <summary>このセルで誤抹消が確定した回数。赤く残ったまま再ドウェルできるので複数回になりうる。</summary>
        public int ErrorCount { get; internal set; }

        /// <summary>抹消が確定したときに視線に足していた、課題中のずれ直しの平行移動(0〜1)。直していなければ null。</summary>
        public double? DriftXAtResolve { get; internal set; }
        public double? DriftYAtResolve { get; internal set; }
    }

    #endregion

    #region ロジック本体 (SymbolCancellationTask)

    /// <summary>
    /// 記号抹消課題(選択性注意)のロジック本体。UI 非依存(WPF 型に一切依存しない)。
    ///
    /// グリッド状に並んだ記号の中から、ターゲット記号(SymbolId==0)だけを「一定時間ポインタを留める」
    /// ことで抹消していく。ディストラクタに留めてしまうと誤抹消として計上され、そのセルは赤く残る
    /// (盤面からは消えず、ポインタが一度離れて入り直せば再び誤抹消になりうる)。
    ///
    /// 呼び出し側(View)の役割は1つだけ: 定期的に Tick(sessionTimeSec) を呼ぶこと。
    /// ポインタ座標はすべて IPointerSource 経由で取得するため、マウス/視線の切り替えは
    /// IPointerSource の実装を差し替えるだけでよく、このクラスのコードは変更不要。
    /// </summary>
    public class SymbolCancellationTask
    {
        private readonly SymbolCancellationTaskDefinition _def;
        private readonly IPointerSource _pointerSource;
        private readonly Random _rng;
        private readonly List<CancellationCell> _cells = new List<CancellationCell>();

        private bool _started;
        private double _hitRadiusNorm;

        private readonly DwellTracker _dwell = new DwellTracker();

        public DateTime StartedAt { get; private set; }
        public bool IsFinished { get; private set; }

        /// <summary>全ターゲットを抹消し終えた相対秒。時間切れで終わった場合は null。</summary>
        public double? CompletedAtSec { get; private set; }

        /// <summary>終了(完走 or 時間切れ)が確定した相対秒。</summary>
        public double FinishedAtSec { get; private set; }
        private double _lastTickSec;       // BuildResult() の未完走時(中断)フォールバック用

        public IReadOnlyList<CancellationCell> Cells => _cells;

        public int TargetTotal { get; private set; }

        /// <summary>正しく抹消したターゲット数(Hit)。</summary>
        public int CancelledCount { get; private set; }

        /// <summary>誤抹消の総回数(同じディストラクタで複数回起きればその回数ぶん加算)。</summary>
        public int FalseCancellationCount { get; private set; }

        /// <summary>直近の誤抹消が起きたセル番号と相対秒。View の赤フラッシュ演出用。誤抹消が未発生なら null。</summary>
        public int? LastErrorCellIndex { get; private set; }
        public double? LastErrorAtSec { get; private set; }

        /// <summary>当たり判定半径(正規化座標)。View が記号の描画サイズを合わせるのに使える。</summary>
        public double HitRadiusNorm => _hitRadiusNorm;

        /// <summary>いまドウェル計測中のセル番号。まだ発火していない状態のときだけ返す(発火後・非接触時は null)。
        /// View の進捗リング表示用。</summary>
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
        private double _spanX, _spanY;

        /// <summary>いま視線(ポインタ)がどれかの的の上にあるか(表示用)。</summary>
        public bool IsOnDwellTarget => _dwell.IsOnTarget;

        /// <summary>累積注視のとき、対象ごとの貯まりの割合(0〜1、表示用)。</summary>
        public double AccumulatedDwellFraction(int index) => _dwell.AccumulatedFraction(index, DwellSec);

        public int? CurrentDwellCellIndex => _dwell.CurrentIndex;

        /// <summary>いまのドウェル進捗(0〜1)。DwellSec に達すると 1。計測していない/発火済みなら null。</summary>
        public double? CurrentDwellFraction => _dwell.CurrentFraction(DwellSec);

        /// <summary>いま輪を出している記号の、貯まった秒数。計測していなければ null(表示用)。</summary>
        public double? CurrentDwellSec => CurrentDwellFraction is double f ? f * DwellSec : null;

        /// <summary>
        /// 課題中のずれ直し(視線のときだけ GazePipeline.Attach が入れる。マウスのときは null)。
        /// ターゲットを消せたとき、その記号を見ていた間の視線と記号の中心との差で、視線に足す平行移動を少しずつ直す。
        /// </summary>
        public DriftCorrection? Drift { get; set; }

        /// <summary>ずれ直しに使う、記号ごとの最近の視線(足す前の視線と課題の時刻)。</summary>
        private readonly Dictionary<int, List<(double T, double X, double Y)>> _driftSamples = new();

        /// <summary>ずれ直しに使う視線の長さ(秒)。これより古い視線は使わない。</summary>
        public const double DriftSampleWindowSec = 3.0;

        public SymbolCancellationTask(SymbolCancellationTaskDefinition def, IPointerSource pointerSource)
        {
            _def = def;
            _pointerSource = pointerSource;
            _rng = def.RandomSeed.HasValue ? new Random(def.RandomSeed.Value) : new Random();
        }

        /// <summary>セッションを開始する。startedAt は絶対時刻(将来の視線データとの突き合わせ用)。</summary>
        public void Start(DateTime startedAt)
        {
            StartedAt = startedAt;
            _cells.Clear();
            BuildGrid();

            TargetTotal = _cells.Count(c => c.IsTarget);
            CancelledCount = 0;
            FalseCancellationCount = 0;
            LastErrorCellIndex = null;
            LastErrorAtSec = null;

            _dwell.Reset();
            _driftSamples.Clear();

            IsFinished = false;
            CompletedAtSec = null;
            FinishedAtSec = 0;
            _started = true;
        }

        /// <summary>毎フレーム(または一定周期)呼ぶ。sessionTimeSec はセッション開始からの相対秒。</summary>
        public void Tick(double sessionTimeSec)
        {
            if (!_started || IsFinished) return;
            _lastTickSec = sessionTimeSec;

            UpdateDwell(sessionTimeSec);

            if (TargetTotal > 0 && CancelledCount >= TargetTotal)
            {
                Finish(sessionTimeSec);
                return;
            }

            if (sessionTimeSec >= _def.DurationSec)
            {
                Finish(sessionTimeSec);
            }
        }

        /// <summary>終了後、結果集計オブジェクトを組み立てる。</summary>
        public SymbolCancellationResult BuildResult()
        {
            double elapsed = CompletedAtSec ?? (FinishedAtSec > 0 ? FinishedAtSec : _lastTickSec);
            return new SymbolCancellationResult
            {
                StartedAt = StartedAt,
                Task = _def,
                TargetTotal = TargetTotal,
                CancelledCount = CancelledCount,
                FalseCancellationCount = FalseCancellationCount,
                ErrorMarkedDistractorCount = _cells.Count(c => c.State == CancellationCellState.ErrorMarked),
                GazeDrift = Drift == null ? "" : Drift.Enabled ? "on" : "off",
                GazeDriftUpdateCount = Drift?.UpdateCount ?? 0,
                GazeDriftSkippedCount = Drift?.SkippedCount ?? 0,
                GazeDriftFinalX = Drift?.OffsetX ?? 0,
                GazeDriftFinalY = Drift?.OffsetY ?? 0,
                Completed = CompletedAtSec.HasValue,
                CompletionTimeSec = CompletedAtSec,
                ElapsedSec = elapsed,
                Cells = new List<CancellationCell>(_cells)
            };
        }

        private void UpdateDwell(double sessionTimeSec)
        {
            var p = _pointerSource.GetCurrent();
            int? cellIndex = p.HasValue ? FindCellAt(p.Value.X, p.Value.Y) : null;
            if (Drift != null && p.HasValue && cellIndex is int ci) KeepDriftSample(ci, p.Value.X, p.Value.Y, sessionTimeSec);

            int? firedCell = _dwell.Update(cellIndex, sessionTimeSec, DwellSec);
            if (firedCell.HasValue)
                ResolveDwell(_cells[firedCell.Value], sessionTimeSec);
        }

        /// <summary>正規化座標 (x,y) に最も近い、まだ抹消されていないセルの番号。半径外なら null。</summary>
        private int? FindCellAt(double x, double y)
        {
            int? best = null;
            double bestDist = double.MaxValue;
            foreach (var c in _cells)
            {
                if (c.State == CancellationCellState.Cancelled) continue; // 消えたターゲットには乗れない
                double dx = x - c.CenterX;
                double dy = y - c.CenterY;
                double d = Math.Sqrt(dx * dx + dy * dy);
                // 視線のときは、当たりを縦横それぞれ記号の間隔に比例させる(縦の当たりが小さすぎないように)。
                bool inside;
                if (GazeCumulativeDwell)
                {
                    double rx = _hitRadiusNorm, ry = _hitRadiusNorm * _spanY / _spanX;
                    // 画面の端に面した側(外周の記号の外側)だけ当たりを広げる。隣の記号との間は広げない。
                    if (GazeEdgeHitExpandNorm > 0)
                    {
                        if ((dx < 0 && c.Column == 0) || (dx > 0 && c.Column == _cols - 1)) rx += GazeEdgeHitExpandNorm;
                        if ((dy < 0 && c.Row == 0) || (dy > 0 && c.Row == _rows - 1)) ry += GazeEdgeHitExpandNorm;
                    }
                    inside = Sq(dx / rx) + Sq(dy / ry) <= 1;
                }
                else inside = d <= _hitRadiusNorm;
                if (inside && d < bestDist)
                {
                    bestDist = d;
                    best = c.Index;
                }
            }
            if (GazeCumulativeDwell)
            {
                // 離れにくさ: 見ていた記号のます目(隣の記号との真ん中まで)の中なら、見続けていることにする。
                if (best == null && _stickIndex is int k && _cells[k].State != CancellationCellState.Cancelled &&
                    _dwell.AccumulatedSec(k) >= StickAfterSec &&
                    Math.Abs(x - _cells[k].CenterX) <= _spanX / 2 && Math.Abs(y - _cells[k].CenterY) <= _spanY / 2)
                    best = k;
                _stickIndex = best;
            }
            return best;
        }

        private static double Sq(double v) => v * v;

        /// <summary>外周の記号の中心を margin に置いたときの、横・縦の間隔と当たりの半径。</summary>
        private (double SpanX, double SpanY, double HitRadius) GridSpans(int cols, int rows, double margin)
        {
            double spanX = cols > 1 ? (1.0 - 2 * margin) / (cols - 1) : 0.0;
            double spanY = rows > 1 ? (1.0 - 2 * margin) / (rows - 1) : 0.0;

            // 当たり判定半径は隣接間隔の小さい方を基準にする(1行/1列なら他方、1x1なら固定値)。
            double refSpan =
                spanX > 0 && spanY > 0 ? Math.Min(spanX, spanY) :
                spanX > 0 ? spanX :
                spanY > 0 ? spanY : 0.3;
            // 記号の数が少ないグリッド(8 × 5 など)でも記号を大きくしない: 間隔は広げるが、大きさは SizeCap のグリッドのときまで。
            if (_def.SizeCapColumns > 1 && _def.SizeCapRows > 1)
            {
                double capSpan = Math.Min((1.0 - 2 * margin) / (_def.SizeCapColumns - 1),
                                          (1.0 - 2 * margin) / (_def.SizeCapRows - 1));
                if (capSpan > 0) refSpan = Math.Min(refSpan, capSpan);
            }
            return (spanX, spanY, _def.HitRadiusRatio * refSpan);
        }

        private void KeepDriftSample(int index, double x, double y, double t)
        {
            if (!_driftSamples.TryGetValue(index, out var list)) _driftSamples[index] = list = new();
            var (rx, ry) = Drift!.Unapply(x, y);
            list.Add((t, rx, ry));
            list.RemoveAll(s => s.T < t - DriftSampleWindowSec);
        }

        /// <summary>ターゲットを消せたとき: 見ていた間の視線で、ずれ直しを進める。</summary>
        private void LearnDrift(CancellationCell cell, double sessionTimeSec)
        {
            if (Drift == null || !Drift.Enabled) return;
            cell.DriftXAtResolve = Drift.OffsetX;
            cell.DriftYAtResolve = Drift.OffsetY;
            if (_driftSamples.TryGetValue(cell.Index, out var list))
            {
                var recent = list.Where(s => s.T >= sessionTimeSec - DriftSampleWindowSec).Select(s => (s.X, s.Y)).ToList();
                double ry = _spanX > 0 ? _hitRadiusNorm * _spanY / _spanX : _hitRadiusNorm;
                Drift.Learn(cell.CenterX, cell.CenterY, recent, _hitRadiusNorm, ry, sessionTimeSec);
            }
            _driftSamples.Remove(cell.Index);
        }

        private void ResolveDwell(CancellationCell cell, double sessionTimeSec)
        {
            if (cell.IsTarget)
            {
                cell.State = CancellationCellState.Cancelled;
                cell.ResolvedAtSec = sessionTimeSec;
                CancelledCount++;
                LearnDrift(cell, sessionTimeSec);
                if (CancelledCount >= TargetTotal && CompletedAtSec == null)
                {
                    CompletedAtSec = sessionTimeSec;
                }
            }
            else
            {
                cell.ErrorCount++;
                if (cell.State != CancellationCellState.ErrorMarked)
                {
                    cell.State = CancellationCellState.ErrorMarked;
                    cell.ResolvedAtSec = sessionTimeSec;
                }
                FalseCancellationCount++;
                LastErrorCellIndex = cell.Index;
                LastErrorAtSec = sessionTimeSec;
            }
        }

        private void Finish(double sessionTimeSec)
        {
            FinishedAtSec = sessionTimeSec;
            IsFinished = true;
        }

        /// <summary>設定に従ってグリッドを生成し、記号(ターゲット/ディストラクタ)をシャッフルして配置する。</summary>
        private void BuildGrid()
        {
            int cols = Math.Max(_def.Columns, 1);
            int rows = Math.Max(_def.Rows, 1);
            int n = cols * rows;

            _cols = cols;
            _rows = rows;

            double margin = _def.EdgeMarginNorm;
            // 視線のとき: 外周の記号の外側(描く大きさ)が、画面の端から GazeEdgeMarginNorm より内側に来るまで寄せる。
            // 記号の大きさは間隔で決まり、間隔は寄せ方で決まるので、何回か繰り返して合わせる。
            if (GazeEdgeMarginNorm > 0)
            {
                double m = Math.Max(margin, GazeEdgeMarginNorm);
                for (int it = 0; it < 6; it++)
                {
                    var (_, _, hr) = GridSpans(cols, rows, m);
                    m = Math.Max(_def.EdgeMarginNorm, GazeEdgeMarginNorm + hr * _def.GazeSymbolScale);
                }
                margin = Math.Min(m, 0.45);
            }
            var (spanX, spanY, hitRadius) = GridSpans(cols, rows, margin);
            double refSpan = _def.HitRadiusRatio > 0 ? hitRadius / _def.HitRadiusRatio : 0.3;
            _hitRadiusNorm = hitRadius;
            _spanX = spanX > 0 ? spanX : refSpan;
            _spanY = spanY > 0 ? spanY : refSpan;

            // ターゲット数: 割合から丸め、セルが1個以上あるなら最低1個は確保する。
            int targetCount = (int)Math.Round(n * _def.TargetRatio);
            targetCount = Math.Clamp(targetCount, n > 0 ? 1 : 0, n);

            var symbols = new List<int>(n);
            for (int i = 0; i < targetCount; i++) symbols.Add(0);
            int kinds = Math.Max(_def.DistractorKinds, 1);
            for (int i = 0; i < n - targetCount; i++) symbols.Add(1 + (i % kinds));
            Shuffle(symbols);

            for (int idx = 0; idx < n; idx++)
            {
                int r = idx / cols;
                int c = idx % cols;
                double cx = cols > 1 ? margin + c * spanX : 0.5;
                double cy = rows > 1 ? margin + r * spanY : 0.5;
                double jitter = Math.Clamp(_def.PositionJitter, 0, 0.3);
                if (jitter > 0)
                {
                    cx += (_rng.NextDouble() * 2 - 1) * jitter * _spanX;
                    cy += (_rng.NextDouble() * 2 - 1) * jitter * _spanY;
                }

                _cells.Add(new CancellationCell
                {
                    Index = idx,
                    Row = r,
                    Column = c,
                    SymbolId = symbols[idx],
                    CenterX = cx,
                    CenterY = cy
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

    #region セッション結果 (SymbolCancellationResult)

    /// <summary>記号抹消課題セッション全体の結果。</summary>
    public class SymbolCancellationResult : IGazeLossRecord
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

        /// <summary>課題中のずれ直し("on" = 直した、"off" = 切っていた、"" = マウスなど)。</summary>
        public string GazeDrift { get; set; } = "";

        /// <summary>課題中にずれを直した回数と、視線が散らばっていて使わなかった回数。</summary>
        public int GazeDriftUpdateCount { get; set; }
        public int GazeDriftSkippedCount { get; set; }

        /// <summary>終わったときに視線に足していた平行移動(課題の表示領域に対する 0〜1)。</summary>
        public double GazeDriftFinalX { get; set; }
        public double GazeDriftFinalY { get; set; }

        public DateTime StartedAt { get; set; }         // 絶対時刻(視線データとの照合用)
        public SymbolCancellationTaskDefinition Task { get; set; } = new SymbolCancellationTaskDefinition();

        /// <summary>盤面に配置されたターゲットの総数。</summary>
        public int TargetTotal { get; set; }

        /// <summary>正しく抹消できたターゲット数(Hit)。</summary>
        public int CancelledCount { get; set; }

        /// <summary>時間切れ時に抹消し残したターゲット数。完走時は 0。</summary>
        public int MissCount => Math.Max(TargetTotal - CancelledCount, 0);

        /// <summary>誤抹消の総回数(同じディストラクタで複数回起きればその回数ぶん加算)。</summary>
        public int FalseCancellationCount { get; set; }

        /// <summary>誤抹消された(重複を除いた)ディストラクタの数。</summary>
        public int ErrorMarkedDistractorCount { get; set; }

        /// <summary>全ターゲット抹消で終了したか(false なら時間切れ)。</summary>
        public bool Completed { get; set; }

        /// <summary>完走タイム[秒]。時間切れなら null。</summary>
        public double? CompletionTimeSec { get; set; }

        /// <summary>実際にかかった時間[秒](完走タイム、または時間切れまでの経過)。</summary>
        public double ElapsedSec { get; set; }

        /// <summary>終了時点の盤面(各セルの最終状態)。</summary>
        public List<CancellationCell> Cells { get; set; } = new List<CancellationCell>();

        // ---- 派生指標 ----

        /// <summary>ターゲット抹消率 = 正抹消数 / ターゲット総数。</summary>
        public double CancellationRate => TargetTotal > 0 ? (double)CancelledCount / TargetTotal : 0;

        /// <summary>正確性 = 正抹消数 /(正抹消数 + 誤抹消回数)。抹消操作全体に占める正抹消の割合。</summary>
        public double Accuracy
        {
            get
            {
                int total = CancelledCount + FalseCancellationCount;
                return total > 0 ? (double)CancelledCount / total : 0;
            }
        }

        /// <summary>ターゲット1個あたりの平均抹消所要時間[秒]。1個も抹消していなければ 0。</summary>
        public double MeanSecPerTarget => CancelledCount > 0 ? ElapsedSec / CancelledCount : 0;

        /// <summary>セル(記号)ごとの明細をCSVテキストにする(§31)。ResolvedAbsTimeは StartedAt(絶対時刻)
        /// ＋ResolvedAtSec(相対秒)で、視線データ(タイムスタンプ)との時刻突き合わせに使える。</summary>
        public string ToTrialCsv()
        {
            var header = new[]
            {
                "CellIndex", "Row", "Column", "SymbolId", "IsTarget", "CenterX", "CenterY",
                "State", "ResolvedAtSec", "ResolvedAbsTime", "ErrorCount", "InputMethod", "GazeLossCount", "GazeLossSec", "GazeShortGapCount", "GazeLossEvents",
                "GazeDrift", "GazeDriftUpdateCount", "GazeDriftSkippedCount", "GazeDriftFinalX", "GazeDriftFinalY",
                "DriftXAtResolve", "DriftYAtResolve"
            };
            var rows = Cells.Select(c => new[]
            {
                c.Index.ToString(GameResultCsv.Ci),
                c.Row.ToString(GameResultCsv.Ci),
                c.Column.ToString(GameResultCsv.Ci),
                c.SymbolId.ToString(GameResultCsv.Ci),
                c.IsTarget ? "1" : "0",
                c.CenterX.ToString("F4", GameResultCsv.Ci),
                c.CenterY.ToString("F4", GameResultCsv.Ci),
                c.State.ToString(),
                c.ResolvedAtSec?.ToString("F3", GameResultCsv.Ci) ?? "",
                GameResultCsv.AbsTime(StartedAt, c.ResolvedAtSec),
                c.ErrorCount.ToString(GameResultCsv.Ci),
                InputMethod,
                GazeLossCount.ToString(GameResultCsv.Ci),
                GazeLossSec.ToString("F2", GameResultCsv.Ci),
                GazeShortGapCount.ToString(GameResultCsv.Ci),
                GazeLossCsv.Events(GazeLossEvents),
                GazeDrift,
                GazeDriftUpdateCount.ToString(GameResultCsv.Ci),
                GazeDriftSkippedCount.ToString(GameResultCsv.Ci),
                GazeDriftFinalX.ToString("F4", GameResultCsv.Ci),
                GazeDriftFinalY.ToString("F4", GameResultCsv.Ci),
                c.DriftXAtResolve?.ToString("F4", GameResultCsv.Ci) ?? "",
                c.DriftYAtResolve?.ToString("F4", GameResultCsv.Ci) ?? ""
            });
            return GameResultCsv.Build(header, rows);
        }
    }

    #endregion
}
