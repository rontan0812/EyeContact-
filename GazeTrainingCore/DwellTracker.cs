using System;
using System.Collections.Generic;
using System.Linq;

namespace GazeTrainingCore
{
    // ============================================================
    //  DwellTracker — 「候補インデックスの上に一定時間(dwellSec)ポインタを
    //  留めたら1回だけ発火する」ドウェル判定の共通状態機械。
    //
    //  後出しじゃんけん(DelayedRpsTask)・神経衰弱(MemoryMatchTask)・
    //  記号抹消課題(SymbolCancellationTask)の3ゲームに、ほぼ同じ形の
    //  「_dwellXxxIndex / _dwellStartSec / _dwellConsumed」状態機械が
    //  コピペされていたのをここに集約したもの(§29 拡張性改善)。
    //
    //  「いま何番の対象に乗っているか」を判定する処理(矩形の当たり判定・
    //  円形の当たり判定・状態によるフィルタなど)はゲームごとに異なるため、
    //  ここでは持たない。呼び出し側が毎フレーム Update() に渡す。
    //  UI 非依存。
    // ============================================================

    /// <summary>
    /// ドウェル判定1本ぶんの状態を持つ。使い方:
    /// 1. Start() 相当のタイミングで Reset() を呼ぶ
    /// 2. 毎フレーム、いま乗っている対象の番号(無ければ null)を Update() に渡す
    /// 3. Update() が値を返したら、その番号でドウェル確定(発火)。呼び出し側が確定処理を行う
    /// 4. 表示用に CurrentIndex / CurrentFraction(dwellSec) を使う
    ///
    /// 発火の仕様(3ゲーム共通)：
    /// - 乗っている対象が変わった(対象外に出た場合も含む)瞬間、計測をリセットする
    /// - 同じ対象に dwellSec 以上留まると1回だけ発火する
    /// - 発火後は、対象が変わる(＝一度離れて入り直す)までは再発火しない
    ///
    /// <see cref="Cumulative"/> を true にすると「累積注視」になる(視線で操作するとき。GazePipeline が入れる):
    /// - 対象ごとに、見ていた時間を足していく。対象から外れてもリセットしない(揺れ・瞬きで外れても続きから)
    /// - どの対象も見ていない(すき間・よそ見・瞬き)ときは、外れてから <see cref="GraceSec"/> 秒までは貯まりを保つ
    ///   (ちょっとしたよそ見なら続きから)。別の対象を見ているときは、すぐ <see cref="SwitchDecayPerSec"/> の速さで減らす(見比べで貯まらないように)。
    ///   それを過ぎると <see cref="DecayPerSec"/>(秒/秒)の速さで減っていく(見て回るだけで選ばれるのを防ぐ)
    /// - 貯まりが dwellSec に達したら発火し、すべての対象の貯まりを 0 に戻す
    /// - 発火後は、その対象から一度外れるまで再発火しない
    /// </summary>
    public class DwellTracker
    {
        private int? _index;
        private double? _startSec;
        private bool _consumed;
        private double _lastTickSec;

        // 累積注視のときだけ使う: 対象ごとの貯まり(秒)と、最後に貯まりが増えた対象(表示用)。
        private readonly Dictionary<int, double> _acc = new();
        private readonly Dictionary<int, double> _awaySec = new();   // 対象ごとの「外れてからの時間」
        private int? _shownIndex;
        private double? _prevTickSec;

        /// <summary>累積注視で、的から外れた後も残りを表示する最小の貯まり(秒)。</summary>
        public const double MinShowSec = 0.15;

        /// <summary>1 回の呼び出しで貯める時間の上限(秒)。これより間が空いたら、その間は貯めない。</summary>
        public const double MaxStepSec = 0.1;

        /// <summary>累積注視にするか(既定 false = 持続注視)。セッションの途中で切り替えないこと。</summary>
        public bool Cumulative { get; set; }

        /// <summary>累積注視のとき、見ていない対象の貯まりが減る速さ(秒/秒)。既定 2(猶予の後、1 秒で 2 秒ぶん減る)。</summary>
        public double DecayPerSec { get; set; } = GazePipeline.CumulativeDecayPerSec;

        /// <summary>累積注視のとき、外れてもこの時間(秒)までは貯まりを減らさない(ちょっとしたよそ見で失わない)。</summary>
        public double GraceSec { get; set; } = GazePipeline.CumulativeGraceSec;

        /// <summary>累積注視のとき、別の対象を見ている間に、見ていない対象の貯まりが減る速さ(秒/秒)。</summary>
        public double SwitchDecayPerSec { get; set; } = GazePipeline.CumulativeSwitchDecayPerSec;

        /// <summary>いまドウェル計測中の対象番号。発火済み/非接触なら null(進捗リング表示用)。
        /// 累積注視のときは、見ている対象(無ければ、最後に見ていて貯まりが残っている対象)。</summary>
        public int? CurrentIndex => Cumulative ? CumulativeShownIndex() : (_consumed ? null : _index);

        /// <summary>いま、どれかの対象の上に乗っているか(表示用。累積注視で、外れても貯まりが残っているときと区別する)。</summary>
        public bool IsOnTarget => _index != null;

        /// <summary>対象番号ごとの貯まり(秒、累積注視のときだけ)。貯まりが無ければ 0。</summary>
        public double AccumulatedSec(int index) => Cumulative && _acc.TryGetValue(index, out var a) ? a : 0;

        /// <summary>対象番号ごとの貯まりの割合(0〜1、累積注視のときだけ。表示用)。貯まりが無ければ 0。</summary>
        public double AccumulatedFraction(int index, double dwellSec) =>
            Cumulative && _acc.TryGetValue(index, out var a) ? Math.Clamp(a / dwellSec, 0, 1) : 0;

        /// <summary>いまのドウェル進捗(0〜1)。dwellSec に達すると1。計測していない/発火済みなら null。</summary>
        public double? CurrentFraction(double dwellSec)
        {
            if (Cumulative)
            {
                var i = CumulativeShownIndex();
                return i is int k ? Math.Clamp(_acc[k] / dwellSec, 0, 1) : null;
            }
            if (_consumed || _index == null || _startSec == null) return null;
            double f = (_lastTickSec - _startSec.Value) / dwellSec;
            return f < 0 ? 0 : f > 1 ? 1 : f;
        }

        /// <summary>
        /// 毎フレーム呼ぶ。candidateIndex はいま乗っている対象(無ければ null)。
        /// dwellSec ぶん留まって発火した場合、その対象番号を返す(呼び出し側はその番号で確定処理を行うこと)。
        /// それ以外(未発火・対象外・発火済みで留まり続けている等)は null。
        /// </summary>
        public int? Update(int? candidateIndex, double sessionTimeSec, double dwellSec)
        {
            if (Cumulative) return UpdateCumulative(candidateIndex, sessionTimeSec, dwellSec);
            _lastTickSec = sessionTimeSec;

            // 乗っている対象が変わったら(対象外に出た場合も含む)ドウェル計測をリセット。
            if (candidateIndex != _index)
            {
                _index = candidateIndex;
                _startSec = candidateIndex.HasValue ? sessionTimeSec : (double?)null;
                _consumed = false;
                return null;
            }

            if (candidateIndex == null || _consumed || _startSec == null) return null;

            if (sessionTimeSec - _startSec.Value >= dwellSec)
            {
                _consumed = true; // 乗り続けている間の連続発火を防ぐ。離れて入り直せば再発火する。
                return candidateIndex;
            }
            return null;
        }

        /// <summary>セッション開始時に呼び、状態を初期化する。</summary>
        public void Reset()
        {
            _index = null;
            _startSec = null;
            _consumed = false;
            _acc.Clear();
            _shownIndex = null;
            _prevTickSec = null;
        }

        /// <summary>累積注視の貯まりをすべて 0 に戻す(並びが変わったとき等。呼び出し側が必要なら呼ぶ)。</summary>
        public void ClearAccumulation()
        {
            _acc.Clear();
            _awaySec.Clear();
            _shownIndex = null;
        }

        private int? UpdateCumulative(int? candidateIndex, double sessionTimeSec, double dwellSec)
        {
            // 前に呼ばれてから間が空いた(カードをめくり戻している間など、課題が判定を止めていた)ときは、
            // その間を貯めない。ふだんは 1 フレーム(約 0.016 秒)。
            double dt = _prevTickSec is double p ? sessionTimeSec - p : 0;
            if (dt < 0 || dt > MaxStepSec) dt = 0;
            _prevTickSec = sessionTimeSec;
            _lastTickSec = sessionTimeSec;

            // 発火済みの対象から外れたら、また選べるようにする。
            if (_consumed && candidateIndex != _index) _consumed = false;
            _index = candidateIndex;

            // 見ていない対象の貯まりを減らす。
            if (_acc.Count > 0)
            {
                foreach (var k in _acc.Keys.ToList())
                {
                    if (k == candidateIndex) { _awaySec[k] = 0; continue; }
                    double away = (_awaySec.TryGetValue(k, out var w) ? w : 0) + dt;
                    _awaySec[k] = away;
                    // 猶予は「どの的も見ていない(すき間・よそ見・瞬き)」ときだけ。別の的に乗り換えたら、すぐ減らし始める
                    // (見比べているうちに、前に見た的まで貯まって選ばれるのを防ぐ)。
                    double amount;
                    if (candidateIndex == null)
                    {
                        if (away <= GraceSec) continue;
                        amount = DecayPerSec * Math.Min(dt, away - GraceSec);
                    }
                    else amount = SwitchDecayPerSec * dt;
                    double v = _acc[k] - amount;
                    if (v <= 0) { _acc.Remove(k); _awaySec.Remove(k); } else _acc[k] = v;
                }
            }

            if (candidateIndex is not int c || _consumed) return null;

            _acc[c] = (_acc.TryGetValue(c, out var a) ? a : 0) + dt;
            _shownIndex = c;
            if (_acc[c] >= dwellSec)
            {
                _consumed = true;
                ClearAccumulation();
                return c;
            }
            return null;
        }

        private int? CumulativeShownIndex()
        {
            if (_index is int c && !_consumed && _acc.ContainsKey(c)) return c;
            // 外れた後も残りを見せるのは、ある程度(MinShowSec 以上)見ていた的だけ。視線が横切っただけの的は光らせない。
            if (_shownIndex is int s && _acc.TryGetValue(s, out var v) && v >= MinShowSec) return s;
            return null;
        }
    }
}
