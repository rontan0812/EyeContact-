using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace EyeContact
{
    /// <summary>
    /// Sota: 「つなぐ → カメラを見る → 課題か操作」の 1 画面(旧システムの別ウィンドウはやめ、ホームの「Sota」から入る)。
    /// ・接続: 「つなぐ」1 つで、Sota 側のプログラム(SotaServer)を SSH で起動してつなぐ(コマンドは打たない)
    /// ・動きと話す: 手を上げる・話させるなどをボタンで。声は VOICEVOX(または Windows の音声合成)で PC が作って送る
    /// ・カメラ: Sota の頭のカメラの映像を出し、録画できる(mp4 と、コマごとの時刻と「見ていたか」)
    /// ・Sota を見ているかの判定: 映像の顔の向きからその場で判定する
    /// ・課題「右・左を向く」: 結果は患者 ID ごとに自動で保存する
    /// 判定の個人調整と操作の記録 CSV は持たない(仕様書で「消す」)。
    /// </summary>
    public sealed class SotaPage : Page
    {
        private readonly bool _returnToMeasure;
        private readonly SotaService _sota = SotaService.Shared;

        private readonly TextBox _hostBox = new() { Width = 220 };
        private readonly TextBox _portBox = new() { Width = 110 };
        private readonly PasswordBox _password = new() { Width = 220, FontSize = 20 };
        private readonly ComboBox _voiceCombo = new() { Width = 320, FontSize = 17 };
        private readonly TextBox _rateBox = new() { Width = 90 };
        private readonly ComboBox _engineCombo = new() { Width = 320, FontSize = 17, ItemsSource = new[] { "VOICEVOX", "Windows の声" } };
        private readonly ComboBox _vvSpeakerCombo = new() { Width = 320, FontSize = 17 };
        private readonly TextBox _vvSpeedBox = new() { Width = 90 };
        private readonly TextBlock _vvStatus = Ui.Text("", 15, Ui.DimBrush);
        private readonly StackPanel _vvPanel = new();
        private readonly StackPanel _winPanel = new();
        private readonly TextBlock _connStatus = Ui.Text("", 18);
        private readonly Button _connectButton;
        private readonly WrapPanel _actions = new();
        private readonly TextBox _sayBox = new() { Width = 420 };

        private readonly Image _camImage = new() { Stretch = Stretch.Uniform, Height = 300 };
        private WriteableBitmap? _camBitmap;
        private volatile bool _previewPending;
        private readonly TextBlock _camInfo = Ui.Text("", 16, Ui.DimBrush);
        private readonly TextBlock _lookText = Ui.Text("", 24, null, FontWeights.Bold);
        private readonly Button _camButton;
        private readonly Button _recButton;
        private readonly TextBlock _camStatus = Ui.Text("", 17);

        private readonly TextBox _countBox = new() { Width = 90 };
        private readonly TextBox _limitBox = new() { Width = 90 };
        private readonly TextBox _holdBox = new() { Width = 90 };
        private readonly ComboBox _cueCombo = new() { Width = 260, FontSize = 17 };
        private readonly CheckBox _mirrorCheck = new() { Content = "鏡のように手を上げる(相手の右には Sota の左手)" };
        private readonly CheckBox _explainCheck = new() { Content = "始める前に Sota がやり方を説明する" };
        private TextBlock? _explainBody;
        private const string ExplainKey = "sota:direction_explain";
        private readonly Button _taskButton;
        private readonly TextBlock _taskStatus = Ui.Text("", 19);
        private readonly ObservableCollection<string> _taskLines = new();

        private readonly System.Windows.Threading.DispatcherTimer _lookTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
        private CancellationTokenSource? _taskCts;
        private readonly List<SotaDirectionTrialResult> _taskResults = new();

        public SotaPage(bool returnToMeasure = false)
        {
            _returnToMeasure = returnToMeasure;
            var s = AppSettingsStore.Current;
            _hostBox.Text = s.SotaHost ?? "";
            _portBox.Text = (s.SotaPort ?? SotaClient.DefaultPort).ToString(CultureInfo.InvariantCulture);
            _password.Password = SotaLauncher.Unprotect(s.SotaSshPasswordProtected) ?? "";
            _rateBox.Text = s.WindowsVoiceRate.ToString("0.00", CultureInfo.InvariantCulture);
            _vvSpeedBox.Text = s.VoicevoxSpeed.ToString("0.00", CultureInfo.InvariantCulture);

            _connectButton = Ui.Primary("🔌 つなぐ", () => _ = ToggleConnectAsync());
            _camButton = Ui.Sub("▶ 映像を出す", () => _ = ToggleCameraAsync());
            _recButton = Ui.Sub("⏺ 録画", ToggleRecording);
            _taskButton = Ui.Primary("▶ 課題を始める", () => _ = ToggleTaskAsync());

            // ---- 左: ① つなぐ・③ 課題 / 右: ② カメラ・動きと話す(左右の高さがそろうように分ける) ----
            var left = new StackPanel { Margin = new Thickness(0, 0, 20, 0) };
            if (_returnToMeasure)
            {
                var back = Ui.Sub("← 計測に戻る(Sota を見る計測)", () => Main.Navigate(new MeasurePage(MeasureKinds.Sota)));
                back.Background = Ui.Blue;
                left.Children.Add(back);
            }
            var conn = Ui.Stack(Ui.Text("① つなぐ", 22, Brushes.White, FontWeights.Bold), Ui.Labeled("Sota の IP アドレス:", _hostBox, 210), _connectButton, _connStatus);
            var more = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            more.Children.Add(Ui.Labeled("ポート:", _portBox, 160));
            more.Children.Add(Ui.Labeled("SSH のパスワード:", _password, 160));
            more.Children.Add(Ui.Text("空なら出荷時のパスワードを使います。", 15, Ui.DimBrush));
            more.Children.Add(Ui.Labeled("声の作り方:", _engineCombo, 160));
            _vvPanel.Children.Add(Ui.Labeled("VOICEVOX の話者:", _vvSpeakerCombo, 160));
            _vvPanel.Children.Add(Ui.Labeled("話す速さ:", _vvSpeedBox, 160));
            _vvPanel.Children.Add(Ui.Row(
                Ui.Sub("話者を読み込む", () => _ = LoadVoicevoxSpeakersAsync()),
                Ui.Sub("run.exe の場所を選ぶ", ChooseVoicevoxEngine)));
            _vvPanel.Children.Add(_vvStatus);
            _vvPanel.Children.Add(Ui.Text("VOICEVOX を入れておけば、起動していなくても自動で動かします(初回は数十秒)。発表・動画で使うときは「VOICEVOX:キャラ名」の表記が要ります。", 15, Ui.DimBrush));
            more.Children.Add(_vvPanel);
            _winPanel.Children.Add(Ui.Labeled("話す声:", _voiceCombo, 160));
            _winPanel.Children.Add(Ui.Labeled("話す速さ:", _rateBox, 160));
            more.Children.Add(_winPanel);
            _engineCombo.SelectionChanged += (_, _) =>
            {
                bool vv = _engineCombo.SelectedIndex == 0;
                _vvPanel.Visibility = vv ? Visibility.Visible : Visibility.Collapsed;
                _winPanel.Visibility = vv ? Visibility.Collapsed : Visibility.Visible;
                SaveVoiceSettings();
                if (vv && _vvSpeakerCombo.Items.Count == 0) _ = LoadVoicevoxSpeakersAsync();
            };
            more.Children.Add(Ui.Sub("Sota 側のプログラムを止める", () => _ = StopServerAsync()));
            conn.Children.Add(new Expander { Header = "ほかの設定", Content = more, Margin = new Thickness(0, 6, 0, 0) });
            left.Children.Add(Ui.Card(conn));

            foreach (var (label, cmd) in new[]
            {
                ("👋 呼びかけ", "ATTEND"), ("👀 相手を見る", "LOOK_USER"), ("🙂 うなずく", "NOD"), ("🎉 ほめる", "PRAISE"),
                ("🤔 はげます", "ENCOURAGE"), ("✋ 右手を上げる", "RAISE_R"), ("🤚 左手を上げる", "RAISE_L"),
                ("👈 左を指す", "POINT L"), ("☝ 正面を指す", "POINT C"), ("👉 右を指す", "POINT R"), ("🏠 基本姿勢", "HOME"),
            })
            {
                string c = cmd;
                _actions.Children.Add(Ui.Sub(label, () => _ = SendAsync(c)));
            }
            var say = Ui.Sub("🗣 話す", () => _ = SayAsync());
            _sayBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; _ = SayAsync(); } };
            var actionsCard = Ui.Card(Ui.Stack(Ui.Text("動きと話す", 22, Brushes.White, FontWeights.Bold), _actions, Ui.Row(_sayBox, say)));

            var right = new StackPanel();
            var camCard = Ui.Stack(Ui.Text("② カメラを見る", 22, Brushes.White, FontWeights.Bold),
                new Border { Background = Brushes.Black, Child = _camImage, Margin = new Thickness(0, 0, 0, 8) },
                _lookText, _camInfo, Ui.Row(_camButton, _recButton), _camStatus);
            right.Children.Add(Ui.Card(camCard));
            right.Children.Add(actionsCard);

            _cueCombo.Items.Add("言葉と手");
            _cueCombo.Items.Add("手だけ");
            _cueCombo.Items.Add("言葉だけ");
            _cueCombo.SelectedIndex = Math.Clamp(s.SotaTaskCue, 0, 2);
            _countBox.Text = s.SotaTaskCount.ToString(CultureInfo.InvariantCulture);
            _limitBox.Text = s.SotaTaskLimitSec.ToString(CultureInfo.InvariantCulture);
            _holdBox.Text = s.SotaTaskHoldSec.ToString(CultureInfo.InvariantCulture);
            _mirrorCheck.IsChecked = s.SotaTaskMirror;
            _explainCheck.IsChecked = s.SotaTaskExplain;
            var explainCard = ScriptCard.Create(ExplainKey, () => ExplainDefault(), "Sota が話す説明(「✏ 文を変える」で変えられます)",
                speak: async t =>
                {
                    SaveVoiceSettings();
                    var ev = await _sota.SayAsync(t);
                    return ev == null ? "Sota につながっていないか、話している途中です" : ev.Ok ? _sota.VoiceNote : "話せませんでした: " + ev.Reply;
                },
                fontSize: 18, bodyCreated: tb => _explainBody = tb);
            void UpdateExplain()
            {
                if (_explainBody != null && !PatientScripts.IsChanged(ExplainKey)) _explainBody.Text = ExplainDefault();
            }
            _cueCombo.SelectionChanged += (_, _) => UpdateExplain();
            _mirrorCheck.Checked += (_, _) => UpdateExplain();
            _mirrorCheck.Unchecked += (_, _) => UpdateExplain();
            _countBox.TextChanged += (_, _) => UpdateExplain();
            explainCard.Visibility = s.SotaTaskExplain ? Visibility.Visible : Visibility.Collapsed;
            _explainCheck.Checked += (_, _) => explainCard.Visibility = Visibility.Visible;
            _explainCheck.Unchecked += (_, _) => explainCard.Visibility = Visibility.Collapsed;
            var results = new ListBox { ItemsSource = _taskLines, Height = 150, FontSize = 16, Background = Ui.CardBg, Foreground = Brushes.White };
            var task = Ui.Stack(Ui.Text("③ 課題「右・左を向く」", 22, Brushes.White, FontWeights.Bold),
                Ui.Text("(説明) → 基本姿勢 → Sota を見るのを待つ(最大 5 秒) → 手を上げて「右を向いてください」 → 決めた秒数向けたらほめる、時間切れならはげます。", 16, Ui.DimBrush),
                Ui.Labeled("回数:", _countBox, 200), Ui.Labeled("待つ秒数:", _limitBox, 200), Ui.Labeled("向き続ける秒数:", _holdBox, 200),
                Ui.Labeled("伝え方:", _cueCombo, 200), _mirrorCheck, _explainCheck, explainCard, new Border { Height = 10 }, _taskButton, _taskStatus, results);
            left.Children.Add(Ui.Card(task));

            var grid = new Grid { Margin = new Thickness(32, 20, 32, 20) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(left);
            Grid.SetColumn(right, 1);
            grid.Children.Add(right);
            Content = Ui.Scroll(grid);

            _lookTimer.Tick += (_, _) => RefreshLook();
        }

        public override string[] Steps => new[] { "① つなぐ", "② カメラを見る", "③ 課題か操作" };

        public override string? CannotLeaveReason => _taskCts != null ? "課題の途中です。「■ 課題を止める」で止めてから戻ってください。" : null;

        public override void OnShown()
        {
            LoadVoices();
            _sota.Changed += Refresh;
            _sota.Camera.Preview += OnPreview;
            _sota.Camera.Stopped += OnCamStopped;
            _lookTimer.Start();
            Refresh();
        }

        public override void OnHidden()
        {
            _sota.Changed -= Refresh;
            _sota.Camera.Preview -= OnPreview;
            _sota.Camera.Stopped -= OnCamStopped;
            _lookTimer.Stop();
            SaveVoiceSettings();
        }

        private void LoadVoices()
        {
            bool vv = AppSettingsStore.Current.SotaVoiceEngine == "voicevox";
            _engineCombo.SelectedIndex = vv ? 0 : 1;   // SelectionChanged で表示を切り替え、VOICEVOX なら話者を読み込む
            try
            {
                var voices = WindowsVoice.JapaneseVoices();
                _voiceCombo.ItemsSource = voices;
                _voiceCombo.SelectedItem = voices.FirstOrDefault(v => v.Id == AppSettingsStore.Current.WindowsVoiceId) ?? voices.FirstOrDefault();
            }
            catch (Exception)
            {
                // 声の一覧が取れなくても、ほかの操作はできる
            }
        }

        private void SaveVoiceSettings()
        {
            var s = AppSettingsStore.Current;
            if (_engineCombo.SelectedIndex >= 0) s.SotaVoiceEngine = _engineCombo.SelectedIndex == 0 ? "voicevox" : "windows";
            if (_vvSpeakerCombo.SelectedItem is VoicevoxStyle st) s.VoicevoxSpeakerId = st.Id;
            if (double.TryParse(_vvSpeedBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double vs) && vs is >= 0.5 and <= 2.0)
                s.VoicevoxSpeed = vs;
            if (_voiceCombo.SelectedItem is WindowsVoiceInfo v) s.WindowsVoiceId = v.Id;
            if (double.TryParse(_rateBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double r) && r is >= 0.5 and <= 2.0)
                s.WindowsVoiceRate = r;
            AppSettingsStore.Save();
        }

        /// <summary>VOICEVOX の話者の一覧を読み込む(エンジンが動いていなければ起動する)。</summary>
        private async Task LoadVoicevoxSpeakersAsync()
        {
            _vvStatus.Text = "VOICEVOX を起動して、話者を読み込んでいます…(初回は数十秒)";
            _vvStatus.Foreground = Ui.DimBrush;
            var s = AppSettingsStore.Current;
            string? err = await _sota.Voicevox.EnsureEngineAsync(s.VoicevoxEnginePath, TimeSpan.FromSeconds(90));
            if (err != null) { _vvStatus.Text = err; _vvStatus.Foreground = Ui.WarnBrush; return; }
            try
            {
                var styles = await _sota.Voicevox.GetStylesAsync();
                _vvSpeakerCombo.ItemsSource = styles;
                _vvSpeakerCombo.SelectedItem = styles.FirstOrDefault(x => x.Id == s.VoicevoxSpeakerId)
                    ?? styles.FirstOrDefault(x => x.Speaker == "ずんだもん" && x.Style == "ノーマル")
                    ?? styles.FirstOrDefault();
                SaveVoiceSettings();
                _vvStatus.Text = $"話者を {styles.Count} 個読み込みました。";
                _vvStatus.Foreground = Ui.OkBrush;
            }
            catch (Exception ex)
            {
                _vvStatus.Text = "話者を読み込めませんでした: " + ex.Message;
                _vvStatus.Foreground = Ui.WarnBrush;
            }
        }

        private void ChooseVoicevoxEngine()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "VOICEVOX のエンジン(run.exe)", Filter = "run.exe|run.exe|実行ファイル|*.exe" };
            if (dlg.ShowDialog(Main) != true) return;
            AppSettingsStore.Current.VoicevoxEnginePath = dlg.FileName;
            AppSettingsStore.Save();
            _ = LoadVoicevoxSpeakersAsync();
        }

        private void Refresh()
        {
            bool connected = _sota.IsConnected;
            bool cam = _sota.Camera.IsRunning;
            Step = !connected ? 0 : !cam ? 1 : 2;
            _connectButton.Content = connected ? "切る" : "🔌 つなぐ";
            _connectButton.Background = connected ? new SolidColorBrush(Color.FromRgb(0x3E, 0x3E, 0x42)) : new SolidColorBrush(Color.FromRgb(0x28, 0xA7, 0x45));
            if (connected && _connStatus.Text.Length == 0) _connStatus.Text = "つながっています";
            bool running = _taskCts != null;
            _actions.IsEnabled = connected && !_sota.Busy && !running;
            _sayBox.IsEnabled = connected && !running;
            _camButton.Content = cam ? "■ 映像を止める" : "▶ 映像を出す";
            _camButton.IsEnabled = _hostBox.Text.Trim().Length > 0 && !running;
            _recButton.IsEnabled = cam && Main.PatientId != null;
            _recButton.Content = _sota.Camera.IsRecording ? "■ 録画を止める" : "⏺ 録画";
            _recButton.Background = _sota.Camera.IsRecording ? Brushes.IndianRed : new SolidColorBrush(Color.FromRgb(0x3E, 0x3E, 0x42));
            _taskButton.Content = running ? "■ 課題を止める" : "▶ 課題を始める";
            _taskButton.Background = running ? Brushes.IndianRed : new SolidColorBrush(Color.FromRgb(0x28, 0xA7, 0x45));
            _taskButton.IsEnabled = running || (connected && cam);
            foreach (var c in new Control[] { _countBox, _limitBox, _holdBox, _cueCombo, _mirrorCheck, _explainCheck }) c.IsEnabled = !running;
            if (!cam) _camInfo.Text = "";
            RefreshLook();
        }

        // ---- ① つなぐ ----

        private async Task ToggleConnectAsync()
        {
            if (_sota.IsConnected)
            {
                if (_taskCts != null) return;
                _sota.Disconnect();
                _connStatus.Text = "切りました";
                Refresh();
                return;
            }
            string host = _hostBox.Text.Trim();
            if (host.Length == 0) { _connStatus.Text = "IP アドレスを入れてください"; return; }
            if (!int.TryParse(_portBox.Text.Trim(), out int port) || port is < 1 or > 65535) { _connStatus.Text = "ポートは 1〜65535 の数字にしてください(既定 50000)"; return; }
            _connectButton.IsEnabled = false;
            try
            {
                string? err = await _sota.ConnectAsync(host, port, _password.Password,
                    msg => Dispatcher.InvokeAsync(() => _connStatus.Text = msg));
                _connStatus.Text = err == null ? $"つながりました({host})" : "つながりませんでした: " + err;
                _connStatus.Foreground = err == null ? Ui.OkBrush : Ui.WarnBrush;
                if (err == null && !_sota.Camera.IsRunning) await ToggleCameraAsync();   // 続けてカメラも出す(次にすることが 1 つになるように)
            }
            finally
            {
                _connectButton.IsEnabled = true;
                Refresh();
            }
        }

        private async Task StopServerAsync()
        {
            string host = _hostBox.Text.Trim();
            if (host.Length == 0 || _taskCts != null) return;
            int port = int.TryParse(_portBox.Text.Trim(), out int p) ? p : SotaClient.DefaultPort;
            if (_sota.IsConnected) _sota.Disconnect();
            _connStatus.Text = "Sota 側のプログラムを止めています…";
            string pw = _password.Password.Length > 0 ? _password.Password : SotaLauncher.DefaultPassword;
            string? err = await SotaLauncher.StopServerAsync(host, port, SotaLauncher.DefaultUser, pw);
            _connStatus.Text = err == null ? "Sota 側のプログラムを止めました" : "止められませんでした: " + err;
            Refresh();
        }

        // ---- 動きと話す ----

        private async Task SendAsync(string command)
        {
            var ev = await _sota.SendAsync(command);
            if (ev != null && !ev.Ok) _connStatus.Text = $"{ev.Command}: {ev.Reply}";
        }

        private async Task SayAsync()
        {
            SaveVoiceSettings();
            try
            {
                var ev = await _sota.SayAsync(_sayBox.Text);
                if (ev != null && !ev.Ok) _connStatus.Text = $"話せませんでした: {ev.Reply}";
                else if (_sota.VoiceNote is string note) _connStatus.Text = note;
            }
            catch (Exception ex)
            {
                _connStatus.Text = "声を作れませんでした: " + ex.Message;
            }
        }

        // ---- ② カメラ ----

        private async Task ToggleCameraAsync()
        {
            var cam = _sota.Camera;
            if (cam.IsRunning)
            {
                cam.Stop();
                _camStatus.Text = "止めました";
                _sota.NotifyChanged();
                return;
            }
            string host = _hostBox.Text.Trim();
            if (host.Length == 0) { _camStatus.Text = "IP アドレスを入れてください"; return; }
            _camButton.IsEnabled = false;
            _camStatus.Text = "カメラにつないでいます…";
            string? err = await cam.StartAsync(SotaService.CameraUrl(host));
            _camStatus.Text = err ?? "映像を出しています";
            _sota.NotifyChanged();
        }

        private void ToggleRecording()
        {
            var cam = _sota.Camera;
            if (cam.IsRecording)
            {
                string? path = cam.RecordingPath;
                cam.StopRecording();
                _camStatus.Text = $"録画を保存しました: {path}";
                _sota.NotifyChanged();
                return;
            }
            if (Main.PatientId is not string id) return;
            string file = Path.Combine(PatientStore.NewSotaFolder(id, DateTime.Now), "sota_camera.mp4");
            string? err = cam.StartRecording(file);
            _camStatus.Text = err ?? $"録画中: {file}";
            _sota.NotifyChanged();
        }

        private void OnCamStopped(string msg) => Dispatcher.InvokeAsync(() =>
        {
            _sota.Camera.Stop();
            _camStatus.Text = "止まりました: " + msg;
            _sota.NotifyChanged();
        });

        /// <summary>受け取りのスレッドから。前の表示が終わっていなければ、この 1 枚は捨てる。</summary>
        private void OnPreview(byte[] bgr, int w, int h, double fps)
        {
            if (_previewPending) return;
            _previewPending = true;
            Dispatcher.InvokeAsync(() =>
            {
                _previewPending = false;
                if (_camBitmap == null || _camBitmap.PixelWidth != w || _camBitmap.PixelHeight != h)
                {
                    _camBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr24, null);
                    _camImage.Source = _camBitmap;
                }
                _camBitmap.WritePixels(new Int32Rect(0, 0, w, h), bgr, w * 3, 0);
                var cam = _sota.Camera;
                _camInfo.Text = $"{fps:0.0} fps  顔 {cam.LastFaceCount} 人" + (cam.IsRecording ? $"  ⏺ 録画中 {cam.RecordedFrames / SotaCameraRecorder.RecordFps:0} 秒" : "");
            });
        }

        private void RefreshLook()
        {
            var cam = _sota.Camera;
            if (!cam.IsRunning) { _lookText.Text = "判定: 映像を出すと判定します"; _lookText.Foreground = Ui.DimBrush; return; }
            if (cam.LastFaceCount == 0) { _lookText.Text = "判定: 顔が見つかりません"; _lookText.Foreground = Ui.DimBrush; return; }
            if (cam.Looking)
            {
                _lookText.Text = $"判定: 👀 Sota を見ている({cam.LookingSeconds:0.0} 秒)";
                _lookText.Foreground = new SolidColorBrush(Color.FromRgb(0x50, 0xDC, 0x50));
                return;
            }
            string dir = cam.Direction switch
            {
                SotaLookDirection.Right => "(➡ 右を向いている)",
                SotaLookDirection.Left => "(⬅ 左を向いている)",
                SotaLookDirection.Up => "(⬆ 上を向いている)",
                SotaLookDirection.Down => "(⬇ 下を向いている)",
                _ => "",
            };
            _lookText.Text = "判定: 見ていない" + dir;
            _lookText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x96, 0x28));
        }

        // ---- ③ 課題「右・左を向く」 ----

        private const double WaitLookSec = 5;
        private const string PhraseStart = "今からトレーニングを始めます。";
        private const string PhrasePraise = "よくできました。";
        private const string PhraseEncourage = "おしいです。";
        private const string PhraseEnd = "これで終わりです。お疲れさまでした。";

        private static string CueSentence(SotaLookDirection target) => $"{SotaDirectionTask.DirectionText(target)}を向いてください。";

        /// <summary>始める前の説明の既定の文(伝え方・手の上げ方・回数に合わせる)。</summary>
        private string ExplainDefault()
        {
            var cue = (SotaCueMode)Math.Max(0, _cueCombo.SelectedIndex);
            bool mirror = _mirrorCheck.IsChecked == true;
            string how = cue switch
            {
                SotaCueMode.HandOnly => mirror
                    ? "私が手を上げますので、上げた手の方を向いてください。"
                    : "私が右手を上げたら右、左手を上げたら左を向いてください。",
                SotaCueMode.VoiceOnly => "私が「右を向いてください」か「左を向いてください」と言いますので、その方を向いてください。",
                _ => "私が手を上げて、「右を向いてください」か「左を向いてください」と言いますので、その方を向いてください。",
            };
            string times = int.TryParse(_countBox.Text.Trim(), out int n) && n > 0 ? $"全部で {n} 回です。" : "";
            return "これから、右か左を向くトレーニングをします。" + how +
                   "少しの間そちらを向いていられたら成功です。1 回ごとに、また私の顔を見てください。" + times;
        }

        private async Task ToggleTaskAsync()
        {
            if (_taskCts != null)
            {
                _taskCts.Cancel();
                _taskStatus.Text = "止めています(いまの動きが終わったら止まります)…";
                return;
            }
            if (!_sota.IsConnected) { _taskStatus.Text = "先に Sota につないでください"; return; }
            if (!_sota.Camera.IsRunning) { _taskStatus.Text = "先にカメラの映像を出してください(向きの判定に使います)"; return; }
            if (Main.PatientId is not string id) { _taskStatus.Text = "患者 ID が決まっていません"; return; }
            if (!int.TryParse(_countBox.Text.Trim(), out int count) || count is < 1 or > 100) { _taskStatus.Text = "回数は 1〜100 にしてください"; return; }
            if (!double.TryParse(_limitBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double limit) || limit is < 2 or > 60) { _taskStatus.Text = "待つ秒数は 2〜60 にしてください"; return; }
            if (!double.TryParse(_holdBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double hold) || hold is < 0.2 or > 10 || hold >= limit)
            { _taskStatus.Text = "向き続ける秒数は 0.2〜10 で、待つ秒数より短くしてください"; return; }
            var cue = (SotaCueMode)Math.Max(0, _cueCombo.SelectedIndex);
            bool mirror = _mirrorCheck.IsChecked == true;

            var s = AppSettingsStore.Current;
            s.SotaTaskCount = count; s.SotaTaskLimitSec = limit; s.SotaTaskHoldSec = hold; s.SotaTaskCue = (int)cue; s.SotaTaskMirror = mirror; s.SotaTaskExplain = _explainCheck.IsChecked == true;
            AppSettingsStore.Save();
            SaveVoiceSettings();

            _taskResults.Clear();
            _taskLines.Clear();
            DateTime startedAt = DateTime.Now;
            _taskCts = new CancellationTokenSource();
            Refresh();
            try
            {
                await RunTaskAsync(count, limit, hold, cue, mirror, _taskCts.Token);
            }
            catch (OperationCanceledException)
            {
                _taskStatus.Text = "止めました。" + Summary();
            }
            catch (Exception ex)
            {
                _taskStatus.Text = "止まりました: " + ex.Message;
            }
            finally
            {
                _taskCts.Dispose();
                _taskCts = null;
                SaveTask(id, startedAt, count, limit, hold, cue, mirror);
                if (_sota.IsConnected) await _sota.SendAsync("HOME");
                Refresh();
            }
        }

        private async Task RunTaskAsync(int count, double limit, double hold, SotaCueMode cue, bool mirror, CancellationToken ct)
        {
            bool voice = cue != SotaCueMode.HandOnly;
            bool hand = cue != SotaCueMode.VoiceOnly;
            var order = SotaDirectionTask.MakeOrder(count, new Random());
            var cam = _sota.Camera;

            // 合図の途中で音声を作って間が空かないよう、使う文を先に作っておく
            _taskStatus.Text = "音声を準備しています…";
            bool explain = _explainCheck.IsChecked == true;
            string explainText = PatientScripts.Get(ExplainKey, ExplainDefault());
            var phrases = new List<string> { PhraseStart, PhrasePraise, PhraseEncourage, PhraseEnd };
            if (explain) phrases.Add(explainText);
            if (voice) phrases.AddRange(new[] { CueSentence(SotaLookDirection.Right), CueSentence(SotaLookDirection.Left) });
            foreach (var p in phrases) await _sota.VoiceAsync(p);

            await _sota.SendAsync("HOME");
            if (explain)
            {
                _taskStatus.Text = "Sota がやり方を説明しています…";
                await _sota.SendAsync("LOOK_USER");
                await _sota.SayAsync(explainText);
                ct.ThrowIfCancellationRequested();
                await Task.Delay(800, ct);
            }
            await _sota.SayAsync(PhraseStart);

            for (int i = 0; i < order.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!_sota.IsConnected) throw new InvalidOperationException("Sota との接続が切れました");
                var target = order[i];
                string head = $"{i + 1}/{order.Count} 回目({SotaDirectionTask.DirectionText(target)})";

                // 相手が Sota を見るのを待つ(見ないままでも、最大 5 秒で先へ進む)
                var wait = Stopwatch.StartNew();
                while (!cam.Looking && wait.Elapsed.TotalSeconds < WaitLookSec)
                {
                    _taskStatus.Text = $"{head}: Sota を見るのを待っています… {wait.Elapsed.TotalSeconds:0} 秒";
                    await Task.Delay(100, ct);
                }

                // 合図。手を上げ始めた時から向きを見始める(言葉の途中で向いてもよい)
                SotaLookDirection? sotaHand = hand ? SotaDirectionTask.SotaHandFor(target, mirror) : null;
                var judge = new SotaDirectionTrialJudge(target, hold);
                DateTime cueStart = DateTime.Now;
                var sw = Stopwatch.StartNew();
                var watch = WatchAsync(judge, sw, limit, head, ct);
                if (sotaHand is SotaLookDirection h) await _sota.SendAsync(h == SotaLookDirection.Right ? "RAISE_R" : "RAISE_L");
                if (voice) await _sota.SayAsync(CueSentence(target));
                bool ok = await watch;

                await _sota.SendAsync("HOME");
                await _sota.SendAsync(ok ? "PRAISE" : "ENCOURAGE");
                await _sota.SayAsync(ok ? PhrasePraise : PhraseEncourage);

                var r = new SotaDirectionTrialResult(i + 1, target, cue, sotaHand, ok, judge.FirstTurn, judge.ReactionSec, cueStart);
                _taskResults.Add(r);
                _taskLines.Add($"{r.Trial,2}  {SotaDirectionTask.DirectionText(target)}  " +
                               (ok ? $"✓ 成功  {r.ReactionSec:0.0} 秒で向いた"
                                   : "✗ 時間切れ" + (r.FirstTurn != SotaLookDirection.None ? $"(最初に{SotaDirectionTask.DirectionText(r.FirstTurn)}を向いた)" : "(どこも向かなかった)")));
                await Task.Delay(1500, ct);
            }

            await _sota.SayAsync(PhraseEnd);
            _taskStatus.Text = "おわりました。" + Summary();
        }

        private async Task<bool> WatchAsync(SotaDirectionTrialJudge judge, Stopwatch sw, double limit, string head, CancellationToken ct)
        {
            var cam = _sota.Camera;
            while (sw.Elapsed.TotalSeconds < limit)
            {
                ct.ThrowIfCancellationRequested();
                var dir = cam.Direction;
                if (judge.Add(sw.Elapsed.TotalSeconds, dir)) return true;
                string now = dir switch
                {
                    SotaLookDirection.None => "顔が見つからない",
                    SotaLookDirection.Center => "Sota を見ている",
                    _ => SotaDirectionTask.DirectionText(dir) + "を向いている",
                };
                _taskStatus.Text = $"{head}: {sw.Elapsed.TotalSeconds:0.0} / {limit:0} 秒  いま: {now}";
                await Task.Delay(50, ct);
            }
            return false;
        }

        private string Summary()
        {
            int n = _taskResults.Count, ok = _taskResults.Count(r => r.Success), wrong = _taskResults.Count(r => r.WrongFirst);
            return n == 0 ? "" : $"成功 {ok}/{n} 回、最初に反対を向いた {wrong} 回";
        }

        /// <summary>1 回以上やっていれば、成績の Excel(「Sota 右・左を向く」のシート)に 1 行足し、1 回ごとの結果を Sota\日時_右左\ に残す。</summary>
        private void SaveTask(string id, DateTime startedAt, int count, double limit, double hold, SotaCueMode cue, bool mirror)
        {
            if (_taskResults.Count == 0) return;
            var sum = SotaDirectionSummary.From(_taskResults);
            static string Of(int ok, int n) => n == 0 ? "—" : $"{ok}/{n}";
            var columns = new List<GameSummary.Column>
            {
                new("終了日時", DateTime.Now),
                new("開始日時", startedAt),
                new("行った回数", (double)sum.Trials),
                new("成功", (double)sum.Successes),
                new("成功率(%)", Math.Round(sum.SuccessRate * 100, 1)),
                new("右の成功", Of(sum.RightSuccesses, sum.RightTrials)),
                new("左の成功", Of(sum.LeftSuccesses, sum.LeftTrials)),
                new("最初に反対を向いた回数", (double)sum.WrongFirst),
                new("向くまでの平均(秒・成功のみ)", sum.MeanReactionSec is double m ? Math.Round(m, 2) : null),
                new("最後まで行った", sum.Trials >= count),
                new("設定: 伝え方", SotaDirectionTask.CueText(cue)),
                new("設定: 手の上げ方", cue == SotaCueMode.VoiceOnly ? "—" : mirror ? "鏡のように" : "言葉と同じ側"),
                new("設定: 説明", AppSettingsStore.Current.SotaTaskExplain ? "あり" : "なし"),
                new("設定: 回数", (double)count),
                new("設定: 待つ秒数", limit),
                new("設定: 向き続ける秒数", hold),
            };
            string? err = ResultBook.Append(id, "Sota 右・左を向く", columns);
            try
            {
                string folder = PatientStore.NewSotaFolder(id, startedAt, "右左");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "右左_結果.csv"), SotaDirectionTask.ToCsv(_taskResults), new UTF8Encoding(true));
            }
            catch (Exception ex)
            {
                err ??= "1 回ごとの結果を保存できませんでした: " + ex.Message;
            }
            _taskStatus.Text += err == null ? "  ✅ 成績を保存しました。" : "  ⚠ " + err;
        }
    }
}
