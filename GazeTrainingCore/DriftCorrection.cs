using System;
using System.Collections.Generic;
using System.Linq;

namespace GazeTrainingCore
{
    /// <summary>
    /// 課題中のずれ直しの判定の値。長さは「当たりの半径」に対する割合(モニタの大きさ・解像度に依らない)。
    /// </summary>
    public sealed record DriftCorrectionOptions(
        // 1 回で直す割合(測ったずれのこの割合だけ動かす。ぶれを何回分かでならす)。
        // シミュレーションでは 0.3 より 0.2 の方が、ずれが無いときに誤って消す数が増えにくかった(直り方はほぼ同じ)。
        double Gain = 0.2,
        // 1 回で動かす量の上限(当たりの半径に対する割合)。
        double MaxStepOfRadius = 0.35,
        // 全部で動かす量の上限(当たりの半径に対する割合)。これより大きなずれは課題中には直さない(較正し直す)。
        double MaxTotalOfRadius = 0.8,
        // 使う視線の点の最少数(30 Hz で約 0.3 秒)。
        int MinSamples = 10,
        // 視線の点の散らばり(中央値からの距離の中央値)がこれより大きければ使わない(よそ見が混ざっている)。
        double MaxSpreadOfRadius = 0.5);

    /// <summary>課題中のずれ直し 1 回ぶん(課題の時刻と、直した後の平行移動。課題の表示領域に対する 0〜1)。</summary>
    public readonly record struct DriftUpdate(double AtSec, double OffsetX, double OffsetY);

    /// <summary>
    /// 課題中のずれ直し。記号を消せたとき(消したい記号を見ていたと分かるとき)に、
    /// その間の視線の中央値と記号の中心との差から、視線に足す平行移動を少しずつ直す。
    /// 座り直し・体の動きで変わる「その回の全体のずれ」を、較正をやり直さずに追いかける。
    ///
    /// 座標は課題の表示領域に対する 0〜1。<see cref="Enabled"/> が false なら何もしない(足さない・覚えない)。
    /// 違う記号を消してしまったときに間違って覚えないよう、1 回で動かす量と全部の量に上限を付け、
    /// 視線が散らばっているときは使わない。
    /// </summary>
    public sealed class DriftCorrection
    {
        private readonly List<DriftUpdate> _history = new();

        public DriftCorrection(DriftCorrectionOptions? options = null) { Options = options ?? new DriftCorrectionOptions(); }

        public DriftCorrectionOptions Options { get; }

        /// <summary>直すか(false なら視線に何も足さず、覚えもしない)。</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>いま視線に足している平行移動(課題の表示領域に対する 0〜1)。</summary>
        public double OffsetX { get; private set; }
        public double OffsetY { get; private set; }

        /// <summary>直した回数。</summary>
        public int UpdateCount => _history.Count;

        /// <summary>視線が散らばっていた・点が足りなかったため使わなかった回数。</summary>
        public int SkippedCount { get; private set; }

        public IReadOnlyList<DriftUpdate> History => _history;

        /// <summary>視線(課題の表示領域に対する 0〜1)に、いまの平行移動を足す。</summary>
        public (double X, double Y) Apply(double x, double y) => Enabled ? (x + OffsetX, y + OffsetY) : (x, y);

        /// <summary><see cref="Apply"/> の逆(足した平行移動を引く)。覚えるときは、足す前の視線で持っておく。</summary>
        public (double X, double Y) Unapply(double x, double y) => Enabled ? (x - OffsetX, y - OffsetY) : (x, y);

        /// <summary>
        /// 記号を消せたときに呼ぶ。rawSamples はその記号を見ていた間の視線(平行移動を足す前、<see cref="Unapply"/> したもの)。
        /// radiusX / radiusY は当たりの半径(横・縦。課題の表示領域に対する 0〜1)。直したら true。
        /// </summary>
        public bool Learn(double targetX, double targetY, IReadOnlyList<(double X, double Y)> rawSamples,
                          double radiusX, double radiusY, double atSec)
        {
            if (!Enabled || radiusX <= 0 || radiusY <= 0) return false;
            if (rawSamples == null || rawSamples.Count < Options.MinSamples) { SkippedCount++; return false; }

            double mx = Median(rawSamples.Select(p => p.X)), my = Median(rawSamples.Select(p => p.Y));
            // 散らばり(半径を 1 とした長さ)。
            double spread = Median(rawSamples.Select(p => Len((p.X - mx) / radiusX, (p.Y - my) / radiusY)));
            if (spread > Options.MaxSpreadOfRadius) { SkippedCount++; return false; }

            // いまの平行移動を足した後の、記号の中心からのずれ(半径を 1 とした長さ)。
            double ex = (targetX - (mx + OffsetX)) / radiusX, ey = (targetY - (my + OffsetY)) / radiusY;
            double sx = ex * Options.Gain, sy = ey * Options.Gain;
            (sx, sy) = Clamp(sx, sy, Options.MaxStepOfRadius);
            double nx = OffsetX / radiusX + sx, ny = OffsetY / radiusY + sy;
            (nx, ny) = Clamp(nx, ny, Options.MaxTotalOfRadius);
            OffsetX = nx * radiusX;
            OffsetY = ny * radiusY;
            _history.Add(new DriftUpdate(atSec, OffsetX, OffsetY));
            return true;
        }

        /// <summary>はじめからやり直す(平行移動を 0 に)。</summary>
        public void Reset()
        {
            OffsetX = OffsetY = 0;
            SkippedCount = 0;
            _history.Clear();
        }

        private static (double, double) Clamp(double x, double y, double max)
        {
            double l = Len(x, y);
            return l > max && l > 0 ? (x * max / l, y * max / l) : (x, y);
        }

        private static double Len(double x, double y) => Math.Sqrt(x * x + y * y);

        private static double Median(IEnumerable<double> values)
        {
            var v = values.OrderBy(x => x).ToList();
            if (v.Count == 0) return 0;
            return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
        }
    }
}
