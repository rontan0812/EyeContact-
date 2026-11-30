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
    /// 神経衰弱の画面。説明→課題→結果を1ウィンドウ内で切り替える。
    /// 課題ロジックは GazeTrainingCore.MemoryMatchTask が持ち、このクラスは
    /// 「マウス入力の橋渡し」と「盤面の描画」だけを担う。
    /// </summary>
    public partial class MemoryMatchView : Window, IGameResultView<MemoryMatchResult>, ITrainingScreenView
    {
        private readonly MemoryMatchTaskDefinition _def = new MemoryMatchTaskDefinition();
        private MemoryMatchTask? _task;
        private IPointerSource? _pointerSource;
        private TrainingInputController? _input;

        // ---- 評価(自動撮影)用。人が使うときは使わない ----
        /// <summary>課題を作る直前に設定(乱数の種・時間など)を差し替える。自動撮影で同じ盤面にするため。</summary>
        internal Action<object>? EvalConfigure;
        internal object? EvalTask => _task;
        internal FrameworkElement EvalCanvas => BoardCanvas;
        internal void EvalStart() => StartButton_Click(this, new RoutedEventArgs());
        private DispatcherTimer? _timer;
        private System.Diagnostics.Stopwatch? _stopwatch;

        // 入力方式(マウス / 視線)。視線は Eye Tracker 5(TrainingInputController・Et5GazeStream)。
        private bool _useGazeInput;

        private static readonly Brush FaceDownBg = Frozen(Color.FromRgb(0x33, 0x40, 0x6A));
        private static readonly Brush FaceDownBorder = Frozen(Color.FromRgb(0x4A, 0x5A, 0x94));
        private static readonly Brush FaceBg = Frozen(Color.FromRgb(0xED, 0xED, 0xED));
        private static readonly Brush FaceText = Frozen(Color.FromRgb(0x1E, 0x1E, 0x1E));
        private static readonly Brush MatchedBg = Frozen(Color.FromRgb(0xC8, 0xE6, 0xC9));
        private static readonly Brush MatchedText = Frozen(Color.FromRgb(0x1B, 0x5E, 0x20));
        private static readonly Brush MismatchBg = Frozen(Color.FromRgb(0xFF, 0xCD, 0xD2));
        private static readonly Brush MismatchText = Frozen(Color.FromRgb(0xB7, 0x1C, 0x1C));
        private static readonly Brush SeenDot = Frozen(Color.FromRgb(0xFF, 0xC1, 0x07));
        private static readonly Brush Accent = Frozen(Color.FromRgb(0x4F, 0xC3, 0xF7));
        private static readonly Brush AccentFill = Frozen(Color.FromArgb(0x55, 0x4F, 0xC3, 0xF7));

        /// <summary>終了後のセッション結果。呼び出し側(MainWindow)は ShowDialog() の戻り後にこれを読む。</summary>
        public MemoryMatchResult? Result { get; private set; }

        /// <summary>画面の分け方(2 モニター)・読み上げ・課題中の表示の切り替え(TrainingScreen)。</summary>
        public TrainingScreen Screen { get; }

        private sealed record SummaryRow(string Label, string Value);

        public MemoryMatchView()
        {
            InitializeComponent();
            UiScale.Attach(this);   // 画面の大きさに合わせて文字などを拡大縮小する
            _input = new TrainingInputController(this, InputModeCombo, InputStatusText, GazeOptionsPanel, GazeMarkerCheckBox, MoveToEt5MonitorButton);
            Screen = new TrainingScreen(this, new TrainingScreenParts
            {
                Title = "神経衰弱",
                ExplainPanel = ExplainPanel, TaskPanel = TaskPanel, ResultPanel = ResultPanel,
                RulesPanel = RulesPanel, SettingsPanel = SettingsPanel, StartBar = StartBar, AbortButton = AbortButton,
                Hud = new[]
                {
                    new TrainingHudItem("手数", TurnText),
                    new TrainingHudItem("そろった組", MatchText),
                    new TrainingHudItem("経過時間", ElapsedText),
                },
                LiveLines = () => _task == null ? Array.Empty<string>() : new[] { ElapsedText.Text, MatchText.Text, TurnText.Text },
                EndSummary = () => Result == null ? string.Empty
                    : $"{(Result.Completed ? "全部そろいました" : "ここまで")}\nそろえた組 {Result.MatchedPairs} / {Result.PairTotal}",
                Input = _input,
            });
            Closed += (_, _) => _timer?.Stop();
            SyncDwellRun();
        }

        // ---- 説明画面の設定変更 ----

        /// <summary>説明画面の「入力方式」選択(マウス / 視線)。視線を選ぶと Eye Tracker 5 の受信を始め、状態を下に出す。</summary>
        private void InputModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (InputModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                _useGazeInput = tag == "Gaze";
            _input?.OnModeChanged();
            if (PointVerbRun != null)
                PointVerbRun.Text = _input?.UseGaze == true ? " 見つめる(視線を止める)と" : " カーソルを止めると";
        }

        private void CardCountCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CardCountCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                var parts = tag.Split('x');
                if (parts.Length == 2 && int.TryParse(parts[0], out int c) && int.TryParse(parts[1], out int r))
                {
                    _def.Columns = c;
                    _def.Rows = r;
                }
            }
        }

        private void DwellCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DwellCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
                double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec > 0)
            {
                _def.DwellSec = sec;
                SyncDwellRun();
            }
        }

        private void SyncDwellRun()
        {
            if (DwellRun != null)
                DwellRun.Text = $"{_def.DwellSec.ToString("0.#", CultureInfo.InvariantCulture)}秒";
        }

        // ---- 開始 / 進行 ----

        /// <summary>練習中か(結果を残さず、終わったら説明の画面に戻る)。</summary>
        private bool _practice;

        private void StartButton_Click(object sender, RoutedEventArgs e) => StartTask(practice: false);

        /// <summary>練習: カード 4 枚(2 組)だけ(結果は残さない)。</summary>
        private void PracticeButton_Click(object sender, RoutedEventArgs e) => StartTask(practice: true);

        private async void StartTask(bool practice)
        {
            if (Screen.IsCountingDown) return;   // 数えている間にもう一度押されたとき
            if (_input != null && !_input.PrepareStart()) return;
            _def.SeenHintEnabled = SeenHintCheckBox.IsChecked == true;

            // 本番の前に、黒い画面で「3・2・1」と数えて音を鳴らす(突然始まると驚くため)。練習では数えない。
            if (!practice && !await Screen.CountdownAsync()) return;
            _practice = practice;
            if (practice) Screen.BeginPractice();
            ShowPanel(TaskPanel);

            // マウスならカーソル、視線なら Eye Tracker 5 の視線(ならして、瞬きの間は直前の点を保つ)。
            EvalConfigure?.Invoke(_def);
            _pointerSource = _input != null ? _input.CreateSource(BoardCanvas) : new MouseCursorPointerSource(BoardCanvas);
            var runDef = _def;
            if (practice)
            {
                runDef = _def.Clone();
                runDef.Columns = 2;
                runDef.Rows = 2;
            }
            _task = new MemoryMatchTask(runDef, _pointerSource);
            GazePipeline.Attach(_pointerSource, _task);
            _task.Start(DateTime.Now);
            _stopwatch = System.Diagnostics.Stopwatch.StartNew();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += Timer_Tick;
            _timer.Start();
        }

        private void Timer_Tick(object? sender, EventArgs e)
        {
            if (_task == null || _stopwatch == null) return;

            double t = _pointerSource != null ? GazePipeline.SessionTime(_pointerSource, _stopwatch.Elapsed.TotalSeconds) : _stopwatch.Elapsed.TotalSeconds;
            _task.Tick(t);
            RenderBoard();
            _input?.UpdateMarker(BoardCanvas, _task);
            UpdateHud(t);

            if (_task.IsFinished) FinishTask();
        }

        private void AbortButton_Click(object sender, RoutedEventArgs e) => FinishTask();

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        private void FinishTask()
        {
            if (_timer == null) return; // 二重呼び出しガード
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

        // ---- 盤面の描画(毎フレーム全描き直し。カードは最大30枚) ----

        private void RenderBoard()
        {
            BoardCanvas.Children.Clear();
            if (_task == null) return;
            double w = BoardCanvas.ActualWidth, h = BoardCanvas.ActualHeight;
            if (w <= 0 || h <= 0) return;

            bool resolving = _task.IsResolving;

            foreach (var card in _task.Cards)
            {
                double cx = card.X * w, cy = card.Y * h, cw = card.W * w, ch = card.H * h;

                Brush bg; Brush borderBrush; Thickness bt = new Thickness(2);
                switch (card.State)
                {
                    case MemoryCardState.Matched:
                        bg = MatchedBg; borderBrush = MatchedText; break;
                    case MemoryCardState.Revealed:
                        bg = resolving ? MismatchBg : FaceBg;
                        borderBrush = resolving ? MismatchText : Frozen(Color.FromRgb(0xBB, 0xBB, 0xBB));
                        break;
                    default: // FaceDown
                        bg = FaceDownBg; borderBrush = FaceDownBorder; break;
                }

                var inner = new Grid();

                if (card.State != MemoryCardState.FaceDown)
                {
                    inner.Children.Add(new TextBlock
                    {
                        Text = (card.SymbolId + 1).ToString(CultureInfo.InvariantCulture),
                        FontSize = Math.Max(ch * 0.5, 14),
                        FontWeight = FontWeights.Bold,
                        Foreground = card.State == MemoryCardState.Matched ? MatchedText
                                   : resolving ? MismatchText : FaceText,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
                else if (_def.SeenHintEnabled && card.HasBeenSeen)
                {
                    inner.Children.Add(new Ellipse
                    {
                        Width = Math.Min(cw, ch) * 0.14,
                        Height = Math.Min(cw, ch) * 0.14,
                        Fill = SeenDot,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 8, 8, 0)
                    });
                }

                var box = new Border
                {
                    Width = cw,
                    Height = ch,
                    CornerRadius = new CornerRadius(8),
                    Background = bg,
                    BorderBrush = borderBrush,
                    BorderThickness = bt,
                    Child = inner
                };
                Canvas.SetLeft(box, cx);
                Canvas.SetTop(box, cy);
                BoardCanvas.Children.Add(box);
            }

            // ドウェル進捗(下から満ちる塗り)＋対象カードの強調枠
            int? di = _task.CurrentDwellCardIndex;
            double? frac = _task.CurrentDwellFraction;
            if (di is int dci && frac is double f && dci >= 0 && dci < _task.Cards.Count)
            {
                var c = _task.Cards[dci];
                double cx = c.X * w, cy = c.Y * h, cw = c.W * w, ch = c.H * h;
                double fillH = ch * Math.Clamp(f, 0, 1);

                var fill = new Rectangle { Width = cw, Height = fillH, Fill = AccentFill, RadiusX = 6, RadiusY = 6 };
                Canvas.SetLeft(fill, cx);
                Canvas.SetTop(fill, cy + ch - fillH);
                BoardCanvas.Children.Add(fill);

                var outline = new Border
                {
                    Width = cw,
                    Height = ch,
                    CornerRadius = new CornerRadius(8),
                    BorderBrush = Accent,
                    BorderThickness = new Thickness(3),
                    Background = Brushes.Transparent
                };
                Canvas.SetLeft(outline, cx);
                Canvas.SetTop(outline, cy);
                BoardCanvas.Children.Add(outline);
            }
        }

        private void UpdateHud(double t)
        {
            if (_task == null) return;
            TurnText.Text = $"手数 {_task.TurnCount}";
            MatchText.Text = $"そろった {_task.MatchedPairs} / {_task.PairTotal}";
            int mm = (int)(t / 60), ss = (int)(t % 60);
            ElapsedText.Text = $"経過 {mm:D2}:{ss:D2}";
        }

        /// <summary>視線で操作したときだけ、見失った回数と時間の行を足す(この間は課題を止めていた)。</summary>
        private static IEnumerable<SummaryRow> GazeLossRows(GazeTrainingCore.IGazeLossRecord r, string inputMethod) =>
            inputMethod == "gaze_et5"
                ? new[] { new SummaryRow("視線が途切れた", TrainingInputController.LossText(r)) }
                : Array.Empty<SummaryRow>();

        private void PopulateResult(MemoryMatchResult r)
        {
            ResultHeadline.Text = r.Completed ? "クリア！" : "中断";
            SummaryDataGrid.ItemsSource = new List<SummaryRow>
            {
                new SummaryRow("そろったペア", $"{r.MatchedPairs} / {r.PairTotal}"),
                new SummaryRow("手数（2枚めくり）", r.TurnCount.ToString()),
                new SummaryRow("ミスマッチ回数", r.MismatchCount.ToString()),
                new SummaryRow("効率（ペア数 ÷ 手数）", $"{r.Efficiency * 100:F0}%"),
                new SummaryRow("所要時間", $"{r.ElapsedSec:F1} 秒"),
                new SummaryRow("1ペアあたり", $"{r.MeanSecPerPair:F1} 秒"),
            }.Concat(GazeLossRows(r, r.InputMethod)).ToList();
        }

        private void ShowPanel(Grid panel)
        {
            ExplainPanel.Visibility = ReferenceEquals(panel, ExplainPanel) ? Visibility.Visible : Visibility.Collapsed;
            TaskPanel.Visibility = ReferenceEquals(panel, TaskPanel) ? Visibility.Visible : Visibility.Collapsed;
            ResultPanel.Visibility = ReferenceEquals(panel, ResultPanel) ? Visibility.Visible : Visibility.Collapsed;
            Screen.OnPanelShown(panel);
        }

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
