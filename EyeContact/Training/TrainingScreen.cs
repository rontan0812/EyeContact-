using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace EyeContact
{
    // ============================================================
    //  TrainingScreen — 4 つのトレーニング課題の画面に共通する「画面の分け方」と「操作する人向けの部品」。
    //
    //  ・どの画面でも: 設定の枠に「🔊 ルールを読み上げる」と「課題中の画面の上に出す(残り時間・得点など)」を足す。
    //  ・モニターが 2 枚以上あり、ゲームを出すモニターがメイン画面と違うとき(分割表示):
    //      ゲームの窓(課題の View)には ルール → 課題 → 「おつかれさまでした」だけを出し、ルールは大きくする。
    //      設定・開始/戻る・中断・結果の表は窓から外して、メイン画面のトレーニングの画面に置く(EnterSplit)。
    //      部品はそのまま移すだけなので、各 View のイベント処理(設定の変更・開始・中断・閉じる)は何も変えずに動く。
    //  ・1 枚のとき・同じモニターを選んだときは、今までどおり 1 つの窓で 説明(設定)→ 課題 → 結果 を切り替える。
    //
    //  ・前回の設定: MainWindow が UseSettingsMemory を呼ぶと、設定の枠の入力欄(選択欄・チェック・数値)を前回の値に戻し、
    //      「▶ 開始」で課題を始めたときに覚え直す。「↺ 初期設定に戻す」で XAML に書いた最初の値に戻せる。
    //
    //  各 View は、コンストラクタで TrainingScreen を作り(部品を渡す)、ShowPanel の最後で OnPanelShown を呼ぶ。
    // ============================================================

    /// <summary>課題の画面の段階。</summary>
    public enum TrainingPhase { Explain, Task, Result }

    /// <summary>課題中の画面の上の帯(HUD)の 1 項目。設定で「出す / 出さない」を選べる。</summary>
    public sealed record TrainingHudItem(string Label, FrameworkElement Element);

    /// <summary>分割表示のときにメイン画面へ移す部品。</summary>
    public sealed record TrainingOperatorParts(
        FrameworkElement Settings, FrameworkElement StartBar, Button AbortButton, Grid ResultPanel);

    /// <summary>各 View が TrainingScreen に渡す部品と、課題中の値の読み出し方。</summary>
    public sealed class TrainingScreenParts
    {
        /// <summary>課題の名前(メイン画面の見出しに出す)。</summary>
        public required string Title { get; init; }
        public required Grid ExplainPanel { get; init; }
        public required Grid TaskPanel { get; init; }
        public required Grid ResultPanel { get; init; }
        /// <summary>説明画面の中身(見出し・ルール・見本・設定の枠を含む StackPanel)。分割表示では設定の枠を外して、残りを大きくする。</summary>
        public required Panel RulesPanel { get; init; }
        /// <summary>設定の枠(入力方式・難しさ・時間など)。中身は StackPanel であること。</summary>
        public required Border SettingsPanel { get; init; }
        /// <summary>設定の枠のほかに、操作する人だけが見ればよい部品(記号の数の案内など)。</summary>
        public IReadOnlyList<FrameworkElement> OperatorExtras { get; init; } = Array.Empty<FrameworkElement>();
        /// <summary>説明画面の下の「← 戻る / ▶ 開始」(開始ボタンだけの課題はそのボタン)。</summary>
        public required FrameworkElement StartBar { get; init; }
        public required Button AbortButton { get; init; }
        public required IReadOnlyList<TrainingHudItem> Hud { get; init; }
        /// <summary>課題中にメイン画面へ出す値(1 行 1 項目)。課題中だけ呼ぶ。</summary>
        public required Func<IReadOnlyList<string>> LiveLines { get; init; }
        /// <summary>終わったときにゲームの画面へ出す、短い成績(分割表示のとき)。</summary>
        public required Func<string> EndSummary { get; init; }
        /// <summary>入力方式(マウス / 視線)。分割表示で「👁 ここを見てみる」枠をゲームの画面に残すのに使う。</summary>
        public TrainingInputController? Input { get; init; }
    }

    /// <summary>TrainingScreen を持つ課題の View。MainWindow はこれで分割表示できるかを見分ける。</summary>
    public interface ITrainingScreenView
    {
        TrainingScreen Screen { get; }
    }

    public sealed class TrainingScreen : IDisposable
    {
        /// <summary>読み上げの速さの選択肢(表示名, 速さ)。ゆっくりを既定にする(聞き取りにくい人が多いため)。</summary>
        private static readonly (string Label, double Rate)[] SpeechRates =
        {
            ("ゆっくり", 0.8),
            ("ふつう", 1.0),
        };

        private readonly Window _window;
        private readonly TrainingScreenParts _p;
        private readonly Dictionary<FrameworkElement, CheckBox> _hudChecks = new();
        private readonly RuleSpeaker _speaker = new();
        private Button? _speakButton;
        private ComboBox? _rateCombo;
        private Grid? _endOverlay;
        private TextBlock? _endSummaryText;

        // 前回の設定(UseSettingsMemory を呼んだときだけ使う)
        private Action<IReadOnlyDictionary<string, string>>? _saveSettings;
        private IReadOnlyDictionary<string, string>? _initialSettings;
        private Button? _resetButton;

        public TrainingScreen(Window window, TrainingScreenParts parts)
        {
            _window = window;
            _p = parts;
            BuildSpeechRow();
            BuildHudRow();
            _speaker.StateChanged += RefreshSpeakButton;
            window.Closed += (_, _) => Dispose();
        }

        public string Title => _p.Title;

        /// <summary>いまの段階(説明 / 課題 / 結果)。</summary>
        public TrainingPhase Phase { get; private set; } = TrainingPhase.Explain;

        /// <summary>分割表示にしたか(<see cref="EnterSplit"/> を呼んだか)。</summary>
        public bool IsSplit { get; private set; }

        /// <summary>段階が変わったとき。</summary>
        public event Action<TrainingPhase>? PhaseChanged;

        // ---- 練習(1〜2 問。結果は残さない) ----

        /// <summary>いま練習をしているか(View が課題を始める前に BeginPractice を呼ぶ)。</summary>
        public bool IsPractice { get; private set; }

        private Border? _practiceBanner;
        private System.Windows.Threading.DispatcherTimer? _practiceBannerTimer;

        /// <summary>練習を始める(課題の画面に切り替える前に呼ぶ。メイン画面に「練習中」と出すため)。</summary>
        public void BeginPractice()
        {
            IsPractice = true;
            if (_practiceBanner != null) _practiceBanner.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// 練習が終わった(View が説明の画面に戻した後に呼ぶ)。ゲームの画面の上に「練習おわり」を数秒出す。
        /// </summary>
        public void EndPractice()
        {
            IsPractice = false;
            if (_practiceBanner == null)
            {
                _practiceBanner = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1B, 0x5E, 0x20)),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(32, 16, 32, 16),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 24, 0, 0),
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = "✔ 練習おわり  本番は「▶ 開始」で始めます",
                        FontSize = 34, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                    },
                };
                Grid.SetRow(_practiceBanner, 0);
                _p.ExplainPanel.Children.Add(_practiceBanner);
                _practiceBannerTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _practiceBannerTimer.Tick += (_, _) =>
                {
                    _practiceBannerTimer!.Stop();
                    if (_practiceBanner != null) _practiceBanner.Visibility = Visibility.Collapsed;
                };
            }
            _practiceBanner.Visibility = Visibility.Visible;
            _practiceBannerTimer!.Stop();
            _practiceBannerTimer.Start();
        }

        // ---- 始める前の「3・2・1」 ----

        /// <summary>カウントダウン中か(View は数えている間の「▶ 開始」を受け付けない)。</summary>
        public bool IsCountingDown { get; private set; }

        /// <summary>カウントダウンでいま出している数字(0 は「はじめ」)。</summary>
        public int CountdownValue { get; private set; }

        /// <summary>カウントダウンが始まった・終わったとき(操作の画面の表示を変えるため)。</summary>
        public event Action<bool>? CountdownChanged;

        /// <summary>
        /// ゲームの画面(課題をする人の画面)で「3・2・1」と数え、音を鳴らす。数え終わったら true。
        /// 窓が閉じられたら false(課題は始めない)。
        /// </summary>
        public async System.Threading.Tasks.Task<bool> CountdownAsync()
        {
            if (IsCountingDown || _window.Content is not Grid root) return !IsCountingDown;
            IsCountingDown = true;
            bool closed = false;
            void OnClosed(object? s, EventArgs e) => closed = true;
            _window.Closed += OnClosed;
            _speaker.Stop();
            CountdownChanged?.Invoke(true);
            try
            {
                return await Countdown.RunAsync(root, n => CountdownValue = n, () => closed);
            }
            finally
            {
                _window.Closed -= OnClosed;
                IsCountingDown = false;
                CountdownChanged?.Invoke(false);
            }
        }

        // ---- 各 View から呼ぶ ----

        /// <summary>View の ShowPanel の最後で呼ぶ(説明・課題・結果のどれを出したか)。</summary>
        public void OnPanelShown(FrameworkElement panel)
        {
            TrainingPhase phase = ReferenceEquals(panel, _p.TaskPanel) ? TrainingPhase.Task
                                : ReferenceEquals(panel, _p.ResultPanel) ? TrainingPhase.Result
                                : TrainingPhase.Explain;
            if (phase == TrainingPhase.Task)
            {
                _speaker.Stop();   // 課題の音と重ならないように
                ApplyHud();
                SaveSettings();    // 始めた設定を「前回の設定」として覚える
                StartedSettings = SettingsReport();   // 結果の表(1 回 = 1 行)に、この回の設定として残す
            }
            if (_endOverlay != null)
            {
                _endOverlay.Visibility = phase == TrainingPhase.Result ? Visibility.Visible : Visibility.Collapsed;
                if (phase == TrainingPhase.Result && _endSummaryText != null)
                {
                    string summary = SafeEndSummary();
                    _endSummaryText.Text = summary;
                    _endSummaryText.Visibility = string.IsNullOrWhiteSpace(summary) ? Visibility.Collapsed : Visibility.Visible;
                }
            }
            Phase = phase;
            PhaseChanged?.Invoke(phase);
        }

        /// <summary>
        /// 課題を始めたときの設定(見出し, 表示の値)。結果の表に「この回の設定」として残す。始める前は空。
        /// 設定の枠の入力欄の、画面に出ている名前と値をそのまま使う(例: 「刺激の種類」「文字（KRXM・Xで反応）」)。
        /// </summary>
        public IReadOnlyList<(string Label, string Value)> StartedSettings { get; private set; } = Array.Empty<(string, string)>();

        /// <summary>HUD の項目を出すことになっているか(View が自分で表示を切り替える項目のため)。</summary>
        public bool IsHudShown(FrameworkElement element) =>
            !_hudChecks.TryGetValue(element, out var cb) || cb.IsChecked == true;

        // ---- MainWindow から呼ぶ ----

        /// <summary>課題中にメイン画面へ出す値。課題中でなければ空。</summary>
        public IReadOnlyList<string> LiveLines()
        {
            if (IsCountingDown) return new[] { CountdownValue > 0 ? $"はじまるまで {CountdownValue}" : "はじめ" };
            if (Phase != TrainingPhase.Task) return Array.Empty<string>();
            try { return _p.LiveLines(); }
            catch (Exception) { return Array.Empty<string>(); }
        }

        /// <summary>
        /// 分割表示にする。設定・開始/戻る・中断・結果の表をゲームの窓から外して返す(呼び出し側がメイン画面に置く)。
        /// ゲームの窓にはルールだけが残り、窓いっぱいに大きく出る。窓を出す(Show)前に呼ぶ。
        /// </summary>
        public TrainingOperatorParts EnterSplit()
        {
            if (IsSplit) throw new InvalidOperationException("すでに分割表示にしています。");
            IsSplit = true;

            // 1. 操作する人向けの部品を、ゲームの窓から外す。
            Detach(_p.SettingsPanel);
            foreach (var extra in _p.OperatorExtras) Detach(extra);
            Detach(_p.StartBar);
            Detach(_p.AbortButton);
            Detach(_p.ResultPanel);

            // 2. 残ったルールを、窓いっぱいに大きく出す(幅を決めて折り返してから、Viewbox で縦横同じ倍率に拡大する)。
            if (_p.RulesPanel.Parent is ScrollViewer sv)
            {
                sv.Content = null;
                sv.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;   // 高さに収まる倍率にするため
                if (!double.IsInfinity(_p.RulesPanel.MaxWidth)) _p.RulesPanel.Width = _p.RulesPanel.MaxWidth;
                sv.Content = new Viewbox
                {
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.Both,
                    Margin = new Thickness(48, 24, 48, 24),
                    Child = _p.RulesPanel,
                };
            }

            // 3. 「👁 ここを見てみる」枠は、見る人の画面(ゲームの窓)に残す。ルールの下(開始ボタンがあった所)に置く。
            if (_p.Input != null)
            {
                var holder = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 24) };
                Grid.SetRow(holder, 1);
                _p.ExplainPanel.Children.Add(holder);
                _p.Input.MoveTryBoxTo(holder);
            }

            // 4. 終わったときに出す画面(結果の表はメイン画面に出すので、こちらは短く)。
            BuildEndOverlay();

            var settings = new StackPanel();
            settings.Children.Add(_p.SettingsPanel);
            foreach (var extra in _p.OperatorExtras) settings.Children.Add(extra);
            return new TrainingOperatorParts(settings, _p.StartBar, _p.AbortButton, _p.ResultPanel);
        }

        // ---- 読み上げ ----

        private void BuildSpeechRow()
        {
            if (_p.SettingsPanel.Child is not Panel panel) return;

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
            _speakButton = new Button
            {
                FontSize = 18, Height = 40, Padding = new Thickness(16, 0, 16, 0),
                Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x63, 0x9C)), Foreground = Brushes.White,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = "ゲームの画面に出ているルールを、Windows の音声で読み上げます。読み上げ中にもう一度押すと止まります。",
            };
            _speakButton.Click += SpeakButton_Click;
            row.Children.Add(_speakButton);

            row.Children.Add(new TextBlock
            {
                Text = "速さ:", Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xDC)), FontSize = 18,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20, 0, 8, 0),
            });
            _rateCombo = new ComboBox { Name = "SpeechRateCombo", Width = 130, Height = 34, FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
            foreach (var (label, _) in SpeechRates) _rateCombo.Items.Add(label);
            _rateCombo.SelectedIndex = 0;
            row.Children.Add(_rateCombo);

            // 前回の設定を使うときだけ出す(UseSettingsMemory)。
            _resetButton = new Button
            {
                Content = "↺ 初期設定に戻す", FontSize = 16, Height = 34, Padding = new Thickness(12, 0, 12, 0),
                Margin = new Thickness(20, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = "前回の設定ではなく、最初から決めてある設定に戻します(次に「▶ 開始」を押すまで、前回の設定は消えません)。",
            };
            _resetButton.Click += (_, _) => { if (_initialSettings != null) ApplySettings(_initialSettings); };
            row.Children.Add(_resetButton);

            panel.Children.Insert(0, row);
            RefreshSpeakButton();
        }

        private async void SpeakButton_Click(object sender, RoutedEventArgs e)
        {
            if (_speaker.IsSpeaking)
            {
                _speaker.Stop();
                return;
            }
            double rate = SpeechRates[Math.Clamp(_rateCombo?.SelectedIndex ?? 0, 0, SpeechRates.Length - 1)].Rate;
            // セラピストが読み上げる文を変えていれば、その文を読む(PatientScripts)
            string? error = await _speaker.SpeakAsync(SpeechText(), rate);
            if (error != null)
            {
                // 押した人の画面(分割表示ならメイン画面)に出す。
                Window owner = (_speakButton != null ? Window.GetWindow(_speakButton) : null) ?? _window;
                MessageBox.Show(owner, error, "ルールの読み上げ", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void RefreshSpeakButton()
        {
            if (_speakButton == null) return;
            _speakButton.Content = _speaker.IsSpeaking ? "⏹ 読み上げを止める" : "🔊 ルールを読み上げる";
        }

        /// <summary>
        /// 読み上げる文。ゲームの画面に出ているルール(<see cref="TrainingScreenParts.RulesPanel"/> の文字)を、上から順に集める。
        /// 設定の枠と見本の図形(〜SampleHost)は読まない。入力方式などで文が変わっても、画面に出ている文と同じになる。
        /// </summary>
        /// <summary>読み上げる文: 変えた文があればそれ、無ければ患者の画面のルールの文。</summary>
        public string SpeechText() => PatientScripts.Get(PatientScripts.GameKey(Title), RulesText());

        public string RulesText()
        {
            var lines = new List<string>();
            void Walk(object node)
            {
                if (node is UIElement ue && ue.Visibility != Visibility.Visible) return;
                if (ReferenceEquals(node, _p.SettingsPanel)) return;
                if (_p.OperatorExtras.Any(x => ReferenceEquals(x, node))) return;
                if (node is ContentControl) return;   // 見本の図形・文字
                if (node is FrameworkElement fe && fe.Name.EndsWith("SampleHost", StringComparison.Ordinal)) return;
                if (node is TextBlock tb)
                {
                    foreach (var line in InlineText(tb).Split('\n'))
                    {
                        string s = line.Trim().TrimEnd(':', '：').Trim();
                        if (s.Length == 0) continue;
                        // 文の切れ目で間を置くよう、句点が無ければ足す。
                        if (!"。！？!?」".Contains(s[^1])) s += "。";
                        lines.Add(s);
                    }
                    return;
                }
                if (node is DependencyObject d)
                    foreach (var child in LogicalTreeHelper.GetChildren(d)) Walk(child);
            }
            Walk(_p.RulesPanel);
            return string.Join("\n", lines);
        }

        private static string InlineText(TextBlock tb)
        {
            var sb = new StringBuilder();
            void Add(Inline inline)
            {
                switch (inline)
                {
                    case Run r: sb.Append(r.Text); break;
                    case LineBreak: sb.Append('\n'); break;
                    case Span s: foreach (var c in s.Inlines) Add(c); break;
                }
            }
            foreach (var inline in tb.Inlines) Add(inline);
            return sb.Length > 0 ? sb.ToString() : tb.Text;
        }

        // ---- 課題中の画面の上に出す項目(HUD) ----

        private void BuildHudRow()
        {
            if (_p.Hud.Count == 0 || _p.SettingsPanel.Child is not Panel panel) return;

            var row = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            row.Children.Add(new TextBlock
            {
                Text = "課題中の画面の上に出す:", Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xDC)), FontSize = 18,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0),
                ToolTip = "残り時間や得点を、課題をする人の画面に出すか。気が散る人には外す(操作する人の画面には、外しても出ます)。",
            });
            foreach (var item in _p.Hud)
            {
                var cb = new CheckBox
                {
                    Name = "Hud_" + (string.IsNullOrEmpty(item.Element.Name) ? _hudChecks.Count.ToString() : item.Element.Name),
                    Content = item.Label, IsChecked = false, FontSize = 18, Margin = new Thickness(0, 0, 18, 0),
                    Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xDC)), VerticalAlignment = VerticalAlignment.Center,
                };
                cb.Checked += (_, _) => ApplyHud();
                cb.Unchecked += (_, _) => ApplyHud();
                _hudChecks[item.Element] = cb;
                row.Children.Add(cb);
            }
            panel.Children.Add(row);
        }

        private void ApplyHud()
        {
            foreach (var (element, cb) in _hudChecks)
                element.Visibility = cb.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---- 前回の設定 ----

        /// <summary>
        /// 前回の設定を使う。saved(前回の値。無ければ null)を設定の枠に戻し、課題を始めたら save で覚え直す。
        /// 窓を出す前に呼ぶ。呼ばなければ(評価の自動撮影など)、XAML に書いた最初の値のまま・何も覚えない。
        /// </summary>
        public void UseSettingsMemory(IReadOnlyDictionary<string, string>? saved, Action<IReadOnlyDictionary<string, string>> save)
        {
            _initialSettings = CaptureSettings();   // 「初期設定に戻す」用に、戻す前の値を控える
            _saveSettings = save;
            if (_resetButton != null) _resetButton.Visibility = Visibility.Visible;
            if (saved != null && saved.Count > 0) ApplySettings(saved);
        }

        private void SaveSettings()
        {
            if (_saveSettings == null) return;
            try { _saveSettings(CaptureSettings()); }
            catch (Exception) { /* 設定を覚えられなくても課題は続ける */ }
        }

        /// <summary>
        /// 設定の枠の入力欄の値を集める(名前 → 値)。名前の無い欄は覚えない。
        /// 選択欄は項目の Tag(無ければ番号)で覚える。項目の並びを変えても、Tag が同じなら同じ物に戻る。
        /// </summary>
        private Dictionary<string, string> CaptureSettings()
        {
            var values = new Dictionary<string, string>();
            foreach (var c in SettingsControls())
            {
                switch (c)
                {
                    case ComboBox combo when combo.SelectedIndex >= 0:
                        values[combo.Name] = combo.SelectedItem is ComboBoxItem { Tag: string tag }
                            ? "tag:" + tag
                            : "index:" + combo.SelectedIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    case CheckBox check:
                        values[check.Name] = check.IsChecked == true ? "true" : "false";
                        break;
                    case TextBox text:
                        values[text.Name] = text.Text;
                        break;
                }
            }
            return values;
        }

        /// <summary>
        /// 覚えた値を入力欄に戻す。各 View の「変わったとき」の処理がそのまま動くので、課題の設定にも反映される。
        /// 今は無い欄・選択肢は飛ばす(版が変わって設定が増減しても壊れない)。
        /// </summary>
        private void ApplySettings(IReadOnlyDictionary<string, string> values)
        {
            foreach (var c in SettingsControls())
            {
                if (!values.TryGetValue(c.Name, out string? v)) continue;
                try
                {
                    switch (c)
                    {
                        case ComboBox combo:
                            int index = -1;
                            if (v.StartsWith("tag:", StringComparison.Ordinal))
                            {
                                string tag = v.Substring(4);
                                for (int i = 0; i < combo.Items.Count; i++)
                                    if (combo.Items[i] is ComboBoxItem { Tag: string t } && t == tag) { index = i; break; }
                            }
                            else if (v.StartsWith("index:", StringComparison.Ordinal) &&
                                     int.TryParse(v.Substring(6), System.Globalization.NumberStyles.Integer,
                                         System.Globalization.CultureInfo.InvariantCulture, out int n) &&
                                     n >= 0 && n < combo.Items.Count)
                            {
                                index = n;
                            }
                            if (index >= 0 && combo.SelectedIndex != index) combo.SelectedIndex = index;
                            break;
                        case CheckBox check:
                            check.IsChecked = v == "true";
                            break;
                        case TextBox text:
                            if (text.Text != v) text.Text = v;
                            break;
                    }
                }
                catch (Exception)
                {
                    // 1 つの欄が戻せなくても、ほかの欄は戻す
                }
            }
        }

        /// <summary>
        /// 設定の枠の入力欄を、人が読める「見出し → 値」にする。見出しは、選択欄・数値は同じ行の左の文字、チェックはその文。
        /// 読み上げの速さと「課題中の画面の上に出す」は、課題の条件ではないので入れない。
        /// </summary>
        private List<(string Label, string Value)> SettingsReport()
        {
            var list = new List<(string, string)>();
            foreach (var c in SettingsControls())
            {
                if (c.Name == "SpeechRateCombo" || c.Name.StartsWith("Hud_", StringComparison.Ordinal)) continue;
                string label;
                string value;
                switch (c)
                {
                    case CheckBox check:
                        label = check.Content?.ToString() ?? check.Name;
                        value = check.IsChecked == true ? "あり" : "なし";
                        break;
                    case ComboBox combo:
                        label = LabelBefore(combo) ?? combo.Name;
                        value = combo.SelectedItem is ComboBoxItem item ? item.Content?.ToString() ?? string.Empty
                                                                        : combo.SelectedItem?.ToString() ?? string.Empty;
                        break;
                    case TextBox text:
                        label = LabelBefore(text) ?? text.Name;
                        value = text.Text;
                        break;
                    default:
                        continue;
                }
                list.Add((label, value));
            }
            return list;
        }

        /// <summary>同じ行(親のパネル)で、その欄より左にある最後の文字(「刺激の種類:」など)。末尾の「:」は外す。</summary>
        private static string? LabelBefore(FrameworkElement element)
        {
            if (element.Parent is not Panel panel) return null;
            string? label = null;
            foreach (var child in panel.Children)
            {
                if (ReferenceEquals(child, element)) break;
                if (child is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text)) label = tb.Text;
            }
            return label?.Trim().TrimEnd(':', '：').Trim();
        }

        /// <summary>設定の枠の中の、名前の付いた入力欄(選択欄・チェック・数値)。上から順。</summary>
        private List<Control> SettingsControls()
        {
            var list = new List<Control>();
            void Walk(object node)
            {
                if (node is ComboBox or CheckBox or TextBox)
                {
                    if (node is Control c && !string.IsNullOrEmpty(c.Name)) list.Add(c);
                    return;
                }
                if (node is DependencyObject d)
                    foreach (var child in LogicalTreeHelper.GetChildren(d)) Walk(child);
            }
            Walk(_p.SettingsPanel);
            return list;
        }

        // ---- 終わったときのゲームの画面(分割表示) ----

        private TextBlock? _endMainText;
        private TextBlock? _endChangeText;

        private void BuildEndOverlay()
        {
            if (_window.Content is not Grid root) return;
            _endOverlay = new Grid { Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)), Visibility = Visibility.Collapsed };
            if (root.RowDefinitions.Count > 0) Grid.SetRowSpan(_endOverlay, root.RowDefinitions.Count);
            Panel.SetZIndex(_endOverlay, 100);
            var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock
            {
                Text = "おつかれさまでした", FontSize = 64, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            // 患者さんに見せる結果: 大きな数字 1〜2 個と、前回からの変化だけ(専門用語は使わない)。
            _endMainText = new TextBlock
            {
                FontSize = 96, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xE0, 0x82)),
                HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, MaxWidth = 1400, Margin = new Thickness(0, 36, 0, 0), Visibility = Visibility.Collapsed,
            };
            sp.Children.Add(_endMainText);
            _endSummaryText = new TextBlock
            {
                FontSize = 40, Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xDC)),
                HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, MaxWidth = 1100, Margin = new Thickness(0, 28, 0, 0),
            };
            sp.Children.Add(_endSummaryText);
            _endChangeText = new TextBlock
            {
                FontSize = 48, Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xE0, 0xA6)),
                HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, MaxWidth = 1400, Margin = new Thickness(0, 28, 0, 0), Visibility = Visibility.Collapsed,
            };
            sp.Children.Add(_endChangeText);
            _endOverlay.Children.Add(new Viewbox { Child = sp, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(40) });
            root.Children.Add(_endOverlay);
        }

        /// <summary>
        /// 終わったときのゲームの画面に、患者さんに見せる結果を出す(main は大きな数字の行、change は前回からの変化。無ければ null)。
        /// 結果を保存した後に、トレーニングの画面から呼ぶ。
        /// </summary>
        public void ShowPatientResult(string main, string? change)
        {
            if (_endMainText == null || _endChangeText == null || _endSummaryText == null) return;
            _endMainText.Text = main;
            _endMainText.Visibility = string.IsNullOrWhiteSpace(main) ? Visibility.Collapsed : Visibility.Visible;
            _endSummaryText.Visibility = Visibility.Collapsed;   // 数字はこちらで出すので、短い成績は出さない
            _endChangeText.Text = change ?? string.Empty;
            _endChangeText.Visibility = string.IsNullOrWhiteSpace(change) ? Visibility.Collapsed : Visibility.Visible;
        }

        private string SafeEndSummary()
        {
            try { return _p.EndSummary(); }
            catch (Exception) { return string.Empty; }
        }

        private static void Detach(FrameworkElement element)
        {
            switch (element.Parent)
            {
                case Panel p: p.Children.Remove(element); break;
                case Decorator d: d.Child = null; break;
                case ContentControl c: c.Content = null; break;
            }
        }

        public void Dispose()
        {
            _speaker.StateChanged -= RefreshSpeakButton;
            _speaker.Dispose();
        }
    }
}
