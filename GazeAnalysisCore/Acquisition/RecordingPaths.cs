using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>
    /// 録画の出力先の決め方。
    ///
    /// eyeTrack.exe は作業フォルダからの相対で "../data/&lt;日時&gt;/" を自分で作り、
    /// その中に gaze_data.txt を書く。frames.tsv もそこに入れないと、
    /// 後からどの視線データと対応するのか分からなくなる。
    /// 絶対パスを決め打ちにはしない(配置が変わると動かなくなるため)。
    /// </summary>
    public static class RecordingPaths
    {
        /// <summary>eyeTrack.exe が作る日時フォルダの名前(例 20260911_152201)。</summary>
        private static readonly Regex SessionFolder = new(@"^\d{8}_\d{6}$", RegexOptions.Compiled);

        public const string GazeDataFileName = "gaze_data.txt";

        // _sync\ の中のファイル名。フォルダで分けてあるので日時の接頭辞は付けない。
        public const string SyncFramesFileName = "frames.tsv";
        public const string SyncClockFileName = "udp_clock.tsv";
        public const string SyncLogFileName = "recording_log.txt";

        /// <summary>eyeTrack.exe の作業フォルダから、データの置き場所 "..\data" を求める。</summary>
        public static string ResolveDataRoot(string eyeTrackWorkingDir)
        {
            if (string.IsNullOrWhiteSpace(eyeTrackWorkingDir))
                throw new ArgumentException("作業フォルダが空です。", nameof(eyeTrackWorkingDir));
            return Path.GetFullPath(Path.Combine(eyeTrackWorkingDir, "..", "data"));
        }

        public static bool IsSessionFolderName(string name) =>
            !string.IsNullOrEmpty(name) && SessionFolder.IsMatch(name);

        /// <summary>
        /// 計測開始の前後でフォルダ一覧を比べ、今回の計測で増えたフォルダを特定する。
        ///
        /// 日時フォルダは eyeTrack.exe 側が "c" を受けてから作るので、こちらでは名前を決められない。
        /// 時刻で推測すると、秒の境目や時計のずれで取り違える。増えたものを見る方が確実。
        /// </summary>
        /// <returns>今回増えたフォルダ名。見つからなければ null。</returns>
        public static string? PickNewSessionFolder(
            IEnumerable<string> namesBefore, IEnumerable<string> namesAfter)
        {
            var before = new HashSet<string>(namesBefore, StringComparer.OrdinalIgnoreCase);
            // 名前が日時なので、複数増えていた場合は辞書順で最も後のものが最新。
            return namesAfter
                .Where(IsSessionFolderName)
                .Where(n => !before.Contains(n))
                .OrderByDescending(n => n, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        /// <summary>日時フォルダの名前だけを列挙する。フォルダが無ければ空。</summary>
        public static IReadOnlyList<string> ListSessionFolderNames(string dataRoot)
        {
            if (!Directory.Exists(dataRoot)) return Array.Empty<string>();
            return Directory.GetDirectories(dataRoot)
                            .Select(Path.GetFileName)
                            .Where(n => n != null && IsSessionFolderName(n))
                            .Select(n => n!)
                            .ToArray();
        }

        /// <summary>
        /// この機能が出すファイルをまとめて入れる、日時フォルダの中のフォルダ名。
        ///
        /// 日時フォルダの直下には eyeTrack.exe 側の出力(gaze_data.txt と
        /// screen_recording.mp4)があるので、混ざらないように分ける。
        /// "screen_recording" にしないのは、eyeTrack.exe が書く screen_recording.mp4 と
        /// 見分けが付きにくくなるため。
        /// </summary>
        public const string OutputFolderName = "screen_capture";

        /// <summary>日時フォルダから、この機能の出力先を求める。</summary>
        public static string OutputFolder(string sessionFolder) =>
            Path.Combine(sessionFolder, OutputFolderName);

        /// <summary>
        /// eyeTrack.exe が日時フォルダを作らなかったときの退避先。
        ///
        /// 退避先を "..\data\screen_capture" のような固定の名前にすると、
        /// 視線が取れない状態で何度も録るたびに同じフォルダへ積み上がり、
        /// どのファイルが同じ計測のものか分からなくなる。日時を名前に入れて計測ごとに分ける。
        ///
        /// 日時だけのフォルダ名(eyeTrack.exe が作るものと同じ形)にはしない。
        /// それだと「今回 eyeTrack.exe が作ったフォルダ」の判定に混ざるため。
        /// </summary>
        public static string OrphanOutputFolder(string dataRoot, string timestamp) =>
            Path.Combine(dataRoot, $"{OutputFolderName}_{timestamp}");

        /// <summary>&lt;日時&gt;_screen.mkv</summary>
        public static string VideoFileName(string timestamp) => $"{timestamp}_screen.mkv";

        /// <summary>&lt;日時&gt;_recording_log.txt</summary>
        public static string LogFileName(string timestamp) => $"{timestamp}_recording_log.txt";
    }
}
