using System;
using System.Collections.Generic;
using System.Linq;

namespace tobiiEyetrackerAnalysis
{
    /// <summary>
    /// 記録中にキーを押した瞬間。時刻は視線データと同じ基準(そのファイルの最初の有効サンプル=0秒)。
    ///
    /// 記録側(eyeTrack.exe)は視線1サンプルごとに「そのときキーが押されていたか」を
    /// 同じ行に書いている。つまりキーの時刻は視線の時刻とそのまま揃っているので、
    /// 別の時計を合わせる必要がない。
    /// </summary>
    public sealed class GazeKeyMark
    {
        /// <summary>押した瞬間の時刻[秒]。押しっぱなしの間は最初の1回だけ。</summary>
        public double TimeSec { get; init; }

        /// <summary>どのキーか。データの見出し(例: enter_key)をそのまま持つ。</summary>
        public string KeyName { get; init; } = "";

        public override string ToString() => $"{GazeKeyRanges.DisplayName(KeyName)} @ {TimeSec:0.00}秒";
    }

    /// <summary>押したキーから区間を作るときの、区切り方。</summary>
    public enum KeyRangeMode
    {
        /// <summary>
        /// 押して開始・もう一度押して終了。1回目〜2回目、3回目〜4回目…が区間になる。
        /// 2回目〜3回目(見る所を移している間)は<b>区間にしない</b>ので、
        /// 7点を順に注視するような課題で、移動中を捨てて注視中だけを比べられる。
        /// </summary>
        Toggle,

        /// <summary>
        /// 押すたびに次の区間へ。1回目〜2回目、2回目〜3回目…と続けて区間にする。
        /// 切れ目で1回だけ押す使い方(捨てる所が無い記録)向け。
        /// </summary>
        Consecutive,
    }

    /// <summary>
    /// 押したキーを目印にして、解析する時間範囲を作る。
    ///
    /// 「見ている間だけキーで囲っておき、その区間ごとに集計する」という使い方のためのもの。
    /// 秒数を数えて打ち込む必要がなくなる。キーは押しっぱなしにする必要はなく、
    /// 押した瞬間だけを見る(押しっぱなしは読み込み側で1回に数えている)。
    /// </summary>
    public static class GazeKeyRanges
    {
        /// <summary>データの見出しを、画面に出す短い名前にする。</summary>
        public static string DisplayName(string? column)
        {
            if (string.IsNullOrWhiteSpace(column)) return "キー";

            string name = column.Trim();
            if (name.EndsWith("_key", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);

            return name.Length == 0 ? "キー" : char.ToUpperInvariant(name[0]) + name.Substring(1);
        }

        /// <summary>
        /// 押した目印から区間を作る。
        ///
        /// 既定は<see cref="KeyRangeMode.Toggle"/>(押して開始・もう一度押して終了)。
        /// 最後の押しが閉じられていない場合は「そこから末尾まで」にする。
        /// 1回だけ押した場合も同じで、「ここから見てほしい」を取りこぼさない。
        /// </summary>
        /// <param name="marks">1ファイルぶんの押した瞬間(時刻の昇順)。</param>
        /// <param name="keyName">使うキーの見出し。null または空なら、最初に見つかったキーを使う。</param>
        /// <param name="mode">区切り方。</param>
        public static List<AnalysisTimeRange> Between(
            IReadOnlyList<GazeKeyMark>? marks, string? keyName = null, KeyRangeMode mode = KeyRangeMode.Toggle)
        {
            var ranges = new List<AnalysisTimeRange>();
            if (marks == null || marks.Count == 0) return ranges;

            string? wanted = string.IsNullOrWhiteSpace(keyName) ? null : keyName;

            // キーを指定しない場合、複数のキーが混ざると区間の意味が変わってしまう。
            // 最初に押されたキーだけに揃える。
            wanted ??= marks[0].KeyName;

            List<double> times = marks
                .Where(m => string.Equals(m.KeyName, wanted, StringComparison.OrdinalIgnoreCase))
                .Select(m => m.TimeSec)
                .OrderBy(t => t)
                .ToList();

            if (times.Count == 0) return ranges;

            // 押しっぱなし(開きっぱなし)で終わった分は、末尾までを1区間にする。
            if (times.Count % 2 == 1 && mode == KeyRangeMode.Toggle)
            {
                if (AnalysisTimeRange.TryCreate(times[times.Count - 1], null, out AnalysisTimeRange tail))
                    ranges.Add(tail);
            }
            else if (times.Count == 1)
            {
                if (AnalysisTimeRange.TryCreate(times[0], null, out AnalysisTimeRange only)) ranges.Add(only);
                return ranges;
            }

            int step = mode == KeyRangeMode.Toggle ? 2 : 1;
            for (int i = 0; i + 1 < times.Count; i += step)
            {
                if (AnalysisTimeRange.TryCreate(times[i], times[i + 1], out AnalysisTimeRange range))
                    ranges.Add(range);
            }

            return ranges.OrderBy(r => r.StartSec ?? 0).ToList();
        }

        /// <summary>区切り方を画面に出すときの一文。</summary>
        public static string Describe(KeyRangeMode mode) => mode switch
        {
            KeyRangeMode.Consecutive => "押すたびに次の区間へ",
            _ => "押して開始・もう一度押して終了",
        };

        /// <summary>そのファイルで押されたキーの種類(押した記録があるものだけ)。</summary>
        public static List<string> KeysPressed(IReadOnlyList<GazeKeyMark>? marks)
        {
            var names = new List<string>();
            if (marks == null) return names;

            foreach (GazeKeyMark m in marks)
                if (!names.Contains(m.KeyName, StringComparer.OrdinalIgnoreCase)) names.Add(m.KeyName);

            return names;
        }
    }
}
