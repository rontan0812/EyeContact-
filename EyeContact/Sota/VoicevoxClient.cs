using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace EyeContact
{
    /// <summary>VOICEVOX の話者 1 スタイル(例: 「ずんだもん(ノーマル)」)。id を合成に使う。</summary>
    public sealed record VoicevoxStyle(int Id, string Speaker, string Style)
    {
        public override string ToString() => $"{Speaker}({Style})";
    }

    /// <summary>
    /// この PC で動いている VOICEVOX エンジン(既定 http://127.0.0.1:50021)で、Sota に話させる音声(wav)を作る。
    /// 同じ文・話者・速さの音声は保存しておき、次からはそれを使う(決まり文句は 2 回目以降すぐ出る。毎回同じ音声になる)。
    ///
    /// VOICEVOX が動いていなければ、入っている VOICEVOX のエンジン(run.exe)を画面なしで自動で起動する
    /// (EnsureEngineAsync)。VOICEVOX のアプリを開いておく必要はない。起動したエンジンは、このアプリの終了と一緒に止まる。
    /// 論文・動画で使うときは「VOICEVOX:キャラ名」のクレジットが要る(キャラごとの規約も確認すること)。
    /// </summary>
    public sealed class VoicevoxClient
    {
        public const string DefaultUrl = "http://127.0.0.1:50021";

        /// <summary>
        /// 出力のサンプリング周波数。VOICEVOX の既定は 24000Hz だが、Sota の再生側が 24kHz を扱えるか分からないため、
        /// どの機器でもまず再生できる 44100Hz にしておく(実機で 24kHz が鳴るなら下げてよい)。
        /// </summary>
        public const int OutputSampleRate = 44100;

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

        private static readonly string CacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "EyeContact", "voicevox_cache");

        public string BaseUrl { get; set; } = DefaultUrl;

        private static Process? _engineProcess;

        /// <summary>
        /// VOICEVOX のエンジンの場所の候補。既定のインストール先(ユーザーごと / PC 全体)、zip を展開した場合の並び、最近の版がダウンロードする場所。
        /// 見つからなければ、画面の「エンジンの場所」で run.exe を指定してもらう。
        /// </summary>
        public static IEnumerable<string> DefaultEngineCandidates()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            yield return Path.Combine(local, "Programs", "VOICEVOX", "vv-engine", "run.exe");
            yield return Path.Combine(local, "Programs", "VOICEVOX", "run.exe");
            yield return Path.Combine(pf, "VOICEVOX", "vv-engine", "run.exe");
            yield return Path.Combine(pf, "VOICEVOX", "run.exe");

            // 最近の VOICEVOX は、エンジンを初回起動時にダウンロードして %APPDATA%\voicevox\vvpp-engines\VOICEVOX_Engine+(ID)\run.exe に置く。
            // 複数あれば新しいものから。
            string vvpp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "voicevox", "vvpp-engines");
            IEnumerable<string> found = Array.Empty<string>();
            try
            {
                if (Directory.Exists(vvpp))
                    found = Directory.GetDirectories(vvpp, "VOICEVOX_Engine*")
                        .Select(d => Path.Combine(d, "run.exe"))
                        .Where(File.Exists)
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .ToList();
            }
            catch { /* 読めなければ候補にしない */ }
            foreach (var f in found) yield return f;
        }

        /// <summary>
        /// エンジンが応答するようにする。動いていなければ run.exe を画面なしで起動し、応答するまで待つ(初回は数十秒かかる)。
        /// うまくいけば null、だめなら理由を返す。BaseUrl が 127.0.0.1 / localhost のときだけ自動で起動する。
        /// </summary>
        public async Task<string?> EnsureEngineAsync(string? enginePath, TimeSpan timeout)
        {
            if (await IsAliveAsync()) return null;

            var uri = new Uri(BaseUrl);
            if (!uri.IsLoopback) return $"VOICEVOX({BaseUrl})が応答しません";
            if (_engineProcess is { HasExited: false })
                return await WaitAliveAsync(timeout) ? null : "VOICEVOX のエンジンが起動しきりませんでした";

            string? exe = !string.IsNullOrWhiteSpace(enginePath) && File.Exists(enginePath)
                ? enginePath
                : DefaultEngineCandidates().FirstOrDefault(File.Exists);
            if (exe == null)
                return "VOICEVOX のエンジン(run.exe)が見つかりません。VOICEVOX を入れるか、「エンジンの場所」で run.exe を指定してください";

            try
            {
                var psi = new ProcessStartInfo(exe, $"--host 127.0.0.1 --port {uri.Port}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(exe)!,
                };
                _engineProcess = Process.Start(psi);
                if (_engineProcess != null) ChildProcessTracker.AddProcess(_engineProcess);   // このアプリを閉じたら一緒に止める
            }
            catch (Exception ex)
            {
                return "VOICEVOX のエンジンを起動できませんでした: " + ex.Message;
            }
            return await WaitAliveAsync(timeout) ? null : $"VOICEVOX のエンジンが {timeout.TotalSeconds:0} 秒以内に起動しませんでした";
        }

        /// <summary>このアプリが起動したエンジンを止める(アプリ終了時)。</summary>
        public static void StopEngine()
        {
            try { if (_engineProcess is { HasExited: false }) _engineProcess.Kill(entireProcessTree: true); }
            catch { }
            _engineProcess = null;
        }

        private async Task<bool> IsAliveAsync()
        {
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var res = await Http.GetAsync(Url("/version"), cts.Token);
                return res.IsSuccessStatusCode;
            }
            catch { return false; }
        }

        private async Task<bool> WaitAliveAsync(TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (await IsAliveAsync()) return true;
                if (_engineProcess is { HasExited: true }) return false;
                await Task.Delay(500);
            }
            return false;
        }

        /// <summary>話者とスタイルの一覧を取る。エンジンが起動していなければ例外。</summary>
        public async Task<List<VoicevoxStyle>> GetStylesAsync()
        {
            string json = await Http.GetStringAsync(Url("/speakers"));
            var list = new List<VoicevoxStyle>();
            using var doc = JsonDocument.Parse(json);
            foreach (var sp in doc.RootElement.EnumerateArray())
            {
                string name = sp.GetProperty("name").GetString() ?? "";
                foreach (var st in sp.GetProperty("styles").EnumerateArray())
                {
                    // 話す用のスタイルだけ出す。type は版によって "talk"(〜0.2x)/"streaming_talk"(0.26〜)。
                    // 歌唱用("sing"・"singing_teacher"・"frame_decode")は話す用途に使えないので出さない。
                    if (st.TryGetProperty("type", out var type) && type.GetString() is string t && t != "talk" && t != "streaming_talk") continue;
                    list.Add(new VoicevoxStyle(st.GetProperty("id").GetInt32(), name, st.GetProperty("name").GetString() ?? ""));
                }
            }
            return list;
        }

        /// <summary>
        /// 文を wav にする。保存済みならそれを返す(fromCache = true)。
        /// speed は話す速さ(1.0 が標準。聞き取りやすさのため 0.8〜0.9 を想定)。
        /// </summary>
        public async Task<(byte[] Wav, bool FromCache)> SynthesizeAsync(string text, int speakerId, double speed)
        {
            string cachePath = Path.Combine(CacheDir, CacheKey(text, speakerId, speed) + ".wav");
            if (File.Exists(cachePath))
            {
                try { return (await File.ReadAllBytesAsync(cachePath), true); }
                catch (IOException) { /* 読めなければ作り直す */ }
            }

            // 1) 読み・抑揚の情報(audio_query)を作る
            var queryUrl = Url($"/audio_query?text={Uri.EscapeDataString(text)}&speaker={speakerId}");
            using var queryRes = await Http.PostAsync(queryUrl, null);
            queryRes.EnsureSuccessStatusCode();
            var query = JsonNode.Parse(await queryRes.Content.ReadAsStringAsync())
                        ?? throw new InvalidOperationException("VOICEVOX の audio_query の結果を読めませんでした");

            // 2) 速さ・出力形式を変える
            query["speedScale"] = speed;
            query["outputSamplingRate"] = OutputSampleRate;
            query["outputStereo"] = false;

            // 3) 音声にする
            using var body = new StringContent(query.ToJsonString(), Encoding.UTF8, "application/json");
            using var synthRes = await Http.PostAsync(Url($"/synthesis?speaker={speakerId}"), body);
            synthRes.EnsureSuccessStatusCode();
            byte[] wav = await synthRes.Content.ReadAsByteArrayAsync();

            try
            {
                Directory.CreateDirectory(CacheDir);
                await File.WriteAllBytesAsync(cachePath, wav);
            }
            catch (IOException) { /* 保存できなくても話すのは続ける */ }
            catch (UnauthorizedAccessException) { }

            return (wav, false);
        }

        private string Url(string pathAndQuery) => BaseUrl.TrimEnd('/') + pathAndQuery;

        private static string CacheKey(string text, int speakerId, double speed)
        {
            string key = $"{speakerId}|{speed.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}|{OutputSampleRate}|{text}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
        }
    }
}
