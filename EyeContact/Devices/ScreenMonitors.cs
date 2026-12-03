using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using TobiiEyetrackerAnalysis.Acquisition;

namespace EyeContact
{
    /// <summary>
    /// 接続されているモニタを物理pxで列挙する。
    /// 返す <see cref="ScreenMonitor"/> 自体は UI も Win32 も伴わないので Core 側にある。
    /// </summary>
    internal static class ScreenMonitors
    {
        /// <summary>
        /// モニタの見える部分の幅(mm)。モニタが知らせる値(EDID)。取れなければ null。
        /// 較正の精度を「60 cm から見た角度」に直すのに使う(目安。モニタによっては正しくない値を返す)。
        /// </summary>
        public static double? PhysicalWidthMm(ScreenMonitor m)
        {
            try
            {
                IntPtr dc = CreateDC("DISPLAY", m.DeviceName, null, IntPtr.Zero);
                if (dc == IntPtr.Zero) return null;
                try
                {
                    int mm = GetDeviceCaps(dc, HORZSIZE);
                    return mm >= 150 && mm <= 2000 ? mm : null;   // 0 や明らかにおかしい値は使わない
                }
                finally { DeleteDC(dc); }
            }
            catch (Exception) { return null; }
        }

        private const int HORZSIZE = 4;

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateDC(string driver, string device, string? output, IntPtr initData);

        [DllImport("gdi32.dll")]
        private static extern int GetDeviceCaps(IntPtr hdc, int index);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        public static IReadOnlyList<ScreenMonitor> Enumerate()
        {
            var list = new List<ScreenMonitor>();
            bool Callback(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data)
            {
                var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfo(hMonitor, ref info))
                {
                    var r = info.rcMonitor;
                    list.Add(new ScreenMonitor(
                        info.szDevice ?? "(unknown)",
                        r.left, r.top, r.right - r.left, r.bottom - r.top,
                        (info.dwFlags & MONITORINFOF_PRIMARY) != 0));
                }
                return true;   // 続行
            }

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero);
            return list;
        }

        /// <summary>そのウィンドウが一番多く載っているモニタ。取れなければ null。</summary>
        public static ScreenMonitor? FromWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            IntPtr hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (hMonitor == IntPtr.Zero) return null;
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfo(hMonitor, ref info)) return null;
            var r = info.rcMonitor;
            return new ScreenMonitor(info.szDevice ?? "(unknown)", r.left, r.top, r.right - r.left, r.bottom - r.top,
                (info.dwFlags & MONITORINFOF_PRIMARY) != 0);
        }

        /// <summary>
        /// ウィンドウを、指定したモニタに最大化して出し直す(物理 px で動かす。PerMonitorV2 なので
        /// DPI の違うモニタへ移っても WPF 側が大きさを合わせる)。
        /// </summary>
        /// <summary>
        /// 一覧に出す名前。「1. 右のモニター(DISPLAY2) 1920×1080 px [主]」のように、並び方(左・右・上・下)を入れる。
        /// 先頭の番号はこの一覧での順番で、Windows の設定画面や Tobii の画面の番号とは関係が無いため、
        /// 置き場所の言葉で見分けられるようにする。
        /// </summary>
        public static string Label(IReadOnlyList<ScreenMonitor> all, int index)
        {
            var m = all[index];
            string pos = PositionWord(all, index);
            string name = pos.Length > 0 ? $"{pos}のモニター({m.DeviceName.TrimStart('\\', '.')})" : m.DeviceName;
            return $"{index + 1}. {name}  {m.WidthPx}×{m.HeightPx} px" + (m.IsPrimary ? "  [主]" : "");
        }

        /// <summary>そのモニターの置き場所の言葉(左・右・中央・上・下)。1 枚なら空。</summary>
        public static string PositionWord(IReadOnlyList<ScreenMonitor> all, int index)
        {
            if (all.Count < 2) return string.Empty;
            double minX = all.Min(a => a.CenterPx.X), maxX = all.Max(a => a.CenterPx.X);
            double minY = all.Min(a => a.CenterPx.Y), maxY = all.Max(a => a.CenterPx.Y);
            bool horizontal = (maxX - minX) >= (maxY - minY);
            var order = all.Select((a, i) => (i, key: horizontal ? a.CenterPx.X : a.CenterPx.Y))
                           .OrderBy(t => t.key).Select(t => t.i).ToList();
            int rank = order.IndexOf(index);
            if (all.Count == 2) return horizontal ? (rank == 0 ? "左" : "右") : (rank == 0 ? "上" : "下");
            if (all.Count == 3 && horizontal) return rank switch { 0 => "左", 1 => "中央", _ => "右" };
            return horizontal ? $"左から{rank + 1}番目" : $"上から{rank + 1}番目";
        }

        public static void MoveMaximizedTo(System.Windows.Window window, ScreenMonitor monitor)
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            window.WindowState = System.Windows.WindowState.Normal;
            int w = Math.Max(200, Math.Min(900, monitor.WidthPx - 80));
            int h = Math.Max(200, Math.Min(700, monitor.HeightPx - 80));
            SetWindowPos(hwnd, IntPtr.Zero, monitor.LeftPx + 40, monitor.TopPx + 40, w, h, SWP_NOZORDER);
            window.WindowState = System.Windows.WindowState.Maximized;
        }

        /// <summary>窓を、そのモニタの真ん中に、決めた大きさ(px)で置く。</summary>
        public static void MoveCenteredTo(System.Windows.Window window, ScreenMonitor monitor, int widthPx, int heightPx)
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int w = Math.Min(widthPx, monitor.WidthPx - 40), h = Math.Min(heightPx, monitor.HeightPx - 40);
            SetWindowPos(hwnd, IntPtr.Zero, monitor.LeftPx + (monitor.WidthPx - w) / 2, monitor.TopPx + (monitor.HeightPx - h) / 2, w, h, SWP_NOZORDER);
        }

        // ---- Win32 ----

        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const uint SWP_NOZORDER = 0x0004;

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        private const int MONITORINFOF_PRIMARY = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int left, top, right, bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);
    }
}
