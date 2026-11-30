using System;
using System.Collections.Generic;
using System.Linq;

namespace GazeTrainingCore
{
    // ============================================================
    //  GameSummary — 1 回のプレイを「1 行」にまとめる(過去の回と見比べるための表の 1 行)。
    //
    //  試行ごとの明細(各 Result の ToTrialCsv)とは別に、課題ごとの主な成績を見出し付きの列で返す。
    //  Excel への書き出し(シート・追記)は UI 側(TrainingResultBook)の責務で、ここは列を組み立てるだけ。
    //  見出しは追記のときの照合キーになるので、変えると別の列として足される(古いファイルとずれる)点に注意。
    //  UI 非依存。
    // ============================================================
    public static class GameSummary
    {
        /// <summary>1 列(見出しと値)。値は数値(double)・文字列・日時・null(空欄)のどれか。</summary>
        public sealed record Column(string Header, object? Value);

        /// <summary>課題の名前(Excel のシート名にも使う)。</summary>
        public static string GameName(object result) => result switch
        {
            SessionResult => "持続性注意課題",
            SymbolCancellationResult => "記号抹消課題",
            DelayedRpsResult => "後出しじゃんけん",
            MemoryMatchResult => "神経衰弱",
            _ => "その他",
        };

        /// <summary>入力方式のコード(mouse / gaze_et5)。</summary>
        public static string InputMethod(object result) => result switch
        {
            SessionResult r => r.InputMethod,
            SymbolCancellationResult r => r.InputMethod,
            DelayedRpsResult r => r.InputMethod,
            MemoryMatchResult r => r.InputMethod,
            _ => "mouse",
        };

        /// <summary>入力方式の表示名。</summary>
        public static string InputLabel(object result) =>
            InputMethod(result) == "gaze_et5" ? "視線(Eye Tracker 5)" : "マウス";

        /// <summary>課題を始めた時刻(結果に無ければ null)。</summary>
        public static DateTime? StartedAt(object result) => result switch
        {
            SessionResult r => r.StartedAt,
            SymbolCancellationResult r => r.StartedAt,
            DelayedRpsResult r => r.StartedAt,
            MemoryMatchResult r => r.StartedAt,
            _ => null,
        };

        /// <summary>一覧に出す短い成績(1 行)。</summary>
        public static string ShortText(object result) => result switch
        {
            SessionResult r => $"正答率 {r.Accuracy * 100:F0}%・正反応 {r.HitCount}/{r.TargetCount}・見逃し {r.MissCount}・誤反応 {r.FalseAlarmCount}",
            SymbolCancellationResult r => $"{(r.Completed ? "完走" : "時間切れ")}・正しく消した {r.CancelledCount}/{r.TargetTotal}・誤って消した {r.FalseCancellationCount}",
            DelayedRpsResult r => $"正答 {r.CorrectCount}/{r.TrialTotal}",
            MemoryMatchResult r => $"{(r.Completed ? "クリア" : "中断")}・そろえた組 {r.MatchedPairs}/{r.PairTotal}・手数 {r.TurnCount}",
            _ => string.Empty,
        };

        /// <summary>
        /// 課題ごとの成績の列(1 回 = 1 行)。視線で操作したときは、見失った回数と秒数の列も値を入れる(マウスは空欄)。
        /// </summary>
        public static IReadOnlyList<Column> Metrics(object result)
        {
            var cols = result switch
            {
                SessionResult r => Sustained(r),
                SymbolCancellationResult r => Symbol(r),
                DelayedRpsResult r => Rps(r),
                MemoryMatchResult r => Memory(r),
                _ => new List<Column>(),
            };
            if (result is IGazeLossRecord g)
            {
                bool gaze = InputMethod(result) == "gaze_et5";
                cols.Add(new Column("視線が途切れた回数", gaze ? (double)g.GazeLossCount : null));
                cols.Add(new Column("視線が途切れた合計(秒)", gaze ? Round(g.GazeLossSec, 2) : null));
            }
            return cols;
        }

        // ---- 課題ごと ----

        private static List<Column> Sustained(SessionResult r) => new()
        {
            new("試行数", (double)r.Trials.Count),
            new("目標の数", (double)r.TargetCount),
            new("正反応", (double)r.HitCount),
            new("見逃し", (double)r.MissCount),
            new("誤反応", (double)r.FalseAlarmCount),
            new("正棄却", (double)r.CorrectRejectionCount),
            new("得点", (double)r.Score),
            new("正答率(%)", Round(r.Accuracy * 100, 1)),
            new("正反応率(%)", Percent(r.HitCount, r.TargetCount)),
            new("誤反応率(%)", Percent(r.FalseAlarmCount, r.NonTargetCount)),
            new("平均反応時間(ms)", r.HitCount > 0 ? Round(r.MeanReactionTimeSec * 1000, 0) : null),
            new("反応時間のSD(ms)", r.HitCount > 1 ? Round(r.ReactionTimeSd * 1000, 0) : null),
        };

        private static List<Column> Symbol(SymbolCancellationResult r) => new()
        {
            new("結果", r.Completed ? "完走" : "時間切れ"),
            new("完走タイム(秒)", r.CompletionTimeSec.HasValue ? Round(r.CompletionTimeSec.Value, 1) : null),
            new("経過時間(秒)", Round(r.ElapsedSec, 1)),
            new("ターゲットの数", (double)r.TargetTotal),
            new("正しく消した", (double)r.CancelledCount),
            new("見逃し", (double)r.MissCount),
            new("誤って消した(回)", (double)r.FalseCancellationCount),
            new("誤って消した(記号の数)", (double)r.ErrorMarkedDistractorCount),
            new("抹消率(%)", Round(r.CancellationRate * 100, 1)),
            new("正確性(%)", Round(r.Accuracy * 100, 1)),
            new("1個あたり(秒)", r.CancelledCount > 0 ? Round(r.MeanSecPerTarget, 2) : null),
        };

        private static List<Column> Rps(DelayedRpsResult r)
        {
            var cols = new List<Column>
            {
                new("問題数", (double)r.TrialTotal),
                new("正答", (double)r.CorrectCount),
                new("誤答", (double)r.IncorrectCount),
                new("正答率(%)", Percent(r.CorrectCount, r.TrialTotal)),
                new("平均反応時間(正答, ms)", r.CorrectCount > 0 ? Round(r.MeanReactionTimeSec * 1000, 0) : null),
                new("反応時間のSD(ms)", r.CorrectCount > 1 ? Round(r.ReactionTimeSd * 1000, 0) : null),
            };
            // 指示ごと(「負けろ」が抑制の目安)。出していない指示は空欄。
            var byGoal = r.GoalBreakdown().ToDictionary(s => s.Goal);
            foreach (RpsGoal goal in Enum.GetValues<RpsGoal>())
            {
                string label = goal switch { RpsGoal.Win => "勝て", RpsGoal.Lose => "負けろ", _ => "あいこ" };
                byGoal.TryGetValue(goal, out var s);
                bool has = s != null && s.Count > 0;
                cols.Add(new Column($"「{label}」正答率(%)", has ? Percent(s!.CorrectCount, s.Count) : null));
                cols.Add(new Column($"「{label}」平均反応時間(ms)",
                    has && s!.MeanReactionTimeSec.HasValue ? Round(s.MeanReactionTimeSec.Value * 1000, 0) : null));
            }
            return cols;
        }

        private static List<Column> Memory(MemoryMatchResult r) => new()
        {
            new("結果", r.Completed ? "クリア" : "中断"),
            new("組の数", (double)r.PairTotal),
            new("そろえた組", (double)r.MatchedPairs),
            new("手数", (double)r.TurnCount),
            new("合わなかった回数", (double)r.MismatchCount),
            new("効率(%)", Round(r.Efficiency * 100, 1)),
            new("所要時間(秒)", Round(r.ElapsedSec, 1)),
            new("1組あたり(秒)", r.MatchedPairs > 0 ? Round(r.MeanSecPerPair, 1) : null),
        };

        // ---- 数の丸め ----

        private static object? Percent(int count, int total) =>
            total > 0 ? Round(100.0 * count / total, 1) : null;

        private static object? Round(double value, int digits) =>
            double.IsFinite(value) ? Math.Round(value, digits) : null;
    }
}
