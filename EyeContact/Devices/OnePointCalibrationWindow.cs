using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using TobiiEyetrackerAnalysis.Acquisition;

namespace EyeContact
{
    /// <summary>
    /// 較正の注視点を、選んだモニタ全体に出すウィンドウ(点は手順に合わせて動かす)。
    ///
    /// 位置は物理pxで決める(<see cref="ScreenMonitor"/> と同じ基準)。WPF の Left/Top は DIP なので、
    /// 拡大率の違うモニタをまたぐとずれる。ウィンドウができた時点で SetWindowPos で直接置く。
    /// 点はウィンドウの大きさに対する割合で置くので、拡大率に関係なくモニタ上の正規化の位置に出る。
    ///
    /// 注視点は、見つめやすいと報告のある「円と十字を重ねた印」(外の円・十字・中心の点)。
    /// 目を向けてもらう間だけ外側の輪を縮めて目を導き、記録の間は何も動かさない。
    /// 案内の文は点から離した下の方に、座った所から読める大きさで出し、何点目かも書く。
    ///
    /// 視線の記録はこのウィンドウでは行わない。呼び出し側が時間を管理する。
    /// Esc で中断できる(<see cref="Cancelled"/> が true になる)。
    /// </summary>
    internal sealed class OnePointCalibrationWindow : Window
    {
        private readonly ScreenMonitor _monitor;
        private readonly Canvas _canvas = new();
        private readonly Grid _target = new() { Width = 120, Height = 120 };
        private readonly Ellipse _ring;
        private readonly ScaleTransform _ringScale;
        private readonly TextBlock _message;
        private readonly TextBlock _counter;
        private bool _closingByOwner;
        private bool _closed;
        private double _tx = 0.5, _ty = 0.5;

        private static readonly Brush Bg = new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x30));

        /// <summary>利用者が Esc で中断したか。</summary>
        public bool Cancelled { get; private set; }

        /// <summary>もう閉じたか(Esc で閉じられた場合も含む)。</summary>
        public bool IsClosed => _closed;

        public OnePointCalibrationWindow(ScreenMonitor monitor)
        {
            _monitor = monitor;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            ShowActivated = true;
            Cursor = Cursors.None;   // マウスカーソルに目が行かないように消す
            Background = Bg;
            Title = "視線の較正";

            // 仮の位置。実際の位置は SourceInitialized で物理pxで置き直す。
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = 0; Top = 0; Width = 400; Height = 300;

            // 外側の輪: 縮みながら目を点へ導く。縮み終わったら止める(動く物を追う目の動きを避ける)。
            _ringScale = new ScaleTransform(3, 3);
            _ring = new Ellipse
            {
                Width = 40, Height = 40, Stroke = Brushes.White, StrokeThickness = 2,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = _ringScale,
            };
            // 円と十字を重ねた印(外の円 → 背景色の十字 → 中心の点)。
            var outer = new Ellipse { Width = 30, Height = 30, Fill = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var crossH = new Rectangle { Width = 32, Height = 5, Fill = Bg,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var crossV = new Rectangle { Width = 5, Height = 32, Fill = Bg,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var dot = new Ellipse { Width = 6, Height = 6, Fill = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            _target.Children.Add(_ring);
            _target.Children.Add(outer);
            _target.Children.Add(crossH);
            _target.Children.Add(crossV);
            _target.Children.Add(dot);
            _canvas.Children.Add(_target);

            // 文は点から離して下の方に出す(読むために目が点から離れないように。点は下端の 15% より上にしか出さない)。
            _message = new TextBlock
            {
                Text = "点を見つめてください",
                Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8)),
                FontSize = 30, TextAlignment = TextAlignment.Center,
            };
            _counter = new TextBlock
            {
                Text = "",
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A)),
                FontSize = 22, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 6, 0, 0),
            };
            var bottom = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
                                          Margin = new Thickness(0, 0, 0, 36) };
            bottom.Children.Add(_message);
            bottom.Children.Add(_counter);
            var escNote = new TextBlock
            {
                Text = "Esc で中断",
                Foreground = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80)),
                FontSize = 18,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 24, 20),
            };

            var grid = new Grid();
            grid.Children.Add(_canvas);
            grid.Children.Add(bottom);
            grid.Children.Add(escNote);
            Content = grid;

            SizeChanged += (_, _) => PlaceTarget();
            SourceInitialized += (_, _) => PlaceOnMonitor();
            KeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                Cancelled = true;
                Close();
            };
            Closing += (_, _) =>
            {
                // 呼び出し側以外(Alt+F4 など)で閉じられた場合も中断として扱う。
                if (!_closingByOwner) Cancelled = true;
            };
            Closed += (_, _) => _closed = true;
        }

        /// <summary>
        /// 点を出して、輪を縮め始める(目を向けてもらう段階)。index は 0 始まり。
        /// x, y はモニタ全体に対する位置(0〜1)。
        /// </summary>
        public void ShowTarget(int index, int count, double x, double y, TimeSpan attract, string? message = null, string? counter = null)
        {
            _tx = x; _ty = y;
            PlaceTarget();
            _ring.Visibility = Visibility.Visible;
            _message.Text = message ?? (index == 0 ? "点を見つめてください" : "次の点を見つめてください");
            _counter.Text = counter ?? (count > 1 ? $"{index + 1} / {count} 点目" : "");
            var anim = new DoubleAnimation(3.0, 1.0, new Duration(attract))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            _ringScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            _ringScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        }

        /// <summary>互換用: 中央の 1 点を出して輪を縮める。</summary>
        public void StartAttractAnimation(TimeSpan duration) => ShowTarget(0, 1, 0.5, 0.5, duration);

        /// <summary>記録中であることを知らせる(点は動かさない。輪は消す)。</summary>
        public void ShowMeasuring()
        {
            _ringScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _ringScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _ring.Visibility = Visibility.Hidden;
            _message.Text = "そのまま点を見つめてください";
        }

        /// <summary>呼び出し側の都合で閉じる(中断扱いにしない)。</summary>
        public void CloseByOwner()
        {
            _closingByOwner = true;
            if (!_closed) Close();
        }

        private void PlaceTarget()
        {
            double w = ActualWidth > 0 ? ActualWidth : Width, h = ActualHeight > 0 ? ActualHeight : Height;
            Canvas.SetLeft(_target, _tx * w - _target.Width / 2);
            Canvas.SetTop(_target, _ty * h - _target.Height / 2);
        }

        private void PlaceOnMonitor()
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            SetWindowPos(hwnd, HWND_TOPMOST,
                _monitor.LeftPx, _monitor.TopPx, _monitor.WidthPx, _monitor.HeightPx,
                SWP_SHOWWINDOW);
        }

        // ---- Win32 ----

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_SHOWWINDOW = 0x0040;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
    }
}
