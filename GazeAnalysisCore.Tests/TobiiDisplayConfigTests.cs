using System;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using TobiiEyetrackerAnalysis.Acquisition;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// Tobii の画面設定ファイルの読み書きの検証。値は 2026-12-03 に実機(Eye Tracker 5、Philips 27 型とノート PC 本体)で
    /// Tobii Experience が書いたファイルと、手で切り替えて動いたファイルから取った。
    /// </summary>
    public class TobiiDisplayConfigTests
    {
        private const string PhilipsId = @"DISPLAY\PHLC33E\4&15A3EE7D&0&UID8262";
        private const string LaptopId = @"DISPLAY\LEN9192\4&15A3EE7D&0&UID8388688";

        private static byte[] PhilipsDisplayInfo()
        {
            var file = new byte[276];
            BitConverter.GetBytes(4).CopyTo(file, 0);
            BitConverter.GetBytes(1).CopyTo(file, 4);
            BitConverter.GetBytes(264).CopyTo(file, 8);
            Encoding.ASCII.GetBytes(PhilipsId + "##eId:410C3EC33B3C00002D23#or:1#v:1.0").CopyTo(file, 12);
            return file;
        }

        private static byte[] PhilipsScreenPlane()
        {
            var file = new byte[48];
            BitConverter.GetBytes(4).CopyTo(file, 0);
            BitConverter.GetBytes(1).CopyTo(file, 4);
            BitConverter.GetBytes(36).CopyTo(file, 8);
            float[] v = { -298.5f, 10.267330169677734f, -3.100020170211792f, -298.5f, 325.8278503417969f, 111.7546157836914f, 298.5f, 325.8278503417969f, 111.7546157836914f };
            for (int i = 0; i < 9; i++) BitConverter.GetBytes(v[i]).CopyTo(file, 12 + i * 4);
            return file;
        }

        [Fact]
        public void InstanceIdFromInterfacePath_ConvertsToTobiiForm()
        {
            string id = TobiiDisplayConfig.InstanceIdFromInterfacePath(
                @"\\?\DISPLAY#LEN9192#4&15a3ee7d&0&UID8388688#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}")!;
            Assert.Equal(LaptopId, id);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(@"\\?\USB#VID_1234#abc")]
        [InlineData(@"\\?\DISPLAY#")]
        public void InstanceIdFromInterfacePath_RejectsOtherForms(string? path)
        {
            Assert.Null(TobiiDisplayConfig.InstanceIdFromInterfacePath(path));
        }

        [Fact]
        public void ParseEdid_ReadsEIdAndSizeFromDetailedTiming()
        {
            var edid = new byte[128];
            new byte[] { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 }.CopyTo(edid, 0);
            new byte[] { 0x30, 0xAE, 0x92, 0x91, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x22 }.CopyTo(edid, 8);
            edid[21] = 33; edid[22] = 21;           // cm(使われないはず)
            edid[54] = 0x10; edid[55] = 0x27;        // ピクセルクロック(0 でない)
            edid[66] = 329 & 0xFF; edid[67] = 206 & 0xFF;
            edid[68] = (byte)(((329 >> 8) << 4) | (206 >> 8));

            var info = TobiiDisplayConfig.ParseEdid(edid)!;
            Assert.Equal("30AE9291000000000C22", info.EId);
            Assert.Equal(329.0, info.WidthMm!.Value);
            Assert.Equal(206.0, info.HeightMm!.Value);
        }

        [Fact]
        public void ParseEdid_FallsBackToCentimetres()
        {
            var edid = new byte[128];
            new byte[] { 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00 }.CopyTo(edid, 0);
            edid[21] = 60; edid[22] = 34;
            var info = TobiiDisplayConfig.ParseEdid(edid)!;
            Assert.Equal(600.0, info.WidthMm!.Value);
            Assert.Equal(340.0, info.HeightMm!.Value);
        }

        [Fact]
        public void ParseEdid_RejectsNonEdid()
        {
            Assert.Null(TobiiDisplayConfig.ParseEdid(new byte[128]));
            Assert.Null(TobiiDisplayConfig.ParseEdid(new byte[10]));
        }

        [Fact]
        public void ReadDisplayInfoId_ReadsTheMonitorId()
        {
            Assert.Equal(PhilipsId, TobiiDisplayConfig.ReadDisplayInfoId(PhilipsDisplayInfo()));
        }

        [Fact]
        public void BuildDisplayInfo_MatchesTheFileThatWorkedOnTheDevice()
        {
            byte[] built = TobiiDisplayConfig.BuildDisplayInfo(PhilipsDisplayInfo(), LaptopId, "30AE9291000000000C22");

            Assert.Equal(276, built.Length);
            Assert.Equal(PhilipsDisplayInfo().Take(12), built.Take(12));
            string text = Encoding.ASCII.GetString(built, 12, built.Length - 12).TrimEnd('\0');
            Assert.Equal(LaptopId + "##eId:30AE9291000000000C22#or:1#v:1.0", text);
            Assert.Equal(LaptopId, TobiiDisplayConfig.ReadDisplayInfoId(built));
        }

        [Fact]
        public void BuildDisplayInfo_RefusesUnknownFormat()
        {
            var broken = PhilipsDisplayInfo();
            BitConverter.GetBytes(5).CopyTo(broken, 0);
            Assert.Throws<FormatException>(() => TobiiDisplayConfig.BuildDisplayInfo(broken, LaptopId, "X"));
        }

        [Fact]
        public void BuildScreenPlane_KeepsMountingAndTiltAndChangesSize()
        {
            byte[] built = TobiiDisplayConfig.BuildScreenPlane(PhilipsScreenPlane(), 329, 206.00000046537014);
            float[] v = TobiiDisplayConfig.ReadScreenPlane(built)!;

            // 実機で動いたファイルの値(Philips と同じ取り付け位置・傾き 20°、329×206 mm)。
            float[] expected = { -164.5f, 10.267330169677734f, -3.100020170211792f, -164.5f, 203.84400939941406f, 67.35613250732422f, 164.5f, 203.84400939941406f, 67.35613250732422f };
            for (int i = 0; i < 9; i++) Assert.Equal(expected[i], v[i], 3);
        }

        [Fact]
        public void BuildScreenPlane_RoundTripsTheOriginalSize()
        {
            byte[] built = TobiiDisplayConfig.BuildScreenPlane(PhilipsScreenPlane(), 597, 335.8124912676746);
            float[] a = TobiiDisplayConfig.ReadScreenPlane(PhilipsScreenPlane())!, b = TobiiDisplayConfig.ReadScreenPlane(built)!;
            for (int i = 0; i < 9; i++) Assert.Equal(a[i], b[i], 2);
        }

        [Fact]
        public void BuildScreenPlane_RefusesUnknownFormat()
        {
            Assert.Throws<FormatException>(() => TobiiDisplayConfig.BuildScreenPlane(new byte[48], 300, 200));
        }

        [Fact]
        public void UpdateTrackingSpaces_ChangesMappingAndSizeOnly()
        {
            string json = "{\r\n  \"global\": {\r\n    \"trackingSpaces\": {\r\n      \"mappings\": {\r\n" +
                          "        \"tobii-prp://IS5FF-1\": { \"primary\": \"DISPLAY\\\\PHLC33E\\\\4&15A3EE7D&0&UID8262\" },\r\n" +
                          "        \"tobii-prp://IS5FF-2\": { \"primary\": \"DISPLAY\\\\PHLC33E\\\\4&15A3EE7D&0&UID8262\" }\r\n      },\r\n" +
                          "      \"spaces\": {},\r\n      \"geometries\": {}\r\n    }\r\n  }\r\n}";
            string updated = TobiiDisplayConfig.UpdateTrackingSpaces(json, "tobii-prp://IS5FF-1", LaptopId, 329, 206);

            var ts = JsonNode.Parse(updated)!["global"]!["trackingSpaces"]!;
            Assert.Equal(LaptopId, ts["mappings"]!["tobii-prp://IS5FF-1"]!["primary"]!.GetValue<string>());
            Assert.Equal(PhilipsId, ts["mappings"]!["tobii-prp://IS5FF-2"]!["primary"]!.GetValue<string>());
            Assert.Equal(329, ts["spaces"]![LaptopId]!["PhysicalMonitorSizeMm"]!["Width"]!.GetValue<double>());
            Assert.NotNull(ts["geometries"]!["tobii-prp://IS5FF-1 && " + LaptopId]);
            Assert.Contains("\"DISPLAY\\\\LEN9192\\\\4&15A3EE7D&0&UID8388688\"", updated);   // & をエスケープしない
            Assert.DoesNotContain("\n", updated.Replace("\r\n", ""));                       // 改行は CRLF
        }

        [Fact]
        public void LastConnectedTracker_AndSerial()
        {
            string common = "{ \"global\": { \"trackers\": { \"lastConnected\": { \"timestamp\": \"1\", \"url\": \"tobii-prp://IS5FF-100204608971\" } } } }";
            string? url = TobiiDisplayConfig.LastConnectedTracker(common);
            Assert.Equal("tobii-prp://IS5FF-100204608971", url);
            Assert.Equal("IS5FF-100204608971", TobiiDisplayConfig.SerialFromTrackerUrl(url));
            Assert.Null(TobiiDisplayConfig.LastConnectedTracker("not json"));
        }

        [Fact]
        public void ServiceScript_BacksUpBeforeOverwriting_AndOnlyWritesFixedPlaces()
        {
            string s = TobiiDisplayConfig.ServiceScript;
            int backup = s.IndexOf("-Destination $bak", StringComparison.Ordinal);
            int write = s.IndexOf("-Destination $rt", StringComparison.Ordinal);
            Assert.True(backup > 0 && write > backup);
            // 利用者が置いたファイルは、作業場所に写して確かめてから使う。
            Assert.Contains("Test-SameShape", s);
            Assert.Contains("ReparsePoint", s);
            Assert.DoesNotContain("param(", s);
        }

        [Fact]
        public void Scripts_ParseInWindowsPowerShell()
        {
            if (!OperatingSystem.IsWindows()) return;
            foreach (string script in new[] { TobiiDisplayConfig.ServiceScript, TobiiDisplayConfig.InstallScript })
            {
                string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".ps1");
                System.IO.File.WriteAllText(path, TobiiDisplayConfig.NormalizeScript(script).Replace("\n", "\r\n"), new UTF8Encoding(true));
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe",
                        "-NoProfile -Command \"$e=$null; [void][System.Management.Automation.Language.Parser]::ParseFile('" + path +
                        "',[ref]$null,[ref]$e); if ($e) { $e | ForEach-Object { $_.Message }; exit 1 }\"")
                    { RedirectStandardOutput = true, UseShellExecute = false };
                    using var p = System.Diagnostics.Process.Start(psi)!;
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit();
                    Assert.True(p.ExitCode == 0, output);
                }
                finally { System.IO.File.Delete(path); }
            }
        }

    }
}
