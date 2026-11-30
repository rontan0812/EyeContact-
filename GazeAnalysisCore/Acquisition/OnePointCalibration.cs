using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using tobiiEyetrackerAnalysis;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>1点較正の判定に使う値。</summary>
    /// <param name="TrimStartSec">先頭から捨てる秒数。計測開始直後の取りこぼし・目の移動を除く。</param>
    /// <param name="TrimEndSec">末尾から捨てる秒数。終わりを察して目が動いた分を除く。</param>
    /// <param name="MinSamples">使う点の最小数。これより少なければ失敗にする。</param>
    /// <param name="MaxSpreadFractionOfHeight">
    /// ばらつき(中央値からの距離の中央値)の上限。モニタの高さに対する割合。
    /// 超えたら「点を見続けていなかった」とみなして失敗にする。
    /// </param>
    /// <param name="MaxOffsetFractionOfHeight">
    /// ずれの上限。モニタの高さに対する割合。
    /// これを超えるずれは機器側の較正が合っていない・別のものを見ていた可能性が高く、
    /// 平行移動で直すべきものではないので失敗にする。
    /// </param>
    public sealed record OnePointCalibrationOptions(
        double TrimStartSec = 0.3,
        double TrimEndSec = 0.2,
        int MinSamples = 20,
        double MaxSpreadFractionOfHeight = 0.06,
        double MaxOffsetFractionOfHeight = 0.25)
    {
        public static OnePointCalibrationOptions Default { get; } = new();
    }

    /// <summary>1点較正の結果。</summary>
    /// <param name="Succeeded">補正に使えるか。</param>
    /// <param name="FailureReason">失敗したときの理由(利用者に見せる文)。</param>
    /// <param name="TargetX">注視点の位置(正規化 0〜1)。</param>
    /// <param name="TargetY">同上。</param>
    /// <param name="MeasuredX">計測された視線の代表値(中央値、正規化)。点が無ければ NaN。</param>
    /// <param name="MeasuredY">同上。</param>
    /// <param name="OffsetX">視線に足す補正量(正規化)。= 注視点 − 計測値。</param>
    /// <param name="OffsetY">同上。</param>
    /// <param name="SpreadPx">ばらつき(中央値からの距離の中央値、物理px)。</param>
    /// <param name="UsedSamples">代表値の計算に使った点の数。</param>
    /// <param name="ValidSamples">有効だった点の数(切り捨て前)。</param>
    /// <param name="TotalRows">読んだ行の数(無効な行を含む)。</param>
    /// <param name="WidthPx">モニタの幅(物理px)。</param>
    /// <param name="HeightPx">モニタの高さ(物理px)。</param>
    public sealed record OnePointCalibrationResult(
        bool Succeeded,
        string? FailureReason,
        double TargetX,
        double TargetY,
        double MeasuredX,
        double MeasuredY,
        double OffsetX,
        double OffsetY,
        double SpreadPx,
        int UsedSamples,
        int ValidSamples,
        int TotalRows,
        int WidthPx,
        int HeightPx)
    {
        /// <summary>補正量(物理px)。右・下が正。</summary>
        public double OffsetXPx => OffsetX * WidthPx;

        /// <summary>補正量(物理px)。右・下が正。</summary>
        public double OffsetYPx => OffsetY * HeightPx;

        /// <summary>補正量の大きさ(物理px)。</summary>
        public double OffsetPx => Math.Sqrt(OffsetXPx * OffsetXPx + OffsetYPx * OffsetYPx);

        /// <summary>
        /// 視線がどちらにずれていたかを言葉で表す(補正はその逆向き)。
        /// 例: 「左に 23 px・上に 10 px ずれていました」。
        /// </summary>
        public string DescribeDeviation()
        {
            if (double.IsNaN(MeasuredX) || double.IsNaN(MeasuredY)) return "視線を取得できませんでした";

            // 計測値 − 注視点 = 視線のずれ。補正量の符号の逆。
            double dx = -OffsetXPx, dy = -OffsetYPx;
            string h = Math.Abs(dx) < 0.5 ? "左右 0 px" : (dx < 0 ? "左に " : "右に ") + $"{Math.Abs(dx):F0} px";
            string v = Math.Abs(dy) < 0.5 ? "上下 0 px" : (dy < 0 ? "上に " : "下に ") + $"{Math.Abs(dy):F0} px";
            return $"{h}・{v}";
        }
    }

    /// <summary>gaze_data.txt に補正を書き込んだ結果。</summary>
    /// <param name="Lines">補正後の行。</param>
    /// <param name="CorrectedRows">補正した行の数。</param>
    /// <param name="UntouchedRows">無効な視線のためそのままにした行の数(ヘッダー・空行は数えない)。</param>
    /// <param name="PushedOutOfRangeRows">補正で 0〜1 の外に出た行の数(読み込み時に無効扱いになる)。</param>
    public sealed record OnePointCalibrationApplyResult(
        IReadOnlyList<string> Lines, int CorrectedRows, int UntouchedRows, int PushedOutOfRangeRows);

    /// <summary>
    /// 画面の中央1点だけを見てもらって、視線データの平行なずれを直す簡易較正。
    ///
    /// Eye Tracker 5 の較正(Tobii 側の多点較正)は済んでいる前提で、その後に残る
    /// 頭の位置・座り直しによる「全体が同じ方向にずれる」分だけを直す。
    /// 拡大縮小や回転のずれは1点では求まらないので扱わない。
    ///
    /// 代表値は平均ではなく中央値を使う。瞬きの直前直後や一瞬の目の動きに引っ張られないため。
    /// </summary>
    public static class OnePointCalibration
    {
        /// <summary>
        /// 注視点を見ていた間の視線から補正量を求める。
        /// </summary>
        /// <param name="validPoints">有効な視線(時刻は先頭からの相対秒。<see cref="GazeDataLoader.Load"/> の結果)。</param>
        /// <param name="totalRows">無効な行も含めた行数(報告用)。</param>
        /// <param name="targetX">注視点の位置(正規化)。</param>
        /// <param name="targetY">同上。</param>
        /// <param name="widthPx">モニタの幅(物理px)。ばらつきと上限の判定に使う。</param>
        /// <param name="heightPx">モニタの高さ(物理px)。</param>
        public static OnePointCalibrationResult Compute(
            IReadOnlyList<GazePointData> validPoints, int totalRows,
            double targetX, double targetY, int widthPx, int heightPx,
            OnePointCalibrationOptions? options = null)
        {
            if (validPoints == null) throw new ArgumentNullException(nameof(validPoints));
            if (widthPx <= 0 || heightPx <= 0) throw new ArgumentOutOfRangeException(nameof(widthPx), "モニタの大きさが不正です。");
            options ??= OnePointCalibrationOptions.Default;

            OnePointCalibrationResult Fail(string reason, double mx = double.NaN, double my = double.NaN,
                                           double spread = double.NaN, int used = 0) =>
                new(false, reason, targetX, targetY, mx, my, 0, 0, spread, used,
                    validPoints.Count, totalRows, widthPx, heightPx);

            if (validPoints.Count == 0)
                return Fail("視線を1点も取得できませんでした。アイトラッカーが目を捉えているか確認してください。");

            double start = validPoints[0].TimeSec + options.TrimStartSec;
            double end = validPoints[validPoints.Count - 1].TimeSec - options.TrimEndSec;
            var used = validPoints
                .Where(p => p.TimeSec >= start && p.TimeSec <= end)
                .Where(p => !double.IsNaN(p.X) && !double.IsNaN(p.Y))
                .ToList();

            if (used.Count < options.MinSamples)
                return Fail($"使える視線が {used.Count} 点しかありません(最低 {options.MinSamples} 点)。" +
                            "瞬きが多い・目を捉えられていない可能性があります。", used: used.Count);

            double mx = Median(used.Select(p => p.X));
            double my = Median(used.Select(p => p.Y));

            // ばらつきは物理pxで測る(正規化座標は縦横で1の長さが違うため)。
            double spreadPx = Median(used.Select(p =>
            {
                double dx = (p.X - mx) * widthPx, dy = (p.Y - my) * heightPx;
                return Math.Sqrt(dx * dx + dy * dy);
            }));

            double maxSpreadPx = options.MaxSpreadFractionOfHeight * heightPx;
            if (spreadPx > maxSpreadPx)
                return Fail($"視線が安定していません(ばらつき {spreadPx:F0} px、上限 {maxSpreadPx:F0} px)。" +
                            "点を見続けてもらってからやり直してください。", mx, my, spreadPx, used.Count);

            double offX = targetX - mx, offY = targetY - my;
            double offPx = Math.Sqrt(Math.Pow(offX * widthPx, 2) + Math.Pow(offY * heightPx, 2));
            double maxOffPx = options.MaxOffsetFractionOfHeight * heightPx;
            if (offPx > maxOffPx)
                return Fail($"ずれが大きすぎます({offPx:F0} px、上限 {maxOffPx:F0} px)。" +
                            "別の場所を見ていたか、アイトラッカー本体の較正(Tobii Experience)が合っていない可能性があります。",
                            mx, my, spreadPx, used.Count);

            return new OnePointCalibrationResult(true, null, targetX, targetY, mx, my, offX, offY, spreadPx,
                used.Count, validPoints.Count, totalRows, widthPx, heightPx);
        }

        /// <summary>
        /// 視線データの行に補正量を足す。
        ///
        /// 列の読み方は <see cref="GazeDataLoader.Load"/> と同じにしてある
        /// (4列以上なら 3・4列目、3列なら 2・3列目が x・y)。それ以外の列には触らない。
        /// 無効な視線(読めない・NaN・0〜1 の外)はそのまま残す。補正で有効になってしまうのを防ぐため。
        /// </summary>
        public static OnePointCalibrationApplyResult Apply(IEnumerable<string> lines, double offsetX, double offsetY)
        {
            if (lines == null) throw new ArgumentNullException(nameof(lines));
            var ci = CultureInfo.InvariantCulture;
            var output = new List<string>();
            int corrected = 0, untouched = 0, pushedOut = 0;

            foreach (string line in lines)
            {
                if (string.IsNullOrWhiteSpace(line) || line.Contains("human_time") || line.Contains("x_position")
                    || line.StartsWith("#", StringComparison.Ordinal))
                {
                    output.Add(line);
                    continue;
                }

                string[] parts = line.Split('\t');
                int xi, yi;
                if (parts.Length >= 4) { xi = 2; yi = 3; }
                else if (parts.Length == 3) { xi = 1; yi = 2; }
                else { output.Add(line); untouched++; continue; }

                bool ok = double.TryParse(parts[xi], NumberStyles.Float, ci, out double x)
                        & double.TryParse(parts[yi], NumberStyles.Float, ci, out double y);
                if (!ok || double.IsNaN(x) || double.IsNaN(y) || x < 0 || x > 1 || y < 0 || y > 1)
                {
                    output.Add(line);
                    untouched++;
                    continue;
                }

                double nx = x + offsetX, ny = y + offsetY;
                if (nx < 0 || nx > 1 || ny < 0 || ny > 1) pushedOut++;

                parts[xi] = nx.ToString("F6", ci);
                parts[yi] = ny.ToString("F6", ci);
                output.Add(string.Join("\t", parts));
                corrected++;
            }

            return new OnePointCalibrationApplyResult(output, corrected, untouched, pushedOut);
        }

        /// <summary>補正前の視線データを残すファイル(.tsv にして、分析のファイル一覧に混ざらないようにする)。</summary>
        public static string RawGazePathFor(string gazeDataPath) => SiblingPath(gazeDataPath, "_raw.tsv");

        /// <summary>較正の結果と、較正中に取った視線を残すファイル。</summary>
        public static string CalibrationPathFor(string gazeDataPath) => SiblingPath(gazeDataPath, "_calibration.tsv");

        private static string SiblingPath(string gazeDataPath, string suffix)
        {
            string dir = Path.GetDirectoryName(gazeDataPath) ?? "";
            return Path.Combine(dir, Path.GetFileNameWithoutExtension(gazeDataPath) + suffix);
        }

        /// <summary>
        /// 較正の記録を作る。先頭の「#」行が結果、その後ろが較正中に取った視線データそのもの。
        /// 後から補正量を確かめ直したり、別の方法で計算し直したりできるようにする。
        /// </summary>
        public static string BuildCalibrationRecord(
            OnePointCalibrationResult r, DateTime calibratedAt, string monitorName, IEnumerable<string> rawCalibrationLines)
        {
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("# 1点較正(画面中央の点を見てもらい、視線の平行なずれを直す)");
            sb.AppendLine($"# calibrated_at\t{calibratedAt.ToString("yyyy-MM-dd HH:mm:ss", ci)}");
            sb.AppendLine($"# monitor\t{monitorName}\t{r.WidthPx}x{r.HeightPx}");
            sb.AppendLine($"# target_xy\t{r.TargetX.ToString("F6", ci)}\t{r.TargetY.ToString("F6", ci)}");
            sb.AppendLine($"# measured_median_xy\t{r.MeasuredX.ToString("F6", ci)}\t{r.MeasuredY.ToString("F6", ci)}");
            sb.AppendLine($"# offset_xy (added to gaze)\t{r.OffsetX.ToString("F6", ci)}\t{r.OffsetY.ToString("F6", ci)}");
            sb.AppendLine($"# offset_px\t{r.OffsetXPx.ToString("F1", ci)}\t{r.OffsetYPx.ToString("F1", ci)}");
            sb.AppendLine($"# spread_px (median distance from median)\t{r.SpreadPx.ToString("F1", ci)}");
            sb.AppendLine($"# samples used/valid/rows\t{r.UsedSamples}\t{r.ValidSamples}\t{r.TotalRows}");
            foreach (string line in rawCalibrationLines) sb.AppendLine(line);
            return sb.ToString();
        }

        private static double Median(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(v => v).ToList();
            if (sorted.Count == 0) return double.NaN;
            int mid = sorted.Count / 2;
            return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
        }
    }
}
