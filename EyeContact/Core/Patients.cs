using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ClosedXML.Excel;
using GazeTrainingCore;
using TobiiEyetrackerAnalysis.Acquisition;

namespace EyeContact
{
    /// <summary>計測の種類。</summary>
    public sealed record MeasureKind(string Key, string Label, string FolderSuffix, int DefaultSec, bool UsesEt5, bool UsesMedia, bool UsesSota)
    {
        /// <summary>成績の Excel のシート名(見出しは後から変えない)。</summary>
        public string SheetName => "計測_" + FolderSuffix;

        /// <summary>
        /// 開始の前に較正するか。検者を見る計測は、視線の散らばり(見続けられているか)だけを使い、
        /// 画面のどこを見たかは使わないため較正しない。画像・動画は画面のどこを見たかを使うので較正する。
        /// </summary>
        public bool UsesCalibration => UsesMedia;
    }

    /// <summary>
    /// 計測の種類の一覧。既定の秒数は仮の値(仕様書の未決事項「計測時間の既定値」)。画面で変えると種類ごとに覚える。
    /// </summary>
    public static class MeasureKinds
    {
        /// <summary>検者(画面の後ろに座る)を見る。黙って見つめるか、質問に答えながらかは、開始の画面で選ぶ(1 つの種類にまとめた)。</summary>
        public static readonly MeasureKind Face = new("face", "検者を見る", "検者", 60, UsesEt5: true, UsesMedia: false, UsesSota: false);
        public static readonly MeasureKind Media = new("media", "画像・動画を設定して測る", "画像動画", 30, UsesEt5: true, UsesMedia: true, UsesSota: false);
        public static readonly MeasureKind Sota = new("sota", "Sota を見る", "Sota", 30, UsesEt5: false, UsesMedia: false, UsesSota: true);

        public static IReadOnlyList<MeasureKind> All { get; } = new[] { Face, Media, Sota };

        /// <summary>まとめる前の種類(「黙って見つめる」「質問に答えながら」)。前に保存した計測を開くためだけに残す。</summary>
        private static readonly MeasureKind[] Legacy =
        {
            new("silent", "黙って見つめる", "見つめる", 30, UsesEt5: true, UsesMedia: false, UsesSota: false),
            new("talk", "質問に答えながら", "質問", 120, UsesEt5: true, UsesMedia: false, UsesSota: false),
        };

        public static MeasureKind? ByKey(string? key) => All.Concat(Legacy).FirstOrDefault(k => k.Key == key);

        /// <summary>この種類の計測時間(秒。前回変えた値があればそれ)。</summary>
        public static int DurationSec(MeasureKind kind) =>
            AppSettingsStore.Current.MeasureDurationSec.TryGetValue(kind.Key, out int s) && s > 0 ? s : kind.DefaultSec;
    }

    /// <summary>1 回の計測の情報(計測のフォルダに info.json として残す。結果の画面はこれを読む)。</summary>
    public sealed class MeasurementInfo
    {
        public string PatientId { get; set; } = "";
        public string Kind { get; set; } = "";
        public string KindLabel { get; set; } = "";
        public DateTime StartedAt { get; set; }
        /// <summary>決めた計測時間(秒)。</summary>
        public double PlannedSec { get; set; }
        /// <summary>実際に測った時間(秒。途中で止めたときは短い)。</summary>
        public double ActualSec { get; set; }
        /// <summary>途中で止めたか。</summary>
        public bool Stopped { get; set; }
        /// <summary>「検者を見る」で、質問に答えてもらいながら測ったか。</summary>
        public bool WithQuestions { get; set; }
        /// <summary>視線データ(info.json からの相対パス)。無ければ null。</summary>
        public string? GazeFile { get; set; }
        /// <summary>刺激の画像・動画(info.json からの相対パス。画像は計測のフォルダに写しを置く。動画は元の場所の絶対パス)。</summary>
        public string? MediaFile { get; set; }
        public bool MediaIsVideo { get; set; }
        /// <summary>視線を測ったモニタの大きさ(物理 px)。図の縦横比に使う。</summary>
        public int MonitorWidthPx { get; set; }
        public int MonitorHeightPx { get; set; }
        /// <summary>使った較正の一言(無ければ「なし」)。</summary>
        public string Calibration { get; set; } = "なし";
        /// <summary>視線が取れなかった割合(0〜1)。Sota の計測では null。</summary>
        public double? InvalidFraction { get; set; }
        public double? LongestInvalidSec { get; set; }
        public bool RetakeRecommended { get; set; }
        /// <summary>Sota を見ていた割合(0〜1。Sota を見る計測だけ)。</summary>
        public double? SotaLookingRatio { get; set; }
        /// <summary>Sota のカメラの動画(info.json からの相対パス)。</summary>
        public string? SotaVideoFile { get; set; }

        // ---- 読み込んだ後に入れる(保存しない) ----
        [System.Text.Json.Serialization.JsonIgnore] public string InfoPath { get; set; } = "";

        [System.Text.Json.Serialization.JsonIgnore]
        public string? GazePath => Resolve(GazeFile);
        [System.Text.Json.Serialization.JsonIgnore]
        public string? MediaPath => Resolve(MediaFile);
        [System.Text.Json.Serialization.JsonIgnore]
        public string? SotaVideoPath => Resolve(SotaVideoFile);

        private string? Resolve(string? rel)
        {
            if (string.IsNullOrEmpty(rel)) return null;
            if (Path.IsPathRooted(rel)) return rel;
            return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(InfoPath) ?? "", rel));
        }

        /// <summary>一覧に出す 1 行。</summary>
        public string ListLabel => $"{StartedAt:yyyy/MM/dd HH:mm}  {KindLabel}" + (Stopped ? "(途中で停止)" : "") + (RetakeRecommended ? "  ⚠測り直しのおすすめ" : "");

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        public void Save(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
            InfoPath = path;
        }

        public static MeasurementInfo? TryLoad(string path)
        {
            try
            {
                var info = JsonSerializer.Deserialize<MeasurementInfo>(File.ReadAllText(path), Json);
                if (info == null) return null;
                info.InfoPath = path;
                return info;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>path から相対パスを作る(同じドライブでなければ絶対パス)。</summary>
        public static string Relative(string infoPath, string target)
        {
            try { return Path.GetRelativePath(Path.GetDirectoryName(infoPath)!, target); }
            catch (Exception) { return target; }
        }
    }

    /// <summary>
    /// 患者 ID ごとの保存先。
    /// &lt;保存先&gt;\&lt;患者 ID&gt;\成績_&lt;患者 ID&gt;.xlsx、計測\&lt;日時&gt;_&lt;種類&gt;\、Sota\&lt;日時&gt;\。
    /// 患者を特定できる名前は入れず、ID だけを使う。
    /// </summary>
    public static class PatientStore
    {
        public const string MeasureFolderName = "計測";
        public const string SotaFolderName = "Sota";
        public const string InfoFileName = "info.json";
        /// <summary>種類分けしたときの、情報ファイルを入れるフォルダ名。</summary>
        public const string InfoFolderName = "info";

        public static string Root => AppSettingsStore.Current.ResolvedSaveRoot;

        /// <summary>患者 ID として使えるか。使えなければ理由、使えれば null。</summary>
        public static string? Validate(string? id)
        {
            string s = (id ?? "").Trim();
            if (s.Length == 0) return "患者 ID を入れてください。";
            if (s.Length > 40) return "患者 ID は 40 文字までにしてください。";
            if (s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || s.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
                return "患者 ID に \\ / : * ? \" < > | は使えません。";
            if (s.Trim('.').Length == 0) return "患者 ID に「.」だけは使えません。";
            return null;
        }

        public static string PatientFolder(string id) => Path.Combine(Root, id.Trim());
        public static string BookPath(string id) => Path.Combine(PatientFolder(id), $"成績_{id.Trim()}.xlsx");
        public static string MeasureRoot(string id) => Path.Combine(PatientFolder(id), MeasureFolderName);
        public static string SotaRoot(string id) => Path.Combine(PatientFolder(id), SotaFolderName);

        /// <summary>今までに使った患者 ID(保存先にフォルダがある物。新しく使った順)。</summary>
        public static IReadOnlyList<string> List()
        {
            try
            {
                if (!Directory.Exists(Root)) return Array.Empty<string>();
                return new DirectoryInfo(Root).GetDirectories()
                    .Where(d => Validate(d.Name) == null && !d.Name.StartsWith("_", StringComparison.Ordinal))
                    .OrderByDescending(d => d.LastWriteTime)
                    .Select(d => d.Name)
                    .ToList();
            }
            catch (Exception)
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>この計測の書き出し先を決める(既にある名前は避ける)。名前は「日時_種類」。</summary>
        public static (RecordingTargets Targets, string InfoPath) ResolveMeasurement(string id, MeasureKind kind, DateTime at)
        {
            string root = MeasureRoot(id);
            var layout = AppSettingsStore.Current.SplitMeasurementByKind ? RecordingLayoutKind.SplitByFileKind : RecordingLayoutKind.OneFolderPerRecording;
            var targets = RecordingLayout.Resolve(root, root, $"{at:yyyyMMdd_HHmmss}_{kind.FolderSuffix}", layout,
                p => Directory.Exists(p) || File.Exists(p));
            string info = layout == RecordingLayoutKind.OneFolderPerRecording
                ? Path.Combine(Path.GetDirectoryName(targets.PathFor(RecordingFileKind.GazeData))!, InfoFileName)
                : Path.Combine(root, InfoFolderName, targets.Name + ".json");
            return (targets, info);
        }

        /// <summary>Sota のカメラの録画を入れるフォルダ(Sota\日時\)。既にあれば _2 などを付ける。</summary>
        public static string NewSotaFolder(string id, DateTime at, string? suffix = null)
        {
            string baseName = $"{at:yyyyMMdd_HHmmss}" + (suffix != null ? "_" + suffix : "");
            string root = SotaRoot(id);
            for (int n = 1; n < 1000; n++)
            {
                string p = Path.Combine(root, n == 1 ? baseName : $"{baseName}_{n}");
                if (!Directory.Exists(p) && !File.Exists(p)) return p;
            }
            return Path.Combine(root, baseName + "_" + Guid.NewGuid().ToString("N")[..6]);
        }

        /// <summary>この患者の計測(新しい順)。</summary>
        public static IReadOnlyList<MeasurementInfo> Measurements(string id) => FindMeasurements(MeasureRoot(id));

        /// <summary>
        /// フォルダの中の計測を探す(新しい順)。info.json のある計測(このアプリで測った物)と、
        /// info.json は無いが視線データ(gaze_data*.txt / *.tsv)がある物(旧システム・他の PC のデータ)の両方。
        /// </summary>
        public static IReadOnlyList<MeasurementInfo> FindMeasurements(string folder)
        {
            var list = new List<MeasurementInfo>();
            if (!Directory.Exists(folder)) return list;
            var seenGaze = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var infos = Directory.EnumerateFiles(folder, InfoFileName, SearchOption.AllDirectories)
                    .Concat(Directory.EnumerateDirectories(folder, InfoFolderName, SearchOption.AllDirectories)
                        .SelectMany(d => Directory.EnumerateFiles(d, "*.json")));
                foreach (string p in infos.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var info = MeasurementInfo.TryLoad(p);
                    if (info == null) continue;
                    list.Add(info);
                    if (info.GazePath != null) seenGaze.Add(info.GazePath);
                }

                // 情報ファイルの無い視線データ(旧システムの計測など)。*_raw.tsv(較正の前)と *_calibration.tsv は除く。
                foreach (string g in Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileName(g);
                    bool gaze = name.Equals(RecordingLayout.GazeDataFileName, StringComparison.OrdinalIgnoreCase)
                                || (Path.GetDirectoryName(g)?.EndsWith(Path.DirectorySeparatorChar + "gaze_data", StringComparison.OrdinalIgnoreCase) == true
                                    && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
                    if (!gaze || seenGaze.Contains(g)) continue;
                    list.Add(new MeasurementInfo
                    {
                        Kind = "", KindLabel = "視線データ(" + Path.GetFileName(Path.GetDirectoryName(g)) + ")",
                        StartedAt = File.GetLastWriteTime(g), GazeFile = g, InfoPath = g,
                    });
                }
            }
            catch (Exception)
            {
                // 読めないフォルダは飛ばす
            }
            return list.OrderByDescending(m => m.StartedAt).ToList();
        }
    }

    /// <summary>
    /// 患者ごとの成績の Excel(成績_&lt;患者 ID&gt;.xlsx)。計測の種類・ゲーム・Sota 課題ごとにシート、1 回 1 行で足していく。
    /// 列は 1 行目の見出しで照合して足す(<see cref="TrainingResultBook"/>。見出しの文字は後から変えない)。
    /// 「前回との比較」はこのファイルを読む。
    /// </summary>
    public static class ResultBook
    {
        /// <summary>1 行足す。保存できなければ理由(Excel で開いている等)、できれば null。</summary>
        public static string? Append(string patientId, string sheet, IReadOnlyList<GameSummary.Column> row)
        {
            string path = PatientStore.BookPath(patientId);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                TrainingResultBook.Append(path, new[] { (sheet, row) });
                return null;
            }
            catch (IOException)
            {
                return $"成績の Excel に書けませんでした。ファイルを Excel で開いていると書けません。閉じてから、もう一度保存してください。\n{path}";
            }
            catch (Exception ex)
            {
                return $"成績の Excel に書けませんでした: {ex.Message}\n{path}";
            }
        }

        /// <summary>シートの行(古い順)。見出し → 値(数・文字・日時)。ファイルやシートが無ければ空。</summary>
        public static IReadOnlyList<Dictionary<string, object?>> Read(string patientId, string sheet)
        {
            var rows = new List<Dictionary<string, object?>>();
            string path = PatientStore.BookPath(patientId);
            if (!File.Exists(path)) return rows;
            try
            {
                // Excel で開いていても読めるよう、共有で開く
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var wb = new XLWorkbook(fs);
                string name = SafeSheetName(sheet);
                if (!wb.Worksheets.TryGetWorksheet(name, out var ws)) return rows;
                int lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
                int lastRow = ws.LastRowUsed()?.RowNumber() ?? 0;
                var headers = new string[lastCol + 1];
                for (int c = 1; c <= lastCol; c++) headers[c] = ws.Cell(1, c).GetString().Trim();
                for (int r = 2; r <= lastRow; r++)
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    for (int c = 1; c <= lastCol; c++)
                    {
                        if (string.IsNullOrEmpty(headers[c])) continue;
                        var cell = ws.Cell(r, c);
                        object? v = cell.IsEmpty() ? null
                            : cell.DataType == XLDataType.Number ? cell.GetDouble()
                            : cell.DataType == XLDataType.DateTime ? cell.GetDateTime()
                            : cell.GetString();
                        row[headers[c]] = v;
                    }
                    rows.Add(row);
                }
            }
            catch (Exception)
            {
                // 読めなければ比べない
            }
            return rows;
        }

        /// <summary>行の中の数(無ければ null)。</summary>
        public static double? Number(Dictionary<string, object?>? row, string header) =>
            row != null && row.TryGetValue(header, out var v) && v is double d ? d : null;

        /// <summary>TrainingResultBook と同じ規則のシート名(使えない文字を外し、31 文字まで)。</summary>
        public static string SafeSheetName(string name)
        {
            var chars = name.Where(ch => "[]:*?/\\".IndexOf(ch) < 0).ToArray();
            string s = new string(chars).Trim('\'');
            if (s.Length == 0) s = "結果";
            return s.Length > 31 ? s.Substring(0, 31) : s;
        }
    }
}
