using GazeAnalysisCore.Sota;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// Sota を見ているかの判定(顔の向き+黒目)。手がかりの計算・調整の前後の判定・ならしを固める。
    /// </summary>
    public class SotaLookJudgeTests
    {
        // 正面の顔: 両目の間 60px、鼻は真ん中の 30px 下、口は 60px 下
        private static SotaLookFeatures Face(double noseDx = 0, double irisDx = 0, double irisDy = 0, bool iris = true) =>
            SotaLookFeatures.FromLandmarks(
                (100, 100), (160, 100), (130 + noseDx, 130), (110, 160), (150, 160),
                iris ? (100 + irisDx, 100 + irisDy) : null, iris ? (160 + irisDx, 100 + irisDy) : null);

        [Fact]
        public void FromLandmarks_FrontalFace_YawZeroPitchHalf()
        {
            var f = Face();
            Assert.Equal(0, f.Yaw, 6);
            Assert.Equal(0.5, f.Pitch, 6);
            Assert.True(f.EyeValid);
        }

        [Fact]
        public void FromLandmarks_NoseShifted_YawIsShiftOverEyeDistance()
        {
            var f = Face(noseDx: 12);
            Assert.Equal(0.2, f.Yaw, 6);
        }

        [Fact]
        public void FromLandmarks_TiltedHead_YawStillZero()
        {
            // 顔全体を 90° 回した(首を大きくかしげた)正面の顔
            var f = SotaLookFeatures.FromLandmarks((100, 100), (100, 160), (70, 130), (40, 110), (40, 150), null, null);
            Assert.Equal(0, f.Yaw, 6);
            Assert.Equal(0.5, f.Pitch, 6);
        }

        [Fact]
        public void FromLandmarks_IrisOffset_NormalizedByEyeDistance()
        {
            var f = Face(irisDx: 6, irisDy: -3);
            Assert.Equal(0.1, f.EyeX, 6);
            Assert.Equal(-0.05, f.EyeY, 6);
        }

        [Fact]
        public void FromLandmarks_SmallFace_EyeNotUsed()
        {
            var f = SotaLookFeatures.FromLandmarks((100, 100), (110, 100), (105, 105), (101, 110), (109, 110), (100, 100), (110, 100));
            Assert.False(f.EyeValid);
        }

        [Fact]
        public void Judge_BeforeCalibration_UsesYawOnly()
        {
            var j = new SotaLookJudge();
            Assert.True(j.Judge(Face(noseDx: 3)).Looking);
            Assert.False(j.Judge(Face(noseDx: 12)).Looking);
        }

        [Fact]
        public void Fit_TooFewLookSamples_StaysUncalibrated()
        {
            var j = new SotaLookJudge();
            for (int i = 0; i < SotaLookJudge.MinLookSamples - 1; i++) j.AddSample(Face(), true);
            Assert.False(j.Fit());
            Assert.False(j.IsCalibrated);
        }

        [Fact]
        public void Calibrated_EyesAverted_FaceFrontal_JudgedNotLooking()
        {
            var j = new SotaLookJudge();
            for (int i = 0; i < 20; i++)
            {
                double n = (i % 5 - 2) * 0.5;        // 少しのゆれ
                j.AddSample(Face(noseDx: n, irisDx: n * 0.3), true);
                j.AddSample(Face(noseDx: 15 + n), false);           // 顔をそらす
                j.AddSample(Face(noseDx: n, irisDx: 8 + n), false); // 顔はそのまま、目だけそらす
            }
            Assert.True(j.Fit());
            Assert.True(j.UsesEye);
            Assert.Equal(1.0, j.CalibrationAccuracy!.Value, 6);

            Assert.True(j.Judge(Face(noseDx: 0.5, irisDx: 0.2)).Looking);
            Assert.False(j.Judge(Face(noseDx: 15)).Looking);
            Assert.False(j.Judge(Face(irisDx: 8)).Looking);
        }

        [Fact]
        public void Calibrated_NoIris_FallsBackToFace()
        {
            var j = new SotaLookJudge();
            for (int i = 0; i < 20; i++) j.AddSample(Face(noseDx: (i % 5 - 2) * 0.5, iris: false), true);
            Assert.True(j.Fit());
            Assert.False(j.UsesEye);
            Assert.True(j.Judge(Face(noseDx: 0.5)).Looking);
            Assert.False(j.Judge(Face(noseDx: 20)).Looking);
        }

        [Fact]
        public void Smoother_SingleFlicker_Ignored_AndCountsLookingTime()
        {
            var s = new SotaLookSmoother(windowSec: 0.4);
            double t = 0;
            for (int i = 0; i < 10; i++, t += 0.1) s.Add(t, true);
            Assert.True(s.Looking);
            s.Add(t, false); t += 0.1;              // 一瞬だけ外れる
            Assert.True(s.Looking);
            Assert.Equal(0.9, s.LookingSeconds(0.9), 6);

            for (int i = 0; i < 5; i++, t += 0.1) s.Add(t, false);
            Assert.False(s.Looking);
            Assert.Equal(0, s.LookingSeconds(t));
        }

        // 下を向く: 鼻が口に近づく
        private static SotaLookFeatures FaceDown(double noseDy) =>
            SotaLookFeatures.FromLandmarks((100, 100), (160, 100), (130, 130 + noseDy), (110, 160), (150, 160), (100, 100), (160, 100));

        private static SotaLookJudge Calibrated()
        {
            var j = new SotaLookJudge();
            for (int i = 0; i < 20; i++)
            {
                double n = (i % 5 - 2) * 0.5;
                j.AddSample(Face(noseDx: n, irisDx: n * 0.3), true);
                j.AddSample(Face(noseDx: 15 + n), false);
                j.AddSample(Face(noseDx: -15 + n), false);
                j.AddSample(Face(noseDx: n, irisDx: 8 + n), false);
                j.AddSample(Face(noseDx: n, irisDx: -8 + n), false);
            }
            Assert.True(j.Fit());
            return j;
        }

        [Fact]
        public void Direction_BeforeCalibration_LeftRightFromYaw()
        {
            var j = new SotaLookJudge();
            Assert.Equal(SotaLookDirection.Center, j.Judge(Face(noseDx: 3)).Direction);
            // 鼻が写っている人の左目の側にずれる = その人の左を向いている
            Assert.Equal(SotaLookDirection.Left, j.Judge(Face(noseDx: 12)).Direction);
            Assert.Equal(SotaLookDirection.Right, j.Judge(Face(noseDx: -12)).Direction);
        }

        [Fact]
        public void Direction_Calibrated_FaceTurned()
        {
            var j = Calibrated();
            Assert.Equal(SotaLookDirection.Center, j.Judge(Face(noseDx: 0.5)).Direction);
            Assert.Equal(SotaLookDirection.Left, j.Judge(Face(noseDx: 15)).Direction);
            Assert.Equal(SotaLookDirection.Right, j.Judge(Face(noseDx: -15)).Direction);
            Assert.Equal(SotaLookDirection.Down, j.Judge(FaceDown(12)).Direction);
            Assert.Equal(SotaLookDirection.Up, j.Judge(FaceDown(-12)).Direction);
        }

        [Fact]
        public void Direction_Calibrated_EyesOnly()
        {
            var j = Calibrated();
            Assert.Equal(SotaLookDirection.Left, j.Judge(Face(irisDx: 8)).Direction);
            Assert.Equal(SotaLookDirection.Right, j.Judge(Face(irisDx: -8)).Direction);
            Assert.Equal(SotaLookDirection.Down, j.Judge(Face(irisDy: 8)).Direction);
        }

        [Fact]
        public void DirectionSmoother_TakesMostFrequentInWindow()
        {
            var s = new SotaDirectionSmoother(windowSec: 0.4);
            s.Add(0.0, SotaLookDirection.Left);
            s.Add(0.1, SotaLookDirection.Left);
            s.Add(0.2, SotaLookDirection.Center);
            Assert.Equal(SotaLookDirection.Left, s.Direction);
            s.Add(0.3, SotaLookDirection.Center);
            Assert.Equal(SotaLookDirection.Center, s.Direction);   // 同数なら新しいほう
            s.Add(1.0, SotaLookDirection.Right);
            Assert.Equal(SotaLookDirection.Right, s.Direction);    // 古いコマは窓の外
        }
    }
}
