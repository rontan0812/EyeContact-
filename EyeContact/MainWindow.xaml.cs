using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace EyeContact
{
    /// <summary>
    /// アプリの窓(操作の画面)。起動するとまず患者 ID を選び、その後ホームの大きな 4 つのボタン
    /// (計測 / トレーニング / Sota / 結果)から選ぶ。旧システムの上の帯・右のサイドバー・タブは使わない。
    /// どの画面も、上に手順の案内(いまどこにいて次に何をするか)を出し、ホームへ戻るボタンを同じ場所に置く。
    /// </summary>
    public partial class MainWindow : Window
    {
        private Page? _page;
        private readonly DispatcherTimer _deviceTimer;
        private bool _streamAcquired;

        /// <summary>いまの患者 ID(選ぶ前は null)。</summary>
        public string? PatientId { get; private set; }

        public MainWindow()
        {
            InitializeComponent();
            UiScale.Attach(this);
            _deviceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _deviceTimer.Tick += (_, _) => RefreshDevices();
            _deviceTimer.Start();
            CalibrationService.Shared.Changed += RefreshDevices;
            Loaded += (_, _) => Navigate(new PatientPage());
            Closing += MainWindow_Closing;
        }

        // ---- 画面の切り替え ----

        public void Navigate(Page page)
        {
            _page?.OnHidden();
            _page = page;
            PageHost.Content = page;
            bool status = page.ShowDeviceStatus;
            if (status && !_streamAcquired) { Et5GazeStream.Shared.Acquire(); _streamAcquired = true; }
            else if (!status && _streamAcquired) { Et5GazeStream.Shared.Release(); _streamAcquired = false; }
            DevicePanel.Visibility = status ? Visibility.Visible : Visibility.Collapsed;
            HomeButton.Visibility = page is PatientPage ? Visibility.Collapsed : Visibility.Visible;
            page.OnShown();
            RefreshGuide();
            RefreshDevices();
        }

        public void GoHome()
        {
            if (PatientId == null) { Navigate(new PatientPage()); return; }
            Navigate(new HomePage());
        }

        /// <summary>説明書(docs/manual/index.html。ビルドで exe の隣の manual\ に写る)を、ふだんのブラウザで開く。</summary>
        /// <summary>上の帯の下端の画面上の位置(DIP。確認用に患者の画面を右半分に出すとき、帯を隠さないために使う)。</summary>
        public double TopBarBottom
        {
            get
            {
                try
                {
                    var px = TopBar.PointToScreen(new Point(0, TopBar.ActualHeight));
                    var src = PresentationSource.FromVisual(this);
                    return src?.CompositionTarget != null ? src.CompositionTarget.TransformFromDevice.Transform(px).Y : px.Y;
                }
                catch (InvalidOperationException) { return SystemParameters.WorkArea.Top; }
            }
        }

        private void ManualButton_Click(object sender, RoutedEventArgs e)
        {
            string path = System.IO.Path.Combine(AppContext.BaseDirectory, "manual", "index.html");
            if (!System.IO.File.Exists(path))
            {
                MessageBox.Show(this, "説明書が見つかりません: " + path, "説明書", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(this, "説明書を開けませんでした: " + ex.Message, "説明書", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private void HomeButton_Click(object sender, RoutedEventArgs e)
        {
            string? reason = _page?.CannotLeaveReason;
            if (reason != null)
            {
                MessageBox.Show(this, reason, "ホームに戻れません", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            GoHome();
        }

        /// <summary>患者 ID を決める。別の人に替えたら、前の人の較正は使わない。</summary>
        public void SetPatient(string id)
        {
            id = id.Trim();
            if (PatientId != null && PatientId != id) CalibrationService.Shared.Forget("患者を替えたため、較正を消しました。");
            PatientId = id;
            AppSettingsStore.Current.LastPatientId = id;
            AppSettingsStore.Save();
            PatientText.Text = $"患者 ID: {id}";
        }

        // ---- 手順の案内 ----

        /// <summary>上の帯の「① 種類を選ぶ → ② 較正 → ③ 開始」を、いまの画面に合わせて書き直す(いまの手順を太く・明るく)。</summary>
        public void RefreshGuide()
        {
            GuidePanel.Children.Clear();
            if (_page == null) return;
            var steps = _page.Steps;
            for (int i = 0; i < steps.Length; i++)
            {
                if (i > 0)
                    GuidePanel.Children.Add(new TextBlock { Text = "→", Foreground = Ui.DimBrush, FontSize = 20, Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
                bool now = i == _page.Step;
                bool done = i < _page.Step;
                GuidePanel.Children.Add(new Border
                {
                    Background = now ? Ui.Blue : Brushes.Transparent,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 4, 10, 4),
                    Child = new TextBlock
                    {
                        Text = (done ? "✓ " : "") + steps[i],
                        Foreground = now ? Brushes.White : done ? Ui.OkBrush : Ui.DimBrush,
                        FontSize = now ? 22 : 19, FontWeight = now ? FontWeights.Bold : FontWeights.Normal,
                    },
                });
            }
        }

        // ---- 機器の状態(色つきの丸) ----

        private static readonly Brush Green = new SolidColorBrush(Color.FromRgb(0x4C, 0xD9, 0x64));
        private static readonly Brush Yellow = new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x07));
        private static readonly Brush RedDot = new SolidColorBrush(Color.FromRgb(0xF4, 0x43, 0x36));

        private void RefreshDevices()
        {
            if (DevicePanel.Visibility != Visibility.Visible) return;
            var s = Et5GazeStream.Shared;
            switch (s.State)
            {
                case Et5GazeState.Connected:
                    Et5Dot.Fill = Green; Et5DotText.Text = "Eye Tracker 5: つながっています"; break;
                case Et5GazeState.Starting:
                case Et5GazeState.Reconnecting:
                    Et5Dot.Fill = Yellow; Et5DotText.Text = "Eye Tracker 5: つないでいます"; break;
                case Et5GazeState.Stopped:
                    Et5Dot.Fill = Brushes.Gray; Et5DotText.Text = "Eye Tracker 5"; break;
                default:
                    Et5Dot.Fill = RedDot; Et5DotText.Text = "Eye Tracker 5: つながっていません"; break;
            }
            int pps = s.State == Et5GazeState.Connected ? s.ValidPointsPerSecond : 0;
            EyeDot.Fill = pps >= 10 ? Green : pps > 0 ? Yellow : s.State == Et5GazeState.Connected ? RedDot : Brushes.Gray;
            EyeDotText.Text = pps >= 10 ? "目: 見つかっています" : pps > 0 ? "目: ときどき見失う" : "目: 見つかりません";
            CalDot.Visibility = CalDotText.Visibility = _page?.ShowCalibrationStatus == false ? Visibility.Collapsed : Visibility.Visible;
            bool cal = CalibrationService.Shared.HasCalibration;
            CalDot.Fill = cal ? Green : Brushes.Gray;
            CalDotText.Text = cal ? "較正: 済み" : "較正: まだ";

            // 原因と次の手(点にマウスを載せると出る)
            string et5Next = s.State switch
            {
                Et5GazeState.Connected => "視線が届いています。",
                Et5GazeState.Starting or Et5GazeState.Reconnecting => "つないでいます。数秒待ってください。",
                Et5GazeState.Stopped => "まだ使っていません(計測・視線のゲームで自動でつなぎます)。",
                _ => "つながっていません。USB を挿し直し、Tobii Experience が動いているかを確かめてください。" +
                     (s.LastError is string err ? "\n理由: " + err : ""),
            };
            Et5Dot.ToolTip = Et5DotText.ToolTip = et5Next;
            EyeDot.ToolTip = EyeDotText.ToolTip = pps >= 10 ? "目が見つかっています。" : "患者さんに、画面の正面 50〜90 cm に座ってもらってください。眼鏡の反射があれば角度を少し変えます。";
            CalDot.ToolTip = CalDotText.ToolTip = cal ? "較正が済んでいます。" : "計測の「② 較正」で合わせてください。";
            bool sota = SotaService.Shared.IsConnected;
            SotaDot.Fill = sota ? Green : Brushes.Gray;
            SotaDotText.Text = sota ? "Sota: つながっています" : "Sota: つないでいません";
            SotaDot.ToolTip = SotaDotText.ToolTip = sota ? "Sota につながっています。" : "Sota を使うときは、ホームの「Sota」で「つなぐ」を押します(電源と、同じネットワークにいるかを確かめます)。";
        }

        private void MainWindow_Closing(object? sender, CancelEventArgs e)
        {
            string? reason = _page?.CannotLeaveReason;
            if (reason != null &&
                MessageBox.Show(this, reason + "\n\nそれでもアプリを閉じますか?", "EyeContact", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _page?.OnHidden();
            if (_streamAcquired) { Et5GazeStream.Shared.Release(); _streamAcquired = false; }
            CalibrationService.Shared.CloseGazeCheck();
        }
    }
}
