using System;
using System.IO;
using TobiiEyetrackerAnalysis.Acquisition;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 計測データの移動の検証。データを失うのが一番まずい失敗なので、
    /// 「移せなかったときに元が残っている」ことを重点的に確かめる。
    /// </summary>
    public class SafeFileMoveTests : IDisposable
    {
        private readonly string _dir;

        public SafeFileMoveTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "move_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        private string Write(string name, string content)
        {
            string path = Path.Combine(_dir, name);
            File.WriteAllText(path, content);
            return path;
        }

        [Fact]
        public void TryMove_MovesTheFileAndRemovesTheOriginal()
        {
            string source = Write("a.txt", "視線データ");
            string target = Path.Combine(_dir, "moved.txt");

            FileMoveResult r = SafeFileMove.TryMove(source, target);

            Assert.True(r.Moved);
            Assert.Null(r.Error);
            Assert.False(File.Exists(source));
            Assert.Equal("視線データ", File.ReadAllText(target));
        }

        /// <summary>中身が大きくても、全部コピーされてから元が消えること。</summary>
        [Fact]
        public void TryMove_PreservesTheWholeContent()
        {
            var bytes = new byte[3 * 1024 * 1024];
            new Random(42).NextBytes(bytes);
            string source = Path.Combine(_dir, "big.mkv");
            File.WriteAllBytes(source, bytes);
            string target = Path.Combine(_dir, "moved.mkv");

            Assert.True(SafeFileMove.TryMove(source, target).Moved);
            Assert.Equal(bytes, File.ReadAllBytes(target));
        }

        /// <summary>同じ名前が先にあれば置き換えること。</summary>
        [Fact]
        public void TryMove_ReplacesAnExistingTarget()
        {
            string source = Write("a.txt", "新しい");
            string target = Write("b.txt", "古い");

            Assert.True(SafeFileMove.TryMove(source, target).Moved);
            Assert.Equal("新しい", File.ReadAllText(target));
        }

        /// <summary>
        /// 元が開かれたままだと移せないこと。そして**元が残っている**こと。
        /// 停止直後は eyeTrack.exe や ffmpeg がまだ開いていることがある。
        /// </summary>
        [Fact]
        public void TryMove_WhenSourceIsLocked_FailsAndKeepsTheOriginal()
        {
            string source = Write("locked.txt", "大事なデータ");
            string target = Path.Combine(_dir, "moved.txt");

            using (var hold = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                FileMoveResult r = SafeFileMove.TryMove(
                    source, target, attempts: 2, waitBetweenAttempts: TimeSpan.FromMilliseconds(1));

                Assert.False(r.Moved);
                Assert.NotNull(r.Error);
                Assert.Contains("元を残", r.Error);
            }

            Assert.True(File.Exists(source));
            Assert.Equal("大事なデータ", File.ReadAllText(source));
        }

        /// <summary>移す先のフォルダが無ければ失敗し、元が残ること。</summary>
        [Fact]
        public void TryMove_WhenTargetFolderIsMissing_FailsAndKeepsTheOriginal()
        {
            string source = Write("a.txt", "大事なデータ");
            string target = Path.Combine(_dir, "no_such_dir", "moved.txt");

            FileMoveResult r = SafeFileMove.TryMove(
                source, target, attempts: 1, waitBetweenAttempts: TimeSpan.FromMilliseconds(1));

            Assert.False(r.Moved);
            Assert.True(File.Exists(source));
            Assert.Equal("大事なデータ", File.ReadAllText(source));
        }

        [Fact]
        public void TryMove_WhenSourceIsMissing_Fails()
        {
            FileMoveResult r = SafeFileMove.TryMove(
                Path.Combine(_dir, "nope.txt"), Path.Combine(_dir, "moved.txt"));

            Assert.False(r.Moved);
            Assert.Contains("元のファイルがありません", r.Error);
        }

        [Fact]
        public void TryMove_WithEmptyPaths_Throws()
        {
            Assert.Throws<ArgumentException>(() => SafeFileMove.TryMove("", "x"));
            Assert.Throws<ArgumentException>(() => SafeFileMove.TryMove("x", "  "));
            Assert.Throws<ArgumentOutOfRangeException>(
                () => SafeFileMove.TryMove("x", "y", attempts: 0));
        }

        /// <summary>空のファイルでも移せること(大きさ0同士の一致判定)。</summary>
        [Fact]
        public void TryMove_WithEmptyFile_Succeeds()
        {
            string source = Write("empty.txt", "");
            string target = Path.Combine(_dir, "moved.txt");

            Assert.True(SafeFileMove.TryMove(source, target).Moved);
            Assert.Equal(0, new FileInfo(target).Length);
        }
    }
}
