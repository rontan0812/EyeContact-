using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TobiiEyetrackerAnalysis.Acquisition;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 保存のしかた(1フォルダにまとめる / 種類ごとに分ける)の検証。
    /// どちらでも上書きしないことが要点。
    /// </summary>
    public class RecordingLayoutTests
    {
        private const string Root = @"D:\研究データ";
        private const string Fallback = @"C:\app\bin\Debug\data";

        private static Func<string, bool> Existing(params string[] paths)
        {
            var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            return set.Contains;
        }

        private static RecordingTargets Resolve(
            string name, RecordingLayoutKind layout, params string[] existing) =>
            RecordingLayout.Resolve(Root, Fallback, name, layout, Existing(existing));

        // ---- 1フォルダにまとめる(今までどおり) ----

        [Fact]
        public void Resolve_OneFolder_PutsEveryFileInTheNamedFolder()
        {
            var t = Resolve("池松01", RecordingLayoutKind.OneFolderPerRecording);

            Assert.Equal(@"D:\研究データ\池松01\gaze_data.txt", t.PathFor(RecordingFileKind.GazeData));
            Assert.Equal(@"D:\研究データ\池松01\screen_recording.mp4", t.PathFor(RecordingFileKind.EyeTrackVideo));
            Assert.Equal(@"D:\研究データ\池松01\screen.mkv", t.PathFor(RecordingFileKind.ScreenVideo));
            Assert.Equal(@"D:\研究データ\池松01\recording_log.txt", t.PathFor(RecordingFileKind.Log));
            Assert.Equal(@"D:\研究データ\池松01", t.DisplayFolder);
            Assert.False(t.WasRenamed);
        }

        [Fact]
        public void Resolve_OneFolder_WhenFolderIsTaken_AppendsNumber()
        {
            var t = Resolve("池松01", RecordingLayoutKind.OneFolderPerRecording, @"D:\研究データ\池松01");

            Assert.Equal("池松01_2", t.Name);
            Assert.True(t.WasRenamed);
            Assert.Equal(@"D:\研究データ\池松01_2\gaze_data.txt", t.PathFor(RecordingFileKind.GazeData));
        }

        // ---- 種類ごとに分ける(新しいやり方) ----

        /// <summary>
        /// 種類ごとのフォルダに、指定した名前をファイル名にして入れること。
        /// フォルダ名は1フォルダのときのファイル名から拡張子を取ったもの。
        /// </summary>
        [Fact]
        public void Resolve_Split_UsesOneFolderPerKindAndTheNameAsFileName()
        {
            var t = Resolve("池松01", RecordingLayoutKind.SplitByFileKind);

            Assert.Equal(@"D:\研究データ\gaze_data\池松01.txt", t.PathFor(RecordingFileKind.GazeData));
            Assert.Equal(@"D:\研究データ\screen_recording\池松01.mp4", t.PathFor(RecordingFileKind.EyeTrackVideo));
            Assert.Equal(@"D:\研究データ\screen\池松01.mkv", t.PathFor(RecordingFileKind.ScreenVideo));
            Assert.Equal(@"D:\研究データ\recording_log\池松01.txt", t.PathFor(RecordingFileKind.Log));
            Assert.Equal(Root, t.DisplayFolder);
        }

        /// <summary>
        /// 同じ名前で録り直しても、前のファイルを上書きしないこと。
        /// </summary>
        [Fact]
        public void Resolve_Split_WhenAFileIsTaken_AppendsNumber()
        {
            var t = Resolve("池松01", RecordingLayoutKind.SplitByFileKind,
                            @"D:\研究データ\gaze_data\池松01.txt");

            Assert.Equal("池松01_2", t.Name);
            Assert.True(t.WasRenamed);
            Assert.Equal(@"D:\研究データ\gaze_data\池松01_2.txt", t.PathFor(RecordingFileKind.GazeData));
        }

        /// <summary>
        /// 4種類のうち**どれか1つ**でも使われていたら、全部まとめて名前を変えること。
        /// 片方だけ番号が付くと、同じ計測のファイルが別の名前に散らばる。
        /// </summary>
        [Theory]
        [InlineData(@"D:\研究データ\gaze_data\池松01.txt")]
        [InlineData(@"D:\研究データ\screen_recording\池松01.mp4")]
        [InlineData(@"D:\研究データ\screen\池松01.mkv")]
        [InlineData(@"D:\研究データ\recording_log\池松01.txt")]
        public void Resolve_Split_RenamesEveryKindTogether(string taken)
        {
            var t = Resolve("池松01", RecordingLayoutKind.SplitByFileKind, taken);

            Assert.Equal("池松01_2", t.Name);
            // 4種類すべてが同じ名前になっている
            foreach (RecordingFileKind kind in RecordingLayout.AllKinds)
                Assert.Equal("池松01_2", Path.GetFileNameWithoutExtension(t.PathFor(kind)));
        }

        /// <summary>同じ名前で続けて録っても、毎回別のファイルになること。</summary>
        [Fact]
        public void Resolve_Split_KeepsCountingUp()
        {
            var taken = new List<string>();
            var exists = (string p) => taken.Contains(p, StringComparer.OrdinalIgnoreCase);

            var names = new List<string>();
            for (int i = 0; i < 3; i++)
            {
                var t = RecordingLayout.Resolve(Root, Fallback, "池松01",
                                                RecordingLayoutKind.SplitByFileKind, exists);
                names.Add(t.Name);
                taken.AddRange(t.Paths.Values);   // 保存した
            }

            Assert.Equal(new[] { "池松01", "池松01_2", "池松01_3" }, names);
        }

        // ---- 共通 ----

        [Theory]
        [InlineData(RecordingLayoutKind.OneFolderPerRecording)]
        [InlineData(RecordingLayoutKind.SplitByFileKind)]
        public void Resolve_WithoutSaveRoot_UsesTheFallback(RecordingLayoutKind layout)
        {
            var t = RecordingLayout.Resolve(null, Fallback, "池松01", layout, Existing());

            Assert.StartsWith(Fallback, t.PathFor(RecordingFileKind.GazeData));
        }

        [Fact]
        public void Resolve_SanitizesTheName()
        {
            var t = Resolve(@"池松01/較正あり", RecordingLayoutKind.SplitByFileKind);

            Assert.Equal("池松01_較正あり", t.Name);
        }

        [Fact]
        public void Resolve_WithNullExistsCheck_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => RecordingLayout.Resolve(
                Root, Fallback, "x", RecordingLayoutKind.SplitByFileKind, null!));
        }

        /// <summary>フォルダ名と拡張子が、1フォルダのときのファイル名と対応していること。</summary>
        [Theory]
        [InlineData(RecordingFileKind.GazeData, "gaze_data.txt", "gaze_data", ".txt")]
        [InlineData(RecordingFileKind.EyeTrackVideo, "screen_recording.mp4", "screen_recording", ".mp4")]
        [InlineData(RecordingFileKind.ScreenVideo, "screen.mkv", "screen", ".mkv")]
        [InlineData(RecordingFileKind.Log, "recording_log.txt", "recording_log", ".txt")]
        public void FileNameFolderAndExtension_AreConsistent(
            RecordingFileKind kind, string fileName, string folder, string ext)
        {
            Assert.Equal(fileName, RecordingLayout.FileNameFor(kind));
            Assert.Equal(folder, RecordingLayout.FolderNameFor(kind));
            Assert.Equal(ext, RecordingLayout.ExtensionFor(kind));
        }

        /// <summary>eyeTrack.exe が書く2ファイルを種類に対応付けられること。</summary>
        [Fact]
        public void KindOfEyeTrackFile_RecognisesWhatEyeTrackWrites()
        {
            Assert.Equal(RecordingFileKind.GazeData, RecordingLayout.KindOfEyeTrackFile("gaze_data.txt"));
            Assert.Equal(RecordingFileKind.EyeTrackVideo, RecordingLayout.KindOfEyeTrackFile("screen_recording.mp4"));
            Assert.Null(RecordingLayout.KindOfEyeTrackFile("index.txt"));
        }

        [Fact]
        public void Describe_ShowsWhereFilesWillGo()
        {
            string one = RecordingLayout.Describe(Resolve("池松01", RecordingLayoutKind.OneFolderPerRecording));
            string split = RecordingLayout.Describe(Resolve("池松01", RecordingLayoutKind.SplitByFileKind));

            Assert.Contains(@"D:\研究データ\池松01", one);
            Assert.Contains("種類ごと", split);
            Assert.Contains("池松01", split);
        }
    }
}
