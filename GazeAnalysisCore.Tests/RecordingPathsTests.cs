using System;
using System.IO;
using TobiiEyetrackerAnalysis.Acquisition;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 出力先の決め方の検証。絶対パスを決め打ちせず、eyeTrack.exe の作業フォルダから
    /// 実行時に求めることを担保する。
    /// </summary>
    public class RecordingPathsTests
    {
        [Fact]
        public void ResolveDataRoot_IsSiblingDataFolderOfWorkingDir()
        {
            string root = RecordingPaths.ResolveDataRoot(@"C:\app\bin\Debug\net10.0-windows");

            Assert.Equal(@"C:\app\bin\Debug\data", root);
        }

        [Fact]
        public void ResolveDataRoot_WithEmptyWorkingDir_Throws()
        {
            Assert.Throws<ArgumentException>(() => RecordingPaths.ResolveDataRoot("   "));
        }

        [Theory]
        [InlineData("20260911_152201", true)]
        [InlineData("20260911_1522", false)]
        [InlineData("gaze_data.txt", false)]
        [InlineData("20260911_152201_old", false)]
        [InlineData("", false)]
        public void IsSessionFolderName_MatchesEyeTrackLayout(string name, bool expected)
        {
            Assert.Equal(expected, RecordingPaths.IsSessionFolderName(name));
        }

        /// <summary>
        /// 日時フォルダは eyeTrack.exe が "c" を受けてから作るので、
        /// 開始前後の差分で特定する。
        /// </summary>
        [Fact]
        public void PickNewSessionFolder_FindsTheFolderCreatedThisSession()
        {
            string? picked = RecordingPaths.PickNewSessionFolder(
                namesBefore: new[] { "20260911_152201" },
                namesAfter: new[] { "20260911_152201", "20261013_090000" });

            Assert.Equal("20261013_090000", picked);
        }

        /// <summary>フォルダが増えていなければ null(呼び出し側で警告する)。</summary>
        [Fact]
        public void PickNewSessionFolder_WhenNothingWasCreated_ReturnsNull()
        {
            Assert.Null(RecordingPaths.PickNewSessionFolder(
                namesBefore: new[] { "20260911_152201" },
                namesAfter: new[] { "20260911_152201" }));
        }

        /// <summary>日時以外の名前のフォルダに引っ張られないこと。</summary>
        [Fact]
        public void PickNewSessionFolder_IgnoresFoldersThatAreNotTimestamps()
        {
            Assert.Null(RecordingPaths.PickNewSessionFolder(
                namesBefore: Array.Empty<string>(),
                namesAfter: new[] { "temp", "backup_20261013" }));
        }

        /// <summary>
        /// 複数増えていた場合(前の計測の取りこぼし等)は、名前が日時なので最も後のものを選ぶ。
        /// </summary>
        [Fact]
        public void PickNewSessionFolder_WithSeveralNewFolders_PicksTheLatest()
        {
            string? picked = RecordingPaths.PickNewSessionFolder(
                namesBefore: Array.Empty<string>(),
                namesAfter: new[] { "20261013_090000", "20261013_091500", "20261013_083000" });

            Assert.Equal("20261013_091500", picked);
        }

        /// <summary>
        /// この機能の出力は、日時フォルダの下のフォルダに入れる
        /// (直下には eyeTrack.exe 側の出力があるため)。
        /// </summary>
        [Fact]
        public void OutputFolder_IsASubfolderOfTheSessionFolder()
        {
            Assert.Equal(@"C:ppin\Debug\data61014_091500\screen_capture",
                         RecordingPaths.OutputFolder(@"C:ppin\Debug\data61014_091500"));
        }

        /// <summary>
        /// eyeTrack.exe が日時フォルダを作らなかったときの退避先は、計測ごとに分かれること。
        /// 固定名にすると、視線が取れない状態で何度も録るたびに同じフォルダへ積み上がり、
        /// どのファイルが同じ計測のものか分からなくなる。
        /// </summary>
        [Fact]
        public void OrphanOutputFolder_IsSeparatePerRun()
        {
            const string dataRoot = @"C:ppin\Debug\data";

            string first = RecordingPaths.OrphanOutputFolder(dataRoot, "20261014_130110");
            string second = RecordingPaths.OrphanOutputFolder(dataRoot, "20261014_130159");

            Assert.NotEqual(first, second);
            Assert.Equal(@"C:ppin\Debug\data\screen_capture_20261014_130110", first);
        }

        /// <summary>
        /// 退避先の名前が、eyeTrack.exe が作る日時フォルダと同じ形にならないこと。
        /// 同じ形だと「今回 eyeTrack.exe が作ったフォルダ」の判定に混ざる。
        /// </summary>
        [Fact]
        public void OrphanOutputFolder_IsNotMistakenForASessionFolder()
        {
            string orphan = RecordingPaths.OrphanOutputFolder(@"C:\data", "20261014_130110");

            Assert.False(RecordingPaths.IsSessionFolderName(Path.GetFileName(orphan)));
            Assert.Null(RecordingPaths.PickNewSessionFolder(
                namesBefore: Array.Empty<string>(),
                namesAfter: new[] { Path.GetFileName(orphan) }));
        }

        [Fact]
        public void FileNames_ShareTheSessionTimestamp()
        {
            const string ts = "20261013_091500";

            Assert.Equal("20261013_091500_screen.mkv", RecordingPaths.VideoFileName(ts));
            Assert.Equal("20261013_091500_recording_log.txt", RecordingPaths.LogFileName(ts));
        }
    }
}
