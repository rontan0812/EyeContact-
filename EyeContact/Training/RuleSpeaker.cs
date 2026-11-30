using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using WinCore = global::Windows.Media.Core;
using WinPlayback = global::Windows.Media.Playback;
using WinSpeech = global::Windows.Media.SpeechSynthesis;

namespace EyeContact
{
    /// <summary>
    /// トレーニングのルールを読み上げる。Windows 標準の音声合成(WinRT の SpeechSynthesizer)を使う。
    /// ネットにつながなくても動き、追加のインストールは要らない(日本語版 Windows には日本語の音声が入っている)。
    /// 読み上げた音はどこにも保存しない。
    /// </summary>
    internal sealed class RuleSpeaker : IDisposable
    {
        private WinSpeech.SpeechSynthesizer? _synth;
        private WinPlayback.MediaPlayer? _player;
        /// <summary>読み上げを始めるたび・止めるたびに増やす。合成の途中で止められたら、出来上がった音を流さないため。</summary>
        private int _generation;
        private bool _disposed;

        /// <summary>いま読み上げているか。</summary>
        public bool IsSpeaking { get; private set; }

        /// <summary><see cref="IsSpeaking"/> が変わったとき(UI のスレッドで呼ぶ)。</summary>
        public event Action? StateChanged;

        /// <summary>日本語の音声。既定の音声が日本語ならそれ、違えば最初に見つかった日本語の音声。無ければ null。</summary>
        private static WinSpeech.VoiceInformation? FindJapaneseVoice()
        {
            try
            {
                var def = WinSpeech.SpeechSynthesizer.DefaultVoice;
                if (def != null && def.Language.StartsWith("ja", StringComparison.OrdinalIgnoreCase)) return def;
                return WinSpeech.SpeechSynthesizer.AllVoices
                    .FirstOrDefault(v => v.Language.StartsWith("ja", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// text を読み上げる(読み上げ中なら止めてから)。rate は速さ(1.0 がふつう)。
        /// 読み上げられなかったときは理由の文を返す(読み上げ始めたら null)。
        /// </summary>
        public async Task<string?> SpeakAsync(string text, double rate)
        {
            if (_disposed) return null;
            Stop();
            if (string.IsNullOrWhiteSpace(text)) return "読み上げるルールの文がありません。";

            var voice = FindJapaneseVoice();
            if (voice == null)
                return "日本語の読み上げ音声が見つかりません。\n" +
                       "Windows の「設定 → 時刻と言語 → 言語と地域」で日本語の音声(音声合成)を追加してください。";

            int gen = ++_generation;
            try
            {
                _synth ??= new WinSpeech.SpeechSynthesizer();
                _synth.Voice = voice;
                _synth.Options.SpeakingRate = Math.Clamp(rate, 0.5, 2.0);
                var stream = await _synth.SynthesizeTextToStreamAsync(text).AsTask();
                if (gen != _generation || _disposed)
                {
                    stream.Dispose();   // 合成している間に止められた・閉じられた
                    return null;
                }
                _player ??= CreatePlayer();
                _player.Source = WinCore.MediaSource.CreateFromStream(stream, stream.ContentType);
                _player.Play();
                SetSpeaking(true);
                return null;
            }
            catch (Exception ex)
            {
                SetSpeaking(false);
                return "読み上げられませんでした: " + ex.Message;
            }
        }

        /// <summary>読み上げを止める(読み上げていなければ何もしない)。</summary>
        public void Stop()
        {
            _generation++;
            try
            {
                if (_player != null)
                {
                    _player.Pause();
                    _player.Source = null;
                }
            }
            catch (Exception)
            {
                // 止めるときの失敗は無視する(次の読み上げで作り直す)
            }
            SetSpeaking(false);
        }

        private WinPlayback.MediaPlayer CreatePlayer()
        {
            var p = new WinPlayback.MediaPlayer { AutoPlay = false };
            // MediaPlayer の通知は UI 以外のスレッドで来るので、UI のスレッドに戻してから状態を変える。
            p.MediaEnded += (_, _) => OnUi(() => SetSpeaking(false));
            p.MediaFailed += (_, _) => OnUi(() => SetSpeaking(false));
            return p;
        }

        private static void OnUi(Action a)
        {
            var d = Application.Current?.Dispatcher;
            if (d == null) return;
            d.BeginInvoke(a);
        }

        private void SetSpeaking(bool speaking)
        {
            if (IsSpeaking == speaking) return;
            IsSpeaking = speaking;
            StateChanged?.Invoke();
        }

        public void Dispose()
        {
            if (_disposed) return;
            Stop();
            _disposed = true;
            try { _player?.Dispose(); } catch (Exception) { }
            try { _synth?.Dispose(); } catch (Exception) { }
            _player = null;
            _synth = null;
        }
    }
}
