using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;

namespace EyeContact
{
    /// <summary>Windows に入っている声 1 つ(例: 「Microsoft Ayumi」)。</summary>
    public sealed record WindowsVoiceInfo(string Id, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>
    /// Windows に最初から入っている日本語の音声合成(Windows.Media.SpeechSynthesis)で、Sota に話させる音声(wav)を作る。
    /// 追加のソフト・ライセンス・ネット接続が要らず、このアプリだけで完結する(Sota の音声合成はライセンスが要るため使わない)。
    /// 日本語の声は、日本語版 Windows なら通常入っている(Ayumi・Haruka・Ichiro など)。
    /// 無い場合は、Windows の「設定 → 時刻と言語 → 音声認識(音声)」で日本語の音声を追加する。
    /// </summary>
    public static class WindowsVoice
    {
        /// <summary>日本語の声の一覧。</summary>
        public static List<WindowsVoiceInfo> JapaneseVoices() =>
            SpeechSynthesizer.AllVoices
                .Where(v => v.Language.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
                .Select(v => new WindowsVoiceInfo(v.Id, v.DisplayName))
                .ToList();

        /// <summary>
        /// 文を wav(RIFF、PCM)にする。voiceId が見つからなければ最初の日本語の声を使う。
        /// rate は話す速さ(1.0 が標準。聞き取りやすさのため 0.8〜0.9 を想定。Windows の許す範囲は 0.5〜6.0)。
        /// </summary>
        public static async Task<byte[]> SynthesizeAsync(string text, string? voiceId, double rate)
        {
            var voice = SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Id == voiceId)
                        ?? SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException(
                            "日本語の音声が Windows に入っていません。Windows の設定で日本語の音声を追加してください。");

            using var synth = new SpeechSynthesizer { Voice = voice };
            synth.Options.SpeakingRate = Math.Clamp(rate, 0.5, 6.0);
            using SpeechSynthesisStream stream = await synth.SynthesizeTextToStreamAsync(text);
            ulong size = stream.Size;
            if (size == 0 || size > int.MaxValue) throw new InvalidOperationException("音声を作れませんでした(空の結果)");

            using var input = stream.GetInputStreamAt(0);
            using var reader = new DataReader(input);
            await reader.LoadAsync((uint)size);
            var bytes = new byte[size];
            reader.ReadBytes(bytes);
            return bytes;
        }
    }
}
