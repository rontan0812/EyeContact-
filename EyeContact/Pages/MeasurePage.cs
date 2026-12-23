using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace EyeContact
{
    /// <summary>
    /// 計測: 「種類を選ぶ → 準備(較正など) → 開始 → 自動で止まる → 保存」の一本道。画面にはその段階のボタンだけを出す。
    /// ・種類: 検者を見る(黙って / 質問に答えながら) / 画像・動画を設定して測る / Sota を見る(画像・動画は前回のファイルを覚える)
    /// ・計測時間: 種類ごとに既定の秒数を持ち、画面で変えられる。決めた秒数で自動で止める
    /// ・準備: 画像・動画は較正、Sota はカメラ。検者を見る計測は較正せず、Eye Tracker 5 のモニタが決まっていればすぐ開始へ進む
    /// ・較正: 既定は 5 点。ほかの方法は畳んでおく。終わったら「視線を確かめる」で合っているかを見られる
    /// ・開始: 黒い画面で「3・2・1」と数え、音を鳴らしてから始める。終わるときも音で知らせる
    /// ・止まった後: 視線が取れなかった割合が 20% 以上、または続けて 2 秒以上取れなかった所があれば「測り直しのおすすめ」を出す。
    ///   問題なければ自動で保存する(成績の Excel に 1 行足す)
    /// 「Sota を見る計測」は視線の機器ではなく、Sota のカメラで相手が Sota を見ているかを判定し、見ていた割合を結果にする。
    /// </summary>
    public sealed class MeasurePage : Page
    {
        private enum Stage { Kind, Prepare, Ready, Running, Done }

        private readonly Grid _host = new();
        private readonly ContentControl _body = new();
        private Stage _stage = Stage.Kind;
        private MeasureKind? _kind;
        private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(250) };

        // ---- 計測中 ----
        private PatientScreen? _patientScreen;
        private DispatcherTimer? _runTimer;
        private Stopwatch? _runClock;
        private double _plannedSec;
        private DateTime _startedAt;
        private RecordingTargets? _targets;
        private string? _infoPath;
        private string _calibrationNote = "なし";
        private string? _sotaVideo;
        private int _sotaSamples, _sotaLooking, _sotaFace;
        private bool _stopping;
        private bool _countingDown;
        private TextBlock? _bigText;
        private TextBlock? _subText;

        // ---- 終わった後 ----
        private MeasurementInfo? _lastInfo;

        public MeasurePage(MeasureKind? start = null)
        {
            _host.Children.Add(_body);
            Content = _host;
            _refresh.Tick += (_, _) => RefreshLive();
            if (start != null) { _kind = start; _stage = Stage.Prepare; }
        }

        public override string[] Steps => new[]
        {
            "① 種類を選ぶ", PrepareStep, "③ 開始", "④ 保存",
        };

        private string PrepareStep =>
            _kind == null ? "② 準備" : _kind.UsesSota ? "② Sota の準備" : _kind.UsesCalibration ? "② 較正" : "② 機器の確認";

        public override bool ShowDeviceStatus => _kind?.UsesSota != true;

        public override bool ShowCalibrationStatus => _kind?.UsesCalibration != false;

        public override string? CannotLeaveReason =>
            _stage == Stage.Running || _countingDown ? "計測中です。「■ 止める」で止めてから戻ってください。" : null;

        public override void OnShown()
        {
            CalibrationService.Shared.Changed += OnCalibrationChanged;
            SotaService.Shared.Changed += OnSotaChanged;
            _refresh.Start();
            Show(_stage);
        }

        public override void OnHidden()
        {
            CalibrationService.Shared.Changed -= OnCalibrationChanged;
            SotaService.Shared.Changed -= OnSotaChanged;
            _refresh.Stop();
            CalibrationService.Shared.CloseGazeCheck();
            _patientScreen?.Close();
        }

        private void OnCalibrationChanged() { if (_stage == Stage.Prepare && _kind?.UsesEt5 == true) Dispatcher.InvokeAsync(() => Show(Stage.Prepare)); }
        private void OnSotaChanged() { if (_stage == Stage.Prepare && _kind?.UsesSota == true) Dispatcher.InvokeAsync(() => Show(Stage.Prepare)); }

        private void Show(Stage stage)
        {
            _stage = stage;
            Step = stage switch { Stage.Kind => 0, Stage.Prepare => 1, Stage.Ready or Stage.Running => 2, _ => 3 };
            var root = new StackPanel { Margin = new Thickness(48, 28, 48, 28), MaxWidth = 1200, HorizontalAlignment = HorizontalAlignment.Left };
            switch (stage)
            {
                case Stage.Kind: BuildKind(root); break;
                case Stage.Prepare:
                    if (_kind!.UsesSota) BuildSotaPrepare(root);
                    else if (_kind.UsesCalibration) BuildCalibrate(root);
                    else BuildDeviceCheck(root);
                    break;
                case Stage.Ready: BuildReady(root); break;
                case Stage.Running: BuildRunning(root); break;
                case Stage.Done: BuildDone(root); break;
            }
            _body.Content = Ui.Scroll(root);
            Main.RefreshGuide();
        }

        // ================= ① 種類を選ぶ =================

        private void BuildKind(StackPanel root)
        {
            root.Children.Add(Ui.Heading("① 計測の種類を選んでください"));
            var tiles = new WrapPanel();
            foreach (var k in MeasureKinds.All)
            {
                string sub = k.Key switch
                {
                    "face" => "検者が画面の後ろに座り、患者さんに検者を見てもらいます(黙って / 質問に答えながら)",
                    "media" => "見せる画像や動画を選び、それを見ている間の視線を測ります",
                    _ => "Sota のカメラで、患者さんが Sota を見ているかを判定します",
                };
                var kind = k;
                tiles.Children.Add(Ui.Tile(k.Label, sub, () => ChooseKind(kind), 520, 170));
            }
            root.Children.Add(tiles);
        }

        private void ChooseKind(MeasureKind kind)
        {
            _kind = kind;
            AppSettingsStore.Current.LastMeasureKind = kind.Key;
            AppSettingsStore.Save();
            Main.Navigate(this);   // 上の帯(機器の状態を出すか)を、この種類に合わせ直す
            if (kind.UsesMedia) BuildMediaChoice();
            else Show(PrepareOrReady(kind));
        }

        /// <summary>種類を選んだ後に出す段階。検者を見る計測は較正しないので、Eye Tracker 5 のモニタが決まっていれば開始の画面へ進む。</summary>
        private static Stage PrepareOrReady(MeasureKind kind) =>
            kind.UsesEt5 && !kind.UsesCalibration && Et5Monitor.Current() != null ? Stage.Ready : Stage.Prepare;

        /// <summary>画像・動画を見る計測: ファイルを選ぶ(前回のファイルを覚えている)。</summary>
        private void BuildMediaChoice()
        {
            Step = 0;
            var root = new StackPanel { Margin = new Thickness(48, 28, 48, 28), MaxWidth = 1200, HorizontalAlignment = HorizontalAlignment.Left };
            root.Children.Add(Ui.Heading("① 見てもらう画像・動画を選んでください"));
            string? last = AppSettingsStore.Current.LastMediaPath;
            bool ok = last != null && File.Exists(last);
            root.Children.Add(Ui.Card(Ui.Text(ok ? $"前回のファイル: {last}" : "まだ選んでいません。", 20)));
            var choose = Ui.Sub("📂 ファイルを選ぶ", () =>
            {
                var dlg = new OpenFileDialog
                {
                    Title = "見てもらう画像・動画",
                    Filter = "画像・動画|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.mp4;*.wmv;*.avi;*.mov|すべてのファイル|*.*",
                };
                if (ok) dlg.InitialDirectory = Path.GetDirectoryName(last);
                if (dlg.ShowDialog(Main) != true) return;
                AppSettingsStore.Current.LastMediaPath = dlg.FileName;
                AppSettingsStore.Save();
                BuildMediaChoice();
            });
            if (ok)
            {
                root.Children.Add(Ui.Primary("▶ このファイルで次へ", () => Show(Stage.Prepare)));
                root.Children.Add(new Border { Height = 12 });
                root.Children.Add(Ui.Row(choose, Ui.Sub("← 種類を選び直す", () => Show(Stage.Kind))));
            }
            else
            {
                choose.Style = (Style)Application.Current.FindResource("PrimaryButton");
                choose.HorizontalAlignment = HorizontalAlignment.Left;
                root.Children.Add(choose);
                root.Children.Add(new Border { Height = 12 });
                root.Children.Add(Ui.Sub("← 種類を選び直す", () => Show(Stage.Kind)));
            }
            _body.Content = Ui.Scroll(root);
        }

        private static bool IsVideo(string path) =>
            new[] { ".mp4", ".wmv", ".avi", ".mov", ".mkv" }.Contains(Path.GetExtension(path).ToLowerInvariant());

        // ================= ② 機器の確認(検者を見る計測。較正はしない) =================

        private void BuildDeviceCheck(StackPanel root)
        {
            root.Children.Add(Ui.Heading("② 機器の確認"));
            bool chosen = Et5Monitor.Current() != null;
            var status = Ui.Text("", 19);
            if (chosen)
            {
                root.Children.Add(Ui.Text("Eye Tracker 5 のモニタは決まっています。この計測では較正は要りません。"));
                root.Children.Add(Ui.Primary("▶ 次へ", () => Show(Stage.Ready)));
            }
            else
            {
                root.Children.Add(Ui.Text(ChooseMonitorText));
                root.Children.Add(Ui.Primary("🖥 Eye Tracker 5 のモニタを選ぶ", async () =>
                {
                    var (found, msg) = await Et5Monitor.ChooseByLabelAsync(Main);
                    status.Text = msg;
                    status.Foreground = found != null ? Ui.OkBrush : Ui.WarnBrush;
                    if (found != null) Show(Stage.Prepare);
                }));
            }
            root.Children.Add(status);
            root.Children.Add(new Border { Height = 10 });
            root.Children.Add(PrepareBackRow(chosen));
        }

        private const string ChooseMonitorText =
            "まず、Eye Tracker 5 がどのモニタに付いているかを選びます。各モニタに番号の札が出るので、付いている方の「このモニタにする」を押してください。";

        /// <summary>② の下に出す小さなボタン(種類を選び直す・モニタを選び直すなど)。</summary>
        private UIElement PrepareBackRow(bool monitorChosen)
        {
            var back = new List<UIElement> { Ui.Sub("← 種類を選び直す", () => Show(Stage.Kind)) };
            if (monitorChosen)
                back.Add(Ui.Sub("🖥 Eye Tracker 5 のモニタを選び直す", async () =>
                {
                    var (_, msg) = await Et5Monitor.ChooseByLabelAsync(Main);
                    MessageBox.Show(Main, msg, "Eye Tracker 5 のモニタ", MessageBoxButton.OK);
                    Show(Stage.Prepare);
                }));
            // 札で選べないとき(どれに付いているか分からないなど)の別の手段: 視線で調べる
            back.Add(Ui.Sub("👁 視線で調べる", async () =>
            {
                var (_, msg) = await Et5Monitor.FindAsync(Main);
                MessageBox.Show(Main, msg, "Eye Tracker 5 のモニタ", MessageBoxButton.OK);
                Show(Stage.Prepare);
            }));
            if (!monitorChosen)
                back.Add(Ui.Sub("Eye Tracker 5 なしで進む(記録しない練習だけ)", () => Show(Stage.Ready)));
            return Ui.Row(back.ToArray());
        }

        // ================= ② 較正(画像・動画の計測) =================

        private void BuildCalibrate(StackPanel root)
        {
            var cal = CalibrationService.Shared;
            root.Children.Add(Ui.Heading("② 較正(視線を合わせる)"));
            var et5 = Et5Monitor.Current();

            // 患者さんにしてもらうこと(どの場合も出す)。決まった教示文を出し、🔊 で読み上げられる。
            root.Children.Add(ScriptCard.Create("calibration", () => PatientScripts.Calibration, "患者さんにしてもらうこと(読み上げる文)"));

            // 次に押すボタンは、その時の状態で 1 つだけ(緑)
            string nextLabel;
            Action next;
            var status = Ui.Text("", 19);
            if (et5 == null)
            {
                root.Children.Add(Ui.Text(ChooseMonitorText));
                nextLabel = "🖥 Eye Tracker 5 のモニタを選ぶ";
                next = async () =>
                {
                    var (found, msg) = await Et5Monitor.ChooseByLabelAsync(Main);
                    status.Text = msg;
                    status.Foreground = found != null ? Ui.OkBrush : Ui.WarnBrush;
                    if (found != null) Show(Stage.Prepare);
                };
            }
            else if (cal.HasCalibration)
            {
                nextLabel = "▶ 次へ";
                next = () => Show(Stage.Ready);
            }
            else
            {
                nextLabel = cal.IsRunning ? "較正中…" : "🎯 較正する";
                next = () => _ = RunCalibration(et5);
            }
            var nextButton = Ui.Primary(nextLabel, next);
            nextButton.IsEnabled = !cal.IsRunning;
            root.Children.Add(nextButton);
            root.Children.Add(status);
            root.Children.Add(new Border { Height = 10 });

            if (et5 != null)
            {
                var text = Ui.Text("", 19);
                var card = Ui.Card(text);
                Ui.SetStatus(card, text, cal.StatusText, cal.StatusWarn, cal.HasCalibration && !cal.StatusWarn);
                root.Children.Add(card);
                var subs = new List<UIElement>
                {
                    Ui.Sub(cal.GazeCheckShown ? "👁 表示を止める" : "👁 視線を確かめる(見ている所に輪)", () => cal.ToggleGazeCheck(et5, Main)),
                };
                if (cal.HasCalibration) subs.Add(Ui.Sub("🎯 もう一度較正する", () => _ = RunCalibration(et5)));
                else subs.Add(Ui.Sub("較正しないで進む", () => Show(Stage.Ready)));
                root.Children.Add(Ui.Row(subs.ToArray()));
            }

            // 較正の方法(畳まずに出す。既定は 5 点。選んだ方法を覚える)
            var modes = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            foreach (var (tag, label) in CalibrationService.Modes)
            {
                var rb = new RadioButton { Content = label, GroupName = "calmode", IsChecked = cal.Mode == tag, Margin = new Thickness(0, 0, 22, 6) };
                string t = tag;
                rb.Checked += (_, _) => cal.Mode = t;
                modes.Children.Add(rb);
            }
            root.Children.Add(Ui.Card(Ui.Stack(
                Ui.Text("較正の方法(既定は 5 点)", 18, Brushes.White, FontWeights.Bold),
                modes,
                Ui.Text("見続けるのがつらい人は「一瞬」、時間をかけられない人は「1 点」。", 16, Ui.DimBrush))));

            root.Children.Add(PrepareBackRow(et5 != null));
        }

        private async Task RunCalibration(TobiiEyetrackerAnalysis.Acquisition.ScreenMonitor monitor)
        {
            CalibrationService.Shared.CloseGazeCheck();
            await CalibrationService.Shared.RunAsync(monitor, Main);
            Show(Stage.Prepare);
        }

        // ================= ② Sota の準備 =================

        private TextBlock? _sotaLiveText;

        private void BuildSotaPrepare(StackPanel root)
        {
            var sota = SotaService.Shared;
            root.Children.Add(Ui.Heading("② Sota の準備"));
            root.Children.Add(Ui.Text("Sota の頭のカメラで、患者さんが Sota を見ているかを判定します。Sota を患者さんの正面に置いてください。"));
            // 次に押すボタンは、その時の状態で 1 つだけ(緑)
            string nextLabel;
            Action next;
            var status = Ui.Text("", 19);
            UIElement info;
            if (!sota.IsConnected)
            {
                info = Ui.Card(Ui.Text("Sota につながっていません。", 20, Ui.WarnBrush));
                nextLabel = "🤖 Sota の画面でつなぐ";
                next = () => Main.Navigate(new SotaPage(returnToMeasure: true));
            }
            else if (!sota.Camera.IsRunning)
            {
                info = Ui.Card(Ui.Text("つながっています。カメラの映像をつけてください(判定に使います)。", 20));
                nextLabel = "📷 カメラをつける";
                next = async () =>
                {
                    string host = AppSettingsStore.Current.SotaHost ?? "";
                    string? err = await sota.Camera.StartAsync(SotaService.CameraUrl(host));
                    if (err != null) { status.Text = err; status.Foreground = Ui.WarnBrush; return; }
                    sota.NotifyChanged();
                };
            }
            else
            {
                _sotaLiveText = Ui.Text("", 24, null, FontWeights.Bold);
                info = Ui.Stack(Ui.Card(_sotaLiveText),
                    Ui.Text("患者さんに Sota を見てもらい、「見ている」と出るかを確かめてから進んでください。", 18, Ui.DimBrush));
                nextLabel = "▶ 次へ";
                next = () => Show(Stage.Ready);
            }
            root.Children.Add(info);
            root.Children.Add(new Border { Height = 10 });
            root.Children.Add(Ui.Primary(nextLabel, next));
            root.Children.Add(status);
            root.Children.Add(new Border { Height = 10 });
            root.Children.Add(Ui.Sub("← 種類を選び直す", () => Show(Stage.Kind)));
        }

        private static string SotaLookNow()
        {
            var cam = SotaService.Shared.Camera;
            if (!cam.IsRunning) return "カメラが止まっています";
            if (cam.LastFaceCount == 0) return "判定: 顔が見つかりません";
            return cam.Looking ? "判定: 👀 Sota を見ている" : "判定: 見ていない";
        }

        // ================= ③ 開始 =================

        private void BuildReady(StackPanel root)
        {
            var kind = _kind!;
            root.Children.Add(Ui.Heading($"③ 開始 — {kind.Label}"));
            string how = kind.Key switch
            {
                "face" => "検者は画面の後ろに座り、患者さんに検者を見てもらいます。患者さんの画面は黒くなります。",
                "media" => $"患者さんの画面に「{Path.GetFileName(AppSettingsStore.Current.LastMediaPath)}」を出します。",
                _ => "患者さんに Sota を見てもらいます。",
            };
            root.Children.Add(Ui.Text(how));
            if (kind == MeasureKinds.Face)
            {
                // 黙って見つめるか、質問に答えながらか(計測の情報に残る。読み上げる文も変わる)
                var q = new CheckBox { Content = "質問に答えてもらいながら測る", IsChecked = _withQuestions, Margin = new Thickness(0, 6, 0, 6) };
                q.Checked += (_, _) => { _withQuestions = true; Show(Stage.Ready); };
                q.Unchecked += (_, _) => { _withQuestions = false; Show(Stage.Ready); };
                root.Children.Add(q);
            }
            root.Children.Add(ScriptCard.Create(PatientScripts.MeasureKey(kind.Key, _withQuestions),
                () => PatientScripts.Measure(kind.Key, _withQuestions) + "\n" + PatientScripts.BeforeCountdown, "患者さんに読み上げる文"));

            var secBox = new TextBox { Width = 120, Text = MeasureKinds.DurationSec(kind).ToString(CultureInfo.InvariantCulture) };
            var secNote = Ui.Text("決めた秒数で自動で止まります。", 17, Ui.DimBrush);
            secBox.TextChanged += (_, _) =>
            {
                if (int.TryParse(secBox.Text.Trim(), out int s) && s is >= 5 and <= 3600)
                {
                    AppSettingsStore.Current.MeasureDurationSec[kind.Key] = s;
                    AppSettingsStore.Save();
                    secNote.Text = "決めた秒数で自動で止まります。";
                    secNote.Foreground = Ui.DimBrush;
                }
                else
                {
                    secNote.Text = "5〜3600 の秒数を入れてください。";
                    secNote.Foreground = Ui.WarnBrush;
                }
            };
            var row = Ui.Labeled("計測時間(秒):", secBox, 180);
            root.Children.Add(row);
            root.Children.Add(secNote);

            string? problem = ReadyProblem();
            if (problem != null) root.Children.Add(Ui.Card(Ui.Text(problem, 19, Ui.WarnBrush)));
            var start = Ui.Primary("▶ 開始(3・2・1 のあと始まります)", () => _ = StartAsync());
            start.IsEnabled = problem == null;
            root.Children.Add(start);
            root.Children.Add(new Border { Height = 14 });
            root.Children.Add(Ui.Row(
                Ui.Sub(kind.UsesSota ? "← Sota の準備に戻る" : kind.UsesCalibration ? "← 較正に戻る" : "← 機器の確認に戻る", () => Show(Stage.Prepare)),
                Ui.Sub("🔁 記録しないで流れを確かめる(練習)", () => _ = StartAsync(rehearsal: true))));
        }

        /// <summary>始められない理由(無ければ null)。</summary>
        private string? ReadyProblem()
        {
            var kind = _kind!;
            if (Main.PatientId == null) return "患者 ID が決まっていません。";
            if (kind.UsesSota)
            {
                if (!SotaService.Shared.IsConnected) return "Sota につながっていません。";
                if (!SotaService.Shared.Camera.IsRunning) return "Sota のカメラが止まっています。";
            }
            if (kind.UsesMedia && (AppSettingsStore.Current.LastMediaPath is not string m || !File.Exists(m)))
                return "見てもらう画像・動画のファイルがありません。";
            return null;
        }

        /// <summary>
        /// 記録しないで流れだけ確かめる(練習)。合図・残り秒数・自動で止まる・終わりの音は本番と同じで、データは残さない。
        /// 患者さんに流れを分かってもらう・機器がない所で手順を覚えるのに使う。
        /// </summary>
        private bool _rehearsal;
        /// <summary>「検者を見る」を、質問に答えてもらいながら測るか。</summary>
        private bool _withQuestions;

        private async Task StartAsync(bool rehearsal = false)
        {
            var kind = _kind!;
            if (_countingDown || _stage == Stage.Running) return;
            if (!rehearsal && ReadyProblem() is string p) { MessageBox.Show(Main, p, "始められません"); return; }
            _rehearsal = rehearsal;
            _plannedSec = MeasureKinds.DurationSec(kind);

            // 記録の準備(eyeTrack.exe は数え始める前に起動しておく。起動に 1 秒ほどかかるため)
            if (kind.UsesEt5 && !rehearsal)
            {
                string? err = EyeTrackRecorder.Shared.EnsureStarted();
                if (err != null) { MessageBox.Show(Main, err, "Eye Tracker 5 の記録を始められません", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            }

            // 患者さんの画面(別のモニタがあるとき・画像や動画を出すとき)
            var monitor = PatientScreen.PatientMonitor(Main, out bool same);
            // 練習でも画像・動画は出す(患者 ID が決まっていなくても。ファイルが無いときだけ出さない)
            bool mediaReady = AppSettingsStore.Current.LastMediaPath is string mp && File.Exists(mp);
            bool usePatientScreen = !kind.UsesSota && (!same || kind.UsesMedia) && !(kind.UsesMedia && !mediaReady);
            if (usePatientScreen)
            {
                _patientScreen = new PatientScreen(monitor, Main);
                _patientScreen.StopRequested += () => _ = StopAsync(manual: true);
                var screen = _patientScreen;
                screen.VideoFailed += why => MessageBox.Show(screen.IsVisible ? screen : Main,
                    "動画を再生できませんでした。\n" + why +
                    "\n\nmp4(H.264)の動画にすると再生できることが多いです。Esc で計測を止められます。",
                    "動画", MessageBoxButton.OK, MessageBoxImage.Warning);
                if (kind.UsesMedia)
                {
                    string media = AppSettingsStore.Current.LastMediaPath!;
                    if (IsVideo(media)) _patientScreen.LoadVideo(media);
                    else if (_patientScreen.ShowImage(media) is string err)
                    {
                        _patientScreen.Close(); _patientScreen = null;
                        MessageBox.Show(Main, err, "始められません");
                        return;
                    }
                }
                _patientScreen.Show();
                _patientScreen.Activate();
            }

            // 3・2・1(患者さんの画面があればそこ、無ければこの画面で)
            _countingDown = true;
            Show(Stage.Running);
            _bigText!.Text = "はじまるまで 3";
            bool go;
            try
            {
                void Tick(int n) => _bigText!.Text = n > 0 ? $"はじまるまで {n}" : "はじめ";
                go = _patientScreen != null
                    ? await _patientScreen.CountdownAsync(Tick, () => _stopping)
                    : await Countdown.RunAsync(_host, Tick, () => _stopping);
            }
            finally
            {
                _countingDown = false;
            }
            if (!go) { _stopping = false; _patientScreen?.Close(); _patientScreen = null; Show(Stage.Ready); return; }

            Begin();
        }

        private void Begin()
        {
            var kind = _kind!;
            string id = Main.PatientId!;
            _startedAt = DateTime.Now;
            if (_rehearsal)
            {
                _patientScreen?.PlayVideo();
                StartClock();
                return;
            }
            (_targets, _infoPath) = PatientStore.ResolveMeasurement(id, kind, _startedAt);
            _sotaSamples = _sotaLooking = _sotaFace = 0;
            _sotaVideo = null;

            if (kind.UsesEt5)
            {
                // 検者を見る計測では較正を使わない(トレーニング用に取った較正があっても、補正に使わず、消しもしない)
                _calibrationNote = kind.UsesCalibration ? CalibrationService.Shared.BeginSession(Et5Monitor.Current()) : "なし";
                string? err = EyeTrackRecorder.Shared.Begin();
                if (err != null)
                {
                    CalibrationService.Shared.EndSession();
                    _patientScreen?.Close(); _patientScreen = null;
                    MessageBox.Show(Main, err, "記録を始められません", MessageBoxButton.OK, MessageBoxImage.Warning);
                    Show(Stage.Ready);
                    return;
                }
            }
            else if (kind.UsesSota)
            {
                _calibrationNote = "—";
                string folder = PatientStore.NewSotaFolder(id, _startedAt);
                _sotaVideo = Path.Combine(folder, "sota_camera.mp4");
                string? err = SotaService.Shared.Camera.StartRecording(_sotaVideo);
                if (err != null)
                {
                    MessageBox.Show(Main, err, "記録を始められません", MessageBoxButton.OK, MessageBoxImage.Warning);
                    Show(Stage.Ready);
                    return;
                }
            }
            _patientScreen?.PlayVideo();
            StartClock();
        }

        private void StartClock()
        {
            _runClock = Stopwatch.StartNew();
            _runTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _runTimer.Tick += RunTick;
            _runTimer.Start();
            RunTick(null, EventArgs.Empty);
        }

        private void RunTick(object? sender, EventArgs e)
        {
            if (_runClock == null) return;
            double elapsed = _runClock.Elapsed.TotalSeconds;
            double remaining = Math.Max(0, _plannedSec - elapsed);
            if (_kind!.UsesSota)
            {
                var cam = SotaService.Shared.Camera;
                _sotaSamples++;
                if (cam.LastFaceCount > 0) _sotaFace++;
                if (cam.Looking) _sotaLooking++;
            }
            if (_bigText != null) _bigText.Text = $"残り {Math.Ceiling(remaining):0} 秒";
            if (_subText != null)
                // 時間は上の「残り」だけを出す(経過時間は重ねて出さない)。ここには Sota の判定と目の状態だけ。
                _subText.Text = ((_kind.UsesSota ? SotaLookNow() + "    " : "") +
                                 (_kind.UsesEt5 && Et5GazeStream.Shared.State == Et5GazeState.Connected
                                     ? (Et5GazeStream.Shared.ValidPointsPerSecond >= 10 ? "目: 見つかっています" : "⚠ 目が見つかりません")
                                     : "")).Trim();
            if (remaining <= 0) _ = StopAsync(manual: false);
        }

        // ================= 計測中 =================

        private void BuildRunning(StackPanel root)
        {
            root.Children.Add(Ui.Heading(_rehearsal ? $"練習中(記録していません) — {_kind!.Label}" : $"計測中 — {_kind!.Label}"));
            _bigText = new TextBlock { FontSize = 120, FontWeight = FontWeights.Bold, Foreground = Brushes.White, Margin = new Thickness(0, 10, 0, 10) };
            _subText = Ui.Text("", 22);
            root.Children.Add(_bigText);
            root.Children.Add(_subText);
            root.Children.Add(Ui.Sub("■ 止める", () =>
            {
                if (_countingDown) { _stopping = true; return; }
                if (MessageBox.Show(Main, _rehearsal ? "練習を止めますか?" : "途中で止めますか? ここまでのデータは保存します。", "計測を止める", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    _ = StopAsync(manual: true);
            }, Ui.Red));
            if (_patientScreen != null)
                root.Children.Add(Ui.Text("患者さんの画面で Esc キーを押しても止まります。", 16, Ui.DimBrush));
        }

        private async Task StopAsync(bool manual)
        {
            if (_countingDown) { _stopping = true; return; }
            if (_stopping || _runTimer == null) return;
            if (manual && _patientScreen != null && _patientScreen.IsActive &&
                MessageBox.Show(_patientScreen, "途中で止めますか? ここまでのデータは保存します。", "計測を止める", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            _stopping = true;
            _runTimer.Stop();
            _runTimer.Tick -= RunTick;
            _runTimer = null;
            double actual = _runClock?.Elapsed.TotalSeconds ?? 0;
            _runClock = null;
            Chime.End();
            _patientScreen?.StopVideo();
            _patientScreen?.Close();
            _patientScreen = null;
            if (_rehearsal)
            {
                _stopping = false;
                _rehearsal = false;
                Show(Stage.Ready);
                MessageBox.Show(Main, "練習が終わりました(記録はしていません)。本番は「▶ 開始」です。", "練習", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (_bigText != null) _bigText.Text = "保存しています…";

            try
            {
                _lastInfo = await SaveAsync(actual, stoppedEarly: actual + 0.5 < _plannedSec);
            }
            catch (Exception ex)
            {
                MessageBox.Show(Main, "保存の途中でエラーが起きました: " + ex.Message, "計測", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _stopping = false;
            }
            Show(Stage.Done);
        }

        private string _saveReport = "";
        private IReadOnlyList<string> _retakeReasons = Array.Empty<string>();
        private bool _bookWritten;
        private string? _bookError;

        /// <summary>計測のフォルダに視線データ・情報を置き、問題なければ成績の Excel に 1 行足す。</summary>
        private async Task<MeasurementInfo> SaveAsync(double actualSec, bool stoppedEarly)
        {
            var kind = _kind!;
            var report = new StringBuilder();
            var targets = _targets!;
            string infoPath = _infoPath!;
            var monitor = Et5Monitor.Current();
            var info = new MeasurementInfo
            {
                PatientId = Main.PatientId!, Kind = kind.Key, StartedAt = _startedAt,
                KindLabel = kind == MeasureKinds.Face ? kind.Label + (_withQuestions ? "(質問あり)" : "(黙って)") : kind.Label,
                WithQuestions = kind == MeasureKinds.Face && _withQuestions,
                PlannedSec = _plannedSec, ActualSec = Math.Round(actualSec, 1), Stopped = stoppedEarly,
                MonitorWidthPx = monitor?.WidthPx ?? 1920, MonitorHeightPx = monitor?.HeightPx ?? 1080,
                Calibration = _calibrationNote,
            };
            var reasons = new List<string>();

            if (kind.UsesEt5)
            {
                string? gaze = await EyeTrackRecorder.Shared.EndAsync(targets, report);
                if (gaze != null)
                {
                    CalibrationService.Shared.ApplyToRecording(gaze, report);
                    info.GazeFile = MeasurementInfo.Relative(infoPath, gaze);
                    // 較正で補正した場合は、補正前(*_raw.tsv)で見る(補正で画面の外に押し出された点を「取れなかった」と数えないため)。
                    string raw = TobiiEyetrackerAnalysis.Acquisition.OnePointCalibration.RawGazePathFor(gaze);
                    var q = RecordingQualityCheck.Assess(File.ReadLines(File.Exists(raw) ? raw : gaze));
                    info.InvalidFraction = q.InvalidFraction;
                    info.LongestInvalidSec = q.LongestInvalidSec;
                    info.RetakeRecommended = q.RetakeRecommended;
                    reasons.AddRange(q.Reasons);
                }
                else
                {
                    info.RetakeRecommended = true;
                    reasons.Add("視線データが保存されませんでした(Eye Tracker 5 がつながっていたかを確かめてください)。");
                }
                CalibrationService.Shared.EndSession();
            }
            else if (kind.UsesSota)
            {
                SotaService.Shared.Camera.StopRecording();
                if (_sotaVideo != null && File.Exists(_sotaVideo)) info.SotaVideoFile = MeasurementInfo.Relative(infoPath, _sotaVideo);
                double face = _sotaSamples > 0 ? (double)_sotaFace / _sotaSamples : 0;
                info.SotaLookingRatio = _sotaSamples > 0 ? (double)_sotaLooking / _sotaSamples : 0;
                info.InvalidFraction = 1 - face;   // 顔が映っていなかった割合
                if (face < 0.8)
                {
                    info.RetakeRecommended = true;
                    reasons.Add($"顔が映っていなかった時間が {1 - face:P0} あります(Sota のカメラに顔が入るように座ってもらってください)。");
                }
            }

            if (kind.UsesMedia && AppSettingsStore.Current.LastMediaPath is string media && File.Exists(media))
            {
                if (IsVideo(media))
                {
                    info.MediaFile = media;   // 動画は大きいので写さず、元の場所を覚える
                    info.MediaIsVideo = true;
                }
                else
                {
                    try
                    {
                        string copy = Path.Combine(Path.GetDirectoryName(infoPath)!, "stimulus" + Path.GetExtension(media));
                        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                        if (!File.Exists(copy)) File.Copy(media, copy);
                        info.MediaFile = MeasurementInfo.Relative(infoPath, copy);
                    }
                    catch (Exception)
                    {
                        info.MediaFile = media;
                    }
                }
            }

            info.Save(infoPath);
            _saveReport = report.ToString().Trim();
            _retakeReasons = reasons;
            _bookWritten = false;
            _bookError = null;
            if (!info.RetakeRecommended) WriteBook(info);
            return info;
        }

        /// <summary>成績の Excel(計測の種類ごとのシート)に 1 行足す。</summary>
        private void WriteBook(MeasurementInfo info)
        {
            var kind = MeasureKinds.ByKey(info.Kind)!;
            var cols = new List<GameSummary.Column>
            {
                new("開始日時", info.StartedAt),
                new("計測時間(秒)", info.ActualSec),
                new("決めた時間(秒)", info.PlannedSec),
                new("途中で止めた", info.Stopped),
            };
            if (kind.UsesEt5)
            {
                cols.Add(new("視線が取れた割合(%)", info.InvalidFraction is double f ? Math.Round((1 - f) * 100, 1) : null));
                cols.Add(new("続けて取れなかった最長(秒)", info.LongestInvalidSec is double l ? Math.Round(l, 1) : null));
                cols.Add(new("較正", info.Calibration));
            }
            if (kind.UsesSota)
            {
                cols.Add(new("Sotaを見ていた割合(%)", info.SotaLookingRatio is double r ? Math.Round(r * 100, 1) : null));
                cols.Add(new("顔が映っていた割合(%)", info.InvalidFraction is double f2 ? Math.Round((1 - f2) * 100, 1) : null));
            }
            if (kind.UsesMedia) cols.Add(new("刺激", info.MediaFile != null ? Path.GetFileName(info.MediaFile) : null));
            cols.Add(new("測り直しのおすすめ", info.RetakeRecommended));
            cols.Add(new("フォルダ", Path.GetRelativePath(PatientStore.PatientFolder(info.PatientId), Path.GetDirectoryName(info.InfoPath)!)));
            _bookError = ResultBook.Append(info.PatientId, kind.SheetName, cols);
            _bookWritten = _bookError == null;
        }

        // ================= ④ 保存 =================

        private void BuildDone(StackPanel root)
        {
            var info = _lastInfo;
            if (info == null)
            {
                root.Children.Add(Ui.Heading("保存できませんでした"));
                root.Children.Add(Ui.Sub("▶ もう一度測る", () => Show(Stage.Kind)));
                return;
            }
            var kind = MeasureKinds.ByKey(info.Kind)!;
            bool retake = info.RetakeRecommended && !_bookWritten;

            var lines = new List<string> { $"保存先: {Path.GetDirectoryName(info.InfoPath)}" };
            if (kind.UsesEt5 && info.InvalidFraction is double inv)
                lines.Add($"視線が取れなかった割合: {inv:P0}  /  続けて取れなかった最長: {info.LongestInvalidSec:0.0} 秒" +
                          (kind.UsesCalibration ? $"  /  較正: {info.Calibration}" : ""));
            if (kind.UsesSota && info.SotaLookingRatio is double look)
                lines.Add($"Sota を見ていた割合: {look:P0}");
            if (info.Stopped) lines.Add($"途中で止めました({info.ActualSec:0} / {info.PlannedSec:0} 秒)。");
            if (_saveReport.Length > 0) lines.Add(_saveReport);
            if (_bookError != null) lines.Add("⚠ " + _bookError);

            if (retake)
            {
                root.Children.Add(Ui.Heading("⚠ 測り直しをおすすめします"));
                var warn = Ui.Text(string.Join("\n", _retakeReasons.Select(r => "・" + r)) +
                                   "\n考えられる原因: 顔が Eye Tracker 5 の範囲から外れた(画面の正面 50〜90 cm)、画面の外を見ていた、眼鏡の反射、部屋の明るさ。", 19, Ui.WarnBrush);
                var card = Ui.Card(warn);
                card.Background = Ui.WarnBg;
                root.Children.Add(card);
            }
            else
            {
                root.Children.Add(Ui.Heading("④ 保存しました"));
            }
            // 次に押すボタンは 1 つだけ(緑): 測り直しをすすめるときは「測り直す」、そうでなければ「次の計測へ」
            root.Children.Add(Ui.Primary(retake ? "🔁 測り直す" : "▶ 次の計測へ", () => Show(retake ? PrepareOrReady(kind) : Stage.Kind)));
            root.Children.Add(new Border { Height = 14 });
            if (retake)
            {
                root.Children.Add(Ui.Sub("このまま残す(成績に記録する)", () => { WriteBook(info); Show(Stage.Done); }));
                root.Children.Add(Ui.Text("「測り直す」を選んでも、今のデータはフォルダに残ります(成績の Excel には入れません)。", 16, Ui.DimBrush));
            }
            else
            {
                root.Children.Add(Ui.Row(
                    Ui.Sub("👤 患者に見せる", () => ShowPatientResult(info)),
                    Ui.Sub("📊 結果を見る", () => Main.Navigate(new ResultsPage(info)))));
            }
            root.Children.Add(Ui.Card(Ui.Text(string.Join("\n", lines), 17)));
        }

        /// <summary>患者に見せる結果画面(大きな数字 1 つと、前回からの変化)。</summary>
        private void ShowPatientResult(MeasurementInfo info)
        {
            var kind = MeasureKinds.ByKey(info.Kind)!;
            string label = kind.Key switch { "face" or "silent" or "talk" => "こちらを見ていた割合", "media" => "画面を見ていた割合", _ => "Sota を見ていた割合" };
            double? now = kind.UsesSota ? info.SotaLookingRatio * 100 : info.InvalidFraction is double f ? (1 - f) * 100 : null;
            string header = kind.UsesSota ? "Sotaを見ていた割合(%)" : "視線が取れた割合(%)";
            var rows = ResultBook.Read(info.PatientId, kind.SheetName);
            // 前回 = 今回より前に始めた最後の行
            var prev = rows.Where(r => r.TryGetValue("開始日時", out var v) && v is DateTime d && d < info.StartedAt.AddSeconds(-1)).LastOrDefault();
            PatientScreen.ShowResultOn(Main, "おつかれさまでした",
                now is double n ? $"{label}\n{n:0} %" : label,
                PatientResultText.Change(now, ResultBook.Number(prev, header), higherIsBetter: true, unit: " %"));
        }

        private void RefreshLive()
        {
            if (_stage == Stage.Prepare && _sotaLiveText != null && _kind?.UsesSota == true) _sotaLiveText.Text = SotaLookNow();
        }
    }

    /// <summary>患者に見せる「前回からの変化」の言い方(専門用語を使わず、下がったときも責めない言い方にする)。</summary>
    public static class PatientResultText
    {
        public static string? Change(double? now, double? previous, bool higherIsBetter, string unit = "")
        {
            if (now is not double n) return null;
            if (previous is not double p) return "はじめての記録です";
            double d = n - p;
            if (Math.Abs(d) < 0.5) return "前回と同じくらいです";
            bool better = higherIsBetter ? d > 0 : d < 0;
            return better
                ? $"前回より {Math.Abs(d):0}{unit} よくなりました!"
                : $"前回は {p:0}{unit} でした";
        }
    }
}
