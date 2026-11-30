using System;
using System.IO;
using tobiiEyetrackerAnalysis;
using Xunit;

namespace GazeAnalysisCore.Tests
{
    /// <summary>
    /// 読み込み時の時間軸の検証。
    ///
    /// 機器の時計(2列目)は記録の出だしで跳ぶ実データがある(記録10秒のファイルで
    /// 384,795秒と出た)。時間軸は記録長・固視時間・滞在時間・時間範囲の指定すべてに
    /// 効くため、一定間隔で刻まれる記録側の時刻(1列目)を使うことを固める。
    /// </summary>
    public class GazeTimeSourceTests : IDisposable
    {
        private readonly string _dir;

        public GazeTimeSourceTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "gaze_time_source_" + Guid.NewGuid().ToString("N"));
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

        [Fact]
        public void Load_WhenDeviceClockJumps_UsesTheRecorderClock()
        {
            // 実データと同じ形: 30ms刻みの1列目に対し、2列目が隣の行で5.8秒跳ぶ。
            string path = WriteFile("jump.txt",
                "human_time\ttobii_timestamp_us\tx_position\ty_position\tenter_key",
                "0\t384756180794\t0.5\t0.5\t0",
                "30\t384761980900\t0.5\t0.5\t0",   // 2列目は +5.8 秒
                "60\t384766783889\t0.5\t0.5\t0",
                "90\t384766813889\t0.5\t0.5\t0");

            var result = GazeDataLoader.Load(path);

            Assert.Equal(GazeTimeSource.RecorderClock, result.TimeSource);
            Assert.Equal(0.09, result.DurationSec, 6);          // 1列目どおり90ms
            Assert.Equal(0.03, result.MedianIntervalSec, 6);
        }

        [Fact]
        public void Load_WhenRecorderClockIsMissing_FallsBackToTheDeviceClock()
        {
            string path = WriteFile("no_human.txt",
                "human_time\ttobii_timestamp_us\tx_position\ty_position\tenter_key",
                "-\t1000000\t0.5\t0.5\t0",
                "-\t1030000\t0.5\t0.5\t0",
                "-\t1060000\t0.5\t0.5\t0");

            var result = GazeDataLoader.Load(path);

            Assert.Equal(GazeTimeSource.DeviceClock, result.TimeSource);
            Assert.Equal(0.06, result.DurationSec, 6);
        }

        [Fact]
        public void Load_WhenRecorderClockGoesBackwards_FallsBackToTheDeviceClock()
        {
            // 1列目が逆行しているなら時刻として当てにならない。
            string path = WriteFile("backwards.txt",
                "human_time\ttobii_timestamp_us\tx_position\ty_position\tenter_key",
                "0\t1000000\t0.5\t0.5\t0",
                "300\t1030000\t0.5\t0.5\t0",
                "60\t1060000\t0.5\t0.5\t0");

            var result = GazeDataLoader.Load(path);

            Assert.Equal(GazeTimeSource.DeviceClock, result.TimeSource);
            Assert.Equal(0.06, result.DurationSec, 6);
        }

        [Fact]
        public void Load_WhenBothColumnsHoldTheSameSeconds_IsUnchanged()
        {
            // Glasses 3 の取り込みは1列目・2列目に同じ秒を書く。挙動が変わらないこと。
            string path = WriteFile("g3.txt",
                "10.000000\t10.000000\t0.5\t0.5\t0",
                "10.020000\t10.020000\t0.5\t0.5\t0",
                "10.040000\t10.040000\t0.5\t0.5\t0");

            var result = GazeDataLoader.Load(path);

            Assert.Equal(GazeTimeSource.RecorderClock, result.TimeSource);
            Assert.Equal(0.04, result.DurationSec, 6);
            Assert.Equal(0.02, result.MedianIntervalSec, 6);
        }

        [Fact]
        public void Load_WhenInvalidRowsAreDropped_TimeStillComesFromTheKeptRows()
        {
            // 無効行(-1)は捨てる。残った行の時刻がそのまま使われること。
            string path = WriteFile("with_invalid.txt",
                "human_time\ttobii_timestamp_us\tx_position\ty_position\tenter_key",
                "0\t-1\t-1\t-1\t0",
                "30\t1000000\t0.5\t0.5\t0",
                "60\t-1\t-1\t-1\t0",
                "90\t1060000\t0.5\t0.5\t0");

            var result = GazeDataLoader.Load(path);

            Assert.Equal(2, result.Points.Count);
            Assert.Equal(GazeTimeSource.RecorderClock, result.TimeSource);
            Assert.Equal(0.06, result.DurationSec, 6);   // 30ms の行と 90ms の行
        }
    }
}
