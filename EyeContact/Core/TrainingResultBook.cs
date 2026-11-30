using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClosedXML.Excel;
using GazeTrainingCore;

namespace EyeContact
{
    /// <summary>
    /// アプリを開いてから終えた 1 回のプレイ。結果の表(Excel)の 1 行になる。
    /// 列(成績・設定・較正)は終えた時点で作っておく(後で設定や較正を変えても、この回の分のまま)。
    /// </summary>
    public sealed class TrainingPlayRecord
    {
        public required int Number { get; init; }
        /// <summary>課題の名前(シート名)。</summary>
        public required string Game { get; init; }
        public required DateTime FinishedAt { get; init; }
        public required string InputLabel { get; init; }
        /// <summary>一覧に出す短い成績。</summary>
        public required string ShortText { get; init; }
        /// <summary>「メモ」以外の列(終了日時・入力方式・成績・設定・較正)。</summary>
        public required IReadOnlyList<GameSummary.Column> Columns { get; init; }
        /// <summary>Excel に保存したか。</summary>
        public bool Saved { get; set; }
        /// <summary>保存したファイル(保存していなければ null)。</summary>
        public string? SavedTo { get; set; }

        /// <summary>この回の 1 行(memo は「メモ」の列に入れる)。</summary>
        public IReadOnlyList<GameSummary.Column> RowWithMemo(string memo)
        {
            var row = new List<GameSummary.Column>(Columns.Count + 1);
            row.Add(Columns[0]);                                         // 終了日時
            row.Add(new GameSummary.Column("メモ", string.IsNullOrWhiteSpace(memo) ? null : memo.Trim()));
            row.AddRange(Columns.Skip(1));
            return row;
        }
    }

    /// <summary>
    /// トレーニングの結果を Excel(.xlsx)に書く。課題ごとにシートを分け、1 回のプレイを 1 行にする。
    /// すでにあるファイルなら、課題のシートの最後の行の後に足す(今ある行は消さない・書き換えない)ので、過去の回と見比べられる。
    /// 列は 1 行目の見出しで照合する。新しい見出し(設定が増えた等)は右端に足し、その列の古い行は空欄のまま。
    /// </summary>
    public static class TrainingResultBook
    {
        /// <summary>
        /// rows を path に書く(無ければ作る)。書いた行の数を返す。
        /// ファイルが Excel などで開かれていると <see cref="IOException"/> になる。
        /// </summary>
        public static int Append(string path, IEnumerable<(string Sheet, IReadOnlyList<GameSummary.Column> Row)> rows)
        {
            bool exists = File.Exists(path);
            using var wb = exists ? new XLWorkbook(path) : new XLWorkbook();
            int written = 0;

            foreach (var group in rows.GroupBy(r => SafeSheetName(r.Sheet)))
            {
                IXLWorksheet ws = wb.Worksheets.TryGetWorksheet(group.Key, out var found) ? found : wb.Worksheets.Add(group.Key);

                // 1 行目の見出し → 列番号
                var headers = new Dictionary<string, int>(StringComparer.Ordinal);
                int lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
                for (int c = 1; c <= lastCol; c++)
                {
                    string h = ws.Cell(1, c).GetString().Trim();
                    if (h.Length > 0 && !headers.ContainsKey(h)) headers[h] = c;
                }

                // 足す行: 最後の行の次(空のシートなら、1 行目を見出しにして 2 行目から)
                int nextRow = Math.Max((ws.LastRowUsed()?.RowNumber() ?? 0) + 1, 2);

                foreach (var (_, row) in group)
                {
                    foreach (var col in row)
                    {
                        if (!headers.TryGetValue(col.Header, out int c))
                        {
                            c = ++lastCol;
                            headers[col.Header] = c;
                            var head = ws.Cell(1, c);
                            head.Value = col.Header;
                            head.Style.Font.Bold = true;
                            head.Style.Fill.BackgroundColor = XLColor.FromHtml("#DDEBF7");
                            ws.Column(c).Width = Math.Clamp(col.Header.Length * 2.2 + 2, 10, 40);
                        }
                        SetValue(ws.Cell(nextRow, c), col.Value);
                    }
                    nextRow++;
                    written++;
                }
                ws.SheetView.FreezeRows(1);   // 見出しを固定(下へ見ていっても何の列か分かるように)
            }

            if (exists) wb.Save();
            else wb.SaveAs(path);
            return written;
        }

        private static void SetValue(IXLCell cell, object? value)
        {
            switch (value)
            {
                case null:
                    break;   // 空欄
                case DateTime d:
                    cell.Value = d;
                    cell.Style.DateFormat.Format = "yyyy/mm/dd hh:mm:ss";
                    break;
                case double x:
                    if (double.IsFinite(x)) cell.Value = x;
                    break;
                case int i:
                    cell.Value = (double)i;
                    break;
                case bool b:
                    cell.Value = b ? "あり" : "なし";
                    break;
                case string s:
                    cell.Value = s;
                    break;
                default:
                    cell.Value = value.ToString() ?? string.Empty;
                    break;
            }
        }

        /// <summary>Excel のシート名に使えない文字を外し、31 文字までにする。</summary>
        private static string SafeSheetName(string name)
        {
            var chars = name.Where(ch => "[]:*?/\\".IndexOf(ch) < 0).ToArray();
            string s = new string(chars).Trim('\'');
            if (s.Length == 0) s = "結果";
            return s.Length > 31 ? s.Substring(0, 31) : s;
        }
    }
}
