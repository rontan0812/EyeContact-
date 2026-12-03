using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using TobiiEyetrackerAnalysis.Acquisition;

namespace EyeContact
{
    /// <summary>
    /// Eye Tracker 5 が付いているモニタ。「自動で調べる」(画面ごとに ● を見てもらう)で最初に 1 回決め、設定に覚える。
    /// 計測・較正・トレーニング(患者の画面)はこのモニタを使う。
    /// </summary>
    public static class Et5Monitor
    {
        /// <summary>覚えているモニタを、今つながっているモニタに引き当てる。決まっていなければ null。</summary>
        public static ScreenMonitor? Current()
        {
            var s = AppSettingsStore.Current;
            if (s.Et5MonitorWidthPx == null) return null;
            try
            {
                return MonitorSelection.FindBestMatch(ScreenMonitors.Enumerate(),
                    s.Et5MonitorDeviceName, s.Et5MonitorLeftPx, s.Et5MonitorTopPx, s.Et5MonitorWidthPx, s.Et5MonitorHeightPx)?.Monitor;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Eye Tracker 5 のモニタとして覚える。前のモニタで取った較正は使わない。</summary>
        public static void Remember(ScreenMonitor m)
        {
            var s = AppSettingsStore.Current;
            bool changed = !(s.Et5MonitorLeftPx == m.LeftPx && s.Et5MonitorTopPx == m.TopPx &&
                             s.Et5MonitorWidthPx == m.WidthPx && s.Et5MonitorHeightPx == m.HeightPx);
            s.Et5MonitorDeviceName = m.DeviceName;
            s.Et5MonitorLeftPx = m.LeftPx;
            s.Et5MonitorTopPx = m.TopPx;
            s.Et5MonitorWidthPx = m.WidthPx;
            s.Et5MonitorHeightPx = m.HeightPx;
            AppSettingsStore.Save();
            if (changed) CalibrationService.Shared.Forget("モニタを決め直したため、較正を消しました。");
        }

        /// <summary>窓がいちばん多く載っているモニタ。</summary>
        public static ScreenMonitor? Of(Window w)
        {
            try { return ScreenMonitors.FromWindow(new WindowInteropHelper(w).Handle); }
            catch (Exception) { return null; }
        }

        public static bool Same(ScreenMonitor a, ScreenMonitor b) =>
            a.LeftPx == b.LeftPx && a.TopPx == b.TopPx && a.WidthPx == b.WidthPx && a.HeightPx == b.HeightPx;

        /// <summary>
        /// モニタごとに大きな番号の札を出し、Eye Tracker 5 が付いているモニタの札の「このモニタにする」を押して決める。
        /// 機器がつながっていなくても決められる。モニタが 1 枚ならそれに決める。決まったらその旨の文を返す(やめたら Found は null)。
        /// </summary>
        public static async Task<(ScreenMonitor? Found, string Message)> ChooseByLabelAsync(Window owner)
        {
            var (found, msg) = await ChooseByLabelCoreAsync(owner);
            return (found, await WithTobiiSync(owner, found, msg));
        }

        /// <summary>
        /// 選んだモニタに、Tobii 側の画面設定(Eye Tracker 5 が追跡する画面)も合わせる。違っていれば確かめてから書き換える。
        /// 結果の文を元の文の後ろに足して返す。
        /// </summary>
        private static async Task<string> WithTobiiSync(Window owner, ScreenMonitor? found, string message)
        {
            if (found == null) return message;
            string? sync = await TobiiDisplaySync.EnsureAsync(owner, found);
            return sync == null ? message : message + "\n" + sync;
        }

        private static Task<(ScreenMonitor? Found, string Message)> ChooseByLabelCoreAsync(Window owner)
        {
            IReadOnlyList<ScreenMonitor> monitors;
            try { monitors = ScreenMonitors.Enumerate(); }
            catch (Exception ex) { return Task.FromResult<(ScreenMonitor?, string)>((null, "モニタの一覧を取れませんでした: " + ex.Message)); }
            if (monitors.Count == 0) return Task.FromResult<(ScreenMonitor?, string)>((null, "モニタが見つかりませんでした。"));
            if (monitors.Count == 1)
            {
                Remember(monitors[0]);
                return Task.FromResult<(ScreenMonitor?, string)>((monitors[0], "モニタが 1 枚なので、このモニタにしました。"));
            }

            var done = new TaskCompletionSource<(ScreenMonitor?, string)>();
            var windows = new List<Window>();
            bool finished = false;
            void Finish(ScreenMonitor? m, string msg)
            {
                // 先に「終わった」にしてから札を閉じる。閉じたときの Closed(=やめる)が後から結果を上書きしないように。
                if (finished) return;
                finished = true;
                if (m != null) Remember(m);
                done.TrySetResult((m, msg));
                foreach (var w in windows) { try { w.Close(); } catch (InvalidOperationException) { } }
            }

            for (int i = 0; i < monitors.Count; i++)
            {
                var m = monitors[i];
                string label = ScreenMonitors.Label(monitors, i);
                var choose = new Button
                {
                    Content = "このモニタにする", FontSize = 30, FontWeight = FontWeights.Bold, Padding = new Thickness(30, 12, 30, 12),
                    Background = new SolidColorBrush(Color.FromRgb(0x2E, 0xA0, 0x43)), Foreground = Brushes.White, Margin = new Thickness(0, 10, 0, 10),
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                choose.Click += (_, _) => Finish(m, $"Eye Tracker 5 のモニタを「{label}」にしました。");
                var cancel = new Button { Content = "やめる", FontSize = 20, Padding = new Thickness(20, 6, 20, 6), HorizontalAlignment = HorizontalAlignment.Center };
                cancel.Click += (_, _) => Finish(null, "選ぶのをやめました。");
                var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                panel.Children.Add(new TextBlock { Text = (i + 1).ToString(), FontSize = 150, FontWeight = FontWeights.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center });
                panel.Children.Add(new TextBlock { Text = label, FontSize = 18, Foreground = Brushes.LightGray, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center });
                panel.Children.Add(new TextBlock { Text = "Eye Tracker 5 がこのモニタに付いていれば、押してください", FontSize = 20, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) });
                panel.Children.Add(choose);
                panel.Children.Add(cancel);
                var w = new Window
                {
                    Content = new Border { Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x63, 0x9C)), BorderBrush = Brushes.White, BorderThickness = new Thickness(4), Child = panel },
                    WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = true,
                    WindowStartupLocation = WindowStartupLocation.Manual, Owner = owner, Width = 700, Height = 520,
                };
                w.SourceInitialized += (_, _) => ScreenMonitors.MoveCenteredTo(w, m, 900, 640);
                w.Closed += (_, _) => Finish(null, "選ぶのをやめました。");
                windows.Add(w);
            }
            foreach (var w in windows) w.Show();
            return done.Task;
        }

        /// <summary>
        /// 画面ごとに ● を出して見てもらい、Eye Tracker 5 のモニタを決める(視線で調べる。ラベルで選べないときの別の手段)。決まったら覚えて、その旨の文を返す。
        /// 決まらなければ理由の文を返す(Found は null)。
        /// </summary>
        public static async Task<(ScreenMonitor? Found, string Message)> FindAsync(Window owner)
        {
            IReadOnlyList<ScreenMonitor> monitors;
            try { monitors = ScreenMonitors.Enumerate(); }
            catch (Exception ex) { return (null, "モニタの一覧を取れませんでした: " + ex.Message); }
            if (monitors.Count == 0) return (null, "モニタが見つかりませんでした。");

            if (MessageBox.Show(owner,
                    "モニタを 1 枚ずつ、真ん中に ● を出します(1 枚 3 秒)。\n" +
                    "Eye Tracker 5 の前に座って、出た ● を見てください。",
                    "Eye Tracker 5 の画面を調べる", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK)
                return (null, "調べるのをやめました。");

            var outcome = await Et5MonitorFinder.FindAsync(monitors, owner);
            if (outcome.Error != null) return (null, outcome.Error);
            if (outcome.Found == null)
                return (null, "はっきり分かりませんでした。● をしっかり見ていたか、Eye Tracker 5 の前に座っていたかを確かめて、もう一度調べてください。");

            Remember(outcome.Found);
            int index = monitors.ToList().IndexOf(outcome.Found);
            return (outcome.Found, await WithTobiiSync(owner, outcome.Found,
                $"Eye Tracker 5 は「{ScreenMonitors.Label(monitors, Math.Max(0, index))}」でした。"));
        }
    }
}
