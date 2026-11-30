using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace GazeAnalysisCore.Sota
{
    /// <summary>「右を向いて」「左を向いて」の伝え方。</summary>
    public enum SotaCueMode
    {
        /// <summary>言葉と、手を上げる(両方)。</summary>
        VoiceAndHand,
        /// <summary>手を上げるだけ(言葉がわからない人向け)。</summary>
        HandOnly,
        /// <summary>言葉だけ。</summary>
        VoiceOnly,
    }

    /// <summary>右・左を向く課題の 1 回分の結果。</summary>
    /// <param name="Trial">何回目か(1 から)。</param>
    /// <param name="Target">向いてほしい向き(相手から見た右・左)。</param>
    /// <param name="Cue">伝え方。</param>
    /// <param name="SotaHand">Sota が上げた手(Sota から見た右・左)。手を上げなければ null。</param>
    /// <param name="Success">決めた時間、指示した向きを向き続けられたか。</param>
    /// <param name="FirstTurn">合図のあと最初に向いた向き(Sota を見ている・顔が無い、は除く)。どこも向かなければ None。</param>
    /// <param name="ReactionSec">合図から、指示した向きを最初に向くまで(秒)。向かなければ null。</param>
    /// <param name="CueStartLocal">合図を出し始めた PC の時刻。</param>
    public sealed record SotaDirectionTrialResult(
        int Trial, SotaLookDirection Target, SotaCueMode Cue, SotaLookDirection? SotaHand,
        bool Success, SotaLookDirection FirstTurn, double? ReactionSec, DateTime CueStartLocal)
    {
        /// <summary>最初に反対を向いた(左右の取り違え)。</summary>
        public bool WrongFirst => FirstTurn != SotaLookDirection.None && FirstTurn != Target;
    }

    /// <summary>右・左を向く課題の 1 セッション(何回か続けて行った分)のまとめ。トレーニングの結果一覧(Excel)の 1 行になる。</summary>
    /// <param name="Trials">行った回数。</param>
    /// <param name="Successes">成功した回数。</param>
    /// <param name="WrongFirst">最初に反対を向いた回数。</param>
    /// <param name="MeanReactionSec">成功した回の、向くまでの秒の平均(成功が無ければ null)。</param>
    /// <param name="RightSuccesses">右の指示で成功した回数。</param>
    /// <param name="RightTrials">右の指示の回数。</param>
    /// <param name="LeftSuccesses">左の指示で成功した回数。</param>
    /// <param name="LeftTrials">左の指示の回数。</param>
    public sealed record SotaDirectionSummary(
        int Trials, int Successes, int WrongFirst, double? MeanReactionSec,
        int RightSuccesses, int RightTrials, int LeftSuccesses, int LeftTrials)
    {
        /// <summary>成功率(0〜1)。回数 0 なら 0。</summary>
        public double SuccessRate => Trials == 0 ? 0 : (double)Successes / Trials;

        public static SotaDirectionSummary From(IReadOnlyCollection<SotaDirectionTrialResult> results)
        {
            var ok = results.Where(r => r.Success && r.ReactionSec.HasValue).Select(r => r.ReactionSec!.Value).ToList();
            return new SotaDirectionSummary(
                results.Count,
                results.Count(r => r.Success),
                results.Count(r => r.WrongFirst),
                ok.Count > 0 ? ok.Average() : null,
                results.Count(r => r.Target == SotaLookDirection.Right && r.Success),
                results.Count(r => r.Target == SotaLookDirection.Right),
                results.Count(r => r.Target == SotaLookDirection.Left && r.Success),
                results.Count(r => r.Target == SotaLookDirection.Left));
        }
    }

    /// <summary>
    /// 右・左を向く課題(Sota が「右を向いて」と言い、手を上げて向きを伝える。向けたらほめる)の、画面や Sota に依らない部分。
    /// 出す順番・1 回分の判定・結果の CSV。
    /// </summary>
    public static class SotaDirectionTask
    {
        /// <summary>
        /// 相手に向いてほしい向きを伝えるために上げる Sota の手(Sota から見た右・左)。
        /// mirror = true なら鏡のように上げる: Sota は相手と向き合っているので、相手の右側に見えるのは Sota の左手。
        /// mirror = false なら言葉と同じ側の手(相手の「右」に Sota の右手。相手からは左側に見える)。
        /// </summary>
        public static SotaLookDirection SotaHandFor(SotaLookDirection target, bool mirror)
        {
            if (target is not (SotaLookDirection.Right or SotaLookDirection.Left))
                throw new ArgumentException("右か左だけ", nameof(target));
            if (!mirror) return target;
            return target == SotaLookDirection.Right ? SotaLookDirection.Left : SotaLookDirection.Right;
        }

        /// <summary>
        /// 出す順番。右と左を同じ数(奇数なら 1 つ差)にし、同じ向きが 3 回続かないように並べる。
        /// </summary>
        public static List<SotaLookDirection> MakeOrder(int count, Random rng)
        {
            if (count <= 0) return new List<SotaLookDirection>();
            for (int attempt = 0; attempt < 200; attempt++)
            {
                var list = new List<SotaLookDirection>(count);
                int right = count / 2 + (count % 2 == 1 && rng.Next(2) == 0 ? 1 : 0);
                for (int i = 0; i < count; i++) list.Add(i < right ? SotaLookDirection.Right : SotaLookDirection.Left);
                for (int i = list.Count - 1; i > 0; i--)
                {
                    int j = rng.Next(i + 1);
                    (list[i], list[j]) = (list[j], list[i]);
                }
                bool ok = true;
                for (int i = 2; i < list.Count && ok; i++)
                    if (list[i] == list[i - 1] && list[i] == list[i - 2]) ok = false;
                if (ok) return list;
            }
            // 並べられないこと(右左の数が大きく違う)は無いが、念のため交互にする
            return Enumerable.Range(0, count).Select(i => i % 2 == 0 ? SotaLookDirection.Right : SotaLookDirection.Left).ToList();
        }

        public static string DirectionText(SotaLookDirection d) => d switch
        {
            SotaLookDirection.Right => "右",
            SotaLookDirection.Left => "左",
            SotaLookDirection.Up => "上",
            SotaLookDirection.Down => "下",
            SotaLookDirection.Center => "Sota",
            _ => "",
        };

        public static string CueText(SotaCueMode c) => c switch
        {
            SotaCueMode.VoiceAndHand => "言葉+手",
            SotaCueMode.HandOnly => "手だけ",
            _ => "言葉だけ",
        };

        public static string ToCsv(IEnumerable<SotaDirectionTrialResult> results)
        {
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder("trial,cue_start,target,cue,sota_hand,success,first_turn,wrong_first,reaction_sec\n");
            foreach (var r in results)
            {
                sb.Append(r.Trial).Append(',')
                  .Append(r.CueStartLocal.ToString("yyyy-MM-dd HH:mm:ss.fff", ci)).Append(',')
                  .Append(r.Target.ToString().ToLowerInvariant()).Append(',')
                  .Append(r.Cue switch { SotaCueMode.VoiceAndHand => "voice_hand", SotaCueMode.HandOnly => "hand", _ => "voice" }).Append(',')
                  .Append(r.SotaHand?.ToString().ToLowerInvariant() ?? "").Append(',')
                  .Append(r.Success ? '1' : '0').Append(',')
                  .Append(r.FirstTurn.ToString().ToLowerInvariant()).Append(',')
                  .Append(r.WrongFirst ? '1' : '0').Append(',')
                  .Append(r.ReactionSec?.ToString("F2", ci) ?? "").Append('\n');
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// 1 回分の判定。合図からの経過秒と、そのときの向き(ならした後)を順に入れる。
    /// 指示した向きを holdSec 秒続けて向いたら成功。
    /// </summary>
    public sealed class SotaDirectionTrialJudge
    {
        private readonly SotaLookDirection _target;
        private readonly double _holdSec;
        private double? _onTargetSince;

        public SotaDirectionTrialJudge(SotaLookDirection target, double holdSec)
        {
            _target = target;
            _holdSec = holdSec;
        }

        public bool Succeeded { get; private set; }
        public SotaLookDirection FirstTurn { get; private set; } = SotaLookDirection.None;
        public double? ReactionSec { get; private set; }

        /// <summary>1 つ入れる。成功したら true。</summary>
        public bool Add(double sec, SotaLookDirection dir)
        {
            if (Succeeded) return true;
            if (FirstTurn == SotaLookDirection.None && dir is not (SotaLookDirection.None or SotaLookDirection.Center))
                FirstTurn = dir;
            if (dir == _target)
            {
                ReactionSec ??= sec;
                _onTargetSince ??= sec;
                if (sec - _onTargetSince.Value >= _holdSec) Succeeded = true;
            }
            else
            {
                _onTargetSince = null;
            }
            return Succeeded;
        }
    }
}
