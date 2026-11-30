using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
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
        /// 画面ごとに ● を出して見てもらい、Eye Tracker 5 のモニタを決める。決まったら覚えて、その旨の文を返す。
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
            return (outcome.Found, $"Eye Tracker 5 は「{ScreenMonitors.Label(monitors, Math.Max(0, index))}」でした。覚えました。");
        }
    }
}
