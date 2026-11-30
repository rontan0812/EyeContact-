using System;
using System.Windows;
using System.Windows.Media;

namespace EyeContact
{
    /// <summary>
    /// 画面の大きさに合わせて、文字・ボタン・余白をまとめて拡大縮小する(トレーニングの画面)。
    ///
    /// 文字の大きさは 1366×768(DIP)の画面で読みやすいように決めてある。窓がそれより大きければ拡大し、
    /// 小さければ縮める(倍率 = 幅の比と高さの比の小さい方。0.8〜2.0 倍、0.05 刻み)。
    /// 大きさは DIP で測るので、Windows の表示の拡大率(125% など)も考えに入る。
    /// LayoutTransform で拡大するので、課題の的の位置・視線の位置(PointFromScreen)は、拡大した後の画面と合ったままになる。
    /// </summary>
    internal static class UiScale
    {
        public const double DesignWidth = 1366, DesignHeight = 768;
        public const double Min = 0.8, Max = 2.0;

        /// <summary>窓の大きさが変わるたびに、target(省略時は窓の中身)の倍率を合わせ直す。</summary>
        public static void Attach(Window window, FrameworkElement? target = null)
        {
            void Apply()
            {
                var t = target ?? window.Content as FrameworkElement;
                if (t == null) return;
                double s = ScaleFor(window.ActualWidth, window.ActualHeight);
                if (t.LayoutTransform is ScaleTransform st && Math.Abs(st.ScaleX - s) < 1e-3) return;
                t.LayoutTransform = Math.Abs(s - 1) < 1e-3 ? Transform.Identity : new ScaleTransform(s, s);
            }
            window.SizeChanged += (_, _) => Apply();
            window.Loaded += (_, _) => Apply();
            window.StateChanged += (_, _) => Apply();
        }

        /// <summary>窓の大きさ(DIP)に対する倍率。</summary>
        public static double ScaleFor(double width, double height)
        {
            if (width <= 0 || height <= 0) return 1;
            double s = Math.Min(width / DesignWidth, height / DesignHeight);
            s = Math.Clamp(s, Min, Max);
            return Math.Round(s * 20) / 20;
        }
    }
}
