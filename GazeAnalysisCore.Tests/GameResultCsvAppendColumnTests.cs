using GazeTrainingCore;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>課題の結果の CSV に列を足す(使った較正を残す)。</summary>
    public class GameResultCsvAppendColumnTests
    {
        [Fact]
        public void AddsHeaderAndValueToEveryRow()
        {
            string csv = GameResultCsv.Build(new[] { "a", "b" }, new[] { new[] { "1", "2" }, new[] { "3", "4" } });
            string r = GameResultCsv.AppendColumn(csv, "calibration", "2026-11-14 10:00:00;model=Offset;coef=1 0 0.01 0 1 -0.02");
            Assert.Equal("a,b,calibration\n1,2,2026-11-14 10:00:00;model=Offset;coef=1 0 0.01 0 1 -0.02\n3,4,2026-11-14 10:00:00;model=Offset;coef=1 0 0.01 0 1 -0.02\n", r);
        }

        [Fact]
        public void KeepsQuotedNewlinesAndQuotesValueWithComma()
        {
            string csv = "a,b\n\"x\ny\",2\n";
            string r = GameResultCsv.AppendColumn(csv, "calibration", "none,1");
            Assert.Equal("a,b,calibration\n\"x\ny\",2,\"none,1\"\n", r);
        }

        [Fact]
        public void HandlesCrLfAndMissingFinalNewline()
        {
            Assert.Equal("a,c\r\n1,v", GameResultCsv.AppendColumn("a\r\n1", "c", "v"));
            Assert.Equal("", GameResultCsv.AppendColumn("", "c", "v"));
        }
    }
}
