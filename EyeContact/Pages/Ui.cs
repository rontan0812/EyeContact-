using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace EyeContact
{
    /// <summary>画面を組み立てる小さな部品(どの画面でも同じ見た目にするため)。</summary>
    public static class Ui
    {
        public static readonly Brush Bg = Freeze(new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)));
        public static readonly Brush CardBg = Freeze(new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x30)));
        public static readonly Brush TextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xDC)));
        public static readonly Brush DimBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)));
        public static readonly Brush OkBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x9C, 0xE0, 0xA6)));
        public static readonly Brush WarnBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xB7, 0x4D)));
        public static readonly Brush OkBg = Freeze(new SolidColorBrush(Color.FromRgb(0x1E, 0x3A, 0x24)));
        public static readonly Brush WarnBg = Freeze(new SolidColorBrush(Color.FromRgb(0x3D, 0x2C, 0x14)));
        public static readonly Brush Blue = Freeze(new SolidColorBrush(Color.FromRgb(0x0E, 0x63, 0x9C)));
        public static readonly Brush Red = Freeze(new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28)));

        private static Brush Freeze(Brush b) { b.Freeze(); return b; }

        public static TextBlock Heading(string text) =>
            new() { Text = text, Style = (Style)Application.Current.FindResource("Heading") };

        public static TextBlock Text(string text, double size = 19, Brush? color = null, FontWeight? weight = null) => new()
        {
            Text = text, FontSize = size, Foreground = color ?? TextBrush, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10), FontWeight = weight ?? FontWeights.Normal,
        };

        public static Button Primary(string text, Action onClick)
        {
            var b = new Button { Content = text, Style = (Style)Application.Current.FindResource("PrimaryButton"), HorizontalAlignment = HorizontalAlignment.Left };
            b.Click += (_, _) => onClick();
            return b;
        }

        public static Button Sub(string text, Action onClick, Brush? background = null)
        {
            var b = new Button { Content = text, Style = (Style)Application.Current.FindResource("SubButton"), HorizontalAlignment = HorizontalAlignment.Left };
            if (background != null) b.Background = background;
            b.Click += (_, _) => onClick();
            return b;
        }

        public static Button Tile(string title, string sub, Action onClick, double width = 380, double height = 200)
        {
            var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            sp.Children.Add(new TextBlock { Text = title, FontSize = 34, FontWeight = FontWeights.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap });
            if (sub.Length > 0)
                sp.Children.Add(new TextBlock { Text = sub, FontSize = 17, Foreground = DimBrush, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) });
            var b = new Button { Content = sp, Style = (Style)Application.Current.FindResource("TileButton"), Width = width, Height = height };
            b.Click += (_, _) => onClick();
            return b;
        }

        public static Border Card(UIElement child) => new() { Style = (Style)Application.Current.FindResource("Card"), Child = child };

        public static StackPanel Stack(params UIElement[] children)
        {
            var sp = new StackPanel();
            foreach (var c in children) sp.Children.Add(c);
            return sp;
        }

        public static WrapPanel Row(params UIElement[] children)
        {
            var wp = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var c in children) wp.Children.Add(c);
            return wp;
        }

        /// <summary>ラベルと入力欄を横に並べる。</summary>
        public static StackPanel Labeled(string label, UIElement input, double labelWidth = 200)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
            sp.Children.Add(new TextBlock { Text = label, FontSize = 19, Foreground = TextBrush, Width = labelWidth, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            sp.Children.Add(input);
            return sp;
        }

        /// <summary>状態の文の色を、注意(橙)か・済み(緑)かで変える。</summary>
        public static void SetStatus(Border card, TextBlock text, string message, bool warn, bool ok = false)
        {
            text.Text = message;
            text.Foreground = warn ? WarnBrush : ok ? OkBrush : TextBrush;
            card.Background = warn ? WarnBg : ok ? OkBg : CardBg;
        }

        public static ScrollViewer Scroll(UIElement content) => new()
        {
            Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    /// <summary>
    /// 1 つの画面(1 画面 1 目的)。上の帯に出す手順の案内(Steps と、いまどこか = Step)を持つ。
    /// </summary>
    public abstract class Page : UserControl
    {
        protected Page()
        {
            Background = Ui.Bg;
        }

        protected static MainWindow Main => (MainWindow)Application.Current.MainWindow;

        /// <summary>上の帯に出す手順(「① 種類を選ぶ」など)。空なら出さない。</summary>
        public virtual string[] Steps => Array.Empty<string>();

        private int _step;
        /// <summary>いまの手順(Steps の番号)。</summary>
        public int Step
        {
            get => _step;
            protected set { _step = value; (Application.Current.MainWindow as MainWindow)?.RefreshGuide(); }
        }

        /// <summary>上の帯に機器の状態(Eye Tracker 5・目・較正)を出すか。</summary>
        public virtual bool ShowDeviceStatus => false;

        /// <summary>機器の状態に「較正: 済み / まだ」も出すか(較正を使わない画面では出さない)。</summary>
        public virtual bool ShowCalibrationStatus => true;

        /// <summary>ホームへ戻ってよいか(計測中などは戻らない)。戻れないときは理由を返す。</summary>
        public virtual string? CannotLeaveReason => null;

        public virtual void OnShown() { }
        public virtual void OnHidden() { }
    }
}
