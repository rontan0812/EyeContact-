using System.Collections.Generic;
using tobiiEyetrackerAnalysis;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 解析する時間範囲を複数まとめて指定する場合の検証。
    ///
    /// 7点を順に注視する課題では、1つの記録の中に見たい所がいくつもある。
    /// 1つの入力欄に「0-3, 5-8, 10-13」と並べて書き、範囲ごとに分けて集計したい。
    /// ここで固めたいのは「並べて読めること」「読めない書き方を黙って通さないこと」
    /// 「まとめて1枚に描くときに同じ点を二重に数えないこと」。
    /// </summary>
    public class AnalysisTimeRangeListTests
    {
        private static List<AnalysisTimeRange> Parse(string text)
        {
            Assert.True(AnalysisTimeRange.TryParseList(text, out List<AnalysisTimeRange> ranges, out string? error), error);
            return ranges;
        }

        private static string? ErrorOf(string text)
        {
            Assert.False(AnalysisTimeRange.TryParseList(text, out _, out string? error));
            Assert.False(string.IsNullOrWhiteSpace(error), "読めない理由が空だと、画面に何も出せない");
            return error;
        }

        [Fact]
        public void TryParseList_WithOneRange_ReadsIt()
        {
            List<AnalysisTimeRange> ranges = Parse("0-3");

            Assert.Single(ranges);
            Assert.Equal(0, ranges[0].StartSec);
            Assert.Equal(3, ranges[0].EndSec);
        }

        [Fact]
        public void TryParseList_WithSeveralRanges_KeepsThemInOrderAsWritten()
        {
            List<AnalysisTimeRange> ranges = Parse("0-3, 5-8, 10-13");

            Assert.Equal(3, ranges.Count);
            Assert.Equal(0, ranges[0].StartSec);
            Assert.Equal(5, ranges[1].StartSec);
            Assert.Equal(10, ranges[2].StartSec);
            Assert.Equal(13, ranges[2].EndSec);
        }

        /// <summary>打ち方は揺れる。全角の区切りや「〜」でも同じに読めること。</summary>
        [Theory]
        [InlineData("0-3、5-8")]
        [InlineData("0〜3, 5〜8")]
        [InlineData("０-３，５-８")]
        [InlineData("0-3;5-8")]
        [InlineData("0 - 3 , 5 - 8")]
        public void TryParseList_AcceptsTheUsualWaysOfWritingIt(string text)
        {
            List<AnalysisTimeRange> ranges = Parse(text);

            Assert.Equal(2, ranges.Count);
            Assert.Equal(0, ranges[0].StartSec);
            Assert.Equal(3, ranges[0].EndSec);
            Assert.Equal(5, ranges[1].StartSec);
            Assert.Equal(8, ranges[1].EndSec);
        }

        /// <summary>改行で並べても読めること(他から貼り付けたときのため)。</summary>
        [Fact]
        public void TryParseList_AcceptsOnePerLine()
        {
            List<AnalysisTimeRange> ranges = Parse("0-3\n5-8\n");

            Assert.Equal(2, ranges.Count);
        }

        /// <summary>時計表記の「:」を範囲の区切りと取り違えないこと。</summary>
        [Fact]
        public void TryParseList_KeepsClockFormatIntact()
        {
            List<AnalysisTimeRange> ranges = Parse("1:30-2:00, 2:30-3:00");

            Assert.Equal(2, ranges.Count);
            Assert.Equal(90, ranges[0].StartSec);
            Assert.Equal(120, ranges[0].EndSec);
            Assert.Equal(150, ranges[1].StartSec);
            Assert.Equal(180, ranges[1].EndSec);
        }

        [Fact]
        public void TryParseList_WithAnOpenEnd_LeavesThatSideUnset()
        {
            List<AnalysisTimeRange> ranges = Parse("-3, 10-");

            Assert.Equal(2, ranges.Count);
            Assert.Null(ranges[0].StartSec);
            Assert.Equal(3, ranges[0].EndSec);
            Assert.Equal(10, ranges[1].StartSec);
            Assert.Null(ranges[1].EndSec);
        }

        /// <summary>空欄は「全体1つ」。呼び出し側が空の一覧を気にせず使えるように。</summary>
        [Fact]
        public void TryParseList_WhenEmpty_ReturnsTheWholeFile()
        {
            Assert.True(AnalysisTimeRange.IsWholeFile(Parse("")));
            Assert.True(AnalysisTimeRange.IsWholeFile(Parse("   ")));
            Assert.True(AnalysisTimeRange.IsWholeFile(Parse(null!)));
        }

        /// <summary>
        /// 区切りの無い書き方を黙って通さないこと。
        /// 通すと「5」を5秒からとも5秒までとも取れ、絞ったつもりの数字を読んでしまう。
        /// </summary>
        [Fact]
        public void TryParseList_WithoutASeparator_SaysSo()
        {
            Assert.Contains("0-3", ErrorOf("5"));
        }

        [Fact]
        public void TryParseList_WithTooManySeparators_SaysSo()
        {
            Assert.Contains("多すぎ", ErrorOf("0-3-5"));
        }

        [Fact]
        public void TryParseList_WhenStartIsAfterEnd_SaysSo()
        {
            Assert.Contains("3-1", ErrorOf("3-1"));
        }

        /// <summary>1つでも読めなければ、全部を採らないこと(半分だけ効いた範囲は分からない)。</summary>
        [Fact]
        public void TryParseList_WhenOneItemIsBad_RejectsTheWholeInput()
        {
            Assert.False(AnalysisTimeRange.TryParseList("0-3, あ-5", out _, out string? error));
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        [Fact]
        public void Describe_ListsEveryRange()
        {
            Assert.Equal("全体", AnalysisTimeRange.Describe(Parse("")));
            Assert.Equal("0秒～3秒、5秒～8秒", AnalysisTimeRange.Describe(Parse("0-3, 5-8")));
        }

        // ---- まとめて切り出す ----

        private static List<GazePointData> Points(int count, double intervalSec = 1)
        {
            var pts = new List<GazePointData>();
            for (int i = 0; i < count; i++)
                pts.Add(new GazePointData { X = 0.5, Y = 0.5, TimeSec = i * intervalSec });
            return pts;
        }

        [Fact]
        public void TrimToAny_KeepsThePointsInsideAnyRange()
        {
            List<GazePointData> pts = Points(20);   // 0〜19秒(1秒刻み)

            List<GazePointData> kept = AnalysisTimeRange.TrimToAny(Parse("0-3, 10-12"), pts);

            Assert.Equal(new double[] { 0, 1, 2, 3, 10, 11, 12 }, kept.ConvertAll(p => p.TimeSec));
        }

        /// <summary>範囲が重なっていても、同じ点を二重に数えないこと(ヒートマップが濃くなってしまう)。</summary>
        [Fact]
        public void TrimToAny_WithOverlappingRanges_KeepsEachPointOnce()
        {
            List<GazePointData> pts = Points(10);

            List<GazePointData> kept = AnalysisTimeRange.TrimToAny(Parse("0-5, 3-8"), pts);

            Assert.Equal(new double[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 }, kept.ConvertAll(p => p.TimeSec));
        }

        /// <summary>基準は点列の先頭。記録の開始時刻が被験者ごとに違っても同じ所を見ること。</summary>
        [Fact]
        public void TrimToAny_CountsFromTheFirstPoint()
        {
            var pts = new List<GazePointData>();
            for (int i = 0; i < 20; i++) pts.Add(new GazePointData { X = 0.5, Y = 0.5, TimeSec = 100 + i });

            List<GazePointData> kept = AnalysisTimeRange.TrimToAny(Parse("0-2, 5-6"), pts);

            Assert.Equal(new double[] { 100, 101, 102, 105, 106 }, kept.ConvertAll(p => p.TimeSec));
        }

        [Fact]
        public void TrimToAny_WhenNotFiltering_ReturnsEverything()
        {
            List<GazePointData> pts = Points(5);

            Assert.Equal(5, AnalysisTimeRange.TrimToAny(Parse(""), pts).Count);
            Assert.Equal(5, AnalysisTimeRange.TrimToAny(null, pts).Count);
            Assert.Equal(5, AnalysisTimeRange.TrimToAny(new List<AnalysisTimeRange>(), pts).Count);
        }

        /// <summary>範囲を1つだけ指定したときは、これまでの Trim と同じ結果になること。</summary>
        [Fact]
        public void TrimToAny_WithOneRange_MatchesTrim()
        {
            List<GazePointData> pts = Points(20);
            List<AnalysisTimeRange> ranges = Parse("2-8");

            Assert.Equal(
                ranges[0].Trim(pts).ConvertAll(p => p.TimeSec),
                AnalysisTimeRange.TrimToAny(ranges, pts).ConvertAll(p => p.TimeSec));
        }
    }
}
