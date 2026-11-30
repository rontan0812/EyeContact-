using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using TobiiEyetrackerAnalysis.Acquisition;

namespace EyeContact
{
    /// <summary>
    /// Eye Tracker 5 の視線の記録(計測)。旧システムと同じく、同梱の eyeTrack.exe に UDP で "c"(始める)・"s"(止める)を送り、
    /// eyeTrack.exe が "..\data\日時\" に書いた視線データ(gaze_data.txt)を、計測のフォルダへ移す。
    /// 画面録画は使わない(eyeTrack.exe が書く screen_recording.mp4 は残さない。仕様書「画面録画: 消す」)。
    /// </summary>
    public sealed class EyeTrackRecorder
    {
        public static EyeTrackRecorder Shared { get; } = new();

        private const string ExeName = "eyeTrack.exe";
        private const int ControlPort = 1234;

        private Process? _process;
        private IReadOnlyList<string> _foldersBefore = Array.Empty<string>();

        /// <summary>eyeTrack.exe が動いているか。</summary>
        public bool IsRunning
        {
            get
            {
                try { return _process != null && !_process.HasExited; }
                catch (Exception) { return false; }
            }
        }

        /// <summary>記録中か。</summary>
        public bool IsRecording { get; private set; }

        private static string DataRoot => RecordingPaths.ResolveDataRoot(AppContext.BaseDirectory);

        /// <summary>eyeTrack.exe を起動する(動いていれば何もしない)。うまくいけば null、だめなら理由。</summary>
        public string? EnsureStarted()
        {
            if (IsRunning) return null;
            string exe = Path.Combine(AppContext.BaseDirectory, ExeName);
            if (!File.Exists(exe))
                return $"{ExeName} が見つかりません({exe})。\nEye Tracker 5 の記録プログラム(eyeTrack.exe と tobii_stream_engine.dll)を、アプリと同じフォルダに置いてください。";
            try
            {
                _process = Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = AppContext.BaseDirectory,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardInput = true,
                });
                if (_process != null) ChildProcessTracker.AddProcess(_process);
                // Eye Tracker 5 がつながっていないと、eyeTrack.exe は初期化ですぐ終わる。
                if (_process == null || _process.WaitForExit(1200))
                    return "eyeTrack.exe がすぐ終わりました。Eye Tracker 5 の USB と Tobii Experience を確かめてください。";
                return null;
            }
            catch (Exception ex)
            {
                return $"eyeTrack.exe を起動できませんでした: {ex.Message}";
            }
        }

        /// <summary>記録を始める。うまくいけば null、だめなら理由。</summary>
        public string? Begin()
        {
            string? err = EnsureStarted();
            if (err != null) return err;
            try
            {
                Directory.CreateDirectory(DataRoot);
                _foldersBefore = RecordingPaths.ListSessionFolderNames(DataRoot);
                Send("c");
                IsRecording = true;
                return null;
            }
            catch (Exception ex)
            {
                return $"記録を始められませんでした: {ex.Message}";
            }
        }

        /// <summary>
        /// 記録を止め、視線データを targets の場所へ移す。移せた視線データのパス(無ければ null)を返す。
        /// 何をしたかは report に足す。
        /// </summary>
        public async Task<string?> EndAsync(RecordingTargets targets, StringBuilder report)
        {
            if (!IsRecording) return null;
            IsRecording = false;
            try { Send("s"); }
            catch (Exception ex) { report.AppendLine($"⚠ 止める合図を送れませんでした: {ex.Message}"); }

            // eyeTrack.exe がファイルを書き終えるのを少し待つ。
            string? session = null;
            for (int i = 0; i < 20 && session == null; i++)
            {
                await Task.Delay(250);
                session = RecordingPaths.PickNewSessionFolder(_foldersBefore, RecordingPaths.ListSessionFolderNames(DataRoot));
            }
            if (session == null)
            {
                report.AppendLine("⚠ 視線データが保存されていません(eyeTrack.exe が記録していない可能性があります)。");
                return null;
            }
            await Task.Delay(500);

            string folder = Path.Combine(DataRoot, session);
            string gazeTarget = targets.PathFor(RecordingFileKind.GazeData);
            string? moved = null;
            foreach (string source in Directory.GetFiles(folder))
            {
                string name = Path.GetFileName(source);
                RecordingFileKind? kind = RecordingLayout.KindOfEyeTrackFile(name);
                if (kind == RecordingFileKind.EyeTrackVideo)
                {
                    // 画面録画は残さない(患者さんが映ることもあるため)。
                    TryDelete(source);
                    continue;
                }
                string target = kind == RecordingFileKind.GazeData ? gazeTarget : Path.Combine(targets.DisplayFolder, name);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                FileMoveResult r = await MoveWithRetryAsync(source, target);
                if (!r.Moved)
                {
                    report.AppendLine($"⚠ {name} を移せませんでした: {r.Error}({source} に残してあります)");
                    continue;
                }
                if (kind == RecordingFileKind.GazeData) moved = target;
            }
            try
            {
                if (Directory.GetFileSystemEntries(folder).Length == 0) Directory.Delete(folder);
            }
            catch (Exception) { }
            if (moved == null) report.AppendLine("⚠ 視線データ(gaze_data.txt)がありませんでした。");
            return moved;
        }

        /// <summary>ファイルを移す(書き終わっていないと失敗することがあるので、少し待って何回か試す)。</summary>
        private static async Task<FileMoveResult> MoveWithRetryAsync(string source, string target)
        {
            FileMoveResult r = SafeFileMove.TryMove(source, target);
            for (int i = 0; i < 8 && !r.Moved; i++)
            {
                await Task.Delay(500);
                r = SafeFileMove.TryMove(source, target);
            }
            return r;
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch (Exception) { }
        }

        private static void Send(string command)
        {
            using var udp = new UdpClient();
            byte[] bytes = Encoding.UTF8.GetBytes(command);
            udp.Send(bytes, bytes.Length, "127.0.0.1", ControlPort);
        }

        /// <summary>アプリを閉じるとき。</summary>
        public void Shutdown()
        {
            try
            {
                if (IsRecording) Send("s");
                if (IsRunning) _process!.Kill();
            }
            catch (Exception) { }
            _process = null;
            IsRecording = false;
        }
    }
}
