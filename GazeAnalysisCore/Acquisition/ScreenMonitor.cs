using System;
using System.Collections.Generic;
using System.Linq;

namespace TobiiEyetrackerAnalysis.Acquisition
{
    /// <summary>
    /// モニタ1台分の情報。範囲はすべて**物理px**。
    ///
    /// WPF の SystemParameters や Screen.Bounds は DPI 仮想化の影響を受けうるので、
    /// 録画対象の指定にはこれを使い、Win32 の GetMonitorInfo が返す物理 px をそのまま使う
    /// (アプリは PerMonitorV2 なので、この値は実際のピクセルと一致する)。
    /// </summary>
    /// <param name="DeviceName">OSが付けている名前(\\.\DISPLAY1 など)。</param>
    /// <param name="LeftPx">仮想デスクトップ上の左端(物理px)。</param>
    /// <param name="TopPx">同・上端。</param>
    /// <param name="WidthPx">幅(物理px)。</param>
    /// <param name="HeightPx">高さ(物理px)。</param>
    /// <param name="IsPrimary">主モニタか。</param>
    public sealed record ScreenMonitor(
        string DeviceName, int LeftPx, int TopPx, int WidthPx, int HeightPx, bool IsPrimary)
    {
        /// <summary>
        /// モニタ選択欄に出す表示名。番号は一覧での位置(1始まり)。
        ///
        /// 座標(LeftPx/TopPx)は出さない。対象の特定には使っているが、選ぶときの手がかりには
        /// ならないため(どちらのモニタかは名前と解像度で分かる)。
        /// </summary>
        public string LabelWithIndex(int oneBasedIndex) =>
            $"{oneBasedIndex}. {DeviceName}  {WidthPx}×{HeightPx} px"
            + (IsPrimary ? "  [主]" : "");

        /// <summary>範囲の中心(物理px)。HMONITOR を引き当てるのに使う。</summary>
        public (int X, int Y) CenterPx => (LeftPx + WidthPx / 2, TopPx + HeightPx / 2);
    }

    /// <summary>設定に覚えたモニタと、今つながっているモニタの突き合わせ方。</summary>
    public enum MonitorMatchKind
    {
        /// <summary>名前も範囲も一致。</summary>
        Exact,
        /// <summary>範囲は一致するが名前が違う。差し替え等。そのまま使って差し支えない。</summary>
        BoundsOnly,
        /// <summary>名前と大きさは一致するが位置が動いている。配置変更。使えるが一応知らせる。</summary>
        NameAndSize,
    }

    /// <param name="Monitor">今つながっているモニタのうち、設定に対応するもの。</param>
    /// <param name="Kind">どの程度一致したか。</param>
    public sealed record MonitorMatch(ScreenMonitor Monitor, MonitorMatchKind Kind);

    /// <summary>
    /// 設定に覚えた録画対象モニタを、今つながっているモニタに引き当てる。
    ///
    /// 一覧の番号で覚えると、モニタの接続順やWindows側の配置変更で番号が入れ替わり、
    /// 黙って別のモニタを録画してしまう。名前と物理pxの範囲で突き合わせる。
    /// </summary>
    public static class MonitorSelection
    {
        /// <returns>対応するモニタ。見つからなければ null(選び直してもらう)。</returns>
        public static MonitorMatch? FindBestMatch(
            IReadOnlyList<ScreenMonitor> monitors,
            string? deviceName, int? leftPx, int? topPx, int? widthPx, int? heightPx)
        {
            if (monitors == null) throw new ArgumentNullException(nameof(monitors));
            if (leftPx == null || topPx == null || widthPx == null || heightPx == null) return null;

            bool SameBounds(ScreenMonitor m) =>
                m.LeftPx == leftPx && m.TopPx == topPx &&
                m.WidthPx == widthPx && m.HeightPx == heightPx;
            bool SameName(ScreenMonitor m) =>
                deviceName != null && string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase);

            ScreenMonitor? exact = monitors.FirstOrDefault(m => SameBounds(m) && SameName(m));
            if (exact != null) return new MonitorMatch(exact, MonitorMatchKind.Exact);

            ScreenMonitor? byBounds = monitors.FirstOrDefault(SameBounds);
            if (byBounds != null) return new MonitorMatch(byBounds, MonitorMatchKind.BoundsOnly);

            ScreenMonitor? byNameAndSize = monitors.FirstOrDefault(
                m => SameName(m) && m.WidthPx == widthPx && m.HeightPx == heightPx);
            if (byNameAndSize != null) return new MonitorMatch(byNameAndSize, MonitorMatchKind.NameAndSize);

            return null;
        }
    }
}
