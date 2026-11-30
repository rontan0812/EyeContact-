using System;
using System.IO;
using System.Threading;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>移動の結果。</summary>
    /// <param name="Moved">移せたか。false なら元のファイルは残っている。</param>
    /// <param name="Error">移せなかった理由。移せた場合は null。</param>
    public sealed record FileMoveResult(bool Moved, string? Error)
    {
        public static readonly FileMoveResult Success = new(true, null);
        public static FileMoveResult Failed(string error) => new(false, error);
    }

    /// <summary>
    /// ファイルを「コピー → 大きさの一致を確認 → 元を削除」の順で移す。
    ///
    /// File.Move に任せないのは、途中で失敗したときに元も移動先も中途半端な状態に
    /// なりうるため。計測データを失うのが一番まずい失敗なので、
    /// 確認が取れるまで元を消さない。
    /// </summary>
    public static class SafeFileMove
    {
        /// <summary>開かれたままのことがあるので、何回か試す。</summary>
        public const int DefaultAttempts = 5;

        /// <param name="source">移す元。</param>
        /// <param name="target">移す先。既にあれば置き換える。</param>
        /// <param name="attempts">試す回数。</param>
        /// <param name="waitBetweenAttempts">
        /// 試行の間に待つ時間。停止直後は eyeTrack.exe や ffmpeg がまだ
        /// ファイルを開いたままのことがあるため。
        /// </param>
        public static FileMoveResult TryMove(
            string source, string target,
            int attempts = DefaultAttempts, TimeSpan? waitBetweenAttempts = null)
        {
            if (string.IsNullOrWhiteSpace(source)) throw new ArgumentException("元が空です。", nameof(source));
            if (string.IsNullOrWhiteSpace(target)) throw new ArgumentException("先が空です。", nameof(target));
            if (attempts < 1) throw new ArgumentOutOfRangeException(nameof(attempts));

            if (!File.Exists(source)) return FileMoveResult.Failed($"元のファイルがありません: {source}");

            TimeSpan wait = waitBetweenAttempts ?? TimeSpan.FromMilliseconds(200);

            for (int attempt = 0; attempt < attempts; attempt++)
            {
                try
                {
                    long expected = new FileInfo(source).Length;
                    File.Copy(source, target, overwrite: true);

                    long actual = new FileInfo(target).Length;
                    if (actual != expected)
                    {
                        // 切れたファイルが保存先にあると、揃っているように見えてしまう。
                        // 中途半端なコピーは消し、元はそのまま残す。
                        TryDelete(target);
                        return FileMoveResult.Failed(
                            $"コピーの大きさが一致しませんでした({expected} → {actual} バイト)。元を残しました。");
                    }

                    File.Delete(source);
                    return FileMoveResult.Success;
                }
                catch (IOException) when (attempt < attempts - 1)
                {
                    Thread.Sleep(wait);
                }
                catch (Exception ex)
                {
                    return FileMoveResult.Failed($"{ex.Message} 元を残しました。");
                }
            }

            return FileMoveResult.Failed("開かれたままの可能性があります。元を残しました。");
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
