using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace GazeTrainingCore
{
    // ============================================================
    //  GameResultCsv — トレーニングゲーム結果をCSVに書き出すための共通ヘルパー(§31 拡張性改善)。
    //
    //  §29(DwellTracker)・§30(RunGame/IGameResultView)に続く、拡張性改善の3つ目。
    //  各ゲームのResultクラス(SessionResult/SymbolCancellationResult/DelayedRpsResult/
    //  MemoryMatchResult)が持つ ToTrialCsv() メソッドから呼ばれる、行の組み立てとエスケープだけを
    //  担う薄いユーティリティ。ファイルへの書き出し(SaveFileDialog・文字コードの選択)はUI側
    //  (MainWindow)の責務なので、ここでは文字列(CSVテキスト)を返すところまでしかやらない。
    //  UI 非依存 — WPF型に一切依存しないため、GazeVerification からも直接呼んで検証できる。
    // ============================================================
    public static class GameResultCsv
    {
        /// <summary>数値のフォーマットに使う不変カルチャ。桁区切り記号や小数点が実行環境のロケールに
        /// 左右されないようにする(CSVを他の解析ツールで読む際の互換性のため)。</summary>
        public static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

        /// <summary>値をCSVのフィールドとして安全な形にする。カンマ・ダブルクォート・改行を
        /// 含む場合のみダブルクォートで囲む(含まない場合はそのまま。他のCSV出力箇所と同じ流儀)。</summary>
        public static string Quote(string? value)
        {
            value ??= string.Empty;
            return value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0
                ? $"\"{value.Replace("\"", "\"\"")}\""
                : value;
        }

        /// <summary>1行ぶんのセルをカンマ区切りで結合する(各セルはQuote済みとして扱う)。</summary>
        public static string Row(IEnumerable<string> cells) => string.Join(",", cells.Select(Quote));

        /// <summary>ヘッダ行＋データ行から完全なCSVテキストを組み立てる(改行はLF)。</summary>
        public static string Build(IEnumerable<string> header, IEnumerable<IEnumerable<string>> rows)
        {
            var sb = new StringBuilder();
            sb.Append(Row(header)).Append('\n');
            foreach (var row in rows)
                sb.Append(Row(row)).Append('\n');
            return sb.ToString();
        }

        /// <summary>
        /// 組み立て済みの CSV(先頭がヘッダ行)の各行の末尾に、同じ値の列を 1 つ足す。
        /// 課題の結果に「どの較正を使ったか」を残すのに使う(どの課題の CSV にも同じ形で足せるように)。
        /// ダブルクォートの中の改行は行の区切りとみなさない。空の CSV はそのまま返す。
        /// </summary>
        public static string AppendColumn(string csv, string name, string value)
        {
            if (string.IsNullOrEmpty(csv)) return csv;
            var sb = new StringBuilder(csv.Length + 64);
            bool inQuotes = false, header = true, lineHasContent = false;
            string cell(bool h) => "," + Quote(h ? name : value);
            for (int i = 0; i < csv.Length; i++)
            {
                char c = csv[i];
                if (c == '"') inQuotes = !inQuotes;
                bool lineEnd = !inQuotes && (c == '\n' || (c == '\r' && (i + 1 >= csv.Length || csv[i + 1] != '\n')));
                bool crlf = !inQuotes && c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n';
                if (lineEnd || crlf)
                {
                    if (lineHasContent) sb.Append(cell(header));
                    header = header && !lineHasContent;
                    lineHasContent = false;
                    sb.Append(c);
                    if (crlf) { sb.Append('\n'); i++; }
                    continue;
                }
                sb.Append(c);
                lineHasContent = true;
            }
            if (lineHasContent) sb.Append(cell(header));
            return sb.ToString();
        }

        /// <summary>セッション開始からの相対秒(OnsetTimeSec等)を絶対時刻の文字列に変換する。
        /// 将来、この試行と同時刻の視線データ(タイムスタンプ)を突き合わせる際のキーになる。
        /// relSec が null(未反応など)なら空文字を返す。</summary>
        public static string AbsTime(DateTime startedAt, double? relSec) =>
            relSec.HasValue
                ? startedAt.AddSeconds(relSec.Value).ToString("yyyy-MM-dd HH:mm:ss.fff", Ci)
                : string.Empty;
    }
}
