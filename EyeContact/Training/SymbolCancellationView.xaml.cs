using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using GazeTrainingCore;

namespace EyeContact
{
    /// <summary>
    /// 記号抹消課題(選択性注意)の画面。説明→課題→結果を1ウィンドウ内で切り替える。
    /// 課題ロジックは GazeTrainingCore.SymbolCancellationTask が持ち、このクラスは
    /// 「マウス入力の橋渡し」と「グリッドの描画」だけを担う(ロジックとUIの分離)。
    /// 記号の見た目(記号セット)は SymbolId → 描画要素 の対応表としてここに閉じている。
    /// </summary>
    public partial class SymbolCancellationView : Window, IGameResultView<SymbolCancellationResult>, ITrainingScreenView
    {
        private enum SymbolSet { Shapes, Kana, Digits, Landolt }

        private readonly SymbolCancellationTaskDefinition _def = new SymbolCancellationTaskDefinition();
        private SymbolSet _symbolSet = SymbolSet.Shapes;

        // 入力方式(マウス / 視線)。視線は Eye Tracker 5(TrainingInputController・Et5GazeStream)。
        private bool _useGazeInput;

        private SymbolCancellationTask? _task;
        private IPointerSource? _pointerSource;
        private TrainingInputController? _input;

        private DispatcherTimer? _timer;
        private System.Diagnostics.Stopwatch? _stopwatch;

        private readonly Dictionary<int, CellVisual> _cellVisuals = new Dictionary<int, CellVisual>();
        private Path? _dwellRing;
        private (double W, double H) _builtSize;
        private const double FlashSec = 0.35;

        // 記号セットごとの見た目。添字0がターゲット、1以降がディストラクタ。
        private static readonly string[] KanaGlyphs = { "ぬ", "め", "ね", "わ", "れ" };
        private static readonly string[] DigitGlyphs = { "6", "9", "8", "0", "5" };
        private static readonly double[] LandoltAnglesDeg = { 0, 90, 180, 270, 45 };

        private static readonly Brush GlyphBrush = Frozen(Color.FromRgb(0xE2, 0xE2, 0xE2));
        private static readonly Brush ErrorBrush = Frozen(Color.FromRgb(0xE5, 0x39, 0x35));
        private static readonly Brush ErrorHaloFaint = Frozen(Color.FromArgb(0x33, 0xE5, 0x39, 0x35));
        private static readonly Brush ErrorHaloStrong = Frozen(Color.FromArgb(0x88, 0xE5, 0x39, 0x35));
        private static readonly Brush DwellBrush = Frozen(Color.FromRgb(0x4F, 0xC3, 0xF7));

        /// <summary>
        /// 選んでいる途中の輪(見ているかの輪)を出し始めるまでの時間(秒)。視線が横切っただけでは出さないよう、
        /// 貯まりがこの時間に届いてから、その時点の進み具合で出す(マウス・視線とも。2026-11-19 に 0.3 → 0.1 秒)。
        /// 目をそらしたときは今までどおり縮んでいき、この時間を下回ったら消える。
        /// </summary>
        private const double DwellRingShowAfterSec = 0.1;

        /// <summary>終了後のセッション結果。呼び出し側(MainWindow)は ShowDialog() の戻り後にこれを読む。</summary>
        public SymbolCancellationResult? Result { get; private set; }

        /// <summary>画面の分け方(2 モニター)・読み上げ・課題中の表示の切り替え(TrainingScreen)。</summary>
        public TrainingScreen Screen { get; }

        private sealed record SummaryRow(string Label, string Value);

        private sealed class CellVisual
        {
            public CellVisual(Grid container, FrameworkElement glyph, Border halo)
            {
                Container = container;
                Glyph = glyph;
                Halo = halo;
            }
            public Grid Container { get; }
            public FrameworkElement Glyph { get; }
            public Border Halo { get; }
        }

        public SymbolCancellationView()
        {
            InitializeComponent();
            UiScale.Attach(this);   // 画面の大きさに合わせて文字などを拡大縮小する
            _input = new TrainingInputController(this, InputModeCombo, InputStatusText, GazeOptionsPanel, GazeMarkerCheckBox, MoveToEt5MonitorButton);
            Screen = new TrainingScreen(this, new TrainingScreenParts
            {
                Title = "記号抹消課題",
                ExplainPanel = ExplainPanel, TaskPanel = TaskPanel, ResultPanel = ResultPanel,
                RulesPanel = RulesPanel, SettingsPanel = SettingsPanel, OperatorExtras = new FrameworkElement[] { InfoText },
                StartBar = StartBar, AbortButton = AbortButton,
                Hud = new[]
                {
                    new TrainingHudItem("残り時間", ProgressText),
                    new TrainingHudItem("消した数", CancelCountText),
                    new TrainingHudItem("誤って消した数", ErrorCountText),
                },
                LiveLines = () => _task == null ? Array.Empty<string>() : new[] { ProgressText.Text, CancelCountText.Text, ErrorCountText.Text },
                EndSummary = () => Result == null ? string.Empty
                    : $"{(Result.Completed ? "全部消せました" : "時間になりました")}\n正しく消した記号 {Result.CancelledCount} / {Result.TargetTotal}",
                Input = _input,
            });
            Closed += (_, _) => _timer?.Stop();
            Loaded += (_, _) => RefreshPreview();
            DriftCorrectionCheckBox.IsChecked = TrainingGazeContext.DriftCorrectionEnabled;
            UpdateInfoText();
        }

        /// <summary>「課題中にずれを直す」のチェック。次に始める課題から効く(アプリを閉じるまで覚えておく)。</summary>
        private void DriftCorrectionCheckBox_Changed(object sender, RoutedEventArgs e) =>
            TrainingGazeContext.DriftCorrectionEnabled = DriftCorrectionCheckBox.IsChecked == true;

        // ---- 説明画面の設定変更 ----

        /// <summary>説明画面の「入力方式」選択(マウス / 視線)。視線を選ぶと Eye Tracker 5 の受信を始め、状態を下に出す。</summary>
        private void InputModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (InputModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                _useGazeInput = tag == "Gaze";
            _input?.OnModeChanged();
            UpdateInfoText();
            if (PointVerbRun != null)
                PointVerbRun.Text = _input?.UseGaze == true ? "じっと 見て" : "矢印を 合わせて";
        }

        private void SymbolSetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SymbolSetCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
                Enum.TryParse(tag, out SymbolSet set))
            {
                _symbolSet = set;
                RefreshPreview();
            }
        }

        private void GridSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (GridSizeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                var parts = tag.Split('x');
                if (parts.Length == 2 && int.TryParse(parts[0], out int c) && int.TryParse(parts[1], out int r))
                {
                    _def.Columns = c;
                    _def.Rows = r;
                    UpdateInfoText();
                }
            }
        }

        private void SymbolSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SymbolSizeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
                double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double scale) && scale > 0)
            {
                _def.SymbolSizeScale = scale;
                UpdateInfoText();
            }
        }

        private void JitterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (JitterCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
                double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double jitter) && jitter >= 0)
            {
                _def.PositionJitter = jitter;
                UpdateInfoText();
            }
        }

        private void TargetRatioCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TargetRatioCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
                double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double ratio))
            {
                _def.TargetRatio = ratio;
                UpdateInfoText();
            }
        }

        private void DwellCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DwellCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
                double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec > 0)
            {
                _def.DwellSec = sec;
            }
        }

        private void UpdateInfoText()
        {
            if (InfoText == null) return;
            int n = Math.Max(_def.Columns, 1) * Math.Max(_def.Rows, 1);
            int targets = Math.Clamp((int)Math.Round(n * _def.TargetRatio), n > 0 ? 1 : 0, n);
            string size = _def.SymbolSizeScale > 1.05 ? "大きい" : _def.SymbolSizeScale < 0.95 ? "小さい" : "ふつう";
            string jitter = _def.PositionJitter <= 0 ? "なし" : _def.PositionJitter < 0.25 ? "少し" : "大きい";
            InfoText.Text = $"難しさ: 記号 {n} 個(消す記号 約 {targets} 個)・大きさ {size}・ばらつき {jitter}";
            // 視線で記号が多いと、画面の端で隣の記号を取り違えやすい(模擬の視線で 12 × 7 のとき端の約 8%)。設定する人に先に知らせる。
            if (_useGazeInput && (_def.Columns > 10 || _def.Rows > 6))
                InfoText.Text += "\n⚠ 視線では、記号が多いと画面の端で隣の記号を取り違えやすくなります。10 × 6 以下をおすすめします。";
        }

        private void RefreshPreview()
        {
            if (TargetSampleHost == null) return;
            _def.DistractorKinds = DistractorKindCount();

            TargetSampleHost.Content = CreateGlyph(0, 40);
            DistractorSampleHost.Children.Clear();
            for (int id = 1; id <= _def.DistractorKinds; id++)
            {
                var box = new Grid { Width = 40, Height = 40, Margin = new Thickness(0, 0, 6, 0) };
                box.Children.Add(CreateGlyph(id, 40));
                DistractorSampleHost.Children.Add(box);
            }
        }

        /// <summary>現在の記号セットで用意しているディストラクタ種類数(ターゲットを除いた見た目の数)。</summary>
        private int DistractorKindCount() => _symbolSet switch
        {
            SymbolSet.Kana => KanaGlyphs.Length - 1,
            SymbolSet.Digits => DigitGlyphs.Length - 1,
            SymbolSet.Landolt => LandoltAnglesDeg.Length - 1,
            _ => 4 // Shapes: ●■◆▲
        };

        // ---- 開始 / 進行 ----

        /// <summary>練習中か(結果を残さず、終わったら説明の画面に戻る)。</summary>
        private bool _practice;

        private void StartButton_Click(object sender, RoutedEventArgs e) => StartTask(practice: false);

        /// <summary>練習: 消す記号が 2 個だけの、4 × 2 の小さな盤面(結果は残さない)。</summary>
        private void PracticeButton_Click(object sender, RoutedEventArgs e) => StartTask(practice: true);

        private async void StartTask(bool practice)
        {
            if (Screen.IsCountingDown) return;   // 数えている間にもう一度押されたとき
            if (!double.TryParse(DurationTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double duration) || duration <= 0)
            {
                MessageBox.Show("制限時間には 0 より大きい秒数を入力してください。", "入力エラー",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_input != null && !_input.PrepareStart()) return;
            _def.DurationSec = duration;
            _def.DistractorKinds = DistractorKindCount();

            // 本番の前に、黒い画面で「3・2・1」と数えて音を鳴らす(突然始まると驚くため)。練習では数えない。
            if (!practice && !await Screen.CountdownAsync()) return;
            _practice = practice;
            if (practice) Screen.BeginPractice();
            ShowPanel(TaskPanel);

            // マウスならカーソル、視線なら Eye Tracker 5 の視線(ならして、瞬きの間は直前の点を保つ)。
            _pointerSource = _input != null ? _input.CreateSource(BoardCanvas) : new MouseCursorPointerSource(BoardCanvas);
            var runDef = _def;
            if (practice)
            {
                runDef = _def.Clone();
                runDef.Columns = 4;
                runDef.Rows = 2;
                runDef.TargetRatio = 0.25;   // 8 個のうち 2 個
            }
            _task = new SymbolCancellationTask(runDef, _pointerSource);
            GazePipeline.Attach(_pointerSource, _task);
            _task.Start(DateTime.Now);
            _stopwatch = System.Diagnostics.Stopwatch.StartNew();

            _cellVisuals.Clear();
            BoardCanvas.Children.Clear();
            _dwellRing = null;
            _builtSize = (0, 0);

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += Timer_Tick;
            _timer.Start();
        }

        private void Timer_Tick(object? sender, EventArgs e)
        {
            if (_task == null || _stopwatch == null) return;

            double t = _pointerSource != null ? GazePipeline.SessionTime(_pointerSource, _stopwatch.Elapsed.TotalSeconds) : _stopwatch.Elapsed.TotalSeconds;
            _task.Tick(t);

            EnsureBoardBuilt();
            RenderBoard(t);
            _input?.UpdateMarker(BoardCanvas, _task);
            UpdateHud(t);

            if (_task.IsFinished)
            {
                FinishTask();
            }
        }

        private void AbortButton_Click(object sender, RoutedEventArgs e) => FinishTask();

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        private void FinishTask()
        {
            if (_timer == null) return; // 二重呼び出しガード(中断ボタン→IsFinished でもう一度)
            _timer.Stop();
            _timer.Tick -= Timer_Tick;
            _timer = null;

            if (_practice)
            {
                // 練習は結果を残さず、説明(設定)の画面に戻る。
                _practice = false;
                ShowPanel(ExplainPanel);
                Screen.EndPractice();
                return;
            }

            if (_task != null)
            {
                Result = _task.BuildResult();
                Result.InputMethod = _input?.InputMethodCode ?? "mouse";
                if (_pointerSource != null) GazePipeline.Finish(_pointerSource, Result);
                PopulateResult(Result);
            }
            ShowPanel(ResultPanel);
        }

        // ---- 盤面の描画 ----

        private void EnsureBoardBuilt()
        {
            if (_task == null) return;
            double w = BoardCanvas.ActualWidth, h = BoardCanvas.ActualHeight;
            if (w <= 0 || h <= 0) return;
            if (_cellVisuals.Count > 0 && Math.Abs(w - _builtSize.W) < 0.5 && Math.Abs(h - _builtSize.H) < 0.5) return;

            BoardCanvas.Children.Clear();
            _cellVisuals.Clear();

            double sizePx = 2 * _task.HitRadiusNorm * Math.Min(w, h);
            // 視線のときは記号を小さめに描く(当たりは記号の間隔に合わせて広いまま)。的が小さいと記号の中心を見るので、
            // 見ていた所が記号の中心に集まり、課題中のずれ直し(消せた記号の中心と見ていた所の差)が確かになる。
            if (_task.GazeCumulativeDwell) sizePx *= _def.GazeSymbolScale;
            sizePx *= _def.SymbolSizeScale;   // 難しさの設定(記号の大きさ)
            sizePx = Math.Max(sizePx, 14);

            foreach (var cell in _task.Cells)
            {
                var halo = new Border
                {
                    Width = sizePx,
                    Height = sizePx,
                    CornerRadius = new CornerRadius(sizePx * 0.22),
                    BorderThickness = new Thickness(2),
                    BorderBrush = Brushes.Transparent,
                    Background = Brushes.Transparent
                };
                var glyph = CreateGlyph(cell.SymbolId, sizePx);
                var container = new Grid
                {
                    Width = sizePx,
                    Height = sizePx,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new ScaleTransform(1, 1)
                };
                container.Children.Add(halo);
                container.Children.Add(glyph);

                Canvas.SetLeft(container, cell.CenterX * w - sizePx / 2);
                Canvas.SetTop(container, cell.CenterY * h - sizePx / 2);
                BoardCanvas.Children.Add(container);

                _cellVisuals[cell.Index] = new CellVisual(container, glyph, halo);
            }

            _dwellRing = new Path
            {
                Stroke = DwellBrush,
                StrokeThickness = Math.Max(3, sizePx * 0.09),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            BoardCanvas.Children.Add(_dwellRing);

            _builtSize = (w, h);
        }

        private void RenderBoard(double t)
        {
            if (_task == null || _cellVisuals.Count == 0) return;

            foreach (var cell in _task.Cells)
            {
                if (!_cellVisuals.TryGetValue(cell.Index, out var v)) continue;

                if (cell.State == CancellationCellState.Cancelled)
                {
                    if (v.Container.Visibility != Visibility.Collapsed)
                        v.Container.Visibility = Visibility.Collapsed;
                    continue;
                }

                if (cell.State == CancellationCellState.ErrorMarked)
                {
                    bool flashing = _task.LastErrorCellIndex == cell.Index
                                    && _task.LastErrorAtSec.HasValue
                                    && t - _task.LastErrorAtSec.Value < FlashSec;
                    v.Halo.BorderBrush = ErrorBrush;
                    v.Halo.Background = flashing ? ErrorHaloStrong : ErrorHaloFaint;
                    v.Glyph.Opacity = flashing ? 1.0 : 0.6;
                    SetScale(v.Container, flashing ? 1.12 : 1.0);
                }
                else
                {
                    v.Halo.BorderBrush = Brushes.Transparent;
                    v.Halo.Background = Brushes.Transparent;
                    v.Glyph.Opacity = 1.0;
                    SetScale(v.Container, 1.0);
                }
            }

            UpdateDwellRing();
        }

        private void UpdateDwellRing()
        {
            if (_task == null || _dwellRing == null) return;

            int? idx = _task.CurrentDwellCellIndex;
            double? frac = _task.CurrentDwellFraction;
            if (idx == null || frac == null || !_cellVisuals.TryGetValue(idx.Value, out var v) ||
                v.Container.Visibility == Visibility.Collapsed ||
                (_task.CurrentDwellSec ?? 0) < DwellRingShowAfterSec)   // 見始めの 0.1 秒は出さない
            {
                _dwellRing.Visibility = Visibility.Collapsed;
                return;
            }

            double cx = Canvas.GetLeft(v.Container) + v.Container.Width / 2;
            double cy = Canvas.GetTop(v.Container) + v.Container.Height / 2;
            double r = v.Container.Width * 0.62;

            _dwellRing.Data = BuildArc(cx, cy, r, frac.Value);
            _dwellRing.Visibility = Visibility.Visible;
        }

        /// <summary>中心(cx,cy)・半径 r の円弧を、真上(-90°)から時計回りに fraction(0〜1)ぶん描く。</summary>
        private static Geometry BuildArc(double cx, double cy, double r, double fraction)
        {
            fraction = Math.Clamp(fraction, 0, 1);
            if (fraction >= 0.999)
                return new EllipseGeometry(new Point(cx, cy), r, r);

            double startAngle = -90.0;
            double endAngle = startAngle + 360.0 * fraction;
            Point p0 = PolarPoint(cx, cy, r, startAngle);
            Point p1 = PolarPoint(cx, cy, r, endAngle);

            var fig = new PathFigure { StartPoint = p0, IsClosed = false };
            fig.Segments.Add(new ArcSegment
            {
                Point = p1,
                Size = new Size(r, r),
                IsLargeArc = fraction > 0.5,
                SweepDirection = SweepDirection.Clockwise
            });
            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            geo.Freeze();
            return geo;
        }

        private static Point PolarPoint(double cx, double cy, double r, double angleDeg)
        {
            double a = angleDeg * Math.PI / 180.0;
            return new Point(cx + r * Math.Cos(a), cy + r * Math.Sin(a));
        }

        private static void SetScale(Grid container, double scale)
        {
            if (container.RenderTransform is ScaleTransform st)
            {
                if (Math.Abs(st.ScaleX - scale) > 0.001) { st.ScaleX = scale; st.ScaleY = scale; }
            }
        }

        private void UpdateHud(double t)
        {
            if (_task == null) return;
            double remaining = Math.Max(_def.DurationSec - t, 0);
            ProgressText.Text = $"残り {(int)(remaining / 60):D2}:{(int)(remaining % 60):D2}";
            CancelCountText.Text = $"抹消 {_task.CancelledCount} / {_task.TargetTotal}";
            ErrorCountText.Text = $"誤抹消 {_task.FalseCancellationCount}";
        }

        /// <summary>視線で操作したときだけ、見失った回数と時間の行を足す(この間は課題を止めていた)。</summary>
        private static IEnumerable<SummaryRow> GazeLossRows(GazeTrainingCore.IGazeLossRecord r, string inputMethod) =>
            inputMethod == "gaze_et5"
                ? new[] { new SummaryRow("視線が途切れた", TrainingInputController.LossText(r)) }
                : Array.Empty<SummaryRow>();

        private void PopulateResult(SymbolCancellationResult r)
        {
            ResultHeadline.Text = r.Completed ? "完走！" : "時間切れ";

            var rows = new List<SummaryRow>
            {
                new SummaryRow("結果", r.Completed ? "全ターゲット抹消" : "時間切れ"),
                new SummaryRow("完走タイム", r.CompletionTimeSec.HasValue ? $"{r.CompletionTimeSec.Value:F1} 秒" : "-"),
                new SummaryRow("経過時間", $"{r.ElapsedSec:F1} 秒"),
                new SummaryRow("正抹消 (Hit)", $"{r.CancelledCount} / {r.TargetTotal}"),
                new SummaryRow("見逃し (Miss)", r.MissCount.ToString()),
                new SummaryRow("誤抹消 (回数)", r.FalseCancellationCount.ToString()),
                new SummaryRow("誤抹消 (記号数)", r.ErrorMarkedDistractorCount.ToString()),
                new SummaryRow("抹消率", $"{r.CancellationRate * 100:F0}%"),
                new SummaryRow("正確性", $"{r.Accuracy * 100:F0}%"),
                new SummaryRow("ターゲット1個あたり", $"{r.MeanSecPerTarget:F2} 秒"),
            };
            rows.AddRange(GazeLossRows(r, r.InputMethod));
            SummaryDataGrid.ItemsSource = rows;
        }

        private void ShowPanel(Grid panel)
        {
            ExplainPanel.Visibility = ReferenceEquals(panel, ExplainPanel) ? Visibility.Visible : Visibility.Collapsed;
            TaskPanel.Visibility = ReferenceEquals(panel, TaskPanel) ? Visibility.Visible : Visibility.Collapsed;
            ResultPanel.Visibility = ReferenceEquals(panel, ResultPanel) ? Visibility.Visible : Visibility.Collapsed;
            Screen.OnPanelShown(panel);
        }

        // ---- 記号セット: SymbolId → 描画要素 ----

        /// <summary>SymbolId(0=ターゲット, 1以上=ディストラクタ)を、現在の記号セットの描画要素にする。</summary>
        private FrameworkElement CreateGlyph(int symbolId, double boxPx)
        {
            switch (_symbolSet)
            {
                case SymbolSet.Kana:
                    return TextGlyph(KanaGlyphs[symbolId % KanaGlyphs.Length], boxPx);
                case SymbolSet.Digits:
                    return TextGlyph(DigitGlyphs[symbolId % DigitGlyphs.Length], boxPx);
                case SymbolSet.Landolt:
                    return LandoltGlyph(LandoltAnglesDeg[symbolId % LandoltAnglesDeg.Length], boxPx);
                case SymbolSet.Shapes:
                default:
                    return ShapeGlyph(symbolId, boxPx);
            }
        }

        private static FrameworkElement TextGlyph(string text, double boxPx) => new TextBlock
        {
            Text = text,
            FontSize = boxPx * 0.72,
            FontWeight = FontWeights.SemiBold,
            Foreground = GlyphBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };

        private static FrameworkElement ShapeGlyph(int symbolId, double boxPx)
        {
            double s = boxPx * 0.8;
            switch (symbolId)
            {
                case 0: // ★ ターゲット
                    return Centered(new Polygon { Points = StarPoints(s), Fill = GlyphBrush }, s);
                case 1: // ●
                    return Centered(new Ellipse { Width = s, Height = s, Fill = GlyphBrush }, s);
                case 2: // ■
                    return Centered(new Rectangle { Width = s * 0.92, Height = s * 0.92, Fill = GlyphBrush }, s);
                case 3: // ◆
                    return Centered(new Polygon
                    {
                        Points = new PointCollection { new Point(s / 2, 0), new Point(s, s / 2), new Point(s / 2, s), new Point(0, s / 2) },
                        Fill = GlyphBrush
                    }, s);
                case 4: // ▲
                default:
                    return Centered(new Polygon
                    {
                        Points = new PointCollection { new Point(s / 2, s * 0.05), new Point(s * 0.95, s * 0.95), new Point(s * 0.05, s * 0.95) },
                        Fill = GlyphBrush
                    }, s);
            }
        }

        private static FrameworkElement Centered(FrameworkElement inner, double s)
        {
            inner.HorizontalAlignment = HorizontalAlignment.Center;
            inner.VerticalAlignment = VerticalAlignment.Center;
            return new Grid { Width = s, Height = s, Children = { inner } };
        }

        private static PointCollection StarPoints(double s)
        {
            var pts = new PointCollection();
            double cx = s / 2, cy = s / 2, rOuter = s / 2, rInner = s * 0.21;
            for (int i = 0; i < 10; i++)
            {
                double r = (i % 2 == 0) ? rOuter : rInner;
                double a = -Math.PI / 2 + i * Math.PI / 5;
                pts.Add(new Point(cx + r * Math.Cos(a), cy + r * Math.Sin(a)));
            }
            return pts;
        }

        /// <summary>ランドルト環風のC字。gapAngleDeg の向きに切れ目を持つ。</summary>
        private static FrameworkElement LandoltGlyph(double gapAngleDeg, double boxPx)
        {
            double s = boxPx * 0.8;
            double r = s * 0.4;
            double thickness = s * 0.17;
            const double gapDeg = 72;

            double a0 = gapAngleDeg + gapDeg / 2;
            double a1 = gapAngleDeg + 360 - gapDeg / 2;
            Point p0 = PolarPoint(s / 2, s / 2, r, a0);
            Point p1 = PolarPoint(s / 2, s / 2, r, a1);

            var fig = new PathFigure { StartPoint = p0, IsClosed = false };
            fig.Segments.Add(new ArcSegment
            {
                Point = p1,
                Size = new Size(r, r),
                IsLargeArc = true,
                SweepDirection = SweepDirection.Clockwise
            });
            var geo = new PathGeometry();
            geo.Figures.Add(fig);

            var path = new Path
            {
                Data = geo,
                Stroke = GlyphBrush,
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Flat,
                StrokeEndLineCap = PenLineCap.Flat,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            return new Grid { Width = s, Height = s, Children = { path } };
        }

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
