using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>
    /// 1回の計測ぶんを、利用者が指定した場所・名前で保存するための決め方。
    ///
    /// eyeTrack.exe は作業フォルダからの相対で "..\data\&lt;日時&gt;\" を自分で作り、その中に
    /// gaze_data.txt と screen_recording.mp4 を書く。**この書き先は実行ファイル内で
    /// 固定されていて外から変えられない**。そのため、指定された場所へは計測を終えてから
    /// まとめて移す。
    /// </summary>
    public static class RecordingDestination
    {
        /// <summary>
        /// この機能が書き出す動画のファイル名。
        /// 実体は <see cref="RecordingLayout.ScreenVideoFileName"/>。
        /// 2か所で別々に定義すると、片方を直したときに食い違う。
        /// </summary>
        public static string VideoFileName => RecordingLayout.ScreenVideoFileName;

        /// <summary>保存先を指定していないときに使う名前。</summary>
        public const string FallbackName = "recording";

        /// <summary>
        /// 指定された名前を、フォルダ名として使える形に直す。
        ///
        /// 利用者は被験者名や条件名をそのまま打つので、Windows で使えない文字
        /// (\ / : * ? " &lt; &gt; |)が混じりうる。弾くのではなく置き換えるのは、
        /// 計測の手を止めないため。
        /// </summary>
        public static string SanitizeFolderName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return FallbackName;

            var invalid = new HashSet<char>(Path.GetInvalidFileNameChars());
            var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
            string cleaned = new string(chars).Trim();

            // 末尾のピリオドと空白は Windows が勝手に落とすので、こちらで落としておく
            // (フォルダを作った後に名前が変わって、探しても見つからなくなる)。
            cleaned = cleaned.TrimEnd('.', ' ');

            return cleaned.Length == 0 ? FallbackName : cleaned;
        }

        /// <summary>
        /// 保存先のフォルダを決める。
        ///
        /// 新しいコードでは <see cref="RecordingLayout.Resolve"/> を使うこと。
        /// こちらは種類ごとの分割に対応しておらず、既にあるものも避けない。
        /// </summary>
        /// <param name="saveRoot">
        /// 利用者が指定した保存先。空なら <paramref name="fallbackRoot"/> を使う。
        /// </param>
        /// <param name="fallbackRoot">指定が無いときの置き場所(通常は "..\data")。</param>
        /// <param name="name">利用者が指定した名前。</param>
        public static string Resolve(string? saveRoot, string fallbackRoot, string? name)
        {
            if (string.IsNullOrWhiteSpace(fallbackRoot))
                throw new ArgumentException("既定の保存先が空です。", nameof(fallbackRoot));

            string root = string.IsNullOrWhiteSpace(saveRoot) ? fallbackRoot : saveRoot.Trim();
            return Path.Combine(root, SanitizeFolderName(name));
        }

        /// <summary>
        /// 保存先の案内文。計測を始める前に、どこへ何という名前で保存されるか見せるために使う。
        /// </summary>
        public static string Describe(string? saveRoot, string fallbackRoot, string? name)
        {
            string folder = Resolve(saveRoot, fallbackRoot, name);
            string note = string.IsNullOrWhiteSpace(saveRoot) ? "(保存先が未指定のため既定の場所)" : "";
            return $"保存先: {folder}  {note}".TrimEnd();
        }

        /// <summary>同期用のファイルを入れるサブフォルダ名。</summary>
        public const string SyncFolderName = "_sync";

        /// <summary>計測フォルダから、同期用ファイルの置き場所を求める。</summary>
        public static string SyncFolder(string destination) =>
            Path.Combine(destination, SyncFolderName);

        /// <summary>
        /// 保存先を決める。同じ名前のフォルダが既にあれば、_2 / _3 … を付けて別の名前にする。
        ///
        /// 上書きはしない。計測のやり直しで前回のデータを失うのが一番まずいため。
        /// </summary>
        /// <param name="exists">
        /// そのフォルダが既にあるかを答える関数。テストから差し替えられるようにしてある。
        /// </param>
        /// <returns>
        /// 決まった保存先と、指定された名前から変えたかどうか。
        /// 変えた場合は呼び出し側が計測前に知らせる。
        /// </returns>
        public static ResolvedDestination ResolveUnique(
            string? saveRoot, string fallbackRoot, string? name, Func<string, bool> exists)
        {
            if (exists == null) throw new ArgumentNullException(nameof(exists));

            string requested = SanitizeFolderName(name);
            string root = string.IsNullOrWhiteSpace(saveRoot) ? fallbackRoot : saveRoot!.Trim();
            if (string.IsNullOrWhiteSpace(root))
                throw new ArgumentException("保存先が空です。", nameof(fallbackRoot));

            string candidate = Path.Combine(root, requested);
            if (!exists(candidate)) return new ResolvedDestination(candidate, requested, false);

            // 2 から順に試す。上限を置くのは、万一 exists が常に true を返しても止まらないため。
            for (int n = 2; n <= 9999; n++)
            {
                string suffixed = $"{requested}_{n}";
                candidate = Path.Combine(root, suffixed);
                if (!exists(candidate)) return new ResolvedDestination(candidate, suffixed, true);
            }

            // ここまで来ることは実際には無い。最後の手段として日時を付ける。
            string fallbackName = $"{requested}_{DateTime.Now:yyyyMMdd_HHmmss}";
            return new ResolvedDestination(Path.Combine(root, fallbackName), fallbackName, true);
        }

        /// <summary>
        /// 名前の末尾の数字を1つ進める。被験者01 → 被験者02。
        /// 末尾が数字でなければそのまま返す。
        ///
        /// 桁数は保たれる(01 → 02)。桁が足りなくなったら増える(09 → 10、99 → 100)。
        /// 計測ごとに名前を打ち直す手間を省くためのもので、推測が外れても
        /// 利用者が欄を直せばよい。
        /// </summary>
        public static string NextName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return name ?? "";

            string text = name!;
            int end = text.Length;
            int start = end;
            while (start > 0 && char.IsAsciiDigit(text[start - 1])) start--;
            if (start == end) return text;   // 末尾が数字ではない

            string digits = text.Substring(start, end - start);
            if (!long.TryParse(digits, out long value)) return text;   // 桁が多すぎる等

            string incremented = (value + 1).ToString();
            // 元の桁数に合わせる(01 → 02)。桁が増えたらそのまま伸ばす。
            if (incremented.Length < digits.Length)
                incremented = incremented.PadLeft(digits.Length, '0');

            return text.Substring(0, start) + incremented;
        }
    }

    /// <summary>決まった保存先。</summary>
    /// <param name="FolderPath">保存先のフォルダ。</param>
    /// <param name="FolderName">そのフォルダの名前。</param>
    /// <param name="WasRenamed">
    /// 指定された名前が既に使われていて、別の名前にしたか。
    /// true なら計測前に利用者へ知らせる。
    /// </param>
    public sealed record ResolvedDestination(string FolderPath, string FolderName, bool WasRenamed);
}
