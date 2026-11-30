using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TobiiEyetrackerAnalysis.Acquisition;

namespace EyeContact
{
    /// <summary>
    /// 視線の確認: いま見ている所に丸い輪を出す(Tobii Experience の視線表示と同じ使い方)。
    ///
    /// Eye Tracker 5 のモニタ全体に、透明でクリックの通る窓を重ね、その上に輪だけを出す。
    /// 下の画面はそのまま見えて、そのまま操作できる。止めるときは、出したボタンをもう一度押す。
    ///
    /// このアプリの較正は機器(Tobii)の較正を書き換えない。受け取った視線に補正の式を当てるだけ
    /// (計測の保存時と、課題を視線で操作するとき)なので、Tobii Experience の視線表示には効かない。
    /// ここでは、このアプリが実際に使う視線(較正の補正の後)を緑の輪で出す。較正してあれば、
    /// 機器が出したままの視線(補正の前)も小さな灰色の点で出す(どれだけ直したかが分かるように)。
    ///
    /// 視線は <see cref="Et5GazeStream"/>(課題と同じ受け取り方、0.12 秒のならし)から受け取る。
    ///
    /// 拡大率の違うモニタ(例: ノートPC 125%・Eye Tracker の 27インチ 150%)で、透明な窓を別のモニタで作ってから
    /// 移すと、WPF が前のモニタの拡大率のまま描き、中身が 150/125 = 1.2 倍に引き伸ばされた(実機で、右へ行くほど輪がずれた)。
    /// そこで (1) 窓を最初から目的のモニタの上で作り、(2) 輪・案内の位置は物理 px から WPF 自身の座標変換
    /// (PointFromScreen)で求める。ActualWidth と拡大率の組み合わせに頼らない。
    /// </summary>
    internal sealed class GazeCheckWindow : Window
    {
        private readonly ScreenMonitor _monitor;
        private readonly Func<GazeCorrection?> _correction;
        private readonly Et5GazeStream _stream = Et5GazeStream.Shared;
        private readonly Canvas _canvas = new();
        private readonly Ellipse _ring, _ringShadow, _raw;
        private readonly Border _badge;
        private readonly TextBlock _badgeText;
        private readonly DispatcherTimer _timer;
        private bool _acquired;

        private static readonly Brush RingBrush = new SolidColorBrush(Color.FromArgb(235, 0x66, 0xE0, 0x7A));
        private static readonly Brush ShadowBrush = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));
        private static readonly Brush RawBrush = new SolidColorBrush(Color.FromArgb(200, 0xB0, 0xB0, 0xB0));

        /// <param name="monitor">Eye Tracker 5 のモニタ。</param>
        /// <param name="correction">このアプリが今使っている補正の式を返す(較正していなければ null)。毎回読み直すので、出している間に較正し直しても合う。</param>
        public GazeCheckWindow(ScreenMonitor monitor, Func<GazeCorrection?> correction)
        {
            _monitor = monitor;
            _correction = correction;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            Topmost = true;
            Title = "視線の確認";
            WindowStartupLocation = WindowStartupLocation.Manual;
            // 最初から目的のモニタの上で窓を作る(作った後に別の拡大率のモニタへ移さない)。
            // 作る前の Left/Top は主モニタの拡大率で px に直されるので、その拡大率で割る。モニタの中心付近の小さな窓にしておけば、
            // 換算が多少違ってもモニタの中に入る。正確な大きさ・位置は作った直後に SetWindowPos で物理 px で決める。
            double sys = SystemDpiScale();
            Width = 100; Height = 100;
            Left = (_monitor.CenterPx.X - 50) / sys;
            Top = (_monitor.CenterPx.Y - 50) / sys;

            _ringShadow = new Ellipse { Width = 56, Height = 56, Stroke = ShadowBrush, StrokeThickness = 8, IsHitTestVisible = false, Visibility = Visibility.Hidden };
            _ring = new Ellipse { Width = 56, Height = 56, Stroke = RingBrush, StrokeThickness = 4, IsHitTestVisible = false, Visibility = Visibility.Hidden };
            _raw = new Ellipse { Width = 10, Height = 10, Fill = RawBrush, IsHitTestVisible = false, Visibility = Visibility.Hidden };
            _canvas.Children.Add(_raw);
            _canvas.Children.Add(_ringShadow);
            _canvas.Children.Add(_ring);

            // 上の真ん中に小さく、何を出しているかと止め方を書く(邪魔にならないよう薄く)。
            _badgeText = new TextBlock { Foreground = Brushes.White, FontSize = 15 };
            _badge = new Border
            {
                Child = _badgeText, Background = new SolidColorBrush(Color.FromArgb(170, 0x20, 0x20, 0x22)), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 5, 12, 5), IsHitTestVisible = false,
            };
            // 案内も canvas の上に置き、モニタの上端の真ん中(物理 px)に合わせる(窓の幅の見積もりに頼らない)。
            _canvas.Children.Add(_badge);
            _canvas.IsHitTestVisible = false;
            Content = _canvas;

            _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _timer.Tick += (_, _) => UpdateGaze();

            SourceInitialized += (_, _) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                // クリック・キー入力を下の窓へ通す(透明・前に出ない・タスクの一覧に出ない)。
                int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
                SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
                SetWindowPos(hwnd, new IntPtr(-1), _monitor.LeftPx, _monitor.TopPx, _monitor.WidthPx, _monitor.HeightPx, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            };
            Loaded += (_, _) =>
            {
                _stream.Acquire();
                _acquired = true;
                _timer.Start();
            };
            Closed += (_, _) =>
            {
                _timer.Stop();
                if (_acquired) { _stream.Release(); _acquired = false; }
            };
        }

        private void UpdateGaze()
        {
            PlaceBadge();
            GazeCorrection? corr = _correction();
            var g = _stream.Current;
            if (g == null || PresentationSource.FromVisual(this) == null)
            {
                _ring.Visibility = _ringShadow.Visibility = _raw.Visibility = Visibility.Hidden;
                _badgeText.Text = _stream.State == Et5GazeState.Connected
                    ? "👁 視線が届いていません(目が見つかりません)。画面の正面 50〜90 cm に座ってください"
                    : "👁 Eye Tracker 5 から視線が届いていません" + (_stream.LastError != null ? $"({_stream.LastError})" : "");
                return;
            }

            var (rx, ry) = (g.Value.X, g.Value.Y);
            var (cx, cy) = (corr ?? GazeCorrection.Identity).Apply(rx, ry);
            var c = ToLocal(cx, cy);
            Place(_ring, c.X, c.Y);
            Place(_ringShadow, c.X, c.Y);
            _ring.Visibility = _ringShadow.Visibility = Visibility.Visible;
            if (corr != null)
            {
                var r = ToLocal(rx, ry);
                Place(_raw, r.X, r.Y);
                _raw.Visibility = Visibility.Visible;
            }
            else _raw.Visibility = Visibility.Hidden;

            _badgeText.Text = corr != null
                ? "👁 見ている所(緑の輪 = 較正の補正の後、灰色の点 = 機器のまま)。止めるときはもう一度ボタンを押す"
                : "👁 見ている所(較正していないので、機器が出したまま)。止めるときはもう一度ボタンを押す";
        }

        private static void Place(FrameworkElement e, double x, double y)
        {
            Canvas.SetLeft(e, x - e.Width / 2);
            Canvas.SetTop(e, y - e.Height / 2);
        }

        /// <summary>モニタ上の正規化の位置(0〜1)を、この窓の中の座標(DIP)にする。物理 px を経て、WPF 自身の座標変換で直す。</summary>
        private Point ToLocal(double nx, double ny) =>
            PointFromScreen(new Point(_monitor.LeftPx + nx * _monitor.WidthPx, _monitor.TopPx + ny * _monitor.HeightPx));

        /// <summary>案内をモニタの上端の真ん中に置く(上から 8 DIP ほど空ける)。</summary>
        private void PlaceBadge()
        {
            if (PresentationSource.FromVisual(this) == null) return;
            var top = ToLocal(0.5, 0);
            Canvas.SetLeft(_badge, top.X - _badge.ActualWidth / 2);
            Canvas.SetTop(_badge, top.Y + 8);
        }

        /// <summary>主モニタの拡大率(1.0 = 96 dpi)。作る前の窓の Left/Top の換算に使う。</summary>
        private static double SystemDpiScale()
        {
            try { uint d = GetDpiForSystem(); return d > 0 ? d / 96.0 : 1.0; }
            catch (EntryPointNotFoundException) { return 1.0; }
        }

        [DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        private const uint SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int index);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int index, int value);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
    }
}
