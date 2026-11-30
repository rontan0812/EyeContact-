using System;
using System.Collections.Generic;
using System.Linq;

namespace GazeAnalysisCore.Sota
{
    /// <summary>
    /// 1 コマの顔から取った「Sota を見ているか」の手がかり。長さはすべて両目の間の距離で割った値(顔の大きさ・距離に左右されない)。
    /// </summary>
    /// <param name="Yaw">顔の左右の向き。鼻が両目の真ん中からどれだけ横にずれているか(正面で 0 付近)。</param>
    /// <param name="Pitch">顔の上下の向き。目の線から鼻までの距離 ÷ 目の線から口までの距離(正面で 0.5 前後)。</param>
    /// <param name="EyeX">黒目の横のずれ(両目の平均)。</param>
    /// <param name="EyeY">黒目の縦のずれ(両目の平均)。</param>
    /// <param name="EyeValid">黒目を見つけられたか。目が小さすぎる・画面の端で切れているときは false。</param>
    public readonly record struct SotaLookFeatures(double Yaw, double Pitch, double EyeX, double EyeY, bool EyeValid)
    {
        /// <summary>この大きさ(両目の間のピクセル数)より小さい顔では、黒目は使わない(ピクセルが足りず当てにならない)。</summary>
        public const double MinEyeDistancePx = 24;

        /// <summary>
        /// 顔検出(YuNet)の 5 点と、両目の黒目の位置から手がかりを作る。黒目が無ければ null を渡す。
        /// 座標は画像のピクセル。右目・左目は写っている人の右・左(YuNet の並びのまま)。
        /// </summary>
        public static SotaLookFeatures FromLandmarks(
            (double X, double Y) rightEye, (double X, double Y) leftEye, (double X, double Y) nose,
            (double X, double Y) rightMouth, (double X, double Y) leftMouth,
            (double X, double Y)? rightIris, (double X, double Y)? leftIris)
        {
            double ax = leftEye.X - rightEye.X, ay = leftEye.Y - rightEye.Y;
            double d = Math.Sqrt(ax * ax + ay * ay);
            if (d < 1e-6) return new SotaLookFeatures(0, 0, 0, 0, false);
            // 顔の傾き(首をかしげる)を打ち消す向き: u = 目の線の向き、v = それに直交(下向き)
            double ux = ax / d, uy = ay / d;
            double vx = -uy, vy = ux;
            double mx = (rightEye.X + leftEye.X) / 2, my = (rightEye.Y + leftEye.Y) / 2;

            double nU = (nose.X - mx) * ux + (nose.Y - my) * uy;
            double nV = (nose.X - mx) * vx + (nose.Y - my) * vy;
            double mouthX = (rightMouth.X + leftMouth.X) / 2, mouthY = (rightMouth.Y + leftMouth.Y) / 2;
            double mV = (mouthX - mx) * vx + (mouthY - my) * vy;

            double yaw = nU / d;
            double pitch = Math.Abs(mV) < 1e-6 ? 0.5 : nV / mV;

            bool eyeValid = rightIris.HasValue && leftIris.HasValue && d >= MinEyeDistancePx;
            double ex = 0, ey = 0;
            if (eyeValid)
            {
                double dx = ((rightIris!.Value.X - rightEye.X) + (leftIris!.Value.X - leftEye.X)) / 2;
                double dy = ((rightIris.Value.Y - rightEye.Y) + (leftIris.Value.Y - leftEye.Y)) / 2;
                ex = (dx * ux + dy * uy) / d;
                ey = (dx * vx + dy * vy) / d;
            }
            return new SotaLookFeatures(yaw, pitch, ex, ey, eyeValid);
        }
    }

    /// <summary>
    /// どちらを向いているか。右・左は写っている人から見た向き(その人の右手の側が「右」)。
    /// </summary>
    public enum SotaLookDirection
    {
        /// <summary>顔が無い。</summary>
        None,
        /// <summary>Sota を見ている。</summary>
        Center,
        Right,
        Left,
        Up,
        Down,
    }

    /// <summary>1 コマの判定。</summary>
    /// <param name="Looking">Sota を見ているか。</param>
    /// <param name="FaceScore">顔の向きの外れ具合(調整で「見ている」ときの平均からの離れ。小さいほど正面)。</param>
    /// <param name="EyeScore">黒目の外れ具合。黒目を使わなかったときは null。</param>
    /// <param name="Direction">どちらを向いているか(見ていれば Center)。</param>
    public readonly record struct SotaLookResult(bool Looking, double FaceScore, double? EyeScore, SotaLookDirection Direction);

    /// <summary>
    /// 「Sota を見ているか」を、顔の向き+黒目の位置で判定する。
    ///
    /// 人によって顔の形・座る位置が違うので、その人に「Sota を見る」「よそを見る」を数秒ずつしてもらい(調整)、
    /// 見ているときの手がかりの平均とばらつきを覚える。判定は、平均からの離れ(ばらつきで割った値)が
    /// しきい値より小さければ「見ている」。顔の向きと黒目の両方が内側のときだけ「見ている」にする
    /// (顔は Sota に向いたまま目だけそらす、を拾うため)。しきい値は、調整のデータで正しく分けられる率が
    /// いちばん高くなる値を選ぶ。
    ///
    /// 調整する前は、顔の向きだけで判定する(左右のずれ 0.15 未満)。仮の値なので、実際に使う前に調整すること。
    ///
    /// 見ていないときは、どちらを向いているか(右・左・上・下)も返す。顔の向きが外れていれば顔の向きで、
    /// 顔はそのままで黒目だけ外れていれば黒目の向きで決め、左右と上下のうち外れの大きいほうを選ぶ。
    /// 向きの符号: 手がかりの横(Yaw・EyeX)は写っている人の右目→左目の向きが正なので、正=左・負=右。
    /// 縦(Pitch・EyeY)は下向きが正(Pitch は鼻が口に近づく=下を向くと大きくなる)。調整前は上下は出さない。
    /// </summary>
    public sealed class SotaLookJudge
    {
        /// <summary>調整する前の、顔の左右のずれの上限。</summary>
        public const double DefaultMaxYaw = 0.15;
        /// <summary>調整に要る「見ている」のコマ数の下限。</summary>
        public const int MinLookSamples = 10;

        // ばらつきの下限(ほとんど動かずに調整したとき、しきい値が厳しくなりすぎないように)
        private const double MinStdFace = 0.03;
        private const double MinStdEye = 0.015;
        private const double DefaultThreshold = 3.0;

        private readonly List<SotaLookFeatures> _look = new();
        private readonly List<SotaLookFeatures> _away = new();

        private double _yawMean, _yawStd, _pitchMean, _pitchStd;
        private double _exMean, _exStd, _eyMean, _eyStd;
        private bool _eyeUsable;

        public bool IsCalibrated { get; private set; }
        public int LookSamples => _look.Count;
        public int AwaySamples => _away.Count;
        /// <summary>黒目も判定に使っているか(調整で黒目が十分見つかったとき)。</summary>
        public bool UsesEye => IsCalibrated && _eyeUsable;
        public double FaceThreshold { get; private set; } = DefaultThreshold;
        public double EyeThreshold { get; private set; } = DefaultThreshold;
        /// <summary>調整のデータを、いまのしきい値で正しく分けられた割合(0〜1)。よそを見るデータが無ければ null。</summary>
        public double? CalibrationAccuracy { get; private set; }

        public void AddSample(SotaLookFeatures f, bool looking)
        {
            (looking ? _look : _away).Add(f);
        }

        public void Reset()
        {
            _look.Clear();
            _away.Clear();
            IsCalibrated = false;
            _eyeUsable = false;
            FaceThreshold = EyeThreshold = DefaultThreshold;
            CalibrationAccuracy = null;
        }

        /// <summary>集めたデータから平均・ばらつき・しきい値を決める。「見ている」が足りなければ false(調整前のまま)。</summary>
        public bool Fit()
        {
            if (_look.Count < MinLookSamples) { IsCalibrated = false; return false; }

            (_yawMean, _yawStd) = MeanStd(_look.Select(f => f.Yaw), MinStdFace);
            (_pitchMean, _pitchStd) = MeanStd(_look.Select(f => f.Pitch), MinStdFace);
            var eyeLook = _look.Where(f => f.EyeValid).ToList();
            _eyeUsable = eyeLook.Count >= MinLookSamples && eyeLook.Count >= _look.Count / 2;
            if (_eyeUsable)
            {
                (_exMean, _exStd) = MeanStd(eyeLook.Select(f => f.EyeX), MinStdEye);
                (_eyMean, _eyStd) = MeanStd(eyeLook.Select(f => f.EyeY), MinStdEye);
            }
            IsCalibrated = true;
            FaceThreshold = EyeThreshold = DefaultThreshold;
            CalibrationAccuracy = null;

            if (_away.Count > 0) ChooseThresholds();
            return true;
        }

        public SotaLookResult Judge(SotaLookFeatures f)
        {
            if (!IsCalibrated)
            {
                double s = Math.Abs(f.Yaw) / DefaultMaxYaw;
                var dir0 = s < 1 ? SotaLookDirection.Center : HorizontalOrVertical(f.Yaw, 0);
                return new SotaLookResult(s < 1, s, null, dir0);
            }
            double face = FaceScore(f);
            double? eye = UsesEye && f.EyeValid ? EyeScore(f) : null;
            bool faceOk = face < FaceThreshold;
            bool looking = faceOk && (eye == null || eye < EyeThreshold);
            SotaLookDirection dir;
            if (looking) dir = SotaLookDirection.Center;
            else if (!faceOk) dir = HorizontalOrVertical((f.Yaw - _yawMean) / _yawStd, (f.Pitch - _pitchMean) / _pitchStd);
            else dir = HorizontalOrVertical((f.EyeX - _exMean) / _exStd, (f.EyeY - _eyMean) / _eyStd);
            return new SotaLookResult(looking, face, eye, dir);
        }

        /// <summary>横(正=左)と縦(正=下)の外れのうち大きいほうで向きを決める。</summary>
        private static SotaLookDirection HorizontalOrVertical(double x, double y)
        {
            if (Math.Abs(x) >= Math.Abs(y)) return x > 0 ? SotaLookDirection.Left : SotaLookDirection.Right;
            return y > 0 ? SotaLookDirection.Down : SotaLookDirection.Up;
        }

        private double FaceScore(SotaLookFeatures f)
        {
            double a = (f.Yaw - _yawMean) / _yawStd, b = (f.Pitch - _pitchMean) / _pitchStd;
            return Math.Sqrt((a * a + b * b) / 2);
        }

        private double EyeScore(SotaLookFeatures f)
        {
            double a = (f.EyeX - _exMean) / _exStd, b = (f.EyeY - _eyMean) / _eyStd;
            return Math.Sqrt((a * a + b * b) / 2);
        }

        /// <summary>見る/よその両方のデータで、正しく分けられる率(両方の正答率の平均)がいちばん高いしきい値を選ぶ。</summary>
        private void ChooseThresholds()
        {
            var faceLook = _look.Select(FaceScore).ToArray();
            var faceAway = _away.Select(FaceScore).ToArray();
            var eyeLook = _look.Select(f => UsesEye && f.EyeValid ? EyeScore(f) : (double?)null).ToArray();
            var eyeAway = _away.Select(f => UsesEye && f.EyeValid ? EyeScore(f) : (double?)null).ToArray();

            var faceCands = Candidates(faceLook.Concat(faceAway));
            var eyeCands = UsesEye
                ? Candidates(eyeLook.Concat(eyeAway).Where(v => v.HasValue).Select(v => v!.Value))
                : new[] { double.PositiveInfinity };

            double best = -1, bestF = DefaultThreshold, bestE = double.PositiveInfinity;
            foreach (double tf in faceCands)
                foreach (double te in eyeCands)
                {
                    double acc = (Rate(faceLook, eyeLook, tf, te, true) + Rate(faceAway, eyeAway, tf, te, false)) / 2;
                    // 同点なら、ゆるいほう(見ているのを取りこぼしにくい)を選ぶ
                    bool better = acc > best + 1e-12
                        || (Math.Abs(acc - best) <= 1e-12 && (tf > bestF || (tf == bestF && te > bestE)));
                    if (better) { best = acc; bestF = tf; bestE = te; }
                }
            FaceThreshold = bestF;
            EyeThreshold = double.IsInfinity(bestE) ? DefaultThreshold : bestE;
            CalibrationAccuracy = best;
        }

        private static double Rate(double[] face, double?[] eye, double tf, double te, bool expectLooking)
        {
            if (face.Length == 0) return 0;
            int ok = 0;
            for (int i = 0; i < face.Length; i++)
            {
                bool looking = face[i] < tf && (eye[i] == null || eye[i] < te);
                if (looking == expectLooking) ok++;
            }
            return (double)ok / face.Length;
        }

        /// <summary>しきい値の候補: 並べたスコアの隣どうしの中間(多すぎるときは 40 点に間引く)。</summary>
        private static double[] Candidates(IEnumerable<double> scores)
        {
            var s = scores.Where(v => !double.IsNaN(v)).Distinct().OrderBy(v => v).ToArray();
            if (s.Length == 0) return new[] { DefaultThreshold };
            var c = new List<double>();
            for (int i = 0; i + 1 < s.Length; i++) c.Add((s[i] + s[i + 1]) / 2);
            c.Add(s[^1] + 1e-6);
            if (c.Count <= 40) return c.ToArray();
            return Enumerable.Range(0, 40).Select(i => c[(int)Math.Round(i * (c.Count - 1) / 39.0)]).Distinct().ToArray();
        }

        private static (double Mean, double Std) MeanStd(IEnumerable<double> values, double minStd)
        {
            var a = values.ToArray();
            double m = a.Average();
            double v = a.Length > 1 ? a.Sum(x => (x - m) * (x - m)) / (a.Length - 1) : 0;
            return (m, Math.Max(Math.Sqrt(v), minStd));
        }
    }

    /// <summary>
    /// 向きの判定をならす。直近 <c>windowSec</c> 秒のコマでいちばん多い向き(同数なら新しいほう)にする。
    /// </summary>
    public sealed class SotaDirectionSmoother
    {
        private readonly double _windowSec;
        private readonly Queue<(double T, SotaLookDirection D)> _q = new();

        public SotaDirectionSmoother(double windowSec = 0.4) { _windowSec = windowSec; }

        public SotaLookDirection Direction { get; private set; }

        public SotaLookDirection Add(double t, SotaLookDirection d)
        {
            _q.Enqueue((t, d));
            while (_q.Count > 0 && _q.Peek().T < t - _windowSec) _q.Dequeue();
            var items = _q.ToArray();
            int best = -1;
            for (int i = items.Length - 1; i >= 0; i--)
            {
                int n = items.Count(x => x.D == items[i].D);
                if (n > best) { best = n; Direction = items[i].D; }
            }
            return Direction;
        }

        public void Reset()
        {
            _q.Clear();
            Direction = SotaLookDirection.None;
        }
    }

    /// <summary>
    /// 1 コマずつの判定をならす(一瞬のちらつきで「見ている/見ていない」が切り替わらないように)。
    /// 直近 <c>windowSec</c> 秒のコマの過半数で決め、見ている状態が続いている秒数も数える。
    /// </summary>
    public sealed class SotaLookSmoother
    {
        private readonly double _windowSec;
        private readonly Queue<(double T, bool Looking)> _q = new();
        private double? _lookingSince;

        public SotaLookSmoother(double windowSec = 0.4) { _windowSec = windowSec; }

        public bool Looking { get; private set; }

        /// <summary>見ている状態が続いている秒数(見ていなければ 0)。</summary>
        public double LookingSeconds(double now) => Looking && _lookingSince.HasValue ? Math.Max(0, now - _lookingSince.Value) : 0;

        /// <summary>1 コマを入れる。顔が無いコマは looking = false で入れる。</summary>
        public bool Add(double t, bool looking)
        {
            _q.Enqueue((t, looking));
            while (_q.Count > 0 && _q.Peek().T < t - _windowSec) _q.Dequeue();
            int yes = _q.Count(x => x.Looking);
            bool now = yes * 2 > _q.Count;
            if (now && !Looking) _lookingSince = t;
            if (!now) _lookingSince = null;
            Looking = now;
            return Looking;
        }

        public void Reset()
        {
            _q.Clear();
            Looking = false;
            _lookingSince = null;
        }
    }
}
