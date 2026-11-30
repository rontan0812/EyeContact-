using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using TobiiEyetrackerAnalysis.Acquisition;

namespace EyeContact
{
    /// <summary>
    /// Eye Tracker 5 が付いている(Tobii Experience で選んである)モニターを、実際に見てもらって見つける。
    ///
    /// Eye Tracker 5 の視線は「Tobii で選んである画面の全体に対する 0〜1」で届くので、
    /// モニターを 1 枚ずつ、真ん中に ● を出して見てもらうと、
    /// ・Eye Tracker 5 の画面のときは、視線が (0.5, 0.5) の近くに集まる
    /// ・別の画面のときは、視線が 0〜1 の外になるか、届かない(Eye Tracker 5 の画面を見ていないため)
    /// ので、真ん中の近くに集まった点がいちばん多いモニターを選ぶ。
    /// アプリの較正は使わない(ずれていても真ん中の近くには来る)。視線は判定に使うだけで保存しない。
    /// </summary>
    internal static class Et5MonitorFinder
    {
        /// <summary>● を出してから測り始めるまで(目を動かす時間。秒)。</summary>
        private const int SettleMs = 1000;
        /// <summary>1 枚あたり測る時間(ミリ秒)。</summary>
        private const int MeasureMs = 2000;
        /// <summary>「真ん中の近く」とみなす距離(Tobii の画面に対する 0〜1 の距離)。</summary>
        private const double NearCenter = 0.3;
        /// <summary>見つかったとみなす、真ん中の近くの点の数の下限(Eye Tracker 5 は毎秒 30 点以上)。</summary>
        private const int MinGood = 10;

        public sealed record Score(ScreenMonitor Monitor, int Good, int Total);

        public sealed record Outcome(ScreenMonitor? Found, IReadOnlyList<Score> Scores, string? Error);

        /// <summary>
        /// モニターを 1 枚ずつ調べる。Eye Tracker 5 につながらないときは Error に理由を入れて返す。
        /// 見つからない(どの画面もはっきりしない)ときは Found が null。
        /// </summary>
        public static async Task<Outcome> FindAsync(IReadOnlyList<ScreenMonitor> monitors, Window owner)
        {
            var stream = Et5GazeStream.Shared;
            stream.Acquire();
            try
            {
                // つながるまで待つ(最大 5 秒)。
                for (int i = 0; i < 50 && stream.State != Et5GazeState.Connected; i++)
                {
                    if (stream.State is Et5GazeState.NoDll or Et5GazeState.Error) break;
                    await Task.Delay(100);
                }
                if (stream.State != Et5GazeState.Connected)
                    return new Outcome(null, Array.Empty<Score>(),
                        "Eye Tracker 5 につながりませんでした。USB と Tobii Experience を確かめてください。" +
                        (stream.LastError != null ? "\n" + stream.LastError : string.Empty));

                var scores = new List<Score>();
                for (int i = 0; i < monitors.Count; i++)
                {
                    var target = CreateTargetWindow(monitors[i], i + 1, monitors.Count, owner);
                    target.Show();
                    try
                    {
                        await Task.Delay(SettleMs);
                        stream.StartCapture();
                        await Task.Delay(MeasureMs);
                        var samples = stream.StopCapture();
                        int good = samples.Count(s => s.X >= 0 && s.X <= 1 && s.Y >= 0 && s.Y <= 1 &&
                                                      Math.Sqrt((s.X - 0.5) * (s.X - 0.5) + (s.Y - 0.5) * (s.Y - 0.5)) <= NearCenter);
                        scores.Add(new Score(monitors[i], good, samples.Count));
                    }
                    finally
                    {
                        target.Close();
                    }
                }

                var ranked = scores.OrderByDescending(s => s.Good).ToList();
                if (ranked.Count == 0 || ranked[0].Good < MinGood)
                    return new Outcome(null, scores, null);
                int second = ranked.Count > 1 ? ranked[1].Good : 0;
                // 2 番目の倍より多いときだけ決める(どちらでも見えてしまう置き方などで、迷ったら決めない)。
                return ranked[0].Good >= 2 * second
                    ? new Outcome(ranked[0].Monitor, scores, null)
                    : new Outcome(null, scores, null);
            }
            finally
            {
                stream.Release();
            }
        }

        /// <summary>そのモニターいっぱいに、真ん中の ● と案内を出す窓。</summary>
        private static Window CreateTargetWindow(ScreenMonitor monitor, int number, int count, Window owner)
        {
            var grid = new Grid { Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)) };
            grid.Children.Add(new TextBlock
            {
                Text = $"真ん中の ● を見てください({number} / {count} 枚目)",
                Foreground = Brushes.White, FontSize = 40, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 80, 0, 0),
            });
            grid.Children.Add(new Ellipse
            {
                Width = 70, Height = 70, Fill = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            });
            grid.Children.Add(new Ellipse
            {
                Width = 18, Height = 18, Fill = new SolidColorBrush(Color.FromRgb(0xE5, 0x39, 0x35)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            });

            var w = new Window
            {
                Content = grid,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                Topmost = true,
                WindowStartupLocation = WindowStartupLocation.Manual,
                WindowState = WindowState.Normal,
                Owner = owner,
            };
            w.SourceInitialized += (_, _) => ScreenMonitors.MoveMaximizedTo(w, monitor);
            return w;
        }
    }
}
