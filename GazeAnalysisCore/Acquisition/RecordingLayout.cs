using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>1回の計測で残る4種類のファイル。</summary>
    public enum RecordingFileKind
    {
        /// <summary>eyeTrack.exe が書く視線データ。</summary>
        GazeData,
        /// <summary>eyeTrack.exe が書く画面録画(仮想デスクトップ全体)。</summary>
        EyeTrackVideo,
        /// <summary>この機能が録る画面録画(選んだモニタだけ)。</summary>
        ScreenVideo,
        /// <summary>計測の記録。</summary>
        Log,
    }

    /// <summary>保存のしかた。</summary>
    public enum RecordingLayoutKind
    {
        /// <summary>計測ごとに1つのフォルダを作り、その中に4ファイルを入れる。</summary>
        OneFolderPerRecording,
        /// <summary>
        /// 種類ごとのフォルダを作り、指定した名前をファイル名にして振り分ける。
        /// 視線データだけ、動画だけ、とまとめて扱いたいときに使う。
        /// </summary>
        SplitByFileKind,
    }

    /// <summary>この計測ぶんの書き出し先。</summary>
    /// <param name="Name">実際に使う名前(衝突していれば _2 などが付いた後のもの)。</param>
    /// <param name="WasRenamed">指定された名前から変えたか。変えたら計測前に知らせる。</param>
    /// <param name="Layout">どちらの保存のしかたか。</param>
    /// <param name="Paths">種類ごとの書き出し先(フルパス)。</param>
    public sealed record RecordingTargets(
        string Name,
        bool WasRenamed,
        RecordingLayoutKind Layout,
        IReadOnlyDictionary<RecordingFileKind, string> Paths)
    {
        /// <summary>利用者に見せる場所。1フォルダなら計測フォルダ、分割なら保存先そのもの。</summary>
        public string DisplayFolder =>
            Layout == RecordingLayoutKind.OneFolderPerRecording
                ? Path.GetDirectoryName(Paths[RecordingFileKind.GazeData])!
                : Directory.GetParent(Path.GetDirectoryName(Paths[RecordingFileKind.GazeData])!)!.FullName;

        public string PathFor(RecordingFileKind kind) => Paths[kind];
    }

    /// <summary>
    /// 保存のしかたの決め方。
    ///
    /// 分割する場合、種類ごとのフォルダ名は「1フォルダのときのファイル名から拡張子を取ったもの」
    /// にしてある(gaze_data.txt → gaze_data\)。対応が見ただけで分かるようにするため。
    /// </summary>
    public static class RecordingLayout
    {
        public const string GazeDataFileName = "gaze_data.txt";
        public const string EyeTrackVideoFileName = "screen_recording.mp4";
        public const string ScreenVideoFileName = "screen.mkv";
        public const string LogFileName = "recording_log.txt";

        /// <summary>1フォルダにまとめるときのファイル名。</summary>
        public static string FileNameFor(RecordingFileKind kind) => kind switch
        {
            RecordingFileKind.GazeData => GazeDataFileName,
            RecordingFileKind.EyeTrackVideo => EyeTrackVideoFileName,
            RecordingFileKind.ScreenVideo => ScreenVideoFileName,
            RecordingFileKind.Log => LogFileName,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        /// <summary>分割するときの、種類ごとのフォルダ名。</summary>
        public static string FolderNameFor(RecordingFileKind kind) =>
            Path.GetFileNameWithoutExtension(FileNameFor(kind));

        /// <summary>分割するときの拡張子。</summary>
        public static string ExtensionFor(RecordingFileKind kind) =>
            Path.GetExtension(FileNameFor(kind));

        /// <summary>種類の説明(画面に出す用)。</summary>
        public static string DescriptionFor(RecordingFileKind kind) => kind switch
        {
            RecordingFileKind.GazeData => "視線データ",
            RecordingFileKind.EyeTrackVideo => "eyeTrack.exe の画面録画",
            RecordingFileKind.ScreenVideo => "画面録画",
            RecordingFileKind.Log => "記録",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        public static readonly IReadOnlyList<RecordingFileKind> AllKinds = new[]
        {
            RecordingFileKind.GazeData,
            RecordingFileKind.EyeTrackVideo,
            RecordingFileKind.ScreenVideo,
            RecordingFileKind.Log,
        };

        /// <summary>
        /// この計測ぶんの書き出し先を決める。
        ///
        /// どちらのやり方でも**上書きはしない**。既に使われていれば _2 / _3 … を付ける。
        /// 分割する場合は、4種類の**どれか1つでも**使われていたら名前を変える。
        /// 片方だけ番号が付くと、同じ計測のファイルが別の名前に散らばってしまうため。
        /// </summary>
        /// <param name="exists">
        /// そのパスが既にあるかを答える関数。フォルダとファイルの両方を見ること。
        /// </param>
        public static RecordingTargets Resolve(
            string? saveRoot, string fallbackRoot, string? name,
            RecordingLayoutKind layout, Func<string, bool> exists)
        {
            if (exists == null) throw new ArgumentNullException(nameof(exists));
            if (string.IsNullOrWhiteSpace(fallbackRoot))
                throw new ArgumentException("既定の保存先が空です。", nameof(fallbackRoot));

            string root = string.IsNullOrWhiteSpace(saveRoot) ? fallbackRoot : saveRoot!.Trim();
            string requested = RecordingDestination.SanitizeFolderName(name);

            for (int n = 1; n <= 9999; n++)
            {
                string candidate = n == 1 ? requested : $"{requested}_{n}";
                Dictionary<RecordingFileKind, string> paths = BuildPaths(root, candidate, layout);

                bool taken = layout == RecordingLayoutKind.OneFolderPerRecording
                    ? exists(Path.Combine(root, candidate))
                    : paths.Values.Any(exists);

                if (!taken) return new RecordingTargets(candidate, n > 1, layout, paths);
            }

            // ここまで来ることは実際には無い。最後の手段として日時を付ける。
            string fallbackName = $"{requested}_{DateTime.Now:yyyyMMdd_HHmmss}";
            return new RecordingTargets(fallbackName, true, layout, BuildPaths(root, fallbackName, layout));
        }

        private static Dictionary<RecordingFileKind, string> BuildPaths(
            string root, string name, RecordingLayoutKind layout)
        {
            var paths = new Dictionary<RecordingFileKind, string>();
            foreach (RecordingFileKind kind in AllKinds)
            {
                paths[kind] = layout == RecordingLayoutKind.OneFolderPerRecording
                    ? Path.Combine(root, name, FileNameFor(kind))
                    : Path.Combine(root, FolderNameFor(kind), name + ExtensionFor(kind));
            }
            return paths;
        }

        /// <summary>
        /// eyeTrack.exe が書いたファイル名から、どの種類かを判定する。
        /// 知らない名前なら null(呼び出し側がそのままの名前で残す)。
        /// </summary>
        public static RecordingFileKind? KindOfEyeTrackFile(string fileName)
        {
            if (string.Equals(fileName, GazeDataFileName, StringComparison.OrdinalIgnoreCase))
                return RecordingFileKind.GazeData;
            if (string.Equals(fileName, EyeTrackVideoFileName, StringComparison.OrdinalIgnoreCase))
                return RecordingFileKind.EyeTrackVideo;
            return null;
        }

        /// <summary>計測前に見せる案内文。</summary>
        public static string Describe(RecordingTargets targets)
        {
            if (targets == null) throw new ArgumentNullException(nameof(targets));

            return targets.Layout == RecordingLayoutKind.OneFolderPerRecording
                ? $"保存先: {targets.DisplayFolder}"
                : $"保存先: {targets.DisplayFolder} の種類ごとのフォルダに「{targets.Name}」として保存";
        }
    }
}
