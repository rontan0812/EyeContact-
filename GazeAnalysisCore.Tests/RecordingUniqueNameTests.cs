using System;
using System.Collections.Generic;
using System.IO;
using TobiiEyetrackerAnalysis.Acquisition;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 同じ名前で録り直したときに前回のデータを失わないことの検証。
    /// 上書きが一番まずい失敗なので、ここは手厚く固める。
    /// </summary>
    public class RecordingUniqueNameTests
    {
        private const string Root = @"D:\研究データ";
        private const string Fallback = @"C:\app\bin\Debug\data";

        private static Func<string, bool> Existing(params string[] paths)
        {
            var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            return set.Contains;
        }

        [Fact]
        public void ResolveUnique_WhenNameIsFree_UsesItAsIs()
        {
            var r = RecordingDestination.ResolveUnique(Root, Fallback, "被験者01", Existing());

            Assert.Equal(@"D:\研究データ\被験者01", r.FolderPath);
            Assert.Equal("被験者01", r.FolderName);
            Assert.False(r.WasRenamed);
        }

        /// <summary>
        /// 既にあれば _2 を付ける。前回のフォルダには一切触らない。
        /// </summary>
        [Fact]
        public void ResolveUnique_WhenNameIsTaken_AppendsTwo()
        {
            var r = RecordingDestination.ResolveUnique(
                Root, Fallback, "被験者01", Existing(@"D:\研究データ\被験者01"));

            Assert.Equal(@"D:\研究データ\被験者01_2", r.FolderPath);
            Assert.Equal("被験者01_2", r.FolderName);
            Assert.True(r.WasRenamed);
        }

        /// <summary>同じ名前で何度も録り直しても、毎回別のフォルダになること。</summary>
        [Fact]
        public void ResolveUnique_KeepsCountingUpWhileNamesAreTaken()
        {
            var taken = new List<string>();
            var exists = (string path) => taken.Contains(path, StringComparer.OrdinalIgnoreCase);

            var names = new List<string>();
            for (int i = 0; i < 4; i++)
            {
                var r = RecordingDestination.ResolveUnique(Root, Fallback, "被験者01", exists);
                names.Add(r.FolderName);
                taken.Add(r.FolderPath);   // 計測して保存した
            }

            Assert.Equal(new[] { "被験者01", "被験者01_2", "被験者01_3", "被験者01_4" }, names);
            Assert.Equal(4, taken.Count);   // どれも別のフォルダ = 前のデータが残る
        }

        /// <summary>間が空いていても、空いている番号を使うこと。</summary>
        [Fact]
        public void ResolveUnique_SkipsOverTakenNumbers()
        {
            var r = RecordingDestination.ResolveUnique(
                Root, Fallback, "被験者01",
                Existing(@"D:\研究データ\被験者01", @"D:\研究データ\被験者01_2"));

            Assert.Equal("被験者01_3", r.FolderName);
        }

        /// <summary>使えない文字を整えた後の名前で衝突を判定すること。</summary>
        [Fact]
        public void ResolveUnique_ChecksTheSanitizedName()
        {
            var r = RecordingDestination.ResolveUnique(
                Root, Fallback, @"被験者01/較正あり", Existing(@"D:\研究データ\被験者01_較正あり"));

            Assert.Equal("被験者01_較正あり_2", r.FolderName);
        }

        [Fact]
        public void ResolveUnique_WithoutSaveRoot_UsesTheFallbackLocation()
        {
            var r = RecordingDestination.ResolveUnique(null, Fallback, "被験者01", Existing());

            Assert.Equal(Path.Combine(Fallback, "被験者01"), r.FolderPath);
        }

        [Fact]
        public void ResolveUnique_WithNullExistsCheck_Throws()
        {
            Assert.Throws<ArgumentNullException>(
                () => RecordingDestination.ResolveUnique(Root, Fallback, "x", null!));
        }

        /// <summary>
        /// 万一 exists が常に true を返しても止まらないこと。
        /// (番号が尽きたら日時を付ける)
        /// </summary>
        [Fact]
        public void ResolveUnique_WhenEverythingLooksTaken_StillReturnsAName()
        {
            var r = RecordingDestination.ResolveUnique(Root, Fallback, "x", _ => true);

            Assert.True(r.WasRenamed);
            Assert.StartsWith("x_", r.FolderName);
        }

        // ---- 次の名前 ----

        /// <summary>保存が済んだら、次の計測のために末尾の数字を1つ進める。</summary>
        [Theory]
        [InlineData("被験者01", "被験者02")]
        [InlineData("被験者1", "被験者2")]
        [InlineData("被験者09", "被験者10")]
        [InlineData("被験者99", "被験者100")]
        [InlineData("subject_007", "subject_008")]
        public void NextName_AdvancesTheTrailingNumberKeepingItsWidth(string name, string expected)
        {
            Assert.Equal(expected, RecordingDestination.NextName(name));
        }

        /// <summary>末尾が数字でなければそのまま。勝手に数字を足さない。</summary>
        [Theory]
        [InlineData("被験者")]
        [InlineData("較正あり")]
        [InlineData("01_被験者")]
        [InlineData("")]
        public void NextName_WithoutTrailingDigits_ReturnsTheSameName(string name)
        {
            Assert.Equal(name, RecordingDestination.NextName(name));
        }

        [Fact]
        public void NextName_WithNull_ReturnsEmpty()
        {
            Assert.Equal("", RecordingDestination.NextName(null));
        }

        /// <summary>同期用ファイルの置き場所。</summary>
        [Fact]
        public void SyncFolder_IsASubfolderOfTheRecording()
        {
            Assert.Equal(@"D:\研究データ\被験者01\_sync",
                         RecordingDestination.SyncFolder(@"D:\研究データ\被験者01"));
            Assert.Equal("_sync", RecordingDestination.SyncFolderName);
        }
    }
}
