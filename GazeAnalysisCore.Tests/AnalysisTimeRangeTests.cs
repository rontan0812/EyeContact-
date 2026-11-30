using System.Collections.Generic;
using System.Linq;
using tobiiEyetrackerAnalysis;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 統計を出す対象を時間で絞る処理の検証。
    ///
    /// ここを間違えると、見た目は同じ表のまま中身だけが別の区間になる。
    /// 「何秒から何秒までを見ているか」と「切った結果の点」が合っていることを固める。
    /// </summary>
    public class AnalysisTimeRangeTests
    {
        private static List<GazePointData> Points(params double[] timesSec)
            => timesSec.Select(t => new GazePointData { X = 0.5, Y = 0.5, TimeSec = t }).ToList();

        // ---- 入力の読み取り ----

        [Theory]
        [InlineData("90", 90)]        // 単位なしは秒
        [InlineData("1.5", 1.5)]
        [InlineData("90s", 90)]
        [InlineData("1.5m", 90)]
        [InlineData("1h", 3600)]
        [InlineData("1:30", 90)]      // 分:秒
        [InlineData("0:05", 5)]
        [InlineData("1:05:30", 3930)] // 時:分:秒
        [InlineData("３０", 30)]      // 全角
        [InlineData("1分30秒", 90)]
        [InlineData("5分 10", 310)]   // 単位を書き切らない続け書き。最後の数は秒として読む
        public void TryParseSeconds_WhenReadable_ReturnsSeconds(string input, double expected)
        {
            Assert.True(AnalysisTimeRange.TryParseSeconds(input, out double? sec));
            Assert.Equal(expected, sec!.Value, 6);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public void TryParseSeconds_WhenBlank_MeansNoLimit(string? input)
        {
            Assert.True(AnalysisTimeRange.TryParseSeconds(input, out double? sec));
            Assert.Null(sec);
        }

        [Theory]
        [InlineData("あ")]
        [InlineData("-5")]
        [InlineData("1:70")]     // 秒が60以上は打ち間違い
        [InlineData("1:2:3:4")]
        [InlineData("m30")]      // 単位から始まっていて数が無い
        [InlineData("5x")]       // 知らない単位
        public void TryParseSeconds_WhenUnreadable_SaysSo(string input)
        {
            Assert.False(AnalysisTimeRange.TryParseSeconds(input, out double? sec));
            Assert.Null(sec);
        }

        // ---- 範囲の成立 ----

        [Fact]
        public void TryCreate_WhenStartIsAtOrAfterEnd_Refuses()
        {
            Assert.False(AnalysisTimeRange.TryCreate(30, 30, out _));
            Assert.False(AnalysisTimeRange.TryCreate(40, 30, out _));
        }

        [Fact]
        public void TryCreate_WhenOnlyOneEndGiven_IsAccepted()
        {
            Assert.True(AnalysisTimeRange.TryCreate(10, null, out AnalysisTimeRange from));
            Assert.Equal(10, from.StartSec);
            Assert.Null(from.EndSec);

            Assert.True(AnalysisTimeRange.TryCreate(null, 10, out AnalysisTimeRange to));
            Assert.Null(to.StartSec);
            Assert.Equal(10, to.EndSec);
        }

        [Fact]
        public void TryCreate_WhenNothingGiven_IsTheWholeRecording()
        {
            Assert.True(AnalysisTimeRange.TryCreate(null, null, out AnalysisTimeRange range));
            Assert.True(range.IsFull);
        }

        // ---- 切り出し ----

        [Fact]
        public void Trim_KeepsBothEnds()
        {
            AnalysisTimeRange.TryCreate(1, 3, out AnalysisTimeRange range);
            var trimmed = range.Trim(Points(0, 1, 2, 3, 4));

            Assert.Equal(new[] { 1.0, 2.0, 3.0 }, trimmed.Select(p => p.TimeSec));
        }

        [Fact]
        public void Trim_CountsFromTheFirstSampleOfThatFile()
        {
            // 記録の時刻が0から始まらない(最初の数行が無効で切り捨てられた)ファイルでも、
            // 「先頭から10秒」は先頭の点から数えた10秒であること。
            AnalysisTimeRange.TryCreate(null, 10, out AnalysisTimeRange range);
            var trimmed = range.Trim(Points(100, 105, 110, 115));

            Assert.Equal(new[] { 100.0, 105.0, 110.0 }, trimmed.Select(p => p.TimeSec));
        }

        [Fact]
        public void Trim_WhenRangeMissesEverything_ReturnsEmptyInsteadOfFallingBackToAll()
        {
            AnalysisTimeRange.TryCreate(60, 90, out AnalysisTimeRange range);
            Assert.Empty(range.Trim(Points(0, 1, 2)));
        }

        [Fact]
        public void Trim_WhenFull_ReturnsEverything()
        {
            var pts = Points(0, 1, 2);
            Assert.Equal(3, AnalysisTimeRange.Full.Trim(pts).Count);
        }

        [Fact]
        public void Trim_DoesNotChangeTheOriginalList()
        {
            var pts = Points(0, 1, 2, 3);
            AnalysisTimeRange.TryCreate(1, 2, out AnalysisTimeRange range);
            range.Trim(pts);

            Assert.Equal(4, pts.Count);
        }

        // ---- 表示 ----

        [Fact]
        public void Describe_ShowsBothEnds()
        {
            AnalysisTimeRange.TryCreate(5, 90, out AnalysisTimeRange range);
            Assert.Equal("5秒～1分30秒", range.Describe());

            AnalysisTimeRange.TryCreate(5, null, out AnalysisTimeRange openEnd);
            Assert.Equal("5秒～末尾", openEnd.Describe());

            AnalysisTimeRange.TryCreate(null, 5, out AnalysisTimeRange openStart);
            Assert.Equal("先頭～5秒", openStart.Describe());

            Assert.Equal("全体", AnalysisTimeRange.Full.Describe());
        }
    }
}
