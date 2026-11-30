using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace EyeContact
{
    /// <summary>
    /// 起動して最初の画面: 患者 ID を選ぶ(または新しく入れる)。保存はすべてこの ID のフォルダの下に自動で行う。
    /// 患者を特定できる名前は入れず、ID だけを使う。保存先は最初に 1 回だけ決める(既定は「ドキュメント\EyeContact」)。
    /// </summary>
    public sealed class PatientPage : Page
    {
        private readonly TextBox _idBox = new() { Width = 360, FontSize = 28, Height = 56 };
        private readonly ListBox _list = new() { FontSize = 24, Height = 300, Width = 520, Background = Ui.CardBg, Foreground = System.Windows.Media.Brushes.White, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly TextBlock _error = Ui.Text("", 19, Ui.WarnBrush);
        private readonly TextBlock _rootText = Ui.Text("", 16, Ui.DimBrush);

        public override string[] Steps => new[] { "① 患者 ID を選ぶ", "② することを選ぶ" };

        public PatientPage()
        {
            Step = 0;
            var root = new StackPanel { Margin = new Thickness(48, 32, 48, 32), MaxWidth = 1100, HorizontalAlignment = HorizontalAlignment.Left };
            root.Children.Add(Ui.Heading("患者 ID を選んでください"));
            root.Children.Add(Ui.Text("名前は入れず、ID だけを使います。初めての人は、新しい ID を入れてください。"));

            var start = Ui.Primary("▶ この ID で始める", Start);
            start.Margin = new Thickness(16, 0, 0, 0);
            _idBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) Start(); };
            root.Children.Add(Ui.Row(_idBox, start));
            root.Children.Add(_error);

            root.Children.Add(Ui.Text("今までの患者 ID(押すと上の欄に入ります。2 回押すとすぐ始めます):", 18, Ui.DimBrush));
            _list.SelectionChanged += (_, _) => { if (_list.SelectedItem is string s) _idBox.Text = s; };
            _list.MouseDoubleClick += (_, _) => { if (_list.SelectedItem is string) Start(); };
            root.Children.Add(_list);

            // 保存先(最初に 1 回だけ決める)・保存先の種類分け。臨床では変えない物なので、下に小さく置く。
            var settings = new Expander { Header = "保存先の設定", Margin = new Thickness(0, 24, 0, 0) };
            var split = new CheckBox
            {
                Content = "計測のフォルダの中を、視線・較正などの種類ごとに分ける(保存先の種類分け)",
                IsChecked = AppSettingsStore.Current.SplitMeasurementByKind, Margin = new Thickness(0, 8, 0, 0),
            };
            split.Click += (_, _) => { AppSettingsStore.Current.SplitMeasurementByKind = split.IsChecked == true; AppSettingsStore.Save(); };
            settings.Content = Ui.Stack(_rootText, Ui.Row(Ui.Sub("📁 保存先を変える", ChooseRoot), Ui.Sub("保存先を開く", OpenRoot)), split);
            root.Children.Add(settings);

            Content = Ui.Scroll(root);
        }

        public override void OnShown()
        {
            RefreshList();
            _idBox.Text = Main.PatientId ?? AppSettingsStore.Current.LastPatientId ?? "";
            _idBox.Focus();
            _idBox.SelectAll();
        }

        private void RefreshList()
        {
            _list.ItemsSource = PatientStore.List();
            _rootText.Text = "保存先: " + PatientStore.Root;
        }

        private void Start()
        {
            string id = _idBox.Text.Trim();
            string? err = PatientStore.Validate(id);
            if (err != null) { _error.Text = err; return; }
            try
            {
                Directory.CreateDirectory(PatientStore.PatientFolder(id));
            }
            catch (Exception ex)
            {
                _error.Text = $"保存先にフォルダを作れませんでした: {ex.Message}";
                return;
            }
            Main.SetPatient(id);
            Main.Navigate(new HomePage());
        }

        private void ChooseRoot()
        {
            var dlg = new OpenFolderDialog { Title = "データの保存先を選んでください(最初に 1 回だけ決めます)" };
            if (Directory.Exists(PatientStore.Root)) dlg.InitialDirectory = PatientStore.Root;
            if (dlg.ShowDialog(Main) != true) return;
            AppSettingsStore.Current.SaveRoot = dlg.FolderName;
            AppSettingsStore.Save();
            RefreshList();
        }

        private void OpenRoot()
        {
            try
            {
                Directory.CreateDirectory(PatientStore.Root);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = PatientStore.Root, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _error.Text = "開けませんでした: " + ex.Message;
            }
        }
    }

    /// <summary>ホーム: 大きな 4 つの入口(計測 / トレーニング / Sota / 結果)。</summary>
    public sealed class HomePage : Page
    {
        public override string[] Steps => new[] { "① 患者 ID を選ぶ", "② することを選ぶ" };

        public HomePage()
        {
            Step = 1;
            var grid = new UniformGrid2x2();
            grid.Add(Ui.Tile("👁 計測", "視線を測る(黙って見つめる・質問・画像や動画・Sota)", () => Main.Navigate(new MeasurePage()), 460, 230));
            grid.Add(Ui.Tile("🧠 トレーニング", "4 つのゲーム(持続性注意・記号抹消・後出しじゃんけん・神経衰弱)", () => Main.Navigate(new TrainingPage()), 460, 230));
            grid.Add(Ui.Tile("🤖 Sota", "つなぐ・カメラを見る・課題「右・左を向く」", () => Main.Navigate(new SotaPage()), 460, 230));
            grid.Add(Ui.Tile("📊 結果", "どこをどれだけ見たか・前回との比較", () => Main.Navigate(new ResultsPage()), 460, 230));

            var change = Ui.Sub("👤 患者を替える", () => Main.Navigate(new PatientPage()));
            change.HorizontalAlignment = HorizontalAlignment.Center;
            change.Margin = new Thickness(0, 20, 0, 0);
            var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(grid.Panel);
            sp.Children.Add(change);
            Content = sp;
        }

        /// <summary>2 × 2 に並べる。</summary>
        private sealed class UniformGrid2x2
        {
            public System.Windows.Controls.Primitives.UniformGrid Panel { get; } = new() { Columns = 2, Rows = 2 };
            public void Add(UIElement e) => Panel.Children.Add(e);
        }
    }
}
