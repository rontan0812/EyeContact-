using System;
using System.Collections.Generic;

namespace GazeTrainingCore
{
    // ============================================================
    //  GazeSmoother — 視線で課題を操作するときの、視線の点のならし。
    //
    //  視線の点は、じっと見ていても数 px〜数十 px 揺れる。そのまま当たり判定に使うと、
    //  的の端を見ているときに出たり入ったりして、ドウェル(DwellTracker)が何度もリセットされる。
    //  また、瞬き(0.1〜0.3 秒)のあいだは点が来ないので、そのたびにドウェルが切れる。
    //
    //  ここでは次の 2 つだけをする。UI にも機器にも依存しない(単体テストで確かめる)。
    //  1. ならし: 直近 windowSec 秒の有効な点の平均を返す。
    //  2. 途切れの保持: 有効な点が途切れても holdSec 秒までは直前の点を返し続ける
    //     (瞬きでドウェルが切れないように)。holdSec を超えたら null(視線ロスト)を返す。
    //
    //  時刻は呼び出し側の時計(秒)で渡す。点を入れる側(受信スレッド)と読む側(画面の更新)が
    //  別のスレッドでもよいよう、中でロックを取る。
    // ============================================================
    public sealed class GazeSmoother
    {
        /// <summary>ならしに使う直近の時間(秒)。既定 0.12 秒。</summary>
        public double WindowSec { get; }

        /// <summary>有効な点が途切れても直前の点を保つ時間(秒)。既定 0.25 秒(瞬きの長さ)。</summary>
        public double HoldSec { get; }

        private readonly object _lock = new();
        private readonly Queue<(double T, double X, double Y)> _samples = new();
        private double? _lastValidSec;

        public GazeSmoother(double windowSec = 0.12, double holdSec = 0.25)
        {
            if (windowSec <= 0) throw new ArgumentOutOfRangeException(nameof(windowSec));
            if (holdSec < 0) throw new ArgumentOutOfRangeException(nameof(holdSec));
            WindowSec = windowSec;
            HoldSec = holdSec;
        }

        /// <summary>有効な視線の点を 1 つ入れる(x, y は 0〜1 の正規化座標。範囲外も入れてよい)。</summary>
        public void Add(double tSec, double x, double y)
        {
            if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y)) return;
            lock (_lock)
            {
                // 時刻が戻った(時計の取り違えなど)ら、古い点は混ぜない。
                if (_lastValidSec.HasValue && tSec < _lastValidSec.Value) _samples.Clear();
                _samples.Enqueue((tSec, x, y));
                _lastValidSec = tSec;
                Trim(tSec);
            }
        }

        /// <summary>
        /// 今の視線の点(ならした値)。有効な点が一度も無い、または最後の有効な点から
        /// <see cref="HoldSec"/> を超えて途切れているときは null。
        /// </summary>
        public (double X, double Y)? Get(double nowSec)
        {
            lock (_lock)
            {
                if (_lastValidSec == null || _samples.Count == 0) return null;
                if (nowSec - _lastValidSec.Value > HoldSec) return null;

                // 平均は「最後の有効な点から windowSec 以内」の点で取る(途切れている間も同じ値を保つ)。
                double from = _lastValidSec.Value - WindowSec;
                double sx = 0, sy = 0;
                int n = 0;
                foreach (var s in _samples)
                {
                    if (s.T < from) continue;
                    sx += s.X; sy += s.Y; n++;
                }
                return n == 0 ? null : (sx / n, sy / n);
            }
        }

        /// <summary>最後の有効な点からの経過(秒)。点がまだ無ければ null。</summary>
        public double? SecondsSinceLastValid(double nowSec)
        {
            lock (_lock) return _lastValidSec.HasValue ? nowSec - _lastValidSec.Value : null;
        }

        /// <summary>貯めた点を捨てる(課題の開始時・機器のつなぎ直し時)。</summary>
        public void Reset()
        {
            lock (_lock)
            {
                _samples.Clear();
                _lastValidSec = null;
            }
        }

        private void Trim(double latestSec)
        {
            double keepFrom = latestSec - WindowSec;
            while (_samples.Count > 0 && _samples.Peek().T < keepFrom) _samples.Dequeue();
        }
    }
}
