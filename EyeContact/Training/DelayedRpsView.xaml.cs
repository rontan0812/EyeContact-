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
    /// 後出しじゃんけんの画面。説明→課題→結果を1ウィンドウ内で切り替える。
    /// 課題ロジックは GazeTrainingCore.DelayedRpsTask が持ち、このクラスは
    /// 「マウス入力の橋渡し」と「盤面の描画」だけを担う。手の見た目(絵文字/ラベル)はここに閉じている。
    /// </summary>
    public partial class DelayedRpsView : Window, IGameResultView<DelayedRpsResult>, ITrainingScreenView
    {
        private readonly DelayedRpsTaskDefinition _def = new DelayedRpsTaskDefinition();
        private DelayedRpsTask? _task;
        private IPointerSource? _pointerSource;
        private TrainingInputController? _input;

        // ---- 評価(自動撮影)用。人が使うときは使わない ----
        /// <summary>課題を作る直前に設定(乱数の種・時間など)を差し替える。自動撮影で同じ盤面にするため。</summary>
        internal Action<object>? EvalConfigure;
        internal object? EvalTask => _task;
        internal FrameworkElement EvalCanvas => PlayCanvas;
        internal void EvalStart() => StartButton_Click(this, new RoutedEventArgs());
        private DispatcherTimer? _timer;
        private System.Diagnostics.Stopwatch? _stopwatch;

        // 入力方式(マウス / 視線)。視線は Eye Tracker 5(TrainingInputController・Et5GazeStream)。
        private bool _useGazeInput;

        private const double FeedbackHoldSec = 1.4;

        private static readonly Brush ZoneBg = Frozen(Color.FromRgb(0x2A, 0x2A, 0x2E));
        private static readonly Brush ZoneBorder = Frozen(Color.FromRgb(0x55, 0x58, 0x5E));
        private static readonly Brush Accent = Frozen(Color.FromRgb(0x4F, 0xC3, 0xF7));
        private static readonly Brush AccentFill = Frozen(Color.FromArgb(0x55, 0x4F, 0xC3, 0xF7));
        private static readonly Brush TextMain = Frozen(Color.FromRgb(0xF1, 0xF1, 0xF1));

        /// <summary>終了後のセッション結果。呼び出し側(MainWindow)は ShowDialog() の戻り後にこれを読む。</summary>
        public DelayedRpsResult? Result { get; private set; }

        /// <summary>画面の分け方(2 モニター)・読み上げ・課題中の表示の切り替え(TrainingScreen)。</summary>
        public TrainingScreen Screen { get; }

        private sealed record SummaryRow(string Label, string Value);
        private sealed record GoalRow(string Goal, int Count, string HitRate, string MeanRt);

        public DelayedRpsView()
        {
            InitializeComponent();
            UiScale.Attach(this);   // 画面の大きさに合わせて文字などを拡大縮小する
            _input = new TrainingInputController(this, InputModeCombo, InputStatusText, GazeOptionsPanel, GazeMarkerCheckBox, MoveToEt5MonitorButton);
            Screen = new TrainingScreen(this, new TrainingScreenParts
            {
                Title = "後出しじゃんけん",
                ExplainPanel = ExplainPanel, TaskPanel = TaskPanel, ResultPanel = ResultPanel,
                RulesPanel = RulesPanel, SettingsPanel = SettingsPanel, StartBar = StartBar, AbortButton = AbortButton,
                // 上の帯は 1 行で、答えた直後は ○×、それ以外は「何問目 / 全部・正答数」を出す。
                Hud = new[] { new TrainingHudItem("○× と何問目か", FeedbackText) },
                LiveLines = () => _task == null ? Array.Empty<string>() : new[]
                {
                    $"{Math.Min(_task.CurrentIndex + 1, _task.TrialTotal)} / {_task.TrialTotal} 問目",
                    $"正答 {_task.CorrectCount} / 回答 {_task.AnsweredCount}",
                },
                EndSummary = () => Result == null ? string.Empty : $"正解 {Result.CorrectCount} / {Result.TrialTotal}",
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

        private void GoalSetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (GoalSetCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
                Enum.TryParse(tag, out RpsGoalSet set))
            {
                _def.GoalSet = set;
            }
        }

        private void TrialCountCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TrialCountCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
                int.TryParse(tag, out int n) && n > 0)
            {
                _def.TrialCount = n;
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

        /// <summary>練習: 2 問だけ(結果は残さない)。</summary>
        private void PracticeButton_Click(object sender, RoutedEventArgs e) => StartTask(practice: true);

        private async void StartTask(bool practice)
        {
            if (Screen.IsCountingDown) return;   // 数えている間にもう一度押されたとき
            if (_input != null && !_input.PrepareStart()) return;

            // 本番の前に、黒い画面で「3・2・1」と数えて音を鳴らす(突然始まると驚くため)。練習では数えない。
            if (!practice && !await Screen.CountdownAsync()) return;
            _practice = practice;
            if (practice) Screen.BeginPractice();
            ShowPanel(TaskPanel);

            // マウスならカーソル、視線なら Eye Tracker 5 の視線(ならして、瞬きの間は直前の点を保つ)。
            EvalConfigure?.Invoke(_def);
            _pointerSource = _input != null ? _input.CreateSource(PlayCanvas) : new MouseCursorPointerSource(PlayCanvas);
            var runDef = _def;
            if (practice)
            {
                runDef = _def.Clone();
                runDef.TrialCount = 2;
            }
            _task = new DelayedRpsTask(runDef, _pointerSource);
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
            RenderPlay();
            _input?.UpdateMarker(PlayCanvas, _task);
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

        // ---- 描画 ----

        private void RenderPlay()
        {
            PlayCanvas.Children.Clear();
            if (_task == null) return;
            double w = PlayCanvas.ActualWidth, h = PlayCanvas.ActualHeight;
            if (w <= 0 || h <= 0) return;

            var trial = _task.CurrentTrial;

            // 選択エリア(グー/チョキ/パー)。下地 → 進み具合の塗り → 手の絵と文字 の順に重ねる
            // (塗りが手の絵を覆わないように)。
            foreach (var zone in _task.Zones)
            {
                var bg = new Border
                {
                    Width = zone.W * w, Height = zone.H * h, CornerRadius = new CornerRadius(10), Background = ZoneBg,
                };
                Canvas.SetLeft(bg, zone.X * w);
                Canvas.SetTop(bg, zone.Y * h);
                PlayCanvas.Children.Add(bg);
            }

            // ドウェル進捗(下から満ちる塗り)
            int? dwellIdx = _task.CurrentDwellZoneIndex;
            double? frac = _task.CurrentDwellFraction;
            bool dwelling = dwellIdx is int di0 && frac is double && di0 >= 0 && di0 < _task.Zones.Count;
            if (dwelling)
            {
                var z = _task.Zones[dwellIdx!.Value];
                double zw = z.W * w, zh = z.H * h, zx = z.X * w, zy = z.Y * h;
                double fillH = zh * Math.Clamp(frac!.Value, 0, 1);
                var fill = new Rectangle { Width = zw, Height = fillH, Fill = AccentFill, RadiusX = 8, RadiusY = 8 };
                Canvas.SetLeft(fill, zx);
                Canvas.SetTop(fill, zy + zh - fillH);
                PlayCanvas.Children.Add(fill);
            }

            // 答えた後に結果を見せている間(視線のとき)は、選んだ手の枠を正誤の色にする。
            var shownFb = _task.IsShowingResult ? _task.LastFeedback : null;

            foreach (var zone in _task.Zones)
            {
                double zw = zone.W * w, zh = zone.H * h;
                double zx = zone.X * w, zy = zone.Y * h;
                bool chosen = shownFb != null && shownFb.Player == zone.Hand;
                bool active = dwelling && _task.Zones[dwellIdx!.Value] == zone;

                var box = new Border
                {
                    Width = zw,
                    Height = zh,
                    CornerRadius = new CornerRadius(10),
                    Background = Brushes.Transparent,
                    BorderBrush = chosen ? (shownFb!.Correct ? OkGreen : NgRed) : active ? Accent : ZoneBorder,
                    BorderThickness = new Thickness(chosen || active ? 3 : 2)
                };
                var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                stack.Children.Add(new TextBlock
                {
                    Text = HandEmoji(zone.Hand),
                    FontFamily = new FontFamily("Segoe UI Emoji"),
                    FontSize = Math.Min(zh * 0.42, 64),
                    Foreground = TextMain,   // 暗い下地の上で黒い線にならないように
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                stack.Children.Add(new TextBlock
                {
                    Text = chosen ? $"{HandLabel(zone.Hand)}  {(shownFb!.Correct ? "○ 正解" : "× ちがう")}" : HandLabel(zone.Hand),
                    Foreground = chosen ? (shownFb!.Correct ? OkGreen : NgRed) : TextMain,
                    FontSize = 20,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                box.Child = stack;
                Canvas.SetLeft(box, zx);
                Canvas.SetTop(box, zy);
                PlayCanvas.Children.Add(box);
            }

            if (trial == null) return;

            // 指示ラベル(大) と コンピュータの手(大) — 全幅グリッドに中央寄せで置く
            // 指示は「あいこにしてください」(10 文字)まで長くなったので、幅に収まらないときは文字を小さくする。
            string goal = GoalLabel(trial.Goal);
            double goalFont = Math.Min(h * 0.09, w * 0.9 / Math.Max(1, goal.Length));
            AddCentered(goal, goalFont, GoalBrush(trial.Goal), bold: true, w: w, y: h * 0.12);
            AddCentered("コンピュータの手", 19, Frozen(Color.FromRgb(0xAA, 0xAA, 0xAA)), bold: false, w: w, y: h * 0.24);
            AddCentered(HandEmoji(trial.ComputerHand), h * 0.22, TextMain, bold: false, w: w, y: h * 0.36, emoji: true);
        }

        /// <summary>キャンバス全幅の透明グリッドに TextBlock を横中央寄せで置く(実測不要の簡易センタリング)。</summary>
        private void AddCentered(string text, double fontSize, Brush brush, bool bold, double w, double y, bool emoji = false)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
                Foreground = brush,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            if (emoji) tb.FontFamily = new FontFamily("Segoe UI Emoji");
            var host = new Grid { Width = w, Children = { tb } };
            Canvas.SetLeft(host, 0);
            Canvas.SetTop(host, y - fontSize / 2);
            PlayCanvas.Children.Add(host);
        }

        private void UpdateHud(double t)
        {
            if (_task == null) return;

            var fb = _task.LastFeedback;
            if (fb != null && t - fb.AtSec < FeedbackHoldSec)
            {
                FeedbackText.Text = $"{(fb.Correct ? "○" : "×")}   相手 {HandLabel(fb.Computer)} ／ あなた {HandLabel(fb.Player)} ／ 指示「{GoalLabel(fb.Goal)}」";
                FeedbackText.Foreground = fb.Correct ? OkGreen : NgRed;
            }
            else
            {
                int shown = Math.Min(_task.CurrentIndex + 1, _task.TrialTotal);
                FeedbackText.Text = $"{shown} / {_task.TrialTotal}      正答 {_task.CorrectCount}";
                FeedbackText.Foreground = Frozen(Color.FromRgb(0x9A, 0xA0, 0xA6));
            }
        }

        /// <summary>視線で操作したときだけ、見失った回数と時間の行を足す(この間は課題を止めていた)。</summary>
        private static IEnumerable<SummaryRow> GazeLossRows(GazeTrainingCore.IGazeLossRecord r, string inputMethod) =>
            inputMethod == "gaze_et5"
                ? new[] { new SummaryRow("視線が途切れた", TrainingInputController.LossText(r)) }
                : Array.Empty<SummaryRow>();

        private void PopulateResult(DelayedRpsResult r)
        {
            SummaryDataGrid.ItemsSource = new List<SummaryRow>
            {
                new SummaryRow("総試行", r.TrialTotal.ToString()),
                new SummaryRow("正答", r.CorrectCount.ToString()),
                new SummaryRow("誤答", r.IncorrectCount.ToString()),
                new SummaryRow("正答率", $"{r.Accuracy * 100:F0}%"),
                new SummaryRow("平均反応時間(正答)", $"{r.MeanReactionTimeSec * 1000:F0} ms"),
                new SummaryRow("反応時間SD", $"{r.ReactionTimeSd * 1000:F0} ms"),
            }.Concat(GazeLossRows(r, r.InputMethod)).ToList();

            GoalDataGrid.ItemsSource = r.GoalBreakdown()
                .Select(s => new GoalRow(
                    GoalShortLabel(s.Goal),
                    s.Count,
                    $"{s.Accuracy * 100:F0}%",
                    s.MeanReactionTimeSec.HasValue ? $"{s.MeanReactionTimeSec.Value * 1000:F0} ms" : "-"))
                .ToList();
        }

        private void ShowPanel(Grid panel)
        {
            ExplainPanel.Visibility = ReferenceEquals(panel, ExplainPanel) ? Visibility.Visible : Visibility.Collapsed;
            TaskPanel.Visibility = ReferenceEquals(panel, TaskPanel) ? Visibility.Visible : Visibility.Collapsed;
            ResultPanel.Visibility = ReferenceEquals(panel, ResultPanel) ? Visibility.Visible : Visibility.Collapsed;
            Screen.OnPanelShown(panel);
        }

        // ---- 手・指示の見た目 ----

        private static string HandEmoji(RpsHand h) => h switch
        {
            RpsHand.Rock => "✊",       // ✊
            RpsHand.Scissors => "✌️", // ✌️
            _ => "✋"                    // ✋
        };

        private static string HandLabel(RpsHand h) => h switch
        {
            RpsHand.Rock => "グー",
            RpsHand.Scissors => "チョキ",
            _ => "パー"
        };

        /// <summary>画面に出す指示。命令形(勝て・負けろ)ではなく、お願いする言い方にする。</summary>
        private static string GoalLabel(RpsGoal g) => g switch
        {
            RpsGoal.Win => "勝ってください",
            RpsGoal.Lose => "負けてください",
            _ => "あいこにしてください"
        };

        /// <summary>結果の表の「指示」の欄に出す短い言葉。</summary>
        private static string GoalShortLabel(RpsGoal g) => g switch
        {
            RpsGoal.Win => "勝ち",
            RpsGoal.Lose => "負け",
            _ => "あいこ"
        };

        private static Brush GoalBrush(RpsGoal g) => g switch
        {
            RpsGoal.Win => OkGreen,
            RpsGoal.Lose => NgRed,
            _ => Frozen(Color.FromRgb(0xFF, 0xC1, 0x07)) // amber
        };

        private static readonly Brush OkGreen = Frozen(Color.FromRgb(0x5C, 0xB8, 0x5C));
        private static readonly Brush NgRed = Frozen(Color.FromRgb(0xE5, 0x73, 0x73));

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
