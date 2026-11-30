using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace tobiiEyetrackerAnalysis
{
    /// <summary>
    /// 統計を出す対象を時間で絞る。
    ///
    /// これまでは1ファイルの全体から平均・分散・BCEAを出していた。
    /// 「最初の数秒(慣れ・探索)を除く」「決めた長さだけで比べる」ために、
    /// 解析に渡す点を時間で切り出す。
    ///
    /// 基準はファイルごとの先頭(そのファイルの最初の有効サンプル)で、0秒から数える。
    /// 被験者ごとに記録開始の時刻は違うため、絶対時刻で切ると比較にならない。
    /// 計算そのもの(平均・分散・BCEA・固視判定)には手を入れず、入力の点列だけを絞る。
    /// </summary>
    public sealed class AnalysisTimeRange
    {
        /// <summary>切らない(これまで通り全体)。</summary>
        public static readonly AnalysisTimeRange Full = new AnalysisTimeRange(null, null);

        private AnalysisTimeRange(double? startSec, double? endSec)
        {
            StartSec = startSec;
            EndSec = endSec;
        }

        /// <summary>先頭から数えた開始秒。null は「最初から」。</summary>
        public double? StartSec { get; }

        /// <summary>先頭から数えた終了秒(この時刻を含む)。null は「最後まで」。</summary>
        public double? EndSec { get; }

        public bool IsFull => !StartSec.HasValue && !EndSec.HasValue;

        /// <summary>開始・終了から作る。開始が終了以降のときは作れない(切ると空になるため)。</summary>
        public static bool TryCreate(double? startSec, double? endSec, out AnalysisTimeRange range)
        {
            range = Full;

            if (startSec.HasValue && (double.IsNaN(startSec.Value) || startSec.Value < 0)) return false;
            if (endSec.HasValue && (double.IsNaN(endSec.Value) || endSec.Value <= 0)) return false;
            if (startSec.HasValue && endSec.HasValue && startSec.Value >= endSec.Value) return false;

            range = new AnalysisTimeRange(startSec, endSec);
            return true;
        }

        /// <summary>
        /// 入力欄の文字を秒として読む。
        ///
        /// 単位なしは**秒**(録画の自動停止は分だが、ここは秒のほうが刻みが細かい)。
        /// "90" = 90秒 / "1:30" = 1分30秒 / "90s" / "1.5m" / "1h" / 全角も可。
        /// 空欄は「指定なし」として true を返し、値は null になる。
        /// </summary>
        public static bool TryParseSeconds(string? text, out double? seconds)
        {
            seconds = null;
            if (string.IsNullOrWhiteSpace(text)) return true;   // 空欄は「端まで」

            string s = Normalize(text);
            if (s.Length == 0) return true;

            if (s.Contains(':')) return TryParseClock(s, out seconds);
            return TryParseNumberWithUnit(s, out seconds);
        }

        /// <summary>全角・単位の日本語表記・空白を、半角の計算しやすい形に直す。</summary>
        private static string Normalize(string text)
        {
            var sb = new StringBuilder(text.Length);
            foreach (char c in text.Trim())
            {
                char n = c switch
                {
                    >= '０' and <= '９' => (char)(c - '０' + '0'),
                    '．' => '.',
                    '：' => ':',
                    '時' => 'h',
                    '分' => 'm',
                    '秒' => 's',
                    _ => c,
                };

                if (n is ' ' or '　' or '間') continue;   // 「1時間」の「間」は読み飛ばす
                sb.Append(char.ToLowerInvariant(n));
            }
            return sb.ToString();
        }

        /// <summary>"1:30"(1分30秒) / "1:05:30"(1時間5分30秒)。分・秒が60以上なら読めない扱い。</summary>
        private static bool TryParseClock(string s, out double? seconds)
        {
            seconds = null;
            string[] parts = s.Split(':');
            if (parts.Length is not (2 or 3)) return false;

            var values = new double[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i])) return false;
                if (values[i] < 0) return false;
                if (i > 0 && values[i] >= 60) return false;   // 分・秒が60以上は打ち間違い
            }

            double total = parts.Length == 2
                ? values[0] * 60 + values[1]
                : values[0] * 3600 + values[1] * 60 + values[2];

            seconds = total;
            return true;
        }

        /// <summary>
        /// "90"(秒) / "90s" / "1.5m" / "1h"、および "1分30秒"(→"1m30s")のような続け書き。
        /// 続け書きは、数と単位の組を順に足していく。
        /// </summary>
        private static bool TryParseNumberWithUnit(string s, out double? seconds)
        {
            seconds = null;
            if (s.Length == 0) return false;

            double total = 0;
            int i = 0;
            bool any = false;

            while (i < s.Length)
            {
                int numStart = i;
                while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
                if (i == numStart) return false;   // 単位だけが続いている

                if (!double.TryParse(s[numStart..i], NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                    return false;
                if (value < 0) return false;

                // 単位が付いていなければ秒。末尾に数だけが残る "1m30" も秒として読む。
                double factor = 1;
                if (i < s.Length)
                {
                    factor = s[i] switch { 'h' => 3600, 'm' => 60, 's' => 1, _ => -1 };
                    if (factor < 0) return false;
                    i++;
                }

                total += value * factor;
                any = true;
            }

            if (!any) return false;

            seconds = total;
            return true;
        }

        // ---- 複数の範囲 ----
        // 7点を順に注視する課題のように、1つの記録の中に見たい所がいくつもあるときのため。
        // 1つの入力欄に「0-3, 5-8, 10-13」と並べて書けるようにする。

        /// <summary>範囲どうしの区切り(「0-3, 5-8」の , の位置)。</summary>
        private static readonly char[] ItemSeparators = { ',', '，', '、', ';', '；', '\u000A', '\u000D' };

        /// <summary>
        /// 1つの範囲の中での開始と終了の区切り。
        /// 「1:30-2:00」のように時計表記も通したいので、: は区切りに入れない。
        /// </summary>
        private static readonly char[] RangeSeparators = { '-', '－', '–', '—', '~', '～', '〜' };

        /// <summary>
        /// 入力欄の文字を範囲の一覧として読む。
        ///
        /// 「0-3」で1つ、「0-3, 5-8, 10-13」で3つ。開始を省けば先頭から、終了を省けば末尾まで。
        /// 空欄は「全体」1つとして返す(呼び出し側で場合分けせずに使えるように、空の一覧は返さない)。
        /// 読めなかったときは false を返し、画面に出せる理由を <paramref name="error"/> に入れる。
        /// </summary>
        public static bool TryParseList(string? text, out List<AnalysisTimeRange> ranges, out string? error)
        {
            ranges = new List<AnalysisTimeRange>();
            error = null;

            if (string.IsNullOrWhiteSpace(text))
            {
                ranges.Add(Full);
                return true;
            }

            foreach (string rawItem in text.Split(ItemSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                string item = rawItem.Trim();
                if (item.Length == 0) continue;

                int cut = item.IndexOfAny(RangeSeparators);
                if (cut < 0)
                {
                    error = $"「{item}」を範囲として読めません。「0-3」のように開始と終了をつないでください。";
                    return false;
                }

                string left = item.Substring(0, cut);
                string right = item.Substring(cut + 1);

                if (right.IndexOfAny(RangeSeparators) >= 0)
                {
                    error = $"「{item}」に区切りが多すぎます。範囲を増やすときは「0-3, 5-8」のように , で並べてください。";
                    return false;
                }

                if (!TryParseSeconds(left, out double? startSec))
                {
                    error = $"開始の時間を読み取れません: 「{left}」（「90」「1:30」「90s」のように入れてください）";
                    return false;
                }

                if (!TryParseSeconds(right, out double? endSec))
                {
                    error = $"終了の時間を読み取れません: 「{right}」（「90」「1:30」「90s」のように入れてください）";
                    return false;
                }

                if (!TryCreate(startSec, endSec, out AnalysisTimeRange range))
                {
                    error = $"「{item}」は開始が終了より後になっています。";
                    return false;
                }

                ranges.Add(range);
            }

            // 「, 」だけを打った場合など、1つも取れなかったときは全体として扱う。
            if (ranges.Count == 0) ranges.Add(Full);
            return true;
        }

        /// <summary>一覧が「切っていない」状態か(全体1つだけ)。</summary>
        public static bool IsWholeFile(IReadOnlyList<AnalysisTimeRange>? ranges)
            => ranges == null || ranges.Count == 0 || (ranges.Count == 1 && ranges[0].IsFull);

        /// <summary>この範囲に入る時刻か。時刻は点列の先頭から数えた相対秒。両端を含む。</summary>
        public bool Contains(double relativeSec)
            => relativeSec >= (StartSec ?? double.NegativeInfinity)
            && relativeSec <= (EndSec ?? double.PositiveInfinity);

        /// <summary>
        /// 複数の範囲のうち、どれかに入る点だけを残す。
        ///
        /// 表は範囲ごとに1行に分けるが、ヒートマップのように1枚にまとめて見せる所では
        /// 選んだ範囲を合わせた点を描きたいので、こちらを使う。
        /// </summary>
        public static List<GazePointData> TrimToAny(
            IReadOnlyList<AnalysisTimeRange>? ranges, List<GazePointData> points)
        {
            if (points == null) return new List<GazePointData>();
            if (IsWholeFile(ranges) || points.Count == 0) return points;

            double origin = points[0].TimeSec;
            var kept = new List<GazePointData>(points.Count);

            foreach (GazePointData p in points)
            {
                double t = p.TimeSec - origin;
                for (int i = 0; i < ranges!.Count; i++)
                {
                    if (!ranges[i].Contains(t)) continue;
                    kept.Add(p);
                    break;   // 範囲が重なっていても、同じ点を二重に数えないこと
                }
            }

            return kept;
        }

        /// <summary>範囲の一覧を一文にする。表の行名ではなく、状態表示に使う。</summary>
        public static string Describe(IReadOnlyList<AnalysisTimeRange>? ranges)
        {
            if (IsWholeFile(ranges)) return "全体";
            return string.Join("、", ranges!.Select(r => r.Describe()));
        }

        /// <summary>
        /// 点列を範囲で切り出す。基準はこの点列の先頭の時刻(そのファイルの0秒)。
        /// 元の列は変えず、新しい列を返す。
        /// </summary>
        public List<GazePointData> Trim(List<GazePointData> points)
        {
            if (points == null) return new List<GazePointData>();
            if (IsFull || points.Count == 0) return points;

            double origin = points[0].TimeSec;
            double start = StartSec ?? double.NegativeInfinity;
            double end = EndSec ?? double.PositiveInfinity;

            return points
                .Where(p =>
                {
                    double t = p.TimeSec - origin;
                    return t >= start && t <= end;
                })
                .ToList();
        }

        /// <summary>
        /// 範囲の両端をつなぐ記号。
        ///
        /// 見た目の同じ「〜」(WAVE DASH)ではなく「～」(FULLWIDTH TILDE)を使う。
        /// CSVはExcelに合わせてShift_JIS(CP932)で書き出しており、WAVE DASH は
        /// その表に無いため「?」に化けて、行名から区間が読めなくなる。
        /// </summary>
        public const char RangeMark = '～';

        /// <summary>画面に出す一文。どこを見ているかが分かるように、両端を書く。</summary>
        public string Describe()
        {
            if (IsFull) return "全体";

            string from = StartSec.HasValue ? Format(StartSec.Value) : "先頭";
            string to = EndSec.HasValue ? Format(EndSec.Value) : "末尾";
            return $"{from}{RangeMark}{to}";
        }

        /// <summary>秒を読みやすい形にする。60秒以上は「1分30秒」にする。</summary>
        public static string Format(double seconds)
        {
            if (seconds < 60) return $"{seconds.ToString("0.##", CultureInfo.InvariantCulture)}秒";

            int whole = (int)Math.Floor(seconds);
            double frac = seconds - whole;
            int m = whole / 60;
            double s = whole % 60 + frac;
            return $"{m}分{s.ToString("0.##", CultureInfo.InvariantCulture)}秒";
        }
    }
}
