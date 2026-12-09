using System;
using System.Linq;
using System.Text;
using TobiiEyetrackerAnalysis.Acquisition;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// EyeContactSetup の計算部分。値は 2026-12-09 に、同意して画面設定した PC(ノート PC 本体、15.3 型)で
    /// Tobii Experience が書いたファイルと、ランタイムのログから取った。
    /// </summary>
    public class TobiiSetupTests
    {
        private const string LaptopId = @"DISPLAY\LEN9192\4&15A3EE7D&0&UID8388688";
        private const string LaptopEId = "30AE9291000000000C22";

        /// <summary>Tobii Experience が書いた screenplane.setpm(ノート PC 本体)。</summary>
        private const string LaptopScreenPlaneHex =
            "040000000100000024000000" +
            "008024C3FC462441BB6646C0" + "008024C311D84B4357B68642" + "0080244311D84B4357B68642";

        private static byte[] FromHex(string hex) =>
            Enumerable.Range(0, hex.Length / 2).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();

        [Fact]
        public void NewDisplayInfo_MatchesTheFileTobiiWrote()
        {
            byte[] file = TobiiSetup.NewDisplayInfo(LaptopId, LaptopEId);
            Assert.Equal(276, file.Length);
            Assert.Equal(new byte[] { 4, 0, 0, 0, 1, 0, 0, 0, 0x08, 0x01, 0, 0 }, file.Take(12).ToArray());
            string text = LaptopId + "##eId:" + LaptopEId + "#or:1#v:1.0";
            Assert.Equal(text, Encoding.ASCII.GetString(file, 12, text.Length));
            Assert.All(file.Skip(12 + text.Length), b => Assert.Equal(0, b));
            // 既存の読み取りでも同じ画面ID として読める。
            Assert.Equal(LaptopId, TobiiDisplayConfig.ReadDisplayInfoId(file));
        }

        [Theory]
        [InlineData("", LaptopEId)]
        [InlineData(LaptopId, "30AE")]
        [InlineData(LaptopId, "30ae9291000000000c22")]
        [InlineData("DISPLAY\\画面\\1", LaptopEId)]
        public void NewDisplayInfo_RejectsBadInput(string id, string eId)
        {
            Assert.Throws<ArgumentException>(() => TobiiSetup.NewDisplayInfo(id, eId));
        }

        [Fact]
        public void NewDisplayInfo_RejectsTooLongId()
        {
            Assert.Throws<ArgumentException>(() => TobiiSetup.NewDisplayInfo(new string('A', 260), LaptopEId));
        }

        [Fact]
        public void NewScreenPlane_MatchesTheFileTobiiWrote()
        {
            byte[] file = TobiiSetup.NewScreenPlane(329, 206, 20);
            Assert.Equal(FromHex(LaptopScreenPlaneHex), file);
        }

        [Fact]
        public void NewScreenPlane_UprightMonitorHasNoDepth()
        {
            float[] v = TobiiDisplayConfig.ReadScreenPlane(TobiiSetup.NewScreenPlane(600, 340, 0))!;
            Assert.Equal(-300f, v[0]);
            Assert.Equal(300f, v[6]);
            Assert.Equal(v[2], v[5], 3);                                  // 上の辺も下の辺と同じ奥行き
            Assert.Equal(340.0, v[4] - v[1], 3);                          // 高さそのまま
        }

        [Theory]
        [InlineData(0, 200, 20)]
        [InlineData(300, -1, 20)]
        [InlineData(300, 200, 90)]
        [InlineData(300, 200, double.NaN)]
        public void NewScreenPlane_RejectsBadInput(double w, double h, double tilt)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => TobiiSetup.NewScreenPlane(w, h, tilt));
        }

        [Theory]
        [InlineData("IS5FF-100204608971", true)]
        [InlineData("dependencies", false)]
        [InlineData("bdtsdata", false)]
        [InlineData("", false)]
        [InlineData("IS5FF-1002 04", false)]
        public void LooksLikeSerialFolder(string name, bool expected)
        {
            Assert.Equal(expected, TobiiSetup.LooksLikeSerialFolder(name));
        }

        // 実際のログ(同意して画面設定した PC)から。
        private static readonly string[] Log =
        {
            "2026-12-07 17:37:42.416 [I] [PLATMOD] [ThreadID=7054] platform_modules/castor/src/standard/platmod_castor_setman_sync.cpp(15): INFO \"No local calibration found\" in function \"start_synchronize_calibrations\"",
            "2026-12-07 17:37:42.525 [D] [PLATMOD] [ThreadID=7054] platform_modules/castor/src/standard/platmod_castor_device.cpp(483): DEBUG \"Setting default screen plane\" in function \"start_host_algo_system\"",
            " 2026-12-07T17:40:00.000+0900 WARN- [statistics] \"Statistics collection is not allowed on this machine\"",
            "2026-12-07 17:41:28.935 [I] [PLATMOD] [ThreadID=6068] platform_modules/castor/src/standard/platmod_castor_properties/property_display_area.cpp(119): INFO \"Commited new screen plane\" in function \"platmod_property_display_area_set\"",
            "2026-12-09 13:13:46.659 [I] [PLATMOD] [ThreadID=7054] platform_modules/castor/src/standard/platmod_castor_setman_sync.cpp(133): INFO \"Restoring screen plane from disk and applying to tracker\" in function \"start_synchronize_screen_plane\"",
            "2026-12-09 13:13:46.771 [D] [PLATMOD] [ThreadID=7054] platform_modules/castor/src/standard/platmod_castor_device.cpp(473): DEBUG \"Setting deferred screen plane\" in function \"start_host_algo_system\"",
        };

        [Fact]
        public void CheckLog_RestoredAfterSince()
        {
            Assert.Equal(TobiiSetup.ScreenPlaneLoad.Restored, TobiiSetup.CheckLog(Log, new DateTime(2026, 12, 9, 13, 0, 0)));
        }

        [Fact]
        public void CheckLog_DefaultWhenOnlyDefaultIsAfterSince()
        {
            Assert.Equal(TobiiSetup.ScreenPlaneLoad.Default, TobiiSetup.CheckLog(Log.Take(3), new DateTime(2026, 12, 7, 17, 0, 0)));
        }

        [Fact]
        public void CheckLog_NotYetWhenNothingAfterSince()
        {
            Assert.Equal(TobiiSetup.ScreenPlaneLoad.NotYet, TobiiSetup.CheckLog(Log, new DateTime(2026, 12, 10)));
        }
    }
}
