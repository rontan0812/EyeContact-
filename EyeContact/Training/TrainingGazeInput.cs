using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using GazeTrainingCore;
using TobiiEyetrackerAnalysis.Acquisition;

namespace EyeContact
{
    /// <summary>
    /// トレーニング課題を視線で操作するときの、課題の外から渡す情報。
    /// MainWindow が課題の画面を開く直前に入れる(録画画面で選んだ Eye Tracker 5 のモニタと、1点較正)。
    /// </summary>
    public static class TrainingGazeContext
    {
        /// <summary>Eye Tracker 5 を付けたモニタ(録画画面で選んだもの)。分からなければ null。</summary>
        public static ScreenMonitor? Et5Monitor { get; set; }

        /// <summary>較正で求めた補正の式(正規化)と、較正したモニタ。無ければ null。</summary>
        public static (GazeCorrection Correction, ScreenMonitor Monitor, string Note)? Calibration { get; set; }

        /// <summary>
        /// 課題の説明画面から較正するときに呼ぶ(MainWindow が入れる。録画画面の「🎯」と同じ較正)。
        /// 引数はモニタと、較正の後に前へ戻す窓。終わったら <see cref="Calibration"/> を入れ直し、結果の文を返す。
        /// </summary>
        public static Func<ScreenMonitor, Window, System.Threading.Tasks.Task<string>>? Calibrate { get; set; }

        /// <summary>視線の確認(見ている所に輪を出す)を出す・止める(MainWindow が入れる)。出したら true。</summary>
        public static Func<ScreenMonitor, Window, bool>? CheckGaze { get; set; }

        /// <summary>
        /// 課題中のずれ直しをするか(記号抹消で、消せた記号の中心と視線の差から平行移動を少しずつ直す)。
        /// 記号抹消の説明画面のチェックで切り替える。アプリを閉じるまで覚えておく。
        /// </summary>
        public static bool DriftCorrectionEnabled { get; set; } = true;
    }

    /// <summary>
    /// 視線の点(Eye Tracker 5 のモニタ全体に対する 0〜1)を、課題の表示領域に対する 0〜1 に直す。
    /// 課題の側(SustainedAttentionTask など)はマウスのときと同じ形で受け取るので、何も変えなくてよい。
    /// </summary>
    public sealed class GazePointerSource : IPointerSource
    {
        private readonly FrameworkElement _relativeTo;
        private readonly Et5GazeStream _stream;
        private readonly ScreenMonitor _monitor;
        private readonly GazeCorrection _correction;

        /// <summary>課題中のずれ直し(無ければ null)。表示領域に直した後の視線に、その平行移動を足す。</summary>
        public DriftCorrection? Drift { get; init; }

        public GazePointerSource(FrameworkElement relativeTo, Et5GazeStream stream, ScreenMonitor monitor, GazeCorrection correction)
        {
            _relativeTo = relativeTo;
            _stream = stream;
            _monitor = monitor;
            _correction = correction;
        }

        /// <summary>今の視線の位置(表示領域の左上からの DIP)。届いていなければ null。</summary>
        public Point? GetLocal()
        {
            var p = _stream.Current;
            if (p == null) return null;
            var (cx, cy) = _correction.Apply(p.Value.X, p.Value.Y);
            double sx = _monitor.LeftPx + cx * _monitor.WidthPx;
            double sy = _monitor.TopPx + cy * _monitor.HeightPx;
            try
            {
                // 物理 px → 表示領域の DIP(モニタごとの DPI も WPF が合わせる)。
                Point local = _relativeTo.PointFromScreen(new Point(sx, sy));
                if (Drift is { Enabled: true } d && _relativeTo.ActualWidth > 0 && _relativeTo.ActualHeight > 0)
                    local = new Point(local.X + d.OffsetX * _relativeTo.ActualWidth, local.Y + d.OffsetY * _relativeTo.ActualHeight);
                return local;
            }
            catch (InvalidOperationException)
            {
                return null;   // まだ画面に出ていない・閉じた後
            }
        }

        public (double X, double Y)? GetCurrent()
        {
            if (_relativeTo.ActualWidth <= 0 || _relativeTo.ActualHeight <= 0) return null;
            Point? local = GetLocal();
            if (local == null) return null;
            double x = local.Value.X / _relativeTo.ActualWidth;
            double y = local.Value.Y / _relativeTo.ActualHeight;
            // 表示領域の外はマウスのときと同じく「見ていない」扱い。
            if (x < 0 || x > 1 || y < 0 || y > 1) return null;
            return (x, y);
        }
    }

    /// <summary>
    /// 4 つのトレーニング課題の説明画面にある「入力方式」まわりの共通処理。
    /// マウス / 視線(Eye Tracker 5)の切り替え、視線の受信状態の表示、視線の位置の円、
    /// 開始前の確認、課題に渡す入力元(IPointerSource)の用意をする。
    /// </summary>
    public sealed class TrainingInputController : IDisposable
    {
        private static readonly Brush OkBrush = new SolidColorBrush(Color.FromRgb(0x81, 0xC7, 0x84));
        private static readonly Brush WarnBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xB7, 0x4D));
        private static readonly Brush NeutralBrush = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8));

        /// <summary>視線が「届いている」とみなす、最後の有効な点からの時間(秒)。</summary>
        private const double FreshSec = 1.0;

        private readonly Window _window;
        private readonly ComboBox _combo;
        private readonly TextBlock _status;
        private readonly FrameworkElement? _gazeOptions;
        private readonly CheckBox? _markerCheck;
        private readonly Button? _moveButton;
        private readonly DispatcherTimer _timer;
        private readonly Et5GazeStream _stream = Et5GazeStream.Shared;
        private bool _acquired;
        private GazePointerSource? _gazeSource;
        private readonly GazeOverlay _overlay = new();
        private Border? _tryBox;
        private TextBlock? _tryText;
        private TextBlock? _guide;

        public TrainingInputController(Window window, ComboBox combo, TextBlock status,
            FrameworkElement? gazeOptions, CheckBox? markerCheck, Button? moveButton)
        {
            _window = window;
            _combo = combo;
            _status = status;
            _gazeOptions = gazeOptions;
            _markerCheck = markerCheck;
            _moveButton = moveButton;
            if (_moveButton != null) _moveButton.Click += (_, _) => MoveToEt5Monitor();
            if (_markerCheck != null)
            {
                // 視線の位置は、はじめから出す(患者さんが「今どこを見ているか」を分かるように)。
                // 輪を追いかけてしまう人のときだけ、印を外す。
                _markerCheck.IsChecked = true;
                _markerCheck.Content = "視線の位置を輪で出す";
            }
            BuildTryBox();
            BuildGuide();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _timer.Tick += (_, _) => { RefreshStatus(); RefreshTryBox(); };
            _timer.Start();
            _window.Closed += (_, _) => Dispose();
            OnModeChanged();
        }

        /// <summary>視線で操作するか(入力方式で「視線」を選んでいるか)。</summary>
        public bool UseGaze => _combo.SelectedItem is ComboBoxItem item && item.Tag is string tag && tag == "Gaze";

        /// <summary>結果の CSV に書く入力方式の名前。</summary>
        public string InputMethodCode => UseGaze ? "gaze_et5" : "mouse";

        /// <summary>入力方式の選択が変わったら呼ぶ(各画面の SelectionChanged から)。</summary>
        public void OnModeChanged()
        {
            if (UseGaze && !_acquired)
            {
                _stream.Acquire();
                _acquired = true;
            }
            else if (!UseGaze && _acquired)
            {
                _stream.Release();
                _acquired = false;
            }
            if (_gazeOptions != null) _gazeOptions.Visibility = UseGaze ? Visibility.Visible : Visibility.Collapsed;
            if (_guide != null) _guide.Visibility = UseGaze ? Visibility.Visible : Visibility.Collapsed;
            if (_tryBoxMoved && _tryBox != null) _tryBox.Visibility = UseGaze ? Visibility.Visible : Visibility.Collapsed;
            RefreshStatus();
        }

        /// <summary>
        /// 「▶ 開始」を押したときに呼ぶ。視線で始められない(届いていない)ときは理由を出して、
        /// マウスに切り替えて始めるか、説明画面に戻るかを選んでもらう。始めてよければ true。
        /// </summary>
        public bool PrepareStart()
        {
            if (!UseGaze) return true;

            if (!IsReceiving(out string why))
            {
                var r = MessageBox.Show(DialogOwner,
                    why + "\n\nマウスに切り替えて始めますか?\n(「いいえ」で説明画面に戻ります)",
                    "視線が届いていません", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (r != MessageBoxResult.Yes) return false;
                SelectMouse();
                return true;
            }

            ScreenMonitor? et5 = TrainingGazeContext.Et5Monitor;
            ScreenMonitor? here = CurrentMonitor();
            if (et5 != null && here != null && !SameMonitor(et5, here))
            {
                var r = MessageBox.Show(DialogOwner,
                    $"課題の画面は Eye Tracker 5 のモニタ({et5.DeviceName})ではなく、{here.DeviceName} に出ています。\n" +
                    "このままだと、見ている所と選ばれる所がずれます。\n\n" +
                    "Eye Tracker 5 のモニタへ移してから始めますか?\n(「いいえ」でこのまま始めます)",
                    "モニタが違います", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
                if (r == MessageBoxResult.Cancel || r == MessageBoxResult.None) return false;
                if (r == MessageBoxResult.Yes) MoveToEt5Monitor();
            }
            return true;
        }

        /// <summary>課題に渡す入力元。視線ならならした視線、マウスならカーソル。</summary>
        public IPointerSource CreateSource(FrameworkElement relativeTo)
        {
            if (!UseGaze)
            {
                _gazeSource = null;
                return new MouseCursorPointerSource(relativeTo);
            }
            ScreenMonitor monitor = TrainingGazeContext.Et5Monitor ?? CurrentMonitor()
                                    ?? new ScreenMonitor("(unknown)", 0, 0,
                                        (int)SystemParameters.PrimaryScreenWidth, (int)SystemParameters.PrimaryScreenHeight, true);
            _stream.Smoother.Reset();
            var drift = new DriftCorrection { Enabled = TrainingGazeContext.DriftCorrectionEnabled };
            _gazeSource = new GazePointerSource(relativeTo, _stream, monitor, CalibrationFor(monitor)) { Drift = drift };
            return GazePipeline.Wrap(_gazeSource, drift);
        }

        /// <summary>
        /// 視線で操作しているときの表示(視線の位置の輪・選んでいる途中の弧・見失ったときの帯)を、
        /// 課題の表示領域に重ねる。課題の画面は描き直すことがあるので、毎フレーム呼ぶ(無ければ足し直す)。
        /// </summary>
        public void UpdateMarker(Canvas canvas, object? task = null)
        {
            if (!UseGaze || _gazeSource == null)
            {
                _overlay.Hide();
                return;
            }
            _overlay.Update(canvas, _gazeSource.GetLocal(), task, showCursor: _markerCheck?.IsChecked != false);
        }

        /// <summary>
        /// 説明画面の、視線で操作するときの案内(座り方・選び方・見失ったとき)。状態の文(届いていない等の警告)とは
        /// 分けて、落ち着いた色で出す。視線を選んだときだけ見せる。
        /// </summary>
        private void BuildGuide()
        {
            if (_status.Parent is not Panel parent) return;
            // スタッフが読み上げやすいよう、見出しつきの短い 5 行にする。
            var g = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xD8, 0xE0)), FontSize = 17, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8), LineHeight = 27,
            };
            var head = new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
            void AddLine(string title, string text, bool last = false)
            {
                g.Inlines.Add(new Run("■ " + title + "　") { FontWeight = FontWeights.Bold, Foreground = head });
                g.Inlines.Add(new Run(text));
                if (!last) g.Inlines.Add(new LineBreak());
            }
            AddLine("座り方", "画面の正面、50〜90 cm。頭は動かさず、目だけで見る。");
            AddLine("選び方", $"的を合わせて約 {GazePipeline.GazeDwellSec:0.0} 秒見る(持続性注意 {GazePipeline.GazeCptDwellSec:0.0} 秒・じゃんけん {GazePipeline.GazeRpsDwellSec:0.0} 秒)。" +
                          $"よそ見は {GazePipeline.CumulativeGraceSec:0.0} 秒以内なら続きから。");
            AddLine("選ばれたら", "白い輪と「✓ 選びました」。ちがっても、そのまま続ける(記録に残る)。");
            AddLine("見ている所", "桃色の輪(選んでいる的の上では点だけ)。");
            AddLine("見失ったら", "一時停止。その時間は成績に数えない(回数と時間は結果に残る)。", last: true);
            _guide = g;
            parent.Children.Insert(parent.Children.IndexOf(_status) + 1, _guide);
        }

        /// <summary>結果の画面に出す、見失った回数と時間の文。</summary>
        public static string LossText(IGazeLossRecord r) =>
            r.GazeLossCount == 0 ? "なし" : $"{r.GazeLossCount} 回・合計 {r.GazeLossSec:F1} 秒(この間は課題を止めています)";

        /// <summary>説明画面の「試しに見る」枠。見ている間は緑になる(始める前に、視線で選べるかを確かめる)。</summary>
        private void BuildTryBox()
        {
            if (_gazeOptions is not Panel panel) return;
            _tryText = new TextBlock { Text = "👁 ここを見てみる(見ると緑に)", Foreground = Brushes.White, FontSize = 17, VerticalAlignment = VerticalAlignment.Center };
            _tryBox = new Border
            {
                Child = _tryText, Margin = new Thickness(16, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6),
                CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x4D, 0xD0, 0xE1)), Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x30)),
                ToolTip = "視線で操作できるかを、始める前に確かめる枠。見ている間は緑になります。",
            };
            panel.Children.Insert(0, _tryBox);

            // 課題の直前に、この画面から較正できるようにする(座り直した後でも合わせ直せる)。
            if (TrainingGazeContext.Calibrate != null)
            {
                _calButton = new Button
                {
                    Content = "🎯 視線の較正", FontSize = 17, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(12, 0, 0, 0),
                    Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x07)), Foreground = Brushes.Black, Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = "画面に出る点を順に見つめてもらい、見ている所と選ばれる所のずれを直します(約 17 秒)。",
                };
                _calButton.Click += async (_, _) =>
                {
                    if (TrainingGazeContext.Calibrate is not { } cal) return;
                    _calButton.IsEnabled = false;
                    try
                    {
                        ScreenMonitor monitor = TrainingGazeContext.Et5Monitor ?? CurrentMonitor()
                            ?? new ScreenMonitor("(unknown)", 0, 0, (int)SystemParameters.PrimaryScreenWidth, (int)SystemParameters.PrimaryScreenHeight, true);
                        _lastCalibrationText = await cal(monitor, _window);
                    }
                    finally { _calButton.IsEnabled = true; }
                };
                panel.Children.Insert(1, _calButton);
            }
            if (TrainingGazeContext.CheckGaze != null)
            {
                var check = new Button
                {
                    Content = "👁 確かめる", FontSize = 17, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(12, 0, 0, 0),
                    Background = new SolidColorBrush(Color.FromRgb(0x3E, 0x3E, 0x42)), Foreground = Brushes.White, Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = "いま見ている所に丸い輪を出します(緑 = 較正の補正の後)。もう一度押すと止まります。",
                };
                check.Click += (_, _) =>
                {
                    ScreenMonitor monitor = TrainingGazeContext.Et5Monitor ?? CurrentMonitor()
                        ?? new ScreenMonitor("(unknown)", 0, 0, (int)SystemParameters.PrimaryScreenWidth, (int)SystemParameters.PrimaryScreenHeight, true);
                    bool shown = TrainingGazeContext.CheckGaze?.Invoke(monitor, _window) ?? false;
                    check.Content = shown ? "👁 表示を止める" : "👁 確かめる";
                };
                panel.Children.Insert(TrainingGazeContext.Calibrate != null ? 2 : 1, check);
            }
        }

        private Button? _calButton;
        private string? _lastCalibrationText;

        private void RefreshTryBox()
        {
            if (_tryBox == null || _tryText == null || !UseGaze || !_tryBox.IsVisible) return;
            ScreenMonitor monitor = TrainingGazeContext.Et5Monitor ?? CurrentMonitor()
                                    ?? new ScreenMonitor("(unknown)", 0, 0,
                                        (int)SystemParameters.PrimaryScreenWidth, (int)SystemParameters.PrimaryScreenHeight, true);
            bool inside = new GazePointerSource(_tryBox, _stream, monitor, CalibrationFor(monitor)).GetCurrent() != null;
            _tryBox.Background = new SolidColorBrush(inside ? Color.FromRgb(0x2E, 0x7D, 0x32) : Color.FromRgb(0x2D, 0x2D, 0x30));
            _tryText.Text = inside ? "✓ 見えています" : "👁 ここを見てみる(見ると緑に)";
        }

        /// <summary>
        /// 「👁 ここを見てみる」枠を newParent へ移す(分割表示のとき、設定はメイン画面へ移るが、この枠は見る人の画面に残すため)。
        /// 移した後は、視線を選んでいるときだけ出す。
        /// </summary>
        public void MoveTryBoxTo(Panel newParent)
        {
            if (_tryBox == null || _tryText == null) return;
            if (_tryBox.Parent is Panel old) old.Children.Remove(_tryBox);
            _tryBox.Margin = new Thickness(0);
            _tryBox.Padding = new Thickness(24, 10, 24, 10);
            _tryText.FontSize = 26;
            newParent.Children.Add(_tryBox);
            _tryBoxMoved = true;
            OnModeChanged();
        }

        private bool _tryBoxMoved;

        /// <summary>
        /// 確認の窓を出す先。設定の部品(入力方式の欄)が載っている窓にする。分割表示ではメイン画面
        /// (押した人が見ている画面。ゲームの画面に出すと、操作する人が気づかない)。
        /// </summary>
        private Window DialogOwner => Window.GetWindow(_status) ?? _window;

        public void Dispose()
        {
            _timer.Stop();
            if (_acquired)
            {
                _stream.Release();
                _acquired = false;
            }
        }

        // ---------------- 内部 ----------------

        private void SelectMouse()
        {
            foreach (var o in _combo.Items)
            {
                if (o is ComboBoxItem item && item.Tag is string tag && tag == "Cursor")
                {
                    _combo.SelectedItem = item;
                    break;
                }
            }
            OnModeChanged();
        }

        private bool IsReceiving(out string why)
        {
            switch (_stream.State)
            {
                case Et5GazeState.NoDll:
                case Et5GazeState.Error:
                    why = "⚠ " + (_stream.LastError ?? "Eye Tracker 5 の視線を受け取れません。");
                    return false;
                case Et5GazeState.NoDevice:
                    why = "⚠ Eye Tracker 5 が見つかりません。USB の接続と、Tobii Experience が動いているかを確かめてください。";
                    return false;
                case Et5GazeState.Reconnecting:
                    why = "⚠ Eye Tracker 5 が切れました。つなぎ直しています…";
                    return false;
                case Et5GazeState.Starting:
                case Et5GazeState.Stopped:
                    why = "Eye Tracker 5 につないでいます…";
                    return false;
            }
            double? since = _stream.Smoother.SecondsSinceLastValid(_stream.NowSec);
            if (since == null || since > FreshSec)
            {
                why = "⚠ Eye Tracker 5 にはつながっていますが、目が見つかりません。画面の正面、50〜90 cm の所に座ってもらってください。";
                return false;
            }
            why = $"● 視線を受信中(毎秒 {_stream.ValidPointsPerSecond} 点)。的を見つめると選べます。";
            return true;
        }

        private void RefreshStatus()
        {
            if (!UseGaze)
            {
                _status.Text = "マウスのカーソルを的の上に置いて選びます。";
                _status.Foreground = NeutralBrush;
                if (_moveButton != null) _moveButton.Visibility = Visibility.Collapsed;
                return;
            }

            bool ok = IsReceiving(out string line);
            // 行ごとに色を変える(受信の警告と、較正の「良好」が同じ橙にならないように)。
            var lines = new List<(string Text, Brush Color)> { (line, ok ? OkBrush : WarnBrush) };

            ScreenMonitor? et5 = TrainingGazeContext.Et5Monitor;
            ScreenMonitor? here = CurrentMonitor();
            bool wrongMonitor = et5 != null && here != null && !SameMonitor(et5, here);
            if (et5 == null)
            {
                lines.Add(("Eye Tracker 5 のモニタは、課題の画面が出ているモニタとみなします(録画画面でモニタを選ぶと、そちらに合わせます)。", NeutralBrush));
            }
            else if (wrongMonitor)
            {
                lines.Add(($"⚠ 課題の画面は Eye Tracker 5 のモニタ({et5.DeviceName})ではなく {here!.DeviceName} に出ています。見ている所と選ばれる所がずれます。", WarnBrush));
            }

            ScreenMonitor target = et5 ?? here ?? new ScreenMonitor("", 0, 0, 1, 1, true);
            var cal = TrainingGazeContext.Calibration;
            if (cal != null && SameMonitor(cal.Value.Monitor, target))
                lines.Add(("✅ 較正の補正を使います(" + cal.Value.Note + ")。", OkBrush));
            else if (_lastCalibrationText != null && _lastCalibrationText.Contains("⚠"))
                lines.Add((_lastCalibrationText.Split('\n')[0].TrimEnd('\r'), WarnBrush));
            else
                lines.Add(("較正: まだです。「🎯 視線の較正」で合わせると、見ている所と選ばれる所のずれが減ります。", NeutralBrush));

            _status.Inlines.Clear();
            for (int i = 0; i < lines.Count; i++)
            {
                if (i > 0) _status.Inlines.Add(new LineBreak());
                _status.Inlines.Add(new Run(lines[i].Text) { Foreground = lines[i].Color });
            }
            if (_moveButton != null) _moveButton.Visibility = wrongMonitor ? Visibility.Visible : Visibility.Collapsed;
        }

        private GazeCorrection CalibrationFor(ScreenMonitor monitor)
        {
            var cal = TrainingGazeContext.Calibration;
            return cal != null && SameMonitor(cal.Value.Monitor, monitor) ? cal.Value.Correction : GazeCorrection.Identity;
        }

        private ScreenMonitor? CurrentMonitor()
        {
            IntPtr hwnd = new WindowInteropHelper(_window).Handle;
            return ScreenMonitors.FromWindow(hwnd);
        }

        private void MoveToEt5Monitor()
        {
            ScreenMonitor? et5 = TrainingGazeContext.Et5Monitor;
            if (et5 == null) return;
            ScreenMonitors.MoveMaximizedTo(_window, et5);
            RefreshStatus();
        }

        private static bool SameMonitor(ScreenMonitor a, ScreenMonitor b) =>
            a.LeftPx == b.LeftPx && a.TopPx == b.TopPx && a.WidthPx == b.WidthPx && a.HeightPx == b.HeightPx;
    }
}
