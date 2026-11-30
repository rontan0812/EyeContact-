using System;
using System.IO;
using System.Media;
using System.Text;

namespace EyeContact
{
    /// <summary>
    /// 開始・終わりの合図の音。音のファイルを同梱しないよう、その場で正弦波の WAV を作って鳴らす。
    /// 鳴らせない環境(音の出る機器が無い等)でも例外は外に出さない(合図が鳴らなくても計測は続ける)。
    /// </summary>
    public static class Chime
    {
        private static SoundPlayer? s_player;   // 鳴っている間に片付けられないよう持っておく

        /// <summary>カウントダウンの 1 つごとの短い音。</summary>
        public static void Tick() => Play(Tone(880, 0.12));

        /// <summary>始まりの音(少し高く長い)。</summary>
        public static void Start() => Play(Tone(1320, 0.35));

        /// <summary>終わりの音(2 回)。</summary>
        public static void End() => Play(Concat(Tone(990, 0.2), Silence(0.08), Tone(990, 0.2), Silence(0.08), Tone(660, 0.45)));

        private const int Rate = 44100;

        private static short[] Tone(double freq, double sec)
        {
            int n = (int)(Rate * sec);
            var s = new short[n];
            int fade = Math.Min(n / 4, Rate / 100);   // 立ち上がり・立ち下がりを 10 ms ならして「プツッ」を消す
            for (int i = 0; i < n; i++)
            {
                double env = i < fade ? (double)i / fade : i > n - fade ? (double)(n - i) / fade : 1.0;
                s[i] = (short)(Math.Sin(2 * Math.PI * freq * i / Rate) * env * 0.35 * short.MaxValue);
            }
            return s;
        }

        private static short[] Silence(double sec) => new short[(int)(Rate * sec)];

        private static short[] Concat(params short[][] parts)
        {
            int len = 0;
            foreach (var p in parts) len += p.Length;
            var all = new short[len];
            int o = 0;
            foreach (var p in parts) { Array.Copy(p, 0, all, o, p.Length); o += p.Length; }
            return all;
        }

        /// <summary>16 bit・モノラルの WAV にする。</summary>
        internal static byte[] ToWav(short[] samples)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            int dataLen = samples.Length * 2;
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + dataLen); w.Write(Encoding.ASCII.GetBytes("WAVE"));
            w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write(dataLen);
            foreach (short v in samples) w.Write(v);
            w.Flush();
            return ms.ToArray();
        }

        private static void Play(short[] samples)
        {
            try
            {
                var player = new SoundPlayer(new MemoryStream(ToWav(samples)));
                player.Load();
                player.Play();
                s_player = player;
            }
            catch (Exception)
            {
                // 音が出せなくても止めない
            }
        }
    }
}
