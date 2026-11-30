using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using tobiiEyetrackerAnalysis;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 記録中に押したキーを目印にして区間を切る、という流れの検証。
    ///
    /// 記録側(eyeTrack.exe)は視線1サンプルごとに「そのときキーが押されていたか」を
    /// 同じ行に書く。つまり目印の時刻は視線の時刻とそのまま揃うので、別の時計合わせは要らない。
    /// ここで固めたいのは「押しっぱなしを1回と数える」「無効な行で押しても取りこぼさない」
    /// 「押した所から次に押した所までを区間にする」の3点。
    /// </summary>
    public class GazeKeyMarkTests : IDisposable
    {
        private const string Header = "human_time\ttobii_timestamp_us\tx_position\ty_position\tenter_key";

        private readonly string _dir;

        public GazeKeyMarkTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "gaze_key_marks_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* 後片付けの失敗はテスト結果に関係しない */ }
        }

        private string WriteFile(string name, params string[] lines)
        {
            string path = Path.Combine(_dir, name);
            File.WriteAllLines(path, lines);
            return path;
        }

        /// <summary>30ms刻みで n 行作り、key が 1 になる行番号を指定する。</summary>
        private string WriteRows(string name, int rowCount, params int[] keyDownRows)
        {
            var lines = new List<string> { Header };
            for (int i = 0; i < rowCount; i++)
            {
                int key = keyDownRows.Contains(i) ? 1 : 0;
                lines.Add($"{i * 30}\t{1_000_000 + i * 30_000}\t0.5\t0.5\t{key}");
            }

            return WriteFile(name, lines.ToArray());
        }

        [Fact]
        public void Load_ReadsTheKeyColumnName_FromTheHeader()
        {
            var result = GazeDataLoader.Load(WriteRows("name.txt", 10, 5));

            Assert.Equal(new[] { "enter_key" }, result.KeyNames);
            Assert.Single(result.KeyMarks);
            Assert.Equal("enter_key", result.KeyMarks[0].KeyName);
        }

        /// <summary>
        /// 実データでは1回のキー押しが数行〜数十行続く(30ms刻みで押しっぱなしになる)。
        /// 行ごとに数えると「3回押した」が「44回押した」になり、区間が細かく割れてしまう。
        /// </summary>
        [Fact]
        public void Load_CountsAHeldKeyAsOnePress()
        {
            var result = GazeDataLoader.Load(WriteRows("held.txt", 40, 10, 11, 12, 13, 14));

            Assert.Single(result.KeyMarks);
            Assert.Equal(0.30, result.KeyMarks[0].TimeSec, 6);   // 10行目 = 300ms
        }

        [Fact]
        public void Load_CountsEachPressSeparately_WhenTheKeyIsReleasedInBetween()
        {
            var result = GazeDataLoader.Load(WriteRows("twice.txt", 40, 10, 11, 20, 21));

            Assert.Equal(2, result.KeyMarks.Count);
            Assert.Equal(0.30, result.KeyMarks[0].TimeSec, 6);
            Assert.Equal(0.60, result.KeyMarks[1].TimeSec, 6);
        }

        /// <summary>
        /// 視線が外れている(x,y が -1)行でもキーの列は書かれている。
        /// 有効な点だけを見て目印を作ると、まさに「見失ったので押した」ときに取りこぼす。
        /// </summary>
        [Fact]
        public void Load_FindsAPressOnARowWhoseGazeIsInvalid()
        {
            string path = WriteFile("invalid.txt",
                Header,
                "0\t1000000\t0.5\t0.5\t0",
                "30\t1030000\t-1\t-1\t1",       // 視線は無効だがキーは押されている
                "60\t1060000\t0.5\t0.5\t0",
                "90\t1090000\t0.5\t0.5\t0");

            var result = GazeDataLoader.Load(path);

            Assert.Equal(3, result.Points.Count);           // 無効な行は点にならない
            Assert.Single(result.KeyMarks);                 // それでも目印は残る
            Assert.Equal(0.03, result.KeyMarks[0].TimeSec, 6);
        }

        /// <summary>
        /// 目印の時刻は視線と同じ基準(最初の有効サンプル=0秒)。
        /// 基準が違うと、区間がまるごとずれる。
        /// </summary>
        [Fact]
        public void Load_MeasuresMarksFromTheFirstValidSample()
        {
            string path = WriteFile("offset.txt",
                Header,
                "0\t1000000\t-1\t-1\t0",        // 先頭は無効(追跡前)
                "30\t1030000\t-1\t-1\t0",
                "60\t1060000\t0.5\t0.5\t0",     // ここが0秒
                "90\t1090000\t0.5\t0.5\t1",     // 0.03秒
                "120\t1120000\t0.5\t0.5\t0");

            var result = GazeDataLoader.Load(path);

            Assert.Single(result.KeyMarks);
            Assert.Equal(0.03, result.KeyMarks[0].TimeSec, 6);
        }

        /// <summary>最初の有効サンプルより前に押した分は、対応する視線が無いので捨てる。</summary>
        [Fact]
        public void Load_DropsPressesBeforeTheFirstValidSample()
        {
            string path = WriteFile("before.txt",
                Header,
                "0\t1000000\t-1\t-1\t1",        // 追跡が始まる前に押した
                "30\t1030000\t-1\t-1\t0",
                "60\t1060000\t0.5\t0.5\t0",
                "90\t1090000\t0.5\t0.5\t0");

            Assert.Empty(GazeDataLoader.Load(path).KeyMarks);
        }

        [Fact]
        public void Load_WithNoKeyColumn_FindsNoMarks()
        {
            string path = WriteFile("nokey.txt",
                "human_time\ttobii_timestamp_us\tx_position\ty_position",
                "0\t1000000\t0.5\t0.5",
                "30\t1030000\t0.5\t0.5");

            var result = GazeDataLoader.Load(path);

            Assert.Empty(result.KeyNames);
            Assert.Empty(result.KeyMarks);
        }

        /// <summary>見出しが無いデータでも、キーの列があれば「キー1」として拾えること。</summary>
        [Fact]
        public void Load_WithoutAHeader_NamesTheKeyByItsColumn()
        {
            string path = WriteFile("noheader.txt",
                "0\t1000000\t0.5\t0.5\t0",
                "30\t1030000\t0.5\t0.5\t1",
                "60\t1060000\t0.5\t0.5\t0");

            var result = GazeDataLoader.Load(path);

            Assert.Single(result.KeyMarks);
            Assert.Equal("キー1", result.KeyMarks[0].KeyName);
        }

        /// <summary>キーの列が2つ以上あれば、別のキーとして分けて拾えること。</summary>
        [Fact]
        public void Load_ReadsSeveralKeyColumnsSeparately()
        {
            string path = WriteFile("twokeys.txt",
                "human_time\ttobii_timestamp_us\tx_position\ty_position\tenter_key\tspace_key",
                "0\t1000000\t0.5\t0.5\t0\t0",
                "30\t1030000\t0.5\t0.5\t1\t0",
                "60\t1060000\t0.5\t0.5\t0\t0",
                "90\t1090000\t0.5\t0.5\t0\t1");

            var result = GazeDataLoader.Load(path);

            Assert.Equal(new[] { "enter_key", "space_key" }, result.KeyNames);
            Assert.Equal(2, result.KeyMarks.Count);
            Assert.Equal("enter_key", result.KeyMarks[0].KeyName);
            Assert.Equal("space_key", result.KeyMarks[1].KeyName);
        }

        // ---- 目印から範囲を作る ----

        [Fact]
        public void Between_InConsecutiveMode_TurnsNPressesIntoNMinusOneRanges()
        {
            var marks = new List<GazeKeyMark>
            {
                new() { TimeSec = 2, KeyName = "enter_key" },
                new() { TimeSec = 7, KeyName = "enter_key" },
                new() { TimeSec = 11, KeyName = "enter_key" },
            };

            List<AnalysisTimeRange> ranges = GazeKeyRanges.Between(marks, null, KeyRangeMode.Consecutive);

            Assert.Equal(2, ranges.Count);
            Assert.Equal(2, ranges[0].StartSec);
            Assert.Equal(7, ranges[0].EndSec);
            Assert.Equal(7, ranges[1].StartSec);
            Assert.Equal(11, ranges[1].EndSec);
        }

        /// <summary>
        /// 既定は「押して開始・もう一度押して終了」。
        /// 1〜2回目、3〜4回目が区間で、2〜3回目(見る所を移している間)は区間にしないこと。
        /// ここを取り違えると、移動中のサッカードが注視の分散に混ざる。
        /// </summary>
        [Fact]
        public void Between_ByDefault_PairsThePressesAndDropsTheGapBetweenPairs()
        {
            var marks = new List<GazeKeyMark>
            {
                new() { TimeSec = 2, KeyName = "enter_key" },    // 1点目を見はじめる
                new() { TimeSec = 7, KeyName = "enter_key" },    // 1点目を見おわる
                new() { TimeSec = 11, KeyName = "enter_key" },   // 2点目を見はじめる
                new() { TimeSec = 15, KeyName = "enter_key" },   // 2点目を見おわる
            };

            List<AnalysisTimeRange> ranges = GazeKeyRanges.Between(marks);

            Assert.Equal(2, ranges.Count);
            Assert.Equal(2, ranges[0].StartSec);
            Assert.Equal(7, ranges[0].EndSec);
            Assert.Equal(11, ranges[1].StartSec);   // 7〜11秒(移動中)は入らない
            Assert.Equal(15, ranges[1].EndSec);
        }

        /// <summary>閉じ忘れた最後の押しは「そこから末尾まで」にして、取りこぼさないこと。</summary>
        [Fact]
        public void Between_ByDefault_WithAnUnclosedLastPress_RunsToTheEnd()
        {
            var marks = new List<GazeKeyMark>
            {
                new() { TimeSec = 2, KeyName = "enter_key" },
                new() { TimeSec = 7, KeyName = "enter_key" },
                new() { TimeSec = 11, KeyName = "enter_key" },   // 閉じていない
            };

            List<AnalysisTimeRange> ranges = GazeKeyRanges.Between(marks);

            Assert.Equal(2, ranges.Count);
            Assert.Equal(2, ranges[0].StartSec);
            Assert.Equal(7, ranges[0].EndSec);
            Assert.Equal(11, ranges[1].StartSec);
            Assert.Null(ranges[1].EndSec);
        }

        /// <summary>7点を順に見る課題。囲んだ7区間がそのまま7行になること。</summary>
        [Fact]
        public void Between_ByDefault_WithSevenPairs_GivesSevenRanges()
        {
            var marks = new List<GazeKeyMark>();
            for (int i = 0; i < 7; i++)
            {
                marks.Add(new GazeKeyMark { TimeSec = i * 10, KeyName = "enter_key" });
                marks.Add(new GazeKeyMark { TimeSec = i * 10 + 5, KeyName = "enter_key" });
            }

            List<AnalysisTimeRange> ranges = GazeKeyRanges.Between(marks);

            Assert.Equal(7, ranges.Count);
            for (int i = 0; i < 7; i++)
            {
                Assert.Equal(i * 10, ranges[i].StartSec);
                Assert.Equal(i * 10 + 5, ranges[i].EndSec);
            }
        }

        /// <summary>1回しか押していない場合は「そこから末尾まで」。「ここから見てほしい」を取りこぼさない。</summary>
        [Fact]
        public void Between_WithASinglePress_RunsToTheEnd()
        {
            var marks = new List<GazeKeyMark> { new() { TimeSec = 4, KeyName = "enter_key" } };

            List<AnalysisTimeRange> ranges = GazeKeyRanges.Between(marks);

            Assert.Single(ranges);
            Assert.Equal(4, ranges[0].StartSec);
            Assert.Null(ranges[0].EndSec);
        }

        [Fact]
        public void Between_WithNoPress_ReturnsNothing()
        {
            Assert.Empty(GazeKeyRanges.Between(new List<GazeKeyMark>()));
            Assert.Empty(GazeKeyRanges.Between(null));
        }

        /// <summary>
        /// キーを指定すれば、そのキーだけで区間を作ること。
        /// 混ぜると「Enterの次がSpace」のような、意味の違う区間ができてしまう。
        /// </summary>
        [Fact]
        public void Between_WithAKeyName_UsesOnlyThatKey()
        {
            var marks = new List<GazeKeyMark>
            {
                new() { TimeSec = 1, KeyName = "enter_key" },
                new() { TimeSec = 3, KeyName = "space_key" },
                new() { TimeSec = 5, KeyName = "enter_key" },
                new() { TimeSec = 9, KeyName = "space_key" },
            };

            List<AnalysisTimeRange> enter = GazeKeyRanges.Between(marks, "enter_key", KeyRangeMode.Consecutive);

            Assert.Single(enter);
            Assert.Equal(1, enter[0].StartSec);
            Assert.Equal(5, enter[0].EndSec);
        }

        /// <summary>キーを指定しないときも、最初に押したキーだけに揃えること。</summary>
        [Fact]
        public void Between_WithoutAKeyName_SticksToTheFirstKeyPressed()
        {
            var marks = new List<GazeKeyMark>
            {
                new() { TimeSec = 1, KeyName = "enter_key" },
                new() { TimeSec = 3, KeyName = "space_key" },
                new() { TimeSec = 5, KeyName = "enter_key" },
            };

            List<AnalysisTimeRange> ranges = GazeKeyRanges.Between(marks, null, KeyRangeMode.Consecutive);

            Assert.Single(ranges);
            Assert.Equal(1, ranges[0].StartSec);
            Assert.Equal(5, ranges[0].EndSec);
        }

        [Fact]
        public void DisplayName_DropsTheColumnSuffix()
        {
            Assert.Equal("Enter", GazeKeyRanges.DisplayName("enter_key"));
            Assert.Equal("Space", GazeKeyRanges.DisplayName("space_key"));
            Assert.Equal("キー1", GazeKeyRanges.DisplayName("キー1"));
            Assert.Equal("キー", GazeKeyRanges.DisplayName(""));
            Assert.Equal("キー", GazeKeyRanges.DisplayName(null));
        }

        /// <summary>読み込みから区間作りまでを通しで。実データと同じ「押しっぱなし3回」の形。</summary>
        [Fact]
        public void LoadThenBetween_TurnsThreeHeldPressesIntoTwoRanges()
        {
            // 100行(0〜2.97秒)。10〜14行目、40〜44行目、70〜79行目で押しっぱなし。
            var down = new List<int>();
            down.AddRange(new[] { 10, 11, 12, 13, 14 });
            down.AddRange(new[] { 40, 41, 42, 43, 44 });
            down.AddRange(Enumerable.Range(70, 10));

            var result = GazeDataLoader.Load(WriteRows("through.txt", 100, down.ToArray()));

            Assert.Equal(3, result.KeyMarks.Count);

            List<AnalysisTimeRange> ranges = GazeKeyRanges.Between(result.KeyMarks, null, KeyRangeMode.Consecutive);

            Assert.Equal(2, ranges.Count);
            Assert.Equal(0.30, ranges[0].StartSec!.Value, 6);
            Assert.Equal(1.20, ranges[0].EndSec!.Value, 6);
            Assert.Equal(1.20, ranges[1].StartSec!.Value, 6);
            Assert.Equal(2.10, ranges[1].EndSec!.Value, 6);

            // 区間で切った点数が、30ms刻みの行数と合うこと(0.30〜1.20秒 = 31点、両端を含む)。
            Assert.Equal(31, ranges[0].Trim(result.Points).Count);
        }
    }
}
