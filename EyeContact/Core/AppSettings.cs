using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace EyeContact
{
    /// <summary>
    /// 前回の設定(アプリを閉じても覚えておく物)。%AppData%\EyeContact\settings.json に置く。
    /// 画面に出す設定は臨床で変える物だけにし、ほかは既定値のままにする(仕様書「設計の原則 2」)。
    /// </summary>
    public sealed class AppSettings
    {
        // ---- 保存先・患者 ----

        /// <summary>データの保存先(最初に 1 回だけ決める)。null なら「ドキュメント\EyeContact」。</summary>
        public string? SaveRoot { get; set; }

        /// <summary>最後に選んだ患者 ID(起動したときに最初から選んでおく)。</summary>
        public string? LastPatientId { get; set; }

        /// <summary>計測のフォルダの中を、視線・較正などの種類ごとに分けるか(保存先の種類分け)。</summary>
        public bool SplitMeasurementByKind { get; set; }

        // ---- Eye Tracker 5 のモニタ(画面ごとに ● を見てもらって決めた物) ----
        // 番号ではなく、名前と物理 px の範囲で覚える(番号はつなぎ直すと入れ替わるため)。
        public string? Et5MonitorDeviceName { get; set; }
        public int? Et5MonitorLeftPx { get; set; }
        public int? Et5MonitorTopPx { get; set; }
        public int? Et5MonitorWidthPx { get; set; }
        public int? Et5MonitorHeightPx { get; set; }

        // ---- 計測 ----

        /// <summary>計測の種類ごとの計測時間(秒)。無い種類は <see cref="MeasureKinds"/> の既定値。</summary>
        public Dictionary<string, int> MeasureDurationSec { get; set; } = new();

        /// <summary>前回選んだ計測の種類。</summary>
        public string? LastMeasureKind { get; set; }

        /// <summary>「画像・動画を設定して測る」計測で前回選んだファイル。</summary>
        public string? LastMediaPath { get; set; }

        /// <summary>較正の方法("5" が既定。"glance" = 一瞬・"1"・"9"・"13")。</summary>
        public string CalibrationMode { get; set; } = "5";

        /// <summary>
        /// 読み上げる文を、セラピストが変えたもの(キー → 文)。キーは PatientScripts のキー(calibration / face / face_q / media / sota)
        /// と、ゲームは "game:題名"。無ければ決まった文を使う。
        /// </summary>
        public Dictionary<string, string> PatientScriptOverrides { get; set; } = new();

        // ---- トレーニング ----

        /// <summary>課題ごと(キーは View のクラス名)の前回の設定。名前 → 値(TrainingScreen が読み書きする)。</summary>
        public Dictionary<string, Dictionary<string, string>> TrainingGameSettings { get; set; } = new();

        // ---- Sota ----

        public string? SotaHost { get; set; }
        public int? SotaPort { get; set; }
        /// <summary>Sota の SSH パスワード(DPAPI で暗号化した物。空なら出荷時の値)。</summary>
        public string? SotaSshPasswordProtected { get; set; }
        /// <summary>Sota に話させる Windows の声(null なら最初の日本語の声)。</summary>
        public string? WindowsVoiceId { get; set; }
        /// <summary>話す速さ(1.0 が標準)。</summary>
        public double WindowsVoiceRate { get; set; } = 1.0;
        /// <summary>Sota の声の作り方。"voicevox"(既定。VOICEVOX を入れておく。エンジンは自動で起動)か "windows"。</summary>
        public string SotaVoiceEngine { get; set; } = "voicevox";
        /// <summary>VOICEVOX のエンジン(run.exe)の場所。空なら既定のインストール先を探す。</summary>
        public string? VoicevoxEnginePath { get; set; }
        /// <summary>VOICEVOX の話者(スタイル)の id。null なら読み込んだ一覧の「ずんだもん(ノーマル)」か最初の話者。</summary>
        public int? VoicevoxSpeakerId { get; set; }
        /// <summary>VOICEVOX の話す速さ(1.0 が標準)。聞き取りやすさのため既定は少し遅め。</summary>
        public double VoicevoxSpeed { get; set; } = 0.9;
        /// <summary>課題「右・左を向く」の前回の設定。</summary>
        public int SotaTaskCount { get; set; } = 6;
        public double SotaTaskLimitSec { get; set; } = 8;
        public double SotaTaskHoldSec { get; set; } = 1.0;
        public int SotaTaskCue { get; set; }
        public bool SotaTaskMirror { get; set; } = true;
        /// <summary>課題「右・左を向く」を始める前に、Sota がやり方を説明するか。</summary>
        public bool SotaTaskExplain { get; set; } = true;

        // ---- 結果(分析) ----

        /// <summary>「フォルダを開く」で開いたフォルダ(新しい順、最大 8 件)。</summary>
        public List<string> RecentFolders { get; set; } = new();

        /// <summary>詳細表示にしているか(既定はかんたん表示)。</summary>
        public bool DetailView { get; set; }

        /// <summary>最後に AOI を保存・読込したフォルダ。</summary>
        public string? LastAoiFolder { get; set; }

        // ---- 便利 ----

        /// <summary>実際に使う保存先(未設定なら「ドキュメント\EyeContact」)。</summary>
        public string ResolvedSaveRoot =>
            string.IsNullOrWhiteSpace(SaveRoot)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "EyeContact")
                : SaveRoot!;

        public void AddRecentFolder(string folder)
        {
            RecentFolders.RemoveAll(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase));
            RecentFolders.Insert(0, folder);
            if (RecentFolders.Count > 8) RecentFolders.RemoveRange(8, RecentFolders.Count - 8);
        }
    }

    /// <summary>設定の読み書き。読めなければ既定値で始める(設定が壊れていても起動できるように)。</summary>
    public static class AppSettingsStore
    {
        private static readonly string Folder =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EyeContact");

        private static string FilePath => Path.Combine(Folder, "settings.json");

        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

        /// <summary>アプリ全体で 1 つの設定。</summary>
        public static AppSettings Current { get; } = Load();

        private static AppSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new AppSettings();
            }
            catch (Exception)
            {
                // 壊れていたら既定値で始める
            }
            return new AppSettings();
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Current, Options));
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (Exception)
            {
                // 覚えられなくても操作は続ける
            }
        }
    }
}
