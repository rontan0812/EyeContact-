using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using GazeTrainingCore;

namespace EyeContact
{
    /// <summary>
    /// 注意トレーニング(持続性注意課題)の画面。説明画面→課題画面→結果画面を1ウィンドウ内で切り替える。
    /// 課題ロジックはGazeTrainingCore.SustainedAttentionTaskが持ち、このクラスは
    /// 「マウス入力の橋渡し」と「最小限の表示」だけを担う(ロジックとUIの分離)。
    /// </summary>
    public partial class TrainingView : Window, IGameResultView<SessionResult>, ITrainingScreenView
    {
        private readonly TaskDefinition _taskDef = new TaskDefinition();
        private SustainedAttentionTask? _task;
        private IPointerSource? _pointerSource;
        private TrainingInputController? _input;

        // ---- 評価(自動撮影)用。人が使うときは使わない ----
        /// <summary>課題を作る直前に設定(乱数の種・時間など)を差し替える。自動撮影で同じ盤面にするため。</summary>
        internal Action<object>? EvalConfigure;
        internal object? EvalTask => _task;
        internal FrameworkElement EvalCanvas => StimulusCanvas;
        internal void EvalStart() => StartTaskButton_Click(this, new RoutedEventArgs());
        private DispatcherTimer? _timer;
        private Stopwatch? _stopwatch;

        // 「選択に成功したら弾ける」演出。有効なら、反応が確定した試行の刺激位置で1回だけ再生する。
        private bool _burstEnabled;
        private int _lastBurstTrialIndex = -1;

        // 入力方式(マウス / 視線)。視線は Eye Tracker 5(TrainingInputController・Et5GazeStream)。
        private bool _useGazeInput;

        /// <summary>終了後のセッション結果。呼び出し側(MainWindow)はShowDialog()の戻り後にこれを読む。
        /// CSVを経由せず、インスタンスの参照渡しでそのまま受け渡す。</summary>
        public SessionResult? Result { get; private set; }

        /// <summary>画面の分け方(2 モニター)・読み上げ・課題中の表示の切り替え(TrainingScreen)。</summary>
        public TrainingScreen Screen { get; }

        private sealed record SummaryRow(string Label, string Value);

        public TrainingView()
        {
            InitializeComponent();
            UiScale.Attach(this);   // 画面の大きさに合わせて文字などを拡大縮小する
            _input = new TrainingInputController(this, InputModeCombo, InputStatusText, GazeOptionsPanel, GazeMarkerCheckBox, MoveToEt5MonitorButton);
            SetupExplainPanel();
            Screen = new TrainingScreen(this, new TrainingScreenParts
            {
                Title = "持続性注意課題",
                ExplainPanel = ExplainPanel, TaskPanel = TaskPanel, ResultPanel = ResultPanel,
                RulesPanel = RulesPanel, SettingsPanel = SettingsPanel, StartBar = StartBar, AbortButton = AbortTaskButton,
                Hud = new[] { new TrainingHudItem("残り時間", ProgressText), new TrainingHudItem("得点", ScoreText) },
                LiveLines = LiveLines,
                EndSummary = () => Result != null && _taskDef.ShowScore ? $"得点 {Result.Score}" : string.Empty,
                Input = _input,
            });
            Closed += (_, _) => _timer?.Stop();
        }

        private void SetupExplainPanel()
        {
            RefreshSamples();
            UpdateDurationInfo();
        }

        /// <summary>説明の文の動詞。マウスなら「カーソルを置く」、視線なら「見つめる」。</summary>
        private string DoVerb => _input?.UseGaze == true ? "を見つめてください" : "にカーソルを置いてください";
        private string DontVerb => _input?.UseGaze == true ? "見つめ続けないでください" : "カーソルを置かないでください";

        /// <summary>説明画面の「入力方式」選択(マウス / 視線)。視線を選ぶと Eye Tracker 5 の受信を始め、状態を下に出す。</summary>
        private void InputModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (InputModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
                _useGazeInput = tag == "Gaze";
            _input?.OnModeChanged();
            RefreshSamples();
        }

        /// <summary>説明画面の「刺激の種類」選択(色つき図形 / KRXM文字課題)。</summary>
        private void StimulusKindCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (StimulusKindCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
                Enum.TryParse(tag, out StimulusKind kind))
            {
                _taskDef.StimulusKind = kind;
                RefreshSamples();
            }
        }

        /// <summary>説明画面の「刺激の出現位置」選択(ランダム / 画面中央に大きく固定)。</summary>
        private void PositionModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PositionModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
                Enum.TryParse(tag, out StimulusPositionMode mode))
            {
                _taskDef.PositionMode = mode;
                RefreshSamples();
            }
        }

        /// <summary>説明画面の見本(目標/非目標)と説明文を、選択中の刺激種類・出現位置に合わせて作り直す。</summary>
        private void RefreshSamples()
        {
            if (TargetSampleHost == null) return; // InitializeComponent 途中の早期呼び出しガード

            bool letters = _taskDef.StimulusKind == StimulusKind.LettersXTask;
            bool center = _taskDef.PositionMode == StimulusPositionMode.CenterFixed;

            string place = center ? "画面中央に大きく" : "画面のいろいろな位置に";
            if (letters)
            {
                TargetSampleHost.Content = CreateLetterVisual(_taskDef.TargetLetter, 26);
                NonTargetSampleHost.Content = CreateLetterVisual(string.Join(" ", _taskDef.NonTargetLetters), 20);
                TargetSampleText.Text = $"「{_taskDef.TargetLetter}」が出たら、その場所{DoVerb}";
                NonTargetSampleText.Text = $"「{_taskDef.TargetLetter}」以外の文字が出ても{DontVerb}";
                IntroText.Text = $"{place} K R X M の文字が1つずつ表示されます（X課題）。";
            }
            else
            {
                TargetSampleHost.Content = new Ellipse { Width = 28, Height = 28, Fill = ToBrush(_taskDef.TargetAppearance.ColorHex) };
                NonTargetSampleHost.Content = new Ellipse { Width = 28, Height = 28, Fill = ToBrush(_taskDef.NonTargetAppearance.ColorHex) };
                TargetSampleText.Text = $"この色が出たら、その場所{DoVerb}";
                NonTargetSampleText.Text = $"この色が出ても{DontVerb}";
                IntroText.Text = $"{place} 丸い刺激が次々と表示されます。";
            }
        }

        private static TextBlock CreateLetterVisual(string text, double fontSize) => new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };

        private void TaskDurationTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (double.TryParse(TaskDurationTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec > 0)
            {
                _taskDef.DurationSec = sec;
                UpdateDurationInfo();
            }
        }

        private void StimulusDurationTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (double.TryParse(StimulusDurationTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec > 0)
                _taskDef.StimulusOnDurationSec = sec;
        }

        /// <summary>説明画面の「刺激の大きさ」選択。ランダム位置モードの直径(StimulusSizeNorm)を決め、
        /// 画面中央固定モードの直径(CenterStimulusSizeNorm)は既定の比率(3.5倍)を保って連動させる。</summary>
        private void StimulusSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (StimulusSizeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
                double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double size) && size > 0)
            {
                _taskDef.StimulusSizeNorm = size;
                _taskDef.CenterStimulusSizeNorm = size * 3.5;
            }
        }

        /// <summary>説明画面の「目標刺激の出現率」選択。</summary>
        private void TargetProbabilityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TargetProbabilityCombo.SelectedItem is ComboBoxItem item &&
                double.TryParse((string)item.Tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double prob))
            {
                _taskDef.TargetProbability = prob;
            }
        }

        /// <summary>練習中か(結果を残さず、終わったら説明の画面に戻る)。</summary>
        private bool _practice;
        /// <summary>いま動かしている課題の設定(練習では、設定の欄の写しを短くした物)。</summary>
        private TaskDefinition? _runDef;

        private void StartTaskButton_Click(object sender, RoutedEventArgs e) => StartTask(practice: false);

        /// <summary>練習: 目標 → 目標でない刺激 の 2 問だけ出す(結果は残さない)。</summary>
        private void PracticeButton_Click(object sender, RoutedEventArgs e) => StartTask(practice: true);

        private async void StartTask(bool practice)
        {
            if (Screen.IsCountingDown) return;   // 数えている間にもう一度押されたとき
            if (!double.TryParse(TaskDurationTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double duration) || duration <= 0 ||
                !double.TryParse(StimulusDurationTextBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double stimulusDuration) || stimulusDuration <= 0)
            {
                MessageBox.Show("プレイ時間と刺激の表示時間には、0より大きい秒数を入力してください。", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_input != null && !_input.PrepareStart()) return;
            _taskDef.DurationSec = duration;
            _taskDef.StimulusOnDurationSec = stimulusDuration;
            _taskDef.ShowScore = ShowScoreCheckBox.IsChecked == true;
            // 反応は円本体(刺激そのもの)へのドウェルのみ。専用の入力エリアは持たない。
            _taskDef.ResponseMode = ResponseMode.GazeDwell;
            _burstEnabled = BurstEffectCheckBox.IsChecked == true;
            _lastBurstTrialIndex = -1;
            BurstCanvas.Children.Clear();
            // 本番の前に、黒い画面で「3・2・1」と数えて音を鳴らす(突然始まると驚くため)。練習では数えない。
            if (!practice && !await Screen.CountdownAsync()) return;
            _practice = practice;
            if (practice) Screen.BeginPractice();
            ShowPanel(TaskPanel);

            // マウスならカーソル、視線なら Eye Tracker 5 の視線(ならして、瞬きの間は直前の点を保つ)。
            EvalConfigure?.Invoke(_taskDef);
            _pointerSource = _input != null ? _input.CreateSource(StimulusCanvas) : new MouseCursorPointerSource(StimulusCanvas);
            _runDef = _taskDef;
            if (practice)
            {
                _runDef = _taskDef.Clone();
                _runDef.FixedTargetSequence = new[] { true, false };
                _runDef.DurationSec = 2 * _runDef.StimulusIntervalSec;
            }
            _task = new SustainedAttentionTask(_runDef, _pointerSource);
            GazePipeline.Attach(_pointerSource, _task);
            _task.Start(DateTime.Now);
            _stopwatch = Stopwatch.StartNew();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += Timer_Tick;
            _timer.Start();
        }

        private void Timer_Tick(object? sender, EventArgs e)
        {
            if (_task == null || _stopwatch == null) return;

            double t = _pointerSource != null ? GazePipeline.SessionTime(_pointerSource, _stopwatch.Elapsed.TotalSeconds) : _stopwatch.Elapsed.TotalSeconds;
            _task.Tick(t);
            UpdateStimulusVisual(t);
            _input?.UpdateMarker(StimulusCanvas, _task);
            UpdateProgressText(t);
            UpdateScoreText();
            CheckBurst();

            if (_task.IsFinished)
            {
                FinishTask();
            }
        }

        /// <summary>反応が確定した試行を見つけたら、その刺激位置で「弾ける」演出を1回だけ再生する。</summary>
        private void CheckBurst()
        {
            if (!_burstEnabled || _task == null) return;

            foreach (var tr in _task.Trials)
            {
                if (tr.ResponseTimeSec.HasValue && tr.Index > _lastBurstTrialIndex)
                {
                    _lastBurstTrialIndex = tr.Index;
                    SpawnBurst(tr);
                }
            }
        }

        /// <summary>刺激がその場で拡大→消滅し、リングと破片が外へ飛び散る短い演出。</summary>
        private void SpawnBurst(TrialResult tr)
        {
            double w = BurstCanvas.ActualWidth, h = BurstCanvas.ActualHeight;
            if (w <= 0 || h <= 0) return;

            double sizeNorm = tr.SizeNorm > 0 ? tr.SizeNorm : _taskDef.StimulusSizeNorm;
            double sizePx = Math.Max(sizeNorm * Math.Min(w, h), 16);
            double cx = tr.StimulusX * w;
            double cy = tr.StimulusY * h;

            bool letters = _taskDef.StimulusKind == StimulusKind.LettersXTask;
            Brush fill = letters
                ? Brushes.White
                : ToBrush((tr.IsTarget ? _taskDef.TargetAppearance : _taskDef.NonTargetAppearance).ColorHex);
            // 成否で色味だけ変える(正反応は刺激色、誤反応は赤)。
            Brush ringBrush = tr.Outcome == TrialOutcome.FalseAlarm
                ? new SolidColorBrush(Color.FromRgb(0xE5, 0x73, 0x73))
                : fill;

            var container = new Canvas();
            Canvas.SetLeft(container, cx);
            Canvas.SetTop(container, cy);
            BurstCanvas.Children.Add(container);

            var dur = TimeSpan.FromMilliseconds(320);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            // 中心(拡大しながら消える刺激そのもの)
            FrameworkElement core = letters
                ? new Grid
                {
                    Width = sizePx,
                    Height = sizePx,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = tr.Label ?? "?",
                            FontSize = sizePx * 0.9,
                            FontWeight = FontWeights.Bold,
                            Foreground = fill,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
                : CreateStimulusShape(tr.IsTarget ? _taskDef.TargetAppearance : _taskDef.NonTargetAppearance, sizePx);
            core.RenderTransformOrigin = new Point(0.5, 0.5);
            var coreScale = new ScaleTransform(1, 1);
            core.RenderTransform = coreScale;
            Canvas.SetLeft(core, -sizePx / 2);
            Canvas.SetTop(core, -sizePx / 2);
            container.Children.Add(core);

            coreScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 2.1, dur) { EasingFunction = ease });
            coreScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 2.1, dur) { EasingFunction = ease });
            core.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0, dur));

            // 外へ広がるリング
            var ring = new Ellipse
            {
                Width = sizePx,
                Height = sizePx,
                Stroke = ringBrush,
                StrokeThickness = Math.Max(2, sizePx * 0.12),
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            var ringScale = new ScaleTransform(0.5, 0.5);
            ring.RenderTransform = ringScale;
            Canvas.SetLeft(ring, -sizePx / 2);
            Canvas.SetTop(ring, -sizePx / 2);
            container.Children.Add(ring);

            ringScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.5, 3.2, dur) { EasingFunction = ease });
            ringScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.5, 3.2, dur) { EasingFunction = ease });
            ring.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.95, 0, dur));

            // 飛び散る破片
            const int shardCount = 8;
            double shard = sizePx * 0.2;
            double distance = sizePx * 1.6;
            for (int i = 0; i < shardCount; i++)
            {
                double ang = i * (2 * Math.PI / shardCount);
                var frag = new Ellipse { Width = shard, Height = shard, Fill = fill };
                var move = new TranslateTransform(0, 0);
                frag.RenderTransform = move;
                Canvas.SetLeft(frag, -shard / 2);
                Canvas.SetTop(frag, -shard / 2);
                container.Children.Add(frag);

                move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, Math.Cos(ang) * distance, dur) { EasingFunction = ease });
                move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, Math.Sin(ang) * distance, dur) { EasingFunction = ease });
                frag.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0, dur));
            }

            // アニメーション終了後にまとめて撤去
            var cleanup = new DispatcherTimer { Interval = dur + TimeSpan.FromMilliseconds(60) };
            cleanup.Tick += (_, _) =>
            {
                cleanup.Stop();
                BurstCanvas.Children.Remove(container);
            };
            cleanup.Start();
        }

        private void AbortTaskButton_Click(object sender, RoutedEventArgs e)
        {
            FinishTask();
        }

        private void CloseResultButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void FinishTask()
        {
            _timer?.Stop();
            if (_practice)
            {
                // 練習は結果を残さず、説明(設定)の画面に戻る。
                _practice = false;
                BurstCanvas.Children.Clear();
                ShowPanel(ExplainPanel);
                Screen.EndPractice();
                return;
            }
            if (_task != null)
            {
                Result = _task.BuildResult();
                Result.InputMethod = _input?.InputMethodCode ?? "mouse";
                if (_pointerSource != null) GazePipeline.Finish(_pointerSource, Result);
                PopulateResultPanel(Result);
            }
            ShowPanel(ResultPanel);
        }

        /// <summary>水色の「見ているかの輪」の色(記号抹消の輪と同じ)。</summary>
        private static readonly Brush DwellRingBrush = CreateFrozenBrush(Color.FromRgb(0x4F, 0xC3, 0xF7));

        /// <summary>
        /// 「見ているかの輪」を出し始めるまでの時間(秒)。記号抹消と同じく、少し見続けてから出す(視線が横切っただけでは出さない)。
        /// </summary>
        private const double DwellRingShowAfterSec = 0.1;

        private static Brush CreateFrozenBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        /// <summary>
        /// 刺激を見ている(カーソルを置いている)とき、刺激のまわりに水色の輪を描く(記号抹消と同じ見せ方)。
        /// 貯まりが DwellRingShowAfterSec に届いたら、その時点の進み具合から選ばれるまで満ちていく(マウス・視線とも)。
        /// 視線で目をそらしたときは、貯まりが減るのに合わせて輪も縮み、DwellRingShowAfterSec を下回ったら消える。
        /// </summary>
        private void AddDwellRing(double cx, double cy, double sizePx)
        {
            double? frac = _task?.CurrentDwellFraction;
            double? dwellSec = _task?.CurrentDwellSec;
            if (frac == null || dwellSec == null || dwellSec.Value < DwellRingShowAfterSec) return;
            var ring = new System.Windows.Shapes.Path
            {
                Data = GazeOverlay.BuildArc(cx, cy, sizePx * 0.62, frac.Value),
                Stroke = DwellRingBrush,
                StrokeThickness = Math.Max(3, sizePx * 0.09),
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false,
            };
            StimulusCanvas.Children.Add(ring);
        }

                private void UpdateStimulusVisual(double sessionTimeSec)
        {
            StimulusCanvas.Children.Clear();
            var stim = _task?.VisibleStimulus(sessionTimeSec);
            if (stim == null) return;
            double w = StimulusCanvas.ActualWidth, h = StimulusCanvas.ActualHeight;
            if (w <= 0 || h <= 0) return;

            // サイズは試行が持つ SizeNorm を使う(位置モードによって通常サイズ / 中央固定の拡大サイズが変わる)。
            double sizeNorm = stim.SizeNorm > 0 ? stim.SizeNorm : _taskDef.StimulusSizeNorm;
            double sizePx = sizeNorm * Math.Min(w, h);

            // 見ている間も刺激の大きさは変えない(ふくらむ・しぼむ演出は焦るのでやめた。2026-11-19)。
            // 見ていることは、記号抹消と同じ水色の「見ているかの輪」で示す(下の AddDwellRing)。
            // 反応が確定すると次のフレームで VisibleStimulus が null になり、代わりに弾ける演出(SpawnBurst)が始まる。
            double drawSizePx = sizePx;

            FrameworkElement visual;
            if (_taskDef.StimulusKind == StimulusKind.LettersXTask)
            {
                var letter = new TextBlock
                {
                    Text = stim.Label ?? "?",
                    FontSize = drawSizePx * 0.9,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center
                };
                visual = new Grid { Width = drawSizePx, Height = drawSizePx, Children = { letter } };
            }
            else
            {
                var appearance = stim.IsTarget ? _taskDef.TargetAppearance : _taskDef.NonTargetAppearance;
                visual = CreateStimulusShape(appearance, drawSizePx);
            }

            Canvas.SetLeft(visual, stim.StimulusX * w - drawSizePx / 2);
            Canvas.SetTop(visual, stim.StimulusY * h - drawSizePx / 2);
            StimulusCanvas.Children.Add(visual);
            AddDwellRing(stim.StimulusX * w, stim.StimulusY * h, drawSizePx);
        }

        private static Shape CreateStimulusShape(StimulusAppearance appearance, double sizePx)
        {
            Brush brush = ToBrush(appearance.ColorHex);
            switch (appearance.Shape)
            {
                case StimulusShape.Square:
                    return new Rectangle { Width = sizePx, Height = sizePx, Fill = brush };

                case StimulusShape.Triangle:
                    return new Polygon
                    {
                        Fill = brush,
                        Width = sizePx,
                        Height = sizePx,
                        Points = new PointCollection
                        {
                            new Point(sizePx / 2, 0),
                            new Point(sizePx, sizePx),
                            new Point(0, sizePx)
                        }
                    };

                case StimulusShape.Circle:
                default:
                    return new Ellipse { Width = sizePx, Height = sizePx, Fill = brush };
            }
        }

        private static Brush ToBrush(string colorHex)
        {
            var brush = (Brush?)new BrushConverter().ConvertFromString(colorHex);
            return brush ?? Brushes.White;
        }

        private void UpdateProgressText(double sessionTimeSec)
        {
            double remaining = Math.Max((_runDef ?? _taskDef).DurationSec - sessionTimeSec, 0);
            int mm = (int)(remaining / 60);
            int ss = (int)(remaining % 60);
            ProgressText.Text = $"残り {mm:D2}:{ss:D2}";
        }

        private void UpdateScoreText()
        {
            if (_task == null) return;
            ScoreText.Visibility = _taskDef.ShowScore && Screen.IsHudShown(ScoreText) ? Visibility.Visible : Visibility.Collapsed;
            ScoreText.Text = $"得点 {_task.BuildResult().Score}";
        }

        /// <summary>視線で操作したときだけ、見失った回数と時間の行を足す(この間は課題を止めていた)。</summary>
        private static IEnumerable<SummaryRow> GazeLossRows(GazeTrainingCore.IGazeLossRecord r, string inputMethod) =>
            inputMethod == "gaze_et5"
                ? new[] { new SummaryRow("視線が途切れた", TrainingInputController.LossText(r)) }
                : Array.Empty<SummaryRow>();

        private void PopulateResultPanel(SessionResult result)
        {
            var summary = new List<SummaryRow>
            {
                new SummaryRow("試行数(目標/非目標)", $"{result.Trials.Count} ({result.TargetCount}/{result.NonTargetCount})"),
                new SummaryRow("正答率(全体)", $"{result.Accuracy * 100:F0}%(正反応+正棄却 / 試行数。誤反応・見逃しで下がる)"),
                new SummaryRow("正反応(Hit)", result.HitCount.ToString()),
                new SummaryRow("見逃し(Miss)", result.MissCount.ToString()),
                new SummaryRow("誤反応(FalseAlarm)", result.FalseAlarmCount.ToString()),
                new SummaryRow("正棄却(CorrectRejection)", result.CorrectRejectionCount.ToString()),
                new SummaryRow("平均反応時間", $"{result.MeanReactionTimeSec * 1000:F0} ms"),
                new SummaryRow("反応時間SD", $"{result.ReactionTimeSd * 1000:F0} ms"),
            };
            if (result.Task.ShowScore)
                summary.Insert(1, new SummaryRow("得点", result.Score.ToString()));
            summary.AddRange(GazeLossRows(result, result.InputMethod));
            SummaryDataGrid.ItemsSource = summary;

        }

        private void UpdateDurationInfo()
        {
            // TaskDurationTextBoxはXAML上でDurationInfoTextより前に定義されているため、
            // InitializeComponent()が初期値("300")をセットした瞬間にTextChanged経由でここが呼ばれる。
            // その時点ではDurationInfoTextがまだ生成されておらずnullなのでガードする。
            if (DurationInfoText == null) return;

            double totalSec = _taskDef.DurationSec;
            int totalMinutes = (int)(totalSec / 60);
            int seconds = (int)(totalSec % 60);
            DurationInfoText.Text = $"所要時間: 約{totalMinutes}分{seconds}秒";
        }

        private void ShowPanel(Grid panel)
        {
            ExplainPanel.Visibility = ReferenceEquals(panel, ExplainPanel) ? Visibility.Visible : Visibility.Collapsed;
            TaskPanel.Visibility = ReferenceEquals(panel, TaskPanel) ? Visibility.Visible : Visibility.Collapsed;
            ResultPanel.Visibility = ReferenceEquals(panel, ResultPanel) ? Visibility.Visible : Visibility.Collapsed;
            Screen.OnPanelShown(panel);
        }

        /// <summary>課題中にメイン画面(操作する人)へ出す値。課題をする人の画面に出さない項目も含める。</summary>
        private IReadOnlyList<string> LiveLines()
        {
            if (_task == null) return Array.Empty<string>();
            var r = _task.BuildResult();
            return new[]
            {
                ProgressText.Text,
                $"得点 {r.Score}",
                $"正反応 {r.HitCount}・見逃し {r.MissCount}・誤反応 {r.FalseAlarmCount}",
            };
        }
    }
}
