using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace EyeContact
{
    /// <summary>
    /// 注意トレーニング: ゲームを選ぶ → 設定(前回の値が入っている) → 必要なら練習 → 開始(黒い画面でカウントダウンと音) → ゲーム →
    /// 患者に見せる結果画面。結果は患者 ID ごとに自動で保存する(成績の Excel のゲームのシートに 1 行。保存の操作は無い)。練習の結果は保存しない。
    ///
    /// 2 つの画面: 患者の画面(Eye Tracker 5 のモニタ)にはルールを大きくとゲームだけを出し、設定・開始・中断・残り時間はこの画面に出す。
    /// モニタが 1 枚のときは、確認用として患者の画面を右半分に出す。
    /// 4 つのゲームの画面とルール・選ぶ仕組み(累積注視)は、旧システムの物をそのまま使う(GazeTrainingCore と Training\*View)。
    /// </summary>
    public sealed class TrainingPage : Page
    {
        private readonly Grid _host = new();
        private Window? _view;
        private TrainingScreen? _screen;
        private readonly DispatcherTimer _liveTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

        // 分割表示の部品の置き場所
        private TextBlock? _title;
        private TextBlock? _where;
        private StackPanel? _settingsHost;
        /// <summary>設定の段階に出す物(設定の欄はスクロールし、練習・開始のボタンは下に固定してスクロールしなくても見えるようにする)。</summary>
        private FrameworkElement? _settingsScroll;
        private StackPanel? _livePanel;
        private ContentControl? _abortHost;
        private StackPanel? _resultHost;
        // 段階ごとに出し入れする「外側」の入れ物。中身だけを隠すと、外側(とくに ScrollViewer)が上に残って、
        // 下にある設定の画面のクリックを受け止めてしまう(開始・練習・チェックが押せなかった不具合)。
        private FrameworkElement? _liveWrap;
        private ScrollViewer? _resultScroll;
        private TextBlock? _savedText;
        private Button? _closeButton;

        // ---- 目の休み(試用で「目が疲れる」が 6 人と多かったため)。患者 ID ごとに、その日のゲームの合計時間を数える ----
        private static readonly Dictionary<string, (DateTime Day, double Sec, int Count)> EyeUse = new();
        /// <summary>休みをすすめる目安(分)。続けてこの長さを超えたら、操作の画面で休みをすすめる。</summary>
        public const double RestAfterMin = 10;
        private DateTime? _taskStartedAt;
        /// <summary>このゲームの画面で練習をしたか(練習の後に「本番へ」の案内を出すため)。</summary>
        private bool _practiced;
        private TextBlock? _scriptText;

        private static (double Sec, int Count) TodayUse(string? id) =>
            id != null && EyeUse.TryGetValue(id, out var u) && u.Day == DateTime.Today ? (u.Sec, u.Count) : (0, 0);

        private static string UseText(string? id)
        {
            var (sec, count) = TodayUse(id);
            string head = $"今日のゲーム: {count} 回・合計 {sec / 60:0.0} 分(目安: {RestAfterMin:0} 分ごとに休み)";
            return sec / 60 >= RestAfterMin
                ? head + "\n⚠ 目の休みをとりましょう。1〜2 分、目を閉じるか遠くを見てもらってから続けます。"
                : head;
        }

        public TrainingPage()
        {
            Content = _host;
            _liveTimer.Tick += (_, _) => RefreshLive();
        }

        public override string[] Steps => new[] { "① ゲームを選ぶ", "② 設定・練習", "③ 開始", "④ 結果" };

        public override bool ShowDeviceStatus => true;

        /// <summary>
        /// 本番のゲーム中(3・2・1 を数えている間も)だけ、ほかの画面に移れないようにする。
        /// 始める前(設定・練習の前後)や結果を出した後は、そのまま移れる(ゲームの画面は自動で閉じる)。
        /// </summary>
        public override string? CannotLeaveReason =>
            _view != null && _screen != null && !_screen.IsPractice && (_screen.IsCountingDown || _screen.Phase == TrainingPhase.Task)
                ? "ゲームの最中です。「■ 中断して結果を出す」で止めてから移ってください。"
                : null;

        public override void OnShown() => ShowList();

        public override void OnHidden()
        {
            _liveTimer.Stop();
            _view?.Close();
        }

        // ================= ① ゲームを選ぶ =================

        private void ShowList()
        {
            Step = 0;
            var root = new StackPanel { Margin = new Thickness(48, 28, 48, 28), MaxWidth = 1200, HorizontalAlignment = HorizontalAlignment.Left };
            root.Children.Add(Ui.Heading("① ゲームを選んでください"));
            var tiles = new WrapPanel();
            tiles.Children.Add(Ui.Tile("持続性注意課題", "持続性注意\n目標が出たら見つめる(練習: 2 問)", () => Open(() => new TrainingView()), 520, 170));
            tiles.Children.Add(Ui.Tile("記号抹消課題", "選択性注意\n決めた記号を探して消す(練習: 8 個で 2 個)", () => Open(() => new SymbolCancellationView()), 520, 170));
            tiles.Children.Add(Ui.Tile("後出しじゃんけん", "抑制・ルールの切り替え\n指示どおりに出す(練習: 2 問)", () => Open(() => new DelayedRpsView()), 520, 170));
            tiles.Children.Add(Ui.Tile("神経衰弱", "作業記憶\n同じ絵のカードをそろえる(練習: 4 枚)", () => Open(() => new MemoryMatchView()), 520, 170));
            root.Children.Add(tiles);
            root.Children.Add(Ui.Text("視線で操作するときは、ゲームの設定の「入力方式」で「視線」を選び、そこで較正してください。", 17, Ui.DimBrush));
            var use = Ui.Text(UseText(Main.PatientId), 19, TodayUse(Main.PatientId).Sec / 60 >= RestAfterMin ? Ui.WarnBrush : Ui.TextBrush);
            root.Children.Add(new Border { Height = 12 });
            root.Children.Add(Ui.Card(Ui.Stack(use,
                Ui.Text("目が疲れやすい人は、設定の「制限時間」「問題の数」を減らしてください(最短 10 秒)。視線で操作しているとき、目を見失うとゲームは止まって待ちます。", 16, Ui.DimBrush))));
            _host.Children.Clear();
            _host.Children.Add(Ui.Scroll(root));
        }

        // ================= ゲームを開く =================

        /// <summary>課題を視線で操作するときに使う情報を渡す(Eye Tracker 5 のモニタと較正。ゲームの画面から較正もできる)。</summary>
        private static void PrepareGazeContext()
        {
            var cal = CalibrationService.Shared;
            TrainingGazeContext.Et5Monitor = Et5Monitor.Current();
            TrainingGazeContext.Calibration = cal.ForTraining();
            TrainingGazeContext.CheckGaze = (monitor, owner) => cal.ToggleGazeCheck(monitor, owner);
            TrainingGazeContext.Calibrate = async (monitor, owner) =>
            {
                await cal.RunAsync(monitor, owner);
                TrainingGazeContext.Calibration = cal.ForTraining();
                return cal.StatusText;
            };
        }

        private void Open(Func<Window> create)
        {
            if (_view != null) return;
            // ゲームの画面を作る前に渡す(入力方式の欄に「🎯 視線の較正」を出すかを、作るときに決めるため)。
            PrepareGazeContext();
            var view = create();
            if (view is not ITrainingScreenView sv) return;
            view.Owner = Main;
            var screen = sv.Screen;

            // 前回の設定に戻す。課題を始めたら覚え直す(ゲームごとに、画面のクラス名をキーにする)。
            var settings = AppSettingsStore.Current;
            string key = view.GetType().Name;
            settings.TrainingGameSettings.TryGetValue(key, out var saved);
            screen.UseSettingsMemory(saved, values =>
            {
                settings.TrainingGameSettings[key] = new Dictionary<string, string>(values);
                AppSettingsStore.Save();
            });

            var parts = screen.EnterSplit();
            BuildSession(screen, parts);

            // 患者の画面: Eye Tracker 5 のモニタ(この画面と違えば最大化)。1 枚のとき・同じモニタのときは、設定の間は右半分、3・2・1 から結果までは画面いっぱい。
            var target = PatientScreen.PatientMonitor(Main, out bool same);
            view.WindowStartupLocation = WindowStartupLocation.Manual;
            view.WindowState = WindowState.Normal;
            // 患者の画面には、題名・最小化・閉じるのボタンを出さない(教示に使わない文字に目が行くため)。閉じるのは操作の画面から。
            view.WindowStyle = WindowStyle.None;
            view.ResizeMode = ResizeMode.NoResize;
            view.ShowActivated = false;
            _single = same || target == null;
            _abortButton = parts.AbortButton;
            if (_single)
            {
                Rect wa = SystemParameters.WorkArea;
                view.Width = wa.Width / 2;
                // 上の帯(手順の案内・機器の状態)を隠さないように、患者の画面は帯の下から出す(確認用の 1 枚のとき)
                double top = Math.Clamp(Main.TopBarBottom, wa.Top, wa.Top + wa.Height / 3);
                view.Height = wa.Bottom - top;
                view.Left = wa.Left + wa.Width / 2;
                view.Top = top;
                _where!.Text = "患者の画面: この画面の右半分(確認用。モニタが 1 枚のため)";
            }
            else
            {
                var t = target;
                view.SourceInitialized += (_, _) => ScreenMonitors.MoveMaximizedTo(view, t);
                _where!.Text = "患者の画面: Eye Tracker 5 のモニタ";
            }
            view.ContentRendered += (_, _) => Main.Activate();
            view.Closed += (_, _) => EndSession(screen);
            if (_single) HookSingleMonitor(view, screen);

            _view = view;
            _practiced = false;
            _screen = screen;
            screen.PhaseChanged += OnPhase;
            screen.CountdownChanged += _ =>
            {
                RefreshLive();
                if (!screen.IsCountingDown && !_full)
                    Dispatcher.BeginInvoke(() => { if (Main.IsVisible) Main.Activate(); }, System.Windows.Threading.DispatcherPriority.Background);
            };
            // ゲームが始まると、枠のない患者の画面が前に出て、操作の画面の最初のクリック(「中断」など)が効かないことがあった。
            // 始まったら操作の画面を前に戻す。
            screen.PhaseChanged += phase =>
            {
                if ((phase == TrainingPhase.Task || phase == TrainingPhase.Result) && !_full)
                    Dispatcher.BeginInvoke(() => { if (Main.IsVisible) Main.Activate(); }, System.Windows.Threading.DispatcherPriority.Background);
            };
            OnPhase(screen.Phase);
            _liveTimer.Start();
            view.Show();
        }

        // ---- モニタが 1 枚のとき: 3・2・1 から結果までは、ゲームの画面だけを画面いっぱいに出す ----

        /// <summary>モニタが 1 枚(患者の画面と操作の画面が同じモニタ)か。</summary>
        private bool _single;
        /// <summary>いま、ゲームの画面を画面いっぱいに出しているか。</summary>
        private bool _full;
        private Button? _abortButton;
        private Rect _splitBounds;

        private void HookSingleMonitor(Window view, TrainingScreen screen)
        {
            _full = false;
            void Update()
            {
                if (_view != view) return;
                bool want = screen.IsCountingDown || screen.Phase == TrainingPhase.Task || screen.Phase == TrainingPhase.Result;
                // 結果は、Esc か押すまで画面いっぱいのまま(下の KeyDown / MouseLeftButtonUp で戻す)
                if (want && !_full) SetFull(view, true);
                else if (!want && _full) SetFull(view, false);
            }
            screen.PhaseChanged += _ => Dispatcher.BeginInvoke(Update);
            screen.CountdownChanged += _ => Dispatcher.BeginInvoke(Update);
            view.PreviewKeyDown += (_, e) =>
            {
                if (!_full || e.Key != System.Windows.Input.Key.Escape) return;
                e.Handled = true;
                if (screen.Phase == TrainingPhase.Result) SetFull(view, false);
                else if (screen.Phase == TrainingPhase.Task && _abortButton != null)
                    _abortButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            };
            view.PreviewMouseLeftButtonUp += (_, _) =>
            {
                if (_full && screen.Phase == TrainingPhase.Result) SetFull(view, false);
            };
        }

        private void SetFull(Window view, bool full)
        {
            _full = full;
            if (full)
            {
                _splitBounds = new Rect(view.Left, view.Top, view.Width, view.Height);
                view.Topmost = true;
                view.WindowState = WindowState.Maximized;
                view.Activate();
                view.Focus();
                _where!.Text = "ゲームの画面を画面いっぱいに出しています。Esc キーで中断します(結果のときは Esc か画面を押すと、この画面に戻ります)。";
            }
            else
            {
                view.Topmost = false;
                view.WindowState = WindowState.Normal;
                view.Left = _splitBounds.Left; view.Top = _splitBounds.Top;
                view.Width = _splitBounds.Width; view.Height = _splitBounds.Height;
                // 案内の文を段階に合わせて戻す(OnPhase は結果の保存もするので呼ばない)
                if (_screen?.Phase == TrainingPhase.Result)
                    _where!.Text = "終わりました。患者の画面に結果が出ています。「閉じる」でゲームの一覧に戻ります。";
                else if (_screen?.Phase == TrainingPhase.Explain)
                    _where!.Text = _practiced
                        ? "✅ 練習が終わりました(結果は残っていません)。患者さんがルールを分かったら、下の「▶ 開始」で本番です。"
                        : "設定を決めて、必要なら練習してから「▶ 開始」を押してください(3・2・1 のあと始まります)。";
                if (Main.IsVisible) Main.Activate();
            }
        }

        private void BuildSession(TrainingScreen screen, TrainingOperatorParts parts)
        {
            _title = Ui.Heading("🧠 " + screen.Title);
            _where = Ui.Text("", 18, Ui.DimBrush);

            _settingsHost = new StackPanel();
            // 始める前なら、いつでもゲームの一覧に戻れる(ゲームの画面は閉じる)
            _settingsHost.Children.Add(Ui.Sub("← ゲームを選び直す", () => _view?.Close()));
            _settingsHost.Children.Add(new Border { Height = 8 });
            // 患者さんに読み上げる文(既定は患者の画面のルールと同じ文。「✏ 文を変える」で変えると、「ルールを読み上げる」もその文を読む)
            string gameKey = PatientScripts.GameKey(screen.Title);
            _settingsHost.Children.Add(ScriptCard.Create(gameKey, () => screen.RulesText(),
                "患者さんに読み上げる文(既定は患者の画面のルールと同じ)", fontSize: 20, bodyCreated: tb => _scriptText = tb));
            _settingsHost.Children.Add(parts.Settings);
            if (parts.StartBar is Border startBorder)
            {
                startBorder.Background = Brushes.Transparent;
                startBorder.BorderThickness = new Thickness(0);
            }
            parts.StartBar.HorizontalAlignment = HorizontalAlignment.Left;
            parts.StartBar.Margin = new Thickness(0, 4, 0, 0);
            var settingsArea = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(parts.StartBar, Dock.Bottom);
            settingsArea.Children.Add(parts.StartBar);
            settingsArea.Children.Add(Ui.Scroll(_settingsHost));
            _settingsScroll = settingsArea;

            _livePanel = new StackPanel { Margin = new Thickness(0, 10, 0, 10) };
            parts.AbortButton.Width = double.NaN;
            parts.AbortButton.Height = 64;
            parts.AbortButton.FontSize = 22;
            parts.AbortButton.Padding = new Thickness(24, 0, 24, 0);
            parts.AbortButton.Content = "■ 中断して結果を出す";
            parts.AbortButton.HorizontalAlignment = HorizontalAlignment.Left;
            _abortHost = new ContentControl { Content = parts.AbortButton };

            _savedText = Ui.Text("", 19);
            _closeButton = Ui.Primary("閉じる(ゲームの一覧に戻る)", () => _view?.Close());
            _resultHost = new StackPanel();
            _resultHost.Children.Add(_savedText);
            _resultHost.Children.Add(_closeButton);
            _resultHost.Children.Add(new Border { Height = 14 });
            _resultHost.Children.Add(parts.ResultPanel);

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var head = new StackPanel();
            head.Children.Add(_title);
            head.Children.Add(_where);
            Grid.SetRow(head, 0);
            grid.Children.Add(head);
            var body = new Grid();
            body.Children.Add(_settingsScroll);
            _liveWrap = Ui.Stack(_livePanel, _abortHost);
            _resultScroll = Ui.Scroll(_resultHost);
            body.Children.Add(_liveWrap);
            body.Children.Add(_resultScroll);
            Grid.SetRow(body, 1);
            grid.Children.Add(body);

            // モニタが 1 枚のとき、右半分は患者の画面が覆うので、操作の物は左半分に置く。
            var outer = new Grid { Margin = new Thickness(32, 20, 32, 20) };
            outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bool same;
            PatientScreen.PatientMonitor(Main, out same);
            if (same) outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            outer.Children.Add(grid);
            _host.Children.Clear();
            _host.Children.Add(outer);
        }

        /// <summary>段階に合わせて、この画面に出す物を切り替える(説明 = 設定 / 課題 = 残り時間など / 結果 = 保存した旨と結果)。</summary>
        private void OnPhase(TrainingPhase phase)
        {
            if (_settingsScroll == null || _livePanel == null || _resultHost == null || _abortHost == null || _screen == null) return;
            bool counting = _screen.IsCountingDown;
            _settingsScroll.Visibility = phase == TrainingPhase.Explain && !counting ? Visibility.Visible : Visibility.Collapsed;
            _livePanel.Visibility = phase == TrainingPhase.Task || counting ? Visibility.Visible : Visibility.Collapsed;
            _abortHost.Visibility = phase == TrainingPhase.Task ? Visibility.Visible : Visibility.Collapsed;
            _resultHost.Visibility = phase == TrainingPhase.Result ? Visibility.Visible : Visibility.Collapsed;
            ApplyWrappers();
            Step = phase switch { TrainingPhase.Explain => 1, TrainingPhase.Task => 2, _ => 3 };
            if (_full)
                _where!.Text = "ゲームの画面を画面いっぱいに出しています。Esc キーで中断します(結果のときは Esc か画面を押すと、この画面に戻ります)。";
            else if (phase == TrainingPhase.Task && _screen.IsPractice)
                _where!.Text = "練習中です(結果は残りません)。終わると設定の画面に戻ります。";
            else if (phase == TrainingPhase.Task)
                _where!.Text = "ゲーム中です。下の値はリアルタイムで変わります。";
            else if (phase == TrainingPhase.Explain && _practiced)
                _where!.Text = "✅ 練習が終わりました(結果は残っていません)。患者さんがルールを分かったら、下の「▶ 開始」で本番です。";
            else if (phase == TrainingPhase.Explain)
                _where!.Text = "設定を決めて、必要なら練習してから「▶ 開始」を押してください(3・2・1 のあと始まります)。";
            else if (phase == TrainingPhase.Result)
                _where!.Text = "終わりました。患者の画面に結果が出ています。「閉じる」でゲームの一覧に戻ります。";
            if (phase == TrainingPhase.Task && _screen.IsPractice) _practiced = true;
            if (phase == TrainingPhase.Task && !_screen.IsPractice && _taskStartedAt == null) _taskStartedAt = DateTime.Now;
            if (phase == TrainingPhase.Result)
            {
                if (_taskStartedAt is DateTime t0 && Main.PatientId is string pid)
                {
                    var (sec, count) = TodayUse(pid);
                    EyeUse[pid] = (DateTime.Today, sec + (DateTime.Now - t0).TotalSeconds, count + 1);
                }
                _taskStartedAt = null;
                _where!.Text += "\n" + UseText(Main.PatientId);
            }
            if (phase == TrainingPhase.Result) SaveResult();
            RefreshLive();
        }

        /// <summary>外側の入れ物は、中身が出ているときだけ出す(隠れた入れ物が上でクリックを受け止めないように)。</summary>
        private void ApplyWrappers()
        {
            if (_liveWrap != null && _livePanel != null && _abortHost != null)
                _liveWrap.Visibility = _livePanel.Visibility == Visibility.Visible || _abortHost.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
            if (_resultScroll != null && _resultHost != null)
                _resultScroll.Visibility = _resultHost.Visibility;
        }

        private void RefreshLive()
        {
            if (_screen == null || _livePanel == null) return;
            if (_scriptText != null && _screen.Phase == TrainingPhase.Explain && _scriptText.IsVisible)
            {
                string script = _screen.SpeechText();
                if (_scriptText.Text != script) _scriptText.Text = script;
            }
            if (_screen.IsCountingDown && _settingsScroll != null)
            {
                _settingsScroll.Visibility = Visibility.Collapsed;
                _livePanel.Visibility = Visibility.Visible;
            }
            else if (_screen.Phase == TrainingPhase.Explain && _settingsScroll != null)
            {
                _settingsScroll.Visibility = Visibility.Visible;
                _livePanel.Visibility = Visibility.Collapsed;
            }
            ApplyWrappers();
            IReadOnlyList<string> lines = _screen.LiveLines();
            var panel = _livePanel;
            while (panel.Children.Count > lines.Count) panel.Children.RemoveAt(panel.Children.Count - 1);
            for (int i = 0; i < lines.Count; i++)
            {
                if (i >= panel.Children.Count)
                    panel.Children.Add(new TextBlock
                    {
                        Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
                        FontSize = i == 0 ? 56 : 30, FontWeight = i == 0 ? FontWeights.Bold : FontWeights.Normal,
                    });
                if (panel.Children[i] is TextBlock tb && tb.Text != lines[i]) tb.Text = lines[i];
            }
        }

        // ================= 結果の保存と、患者に見せる結果 =================

        private static object? ResultOf(Window? v) => v switch
        {
            TrainingView t => t.Result,
            SymbolCancellationView s => s.Result,
            DelayedRpsView d => d.Result,
            MemoryMatchView m => m.Result,
            _ => null,
        };

        private bool _saved;

        private void SaveResult()
        {
            if (_saved || _screen == null || _savedText == null) return;
            object? result = ResultOf(_view);
            string? id = Main.PatientId;
            if (result == null || id == null) return;
            _saved = true;

            string sheet = GameSummary.GameName(result);
            var columns = new List<GameSummary.Column>
            {
                new("終了日時", DateTime.Now),
                new("入力方式", GameSummary.InputLabel(result)),
            };
            DateTime? started = GameSummary.StartedAt(result);
            if (started.HasValue && started.Value != default) columns.Add(new("開始日時", started.Value));
            columns.AddRange(GameSummary.Metrics(result));
            foreach (var (label, value) in _screen.StartedSettings) columns.Add(new("設定: " + label, value));
            columns.Add(new("較正", GameSummary.InputMethod(result) == "gaze_et5" ? CalibrationService.Shared.RecordText() : "—"));

            // 前回(保存する前の最後の行)と比べる
            var previous = ResultBook.Read(id, sheet).LastOrDefault();
            string? err = ResultBook.Append(id, sheet, columns);
            _savedText.Text = err == null
                ? $"✅ 成績を保存しました(成績_{id}.xlsx の「{sheet}」)。{GameSummary.ShortText(result)}"
                : "⚠ " + err;
            _savedText.Foreground = err == null ? Ui.OkBrush : Ui.WarnBrush;

            var (main, change) = PatientNumbers(result, previous);
            _screen.ShowPatientResult(main, change);
        }

        /// <summary>患者に見せる成績(大きな数字の行)と、前回からの変化。比べられないとき(設定の違う回など)は変化を出さない。</summary>
        private static (string Main, string? Change) PatientNumbers(object result, Dictionary<string, object?>? prev)
        {
            static bool Same(Dictionary<string, object?>? p, string header, double value) =>
                ResultBook.Number(p, header) is double v && Math.Abs(v - value) < 1e-9;
            switch (result)
            {
                case SessionResult r:
                {
                    double now = Math.Round(r.Accuracy * 100);
                    return ($"あたり {now:0} %", PatientResultText.Change(now, ResultBook.Number(prev, "正答率(%)"), true, " %"));
                }
                case SymbolCancellationResult r:
                {
                    string? ch = Same(prev, "ターゲットの数", r.TargetTotal)
                        ? PatientResultText.Change(r.CancelledCount, ResultBook.Number(prev, "正しく消した"), true, " 個")
                        : prev == null ? "はじめての記録です" : null;
                    return ($"{r.CancelledCount} 個 消せました\n{r.ElapsedSec:0} 秒", ch);
                }
                case DelayedRpsResult r:
                {
                    string? ch = Same(prev, "問題数", r.TrialTotal)
                        ? PatientResultText.Change(r.CorrectCount, ResultBook.Number(prev, "正答"), true, " 回")
                        : prev == null ? "はじめての記録です" : null;
                    return ($"{r.CorrectCount} 回 正しく出せました", ch);
                }
                case MemoryMatchResult r:
                {
                    string? ch = Same(prev, "組の数", r.PairTotal)
                        ? PatientResultText.Change(r.TurnCount, ResultBook.Number(prev, "手数"), false, " 回")
                        : prev == null ? "はじめての記録です" : null;
                    return ($"{r.TurnCount} 回 めくりました", ch);
                }
                default:
                    return (GameSummary.ShortText(result), null);
            }
        }

        // ================= 閉じたとき =================

        private void EndSession(TrainingScreen screen)
        {
            _liveTimer.Stop();
            screen.PhaseChanged -= OnPhase;
            CalibrationService.Shared.CloseGazeCheck();
            _full = false;
            _view = null;
            _screen = null;
            _saved = false;
            if (IsLoaded) ShowList();
        }
    }
}
