using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace EyeContact
{
    /// <summary>
    /// ロボット Sota との接続・カメラ・声をアプリ全体で 1 つにまとめた物(Sota の画面と、計測の「Sota を見る計測」で使う)。
    /// 接続: 「つなぐ」1 つで、Sota 側のプログラム(SotaServer)が動いていなければ SSH で送って起動してから、つなぐ。
    /// 声: Windows の音声合成で PC が作って送る(Sota の音声合成はライセンスが要るため)。
    /// </summary>
    public sealed class SotaService
    {
        public static SotaService Shared { get; } = new();

        public static readonly TimeSpan MotionTimeout = TimeSpan.FromSeconds(15);
        public static readonly TimeSpan SayTimeout = TimeSpan.FromSeconds(60);

        public SotaClient Client { get; } = new();
        public SotaCameraRecorder Camera { get; } = new();

        private readonly Dictionary<string, byte[]> _voiceCache = new();

        /// <summary>動き・話すのを送っている最中か(重ねて送らない)。</summary>
        public bool Busy { get; private set; }

        /// <summary>つながっているか。</summary>
        public bool IsConnected => Client.IsConnected;

        /// <summary>状態が変わったとき(画面の表示を直すため。UI のスレッドから呼ぶ)。</summary>
        public event Action? Changed;

        public void NotifyChanged() => Changed?.Invoke();

        /// <summary>カメラ映像の URL(SotaServer の配信。接続先の 8080 番)。</summary>
        public static string CameraUrl(string host) => $"http://{host}:8080/";

        /// <summary>つなぐ(動いていなければ Sota 側のプログラムを起動してから)。うまくいけば null、だめなら理由。</summary>
        public async Task<string?> ConnectAsync(string host, int port, string password, Action<string> progress)
        {
            progress($"{host}:{port} につないでいます…");
            string? error = await Client.ConnectAsync(host, port, TimeSpan.FromSeconds(3));
            if (error != null)
            {
                string? startErr = await SotaLauncher.EnsureServerAsync(host, port, SotaLauncher.DefaultUser,
                    password.Length > 0 ? password : SotaLauncher.DefaultPassword, progress);
                if (startErr != null) return startErr;
                progress($"{host}:{port} につないでいます…");
                error = await Client.ConnectAsync(host, port, TimeSpan.FromSeconds(5));
            }
            if (error == null)
            {
                var s = AppSettingsStore.Current;
                s.SotaHost = host;
                s.SotaPort = port;
                s.SotaSshPasswordProtected = SotaLauncher.Protect(password);
                AppSettingsStore.Save();
            }
            Changed?.Invoke();
            return error;
        }

        public void Disconnect()
        {
            Camera.Stop();
            Client.Disconnect();
            Changed?.Invoke();
        }

        /// <summary>コマンドを送る(動き)。重ねて送らない(Busy なら null)。</summary>
        public async Task<SotaEvent?> SendAsync(string command)
        {
            if (Busy || !IsConnected) return null;
            Busy = true;
            Changed?.Invoke();
            try { return await Client.SendAsync(command, MotionTimeout); }
            finally { Busy = false; Changed?.Invoke(); }
        }

        /// <summary>話させる(VOICEVOX か Windows の声で作って送る。同じ文・声・速さなら作り置きを使う)。</summary>
        public async Task<SotaEvent?> SayAsync(string text)
        {
            text = text.Trim();
            if (text.Length == 0 || Busy || !IsConnected) return null;
            Busy = true;
            Changed?.Invoke();
            try
            {
                byte[] wav = await VoiceAsync(text);
                return await Client.SendWavAsync(wav, text, SayTimeout);
            }
            finally { Busy = false; Changed?.Invoke(); }
        }

        public readonly VoicevoxClient Voicevox = new();

        /// <summary>VOICEVOX で作れず Windows の声で代わりに話したときの理由(画面に出す)。うまくいけば null。</summary>
        public string? VoiceNote { get; private set; }

        /// <summary>音声を作る(作り置きがあればそれ)。VOICEVOX が使えなければ Windows の声で作り、理由を VoiceNote に残す。</summary>
        public async Task<byte[]> VoiceAsync(string text)
        {
            var s = AppSettingsStore.Current;
            if (s.SotaVoiceEngine == "voicevox")
            {
                string? why;
                if (s.VoicevoxSpeakerId is not int speaker) why = "VOICEVOX の話者が決まっていません(「ほかの設定」で「話者を読み込む」)";
                else
                {
                    why = await Voicevox.EnsureEngineAsync(s.VoicevoxEnginePath, TimeSpan.FromSeconds(90));
                    if (why == null)
                    {
                        try
                        {
                            var (vv, _) = await Voicevox.SynthesizeAsync(text, speaker, s.VoicevoxSpeed);
                            VoiceNote = null;
                            return vv;
                        }
                        catch (Exception ex) { why = "VOICEVOX で声を作れませんでした: " + ex.Message; }
                    }
                }
                VoiceNote = why + "。Windows の声で話しました。";
            }
            else VoiceNote = null;

            string key = $"{s.WindowsVoiceId}|{s.WindowsVoiceRate:0.00}|{text}";
            if (_voiceCache.TryGetValue(key, out var wav)) return wav;
            wav = await WindowsVoice.SynthesizeAsync(text, s.WindowsVoiceId, s.WindowsVoiceRate);
            _voiceCache[key] = wav;
            return wav;
        }

        public void Shutdown()
        {
            try { Camera.Dispose(); } catch (Exception) { }
            try { Client.Dispose(); } catch (Exception) { }
            VoicevoxClient.StopEngine();
        }
    }
}
