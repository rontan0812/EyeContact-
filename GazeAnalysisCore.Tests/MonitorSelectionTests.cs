using System;
using TobiiEyetrackerAnalysis.Acquisition;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 録画対象モニタの引き当ての検証。
    /// 一覧の番号で覚えると黙って別のモニタを録画してしまうため、
    /// 名前と物理pxの範囲で突き合わせることを担保する。
    /// </summary>
    public class MonitorSelectionTests
    {
        private static readonly ScreenMonitor Primary =
            new(@"\.\DISPLAY1", 0, 0, 1920, 1080, true);
        private static readonly ScreenMonitor Secondary =
            new(@"\.\DISPLAY2", 1920, 0, 2560, 1440, false);

        private static readonly ScreenMonitor[] Both = { Primary, Secondary };

        [Fact]
        public void FindBestMatch_WithSameNameAndBounds_IsExact()
        {
            var match = MonitorSelection.FindBestMatch(
                Both, Secondary.DeviceName, 1920, 0, 2560, 1440);

            Assert.NotNull(match);
            Assert.Equal(MonitorMatchKind.Exact, match!.Kind);
            Assert.Equal(Secondary, match.Monitor);
        }

        /// <summary>
        /// モニタの番号が入れ替わっても、同じ物理範囲のモニタを選び続けること。
        /// 一覧の順序に依存していないことの確認。
        /// </summary>
        [Fact]
        public void FindBestMatch_IgnoresListOrder()
        {
            var reordered = new[] { Secondary, Primary };

            var match = MonitorSelection.FindBestMatch(
                reordered, Primary.DeviceName, 0, 0, 1920, 1080);

            Assert.Equal(Primary, match!.Monitor);
            Assert.Equal(MonitorMatchKind.Exact, match.Kind);
        }

        /// <summary>モニタを差し替えて名前が変わっても、同じ位置・解像度なら使える。</summary>
        [Fact]
        public void FindBestMatch_WithDifferentNameButSameBounds_IsBoundsOnly()
        {
            var match = MonitorSelection.FindBestMatch(
                Both, @"\.\DISPLAY9", 1920, 0, 2560, 1440);

            Assert.Equal(MonitorMatchKind.BoundsOnly, match!.Kind);
            Assert.Equal(Secondary, match.Monitor);
        }

        /// <summary>Windows 側で配置を変えて位置が動いた場合も、同じモニタを選べること。</summary>
        [Fact]
        public void FindBestMatch_WhenMonitorWasMoved_IsNameAndSize()
        {
            var match = MonitorSelection.FindBestMatch(
                Both, Secondary.DeviceName, -2560, 0, 2560, 1440);

            Assert.Equal(MonitorMatchKind.NameAndSize, match!.Kind);
            Assert.Equal(Secondary, match.Monitor);
        }

        /// <summary>
        /// 解像度が変わった場合は引き当てない。録画範囲が変わるので選び直してもらう。
        /// </summary>
        [Fact]
        public void FindBestMatch_WhenResolutionChanged_ReturnsNull()
        {
            Assert.Null(MonitorSelection.FindBestMatch(
                Both, Secondary.DeviceName, 1920, 0, 1280, 720));
        }

        /// <summary>まだ何も覚えていなければ引き当てない(既定で未選択)。</summary>
        [Fact]
        public void FindBestMatch_WithNoStoredBounds_ReturnsNull()
        {
            Assert.Null(MonitorSelection.FindBestMatch(Both, null, null, null, null, null));
            Assert.Null(MonitorSelection.FindBestMatch(Both, @"\.\DISPLAY1", 0, 0, null, null));
        }

        [Fact]
        public void FindBestMatch_WithNoMonitors_ReturnsNull()
        {
            Assert.Null(MonitorSelection.FindBestMatch(
                Array.Empty<ScreenMonitor>(), Primary.DeviceName, 0, 0, 1920, 1080));
        }

        /// <summary>
        /// 選択欄には番号・解像度(物理px)・プライマリを出す。
        /// 座標は出さない(対象の特定には使うが、選ぶときの手がかりにはならない)。
        /// </summary>
        [Fact]
        public void LabelWithIndex_ShowsNumberResolutionAndPrimaryButNotCoordinates()
        {
            string label = Primary.LabelWithIndex(1);

            Assert.StartsWith("1. ", label);
            Assert.Contains("1920×1080 px", label);
            Assert.Contains("[主]", label);
            Assert.DoesNotContain("位置", label);
            Assert.DoesNotContain("[主]", Secondary.LabelWithIndex(2));
        }

        /// <summary>
        /// 表示から座標が消えても、引き当てには座標を使い続けていること。
        /// 表示を変えたついでに照合まで名前頼りにしてしまうと、同型のモニタ2枚で
        /// 取り違える。
        /// </summary>
        [Fact]
        public void FindBestMatch_StillUsesCoordinatesEvenThoughTheyAreNotDisplayed()
        {
            var sameModelTwice = new[]
            {
                new ScreenMonitor(@"\\.\DISPLAY1", 0, 0, 1920, 1080, true),
                new ScreenMonitor(@"\\.\DISPLAY2", 1920, 0, 1920, 1080, false),
            };

            var match = MonitorSelection.FindBestMatch(sameModelTwice, null, 1920, 0, 1920, 1080);

            Assert.Equal(sameModelTwice[1], match!.Monitor);
            Assert.Equal(MonitorMatchKind.BoundsOnly, match.Kind);
        }

        /// <summary>HMONITOR を引き当てるための中心座標。</summary>
        [Fact]
        public void CenterPx_IsTheMiddleOfThePhysicalBounds()
        {
            Assert.Equal((960, 540), Primary.CenterPx);
            Assert.Equal((3200, 720), Secondary.CenterPx);
        }
    }
}
