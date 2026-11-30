using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>
    /// 計測の後に、視線がうまく取れていたかを見る判定の値。
    /// 瞬きは 1 分に 15〜20 回・1 回 0.1〜0.4 秒なので、瞬きだけで取れない割合は多くて 1 割ほど、
    /// 続けて取れない長さは 0.5 秒ほどまで。それを大きく超えたら、瞬き以外(顔が外れた・機器が目を見失った)とみなす。
    /// </summary>
    /// <param name="MaxInvalidFraction">取れなかった点の割合がこれ以上なら、測り直しをすすめる。</param>
    /// <param name="MaxInvalidRunSec">続けて取れなかった長さがこれ以上の所があれば、測り直しをすすめる。</param>
    /// <param name="DefaultSampleIntervalSec">機器の時計から間隔が分からないときの、1 点の間隔(Eye Tracker 5 は約 33 Hz)。</param>
    public sealed record RecordingQualityOptions(
        double MaxInvalidFraction = 0.2,
        double MaxInvalidRunSec = 2.0,
        double DefaultSampleIntervalSec = 1.0 / 33)
    {
        public static RecordingQualityOptions Default { get; } = new();
    }

    /// <summary>計測した視線データの取れ方。</summary>
    /// <param name="Rows">視線の行の数(見出し・空行を除く)。</param>
    /// <param name="Invalid">取れなかった行の数(-1・NaN・画面の外・読めない行)。</param>
    /// <param name="LongestInvalidSec">続けて取れなかったいちばん長い所(秒)。</param>
    /// <param name="LongInvalidRuns">続けて取れなかった長さが上限以上の所の数。</param>
    /// <param name="SampleIntervalSec">1 点の間隔(秒)。機器の時計の差の中央値。</param>
    /// <param name="RetakeRecommended">測り直しをすすめるか。</param>
    /// <param name="Reasons">すすめる理由(画面に出す文)。</param>
    public sealed record RecordingQuality(
        int Rows, int Invalid, double LongestInvalidSec, int LongInvalidRuns, double SampleIntervalSec,
        bool RetakeRecommended, IReadOnlyList<string> Reasons)
    {
        /// <summary>取れなかった割合(0〜1)。行が無ければ 1。</summary>
        public double InvalidFraction => Rows == 0 ? 1 : (double)Invalid / Rows;

        /// <summary>計測の長さ(秒、行の数 × 間隔)。</summary>
        public double DurationSec => Rows * SampleIntervalSec;
    }

    /// <summary>
    /// 計測した視線データ(eyeTrack.exe の TSV)を見て、視線がうまく取れていなかったら測り直しをすすめる。
    /// 取れなかった点は、eyeTrack.exe が -1 を書く(または NaN・画面の外)。
    /// </summary>
    public static class RecordingQualityCheck
    {
        public static RecordingQuality Assess(IEnumerable<string> lines, RecordingQualityOptions? options = null)
        {
            options ??= RecordingQualityOptions.Default;
            var ci = CultureInfo.InvariantCulture;
            var valid = new List<bool>();
            var deviceUs = new List<double>();
            foreach (string line in lines)
            {
                if (string.IsNullOrWhiteSpace(line) || line.Contains("human_time") || line.Contains("x_position")
                    || line.StartsWith("#", StringComparison.Ordinal)) continue;
                string[] p = line.Split('\t');
                int xi, yi;
                if (p.Length >= 4) { xi = 2; yi = 3; }
                else if (p.Length == 3) { xi = 1; yi = 2; }
                else { valid.Add(false); continue; }
                bool ok = double.TryParse(p[xi], NumberStyles.Float, ci, out double x)
                        & double.TryParse(p[yi], NumberStyles.Float, ci, out double y);
                valid.Add(ok && !double.IsNaN(x) && !double.IsNaN(y) && x >= 0 && x <= 1 && y >= 0 && y <= 1);
                if (p.Length >= 4 && double.TryParse(p[1], NumberStyles.Float, ci, out double us)) deviceUs.Add(us);
            }

            double interval = SampleInterval(deviceUs) ?? options.DefaultSampleIntervalSec;
            int invalid = valid.Count(v => !v);
            int longest = 0, run = 0, longRuns = 0;
            int longLimit = (int)Math.Ceiling(options.MaxInvalidRunSec / interval);
            foreach (bool v in valid.Append(true))   // 最後に「取れた」を足して、終わりの取れない区間も数える
            {
                if (!v) { run++; continue; }
                if (run > 0)
                {
                    longest = Math.Max(longest, run);
                    if (run >= longLimit) longRuns++;
                }
                run = 0;
            }

            var reasons = new List<string>();
            int rows = valid.Count;
            double frac = rows == 0 ? 1 : (double)invalid / rows;
            double longestSec = longest * interval;
            if (rows == 0 || invalid == rows)
                reasons.Add("視線が 1 点も取れていません(Eye Tracker 5 が目をとらえていなかった可能性があります)。");
            else
            {
                if (frac >= options.MaxInvalidFraction)
                    reasons.Add($"視線が取れなかった点が {frac:P0} あります(瞬きだけなら多くて 1 割ほど)。");
                if (longestSec >= options.MaxInvalidRunSec)
                    reasons.Add($"視線が続けて {longestSec:F1} 秒取れなかった所があります(瞬きは 0.5 秒ほどまで)" +
                                (longRuns > 1 ? $"。{options.MaxInvalidRunSec:F0} 秒以上の所が {longRuns} か所。" : "。"));
            }
            return new RecordingQuality(rows, invalid, longestSec, longRuns, interval, reasons.Count > 0, reasons);
        }

        /// <summary>機器の時計(µs)の、となり合う差の中央値(秒)。出だしの跳び(数秒〜数日)に引っぱられないよう中央値。</summary>
        private static double? SampleInterval(List<double> us)
        {
            var d = new List<double>();
            for (int i = 1; i < us.Count; i++)
            {
                double v = us[i] - us[i - 1];
                if (v > 0 && v < 1_000_000) d.Add(v);
            }
            if (d.Count < 3) return null;
            d.Sort();
            double med = d[d.Count / 2] / 1e6;
            return med > 0.001 && med < 0.2 ? med : null;
        }
    }
}
