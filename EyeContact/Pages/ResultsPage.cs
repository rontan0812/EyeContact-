using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace EyeContact
{
    /// <summary>
    /// 結果(分析): 「どこをどれだけ見たか」だけに絞る(固視の検出や信頼区間などの研究用の計算は持たない。要るときは旧システム)。
    /// 開き方: 患者 ID の計測が新しい順に並ぶ。「フォルダを開く」「最近のフォルダ(最大 8 件)」は他の PC のデータを見るとき用。
    /// 出すもの: 基本統計(平均・分散・標準偏差・共分散と有効な点の数)、手で描く AOI(矩形・円。保存・読込で使い回す)、
    /// AOI の滞在時間と滞在率(視線の点が AOI の中にあった時間)、AOI のタイムライン、背景の上にヒートマップ・視線の点・AOI の枠、
    /// 前回との比較(同じ患者・同じ種類。成績の Excel の「分析」シートを読む)、患者に見せる結果画面。
    /// 保存: 結果は Excel(成績の Excel の「分析」シートに 1 行)、図は PNG。かんたん表示(既定)と詳細表示を切り替えられる。
    /// </summary>
    public sealed class ResultsPage : Page
    {
        private const double FigureWidth = 960;
        private const string AnalysisSheet = "分析";

        private readonly MeasurementInfo? _initial;
        private readonly ListBox _list = new() { FontSize = 16, Background = Ui.CardBg, Foreground = Brushes.White, MinHeight = 300 };
        private readonly TextBlock _listTitle = Ui.Text("", 18, Brushes.White, FontWeights.Bold);
        private string? _folderMode;   // フォルダを開いて見ているとき、そのフォルダ

        // 図
        private readonly Grid _figure = new() { Background = Brushes.Black, ClipToBounds = true };
        private readonly Image _bg = new() { Stretch = Stretch.Uniform };
        private readonly MediaElement _bgVideo = new() { Stretch = Stretch.Uniform, LoadedBehavior = MediaState.Manual, IsMuted = true };
        private readonly Image _heat = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
        private readonly Canvas _points = new() { IsHitTestVisible = false };
        private readonly Canvas _aoiCanvas = new() { Background = Brushes.Transparent };
        private readonly CheckBox _showHeat = new() { Content = "ヒートマップ", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
        private readonly CheckBox _showPoints = new() { Content = "視線の点", IsChecked = false, Margin = new Thickness(0, 0, 16, 0) };
        private readonly CheckBox _showAoi = new() { Content = "AOI の枠", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
        private readonly ToggleButton _rectTool = new() { Content = "□ 四角を描く", FontSize = 17, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 8, 0) };
        private readonly ToggleButton _circleTool = new() { Content = "○ 円を描く", FontSize = 17, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 8, 0) };
        private readonly Canvas _timeline = new() { Height = 120, Background = Ui.CardBg, ClipToBounds = true };
        private readonly TextBlock _figureNote = Ui.Text("", 16, Ui.DimBrush);

        // 数字
        private readonly RadioButton _simple = new() { Content = "かんたん表示", GroupName = "view", Margin = new Thickness(0, 0, 16, 0) };
        private readonly RadioButton _detail = new() { Content = "詳細表示", GroupName = "view" };
        private readonly TextBlock _stats = Ui.Text("", 17);
        private readonly StackPanel _aoiRows = new();
        private readonly TextBlock _compare = Ui.Text("", 16);
        private readonly TextBlock _status = Ui.Text("", 16);

        // 読み込んだ物
        private MeasurementInfo? _info;
        private GazeLoadResult? _data;
        private double _aspect = 9.0 / 16;
        private readonly List<AoiItem> _aois = new();
        private Point? _dragStart;
        private Shape? _dragShape;

        public ResultsPage(MeasurementInfo? select = null)
        {
            _initial = select;
            _simple.IsChecked = !AppSettingsStore.Current.DetailView;
            _detail.IsChecked = AppSettingsStore.Current.DetailView;
            _simple.Checked += (_, _) => { AppSettingsStore.Current.DetailView = false; AppSettingsStore.Save(); RefreshNumbers(); };
            _detail.Checked += (_, _) => { AppSettingsStore.Current.DetailView = true; AppSettingsStore.Save(); RefreshNumbers(); };
            _showHeat.Click += (_, _) => RefreshFigure();
            _showPoints.Click += (_, _) => RefreshFigure();
            _showAoi.Click += (_, _) => RefreshFigure();
            _rectTool.Checked += (_, _) => _circleTool.IsChecked = false;
            _circleTool.Checked += (_, _) => _rectTool.IsChecked = false;
            _list.SelectionChanged += (_, _) => { if (_list.SelectedItem is ListBoxItem { Tag: MeasurementInfo m }) Load(m); };

            // ---- 左: 計測を選ぶ ----
            var recent = Ui.Sub("🕘 最近のフォルダ", () => { });
            recent.Click += (_, _) => ShowRecentMenu(recent);
            var left = new DockPanel { Margin = new Thickness(0, 0, 16, 0) };
            var leftTop = Ui.Stack(_listTitle);
            DockPanel.SetDock(leftTop, Dock.Top);
            left.Children.Add(leftTop);
            var leftBottom = Ui.Stack(Ui.Row(Ui.Sub("📂 フォルダを開く", OpenFolder), recent), Ui.Sub("👤 この患者の計測に戻る", () => { _folderMode = null; FillList(); }));
            DockPanel.SetDock(leftBottom, Dock.Bottom);
            left.Children.Add(leftBottom);
            left.Children.Add(_list);

            // ---- 中: 図とタイムライン ----
            _figure.Children.Add(_bg);
            _figure.Children.Add(_bgVideo);
            _figure.Children.Add(_heat);
            _figure.Children.Add(_points);
            _figure.Children.Add(_aoiCanvas);
            _aoiCanvas.MouseLeftButtonDown += AoiMouseDown;
            _aoiCanvas.MouseMove += AoiMouseMove;
            _aoiCanvas.MouseLeftButtonUp += AoiMouseUp;
            var center = new DockPanel();
            var tools = Ui.Stack(
                Ui.Row(_showHeat, _showPoints, _showAoi),
                Ui.Row(_rectTool, _circleTool, Ui.Sub("💾 AOI を保存", SaveAois), Ui.Sub("📥 AOI を読み込む", LoadAois),
                       Ui.Sub("🖼 図を画像で保存", SaveFigure), Ui.Sub("背景の画像を選ぶ", ChooseBackground)));
            DockPanel.SetDock(tools, Dock.Top);
            center.Children.Add(tools);
            var timelineBox = Ui.Stack(Ui.Text("AOI のタイムライン(いつどの AOI を見ていたか)", 16, Ui.DimBrush), _timeline, _figureNote);
            DockPanel.SetDock(timelineBox, Dock.Bottom);
            center.Children.Add(timelineBox);
            center.Children.Add(new Viewbox { Child = _figure, Stretch = Stretch.Uniform, Margin = new Thickness(0, 4, 0, 8) });
            _timeline.SizeChanged += (_, _) => RefreshTimeline();

            // ---- 右: 数字 ----
            var save = Ui.Primary("💾 結果を Excel に保存", SaveExcel);
            save.MinWidth = 0;
            save.FontSize = 20;
            var right = Ui.Stack(
                Ui.Row(_simple, _detail),
                Ui.Card(Ui.Stack(Ui.Text("基本統計", 18, Brushes.White, FontWeights.Bold), _stats)),
                Ui.Card(Ui.Stack(Ui.Text("AOI の滞在(□ / ○ で図に描く)", 18, Brushes.White, FontWeights.Bold), _aoiRows)),
                save,
                new Border { Height = 10 },
                Ui.Row(Ui.Sub("👤 患者に見せる", ShowPatient)),
                _status,
                Ui.Card(Ui.Stack(Ui.Text("前回との比較(同じ種類の計測)", 18, Brushes.White, FontWeights.Bold), _compare)));

            var grid = new Grid { Margin = new Thickness(20, 14, 20, 14) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(420) });
            grid.Children.Add(left);
            Grid.SetColumn(center, 1);
            grid.Children.Add(center);
            var rightScroll = Ui.Scroll(right);
            rightScroll.Margin = new Thickness(16, 0, 0, 0);
            Grid.SetColumn(rightScroll, 2);
            grid.Children.Add(rightScroll);
            Content = grid;
        }

        public override string[] Steps => new[] { "① 計測を選ぶ", "② AOI を描く", "③ 保存・比べる" };

        public override void OnShown()
        {
            FillList();
            SetFigureSize(16, 9);
            if (_initial != null)
                foreach (ListBoxItem item in _list.Items)
                    if (item.Tag is MeasurementInfo m && string.Equals(m.InfoPath, _initial.InfoPath, StringComparison.OrdinalIgnoreCase))
                        _list.SelectedItem = item;
        }

        public override void OnHidden()
        {
            try { _bgVideo.Stop(); _bgVideo.Close(); } catch (Exception) { }
        }

        // ================= ① 計測を選ぶ =================

        private void FillList()
        {
            IReadOnlyList<MeasurementInfo> items;
            if (_folderMode != null)
            {
                items = PatientStore.FindMeasurements(_folderMode);
                _listTitle.Text = $"フォルダ: {_folderMode}";
            }
            else if (Main.PatientId is string id)
            {
                items = PatientStore.Measurements(id);
                _listTitle.Text = $"患者 ID {id} の計測(新しい順)";
            }
            else
            {
                items = Array.Empty<MeasurementInfo>();
                _listTitle.Text = "患者 ID を選んでください";
            }
            _list.Items.Clear();
            foreach (var m in items.Where(m => m.GazePath != null || m.SotaLookingRatio != null))
                _list.Items.Add(new ListBoxItem { Content = m.ListLabel, Tag = m, Padding = new Thickness(6, 6, 6, 6) });
            if (_list.Items.Count == 0)
                _list.Items.Add(new ListBoxItem { Content = "計測がありません", IsEnabled = false });
            Step = 0;
        }

        private void OpenFolder()
        {
            var dlg = new OpenFolderDialog { Title = "計測のフォルダ(他の PC のデータなど)を選んでください" };
            if (AppSettingsStore.Current.RecentFolders.FirstOrDefault() is string last && Directory.Exists(last)) dlg.InitialDirectory = last;
            if (dlg.ShowDialog(Main) != true) return;
            OpenFolder(dlg.FolderName);
        }

        private void OpenFolder(string folder)
        {
            AppSettingsStore.Current.AddRecentFolder(folder);
            AppSettingsStore.Save();
            _folderMode = folder;
            FillList();
        }

        private void ShowRecentMenu(Button anchor)
        {
            var menu = new ContextMenu();
            foreach (string f in AppSettingsStore.Current.RecentFolders.Take(8))
            {
                var item = new MenuItem { Header = f, IsEnabled = Directory.Exists(f) };
                string folder = f;
                item.Click += (_, _) => OpenFolder(folder);
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "(まだありません)", IsEnabled = false });
            menu.PlacementTarget = anchor;
            menu.IsOpen = true;
        }

        private void Load(MeasurementInfo m)
        {
            _info = m;
            _data = null;
            _status.Text = "";
            try { _bgVideo.Stop(); } catch (Exception) { }
            _bgVideo.Source = null;
            _bg.Source = null;
            SetFigureSize(m.MonitorWidthPx > 0 ? m.MonitorWidthPx : 16, m.MonitorHeightPx > 0 ? m.MonitorHeightPx : 9);

            if (m.GazePath != null && File.Exists(m.GazePath))
            {
                try { _data = GazeDataLoader.Load(m.GazePath); }
                catch (Exception ex) { _status.Text = "視線データを読めませんでした: " + ex.Message; }
            }
            else if (m.SotaLookingRatio == null)
            {
                _status.Text = "視線データが見つかりません: " + m.GazePath;
            }

            if (m.MediaPath is string media && File.Exists(media))
            {
                if (m.MediaIsVideo)
                {
                    _bgVideo.Source = new Uri(media);
                    _bgVideo.Play();
                    _bgVideo.Pause();
                    _bgVideo.Position = TimeSpan.Zero;
                }
                else SetBackgroundImage(media);
            }
            Step = 1;
            RefreshFigure();
            RefreshNumbers();
        }

        private void SetFigureSize(double w, double h)
        {
            _aspect = w > 0 && h > 0 ? h / w : 9.0 / 16;
            _figure.Width = FigureWidth;
            _figure.Height = FigureWidth * _aspect;
            _aoiCanvas.Width = _points.Width = _figure.Width;
            _aoiCanvas.Height = _points.Height = _figure.Height;
        }

        private void SetBackgroundImage(string path)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                _bg.Source = bmp;
            }
            catch (Exception ex)
            {
                _status.Text = "背景の画像を読めませんでした: " + ex.Message;
            }
        }

        private void ChooseBackground()
        {
            var dlg = new OpenFileDialog { Title = "背景(刺激)の画像", Filter = "画像|*.png;*.jpg;*.jpeg;*.bmp|すべてのファイル|*.*" };
            if (dlg.ShowDialog(Main) != true) return;
            SetBackgroundImage(dlg.FileName);
        }

        // ================= 図 =================

        private void RefreshFigure()
        {
            double w = _figure.Width, h = _figure.Height;
            // ヒートマップ
            _heat.Source = null;
            if (_showHeat.IsChecked == true && _data != null && _data.Points.Count > 0)
            {
                int cols = 192, rows = Math.Max(1, (int)Math.Round(192 * _aspect));
                var d = GazeAnalysis.Density(_data.Points, cols, rows);
                var px = new byte[cols * rows * 4];
                for (int r = 0; r < rows; r++)
                    for (int c = 0; c < cols; c++)
                    {
                        var (b, g, rr, a) = HeatColor(d[r, c]);
                        int i = (r * cols + c) * 4;
                        px[i] = b; px[i + 1] = g; px[i + 2] = rr; px[i + 3] = a;
                    }
                var bmp = BitmapSource.Create(cols, rows, 96, 96, PixelFormats.Pbgra32, null, Premultiply(px), cols * 4);
                bmp.Freeze();
                _heat.Source = bmp;
            }
            // 視線の点(多いときは間引く)
            _points.Children.Clear();
            if (_showPoints.IsChecked == true && _data != null && _data.Points.Count > 0)
            {
                int step = Math.Max(1, _data.Points.Count / 6000);
                var geo = new GeometryGroup();
                for (int i = 0; i < _data.Points.Count; i += step)
                {
                    var p = _data.Points[i];
                    geo.Children.Add(new EllipseGeometry(new Point(p.X * w, p.Y * h), 2.2, 2.2));
                }
                geo.Freeze();
                _points.Children.Add(new System.Windows.Shapes.Path { Data = geo, Fill = new SolidColorBrush(Color.FromArgb(0xB0, 0x4F, 0xC3, 0xF7)) });
            }
            DrawAois();
            RefreshTimeline();
            _figureNote.Text = _info == null ? "左の一覧から計測を選んでください。"
                : _data == null ? (_info.SotaLookingRatio != null ? "Sota を見る計測です(視線の図はありません)。" : "")
                : $"有効な点 {_data.Points.Count} / {_data.TotalRows} 行(視線が取れなかった点は除いています)";
        }

        /// <summary>密度(0〜1)の色。薄い所は透明に近く、濃い所ほど 青 → 緑 → 黄 → 赤。</summary>
        private static (byte B, byte G, byte R, byte A) HeatColor(double v)
        {
            if (v < 0.03) return (0, 0, 0, 0);
            double t = Math.Clamp(v, 0, 1);
            double r, g, b;
            if (t < 0.33) { double k = t / 0.33; r = 0; g = k; b = 1; }
            else if (t < 0.66) { double k = (t - 0.33) / 0.33; r = k; g = 1; b = 1 - k; }
            else { double k = (t - 0.66) / 0.34; r = 1; g = 1 - k; b = 0; }
            byte a = (byte)(Math.Clamp(0.25 + 0.6 * t, 0, 1) * 255);
            return ((byte)(b * 255), (byte)(g * 255), (byte)(r * 255), a);
        }

        private static byte[] Premultiply(byte[] bgra)
        {
            for (int i = 0; i < bgra.Length; i += 4)
            {
                int a = bgra[i + 3];
                bgra[i] = (byte)(bgra[i] * a / 255);
                bgra[i + 1] = (byte)(bgra[i + 1] * a / 255);
                bgra[i + 2] = (byte)(bgra[i + 2] * a / 255);
            }
            return bgra;
        }

        private static Brush BrushOf(string hex)
        {
            try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
            catch (Exception) { return Brushes.Red; }
        }

        private void DrawAois()
        {
            _aoiCanvas.Children.Clear();
            if (_showAoi.IsChecked != true) return;
            double w = _figure.Width, h = _figure.Height;
            foreach (var a in _aois)
            {
                Shape s = a.IsCircle ? new Ellipse() : new Rectangle();
                s.Width = Math.Max(1, a.Width * w);
                s.Height = Math.Max(1, a.Height * h);
                s.Stroke = BrushOf(a.ColorHex);
                s.StrokeThickness = 3;
                s.IsHitTestVisible = false;
                Canvas.SetLeft(s, a.X * w);
                Canvas.SetTop(s, a.Y * h);
                _aoiCanvas.Children.Add(s);
                var label = new TextBlock { Text = a.Name, Foreground = BrushOf(a.ColorHex), FontSize = 20, FontWeight = FontWeights.Bold, IsHitTestVisible = false, Background = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)) };
                Canvas.SetLeft(label, a.X * w + 4);
                Canvas.SetTop(label, a.Y * h + 2);
                _aoiCanvas.Children.Add(label);
            }
        }

        // ---- AOI を手で描く ----

        private bool Drawing => _rectTool.IsChecked == true || _circleTool.IsChecked == true;

        private void AoiMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!Drawing) return;
            _dragStart = e.GetPosition(_aoiCanvas);
            _dragShape = _circleTool.IsChecked == true ? new Ellipse() : new Rectangle();
            _dragShape.Stroke = Brushes.White;
            _dragShape.StrokeThickness = 2;
            _dragShape.StrokeDashArray = new DoubleCollection { 4, 3 };
            _dragShape.IsHitTestVisible = false;
            _aoiCanvas.Children.Add(_dragShape);
            _aoiCanvas.CaptureMouse();
        }

        private void AoiMouseMove(object sender, MouseEventArgs e)
        {
            if (_dragStart is not Point s || _dragShape == null) return;
            var p = e.GetPosition(_aoiCanvas);
            Canvas.SetLeft(_dragShape, Math.Min(s.X, p.X));
            Canvas.SetTop(_dragShape, Math.Min(s.Y, p.Y));
            _dragShape.Width = Math.Abs(p.X - s.X);
            _dragShape.Height = Math.Abs(p.Y - s.Y);
        }

        private void AoiMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_dragStart is not Point s) return;
            _aoiCanvas.ReleaseMouseCapture();
            var p = e.GetPosition(_aoiCanvas);
            double w = _figure.Width, h = _figure.Height;
            double x0 = Math.Clamp(Math.Min(s.X, p.X) / w, 0, 1), y0 = Math.Clamp(Math.Min(s.Y, p.Y) / h, 0, 1);
            double x1 = Math.Clamp(Math.Max(s.X, p.X) / w, 0, 1), y1 = Math.Clamp(Math.Max(s.Y, p.Y) / h, 0, 1);
            bool circle = _circleTool.IsChecked == true;
            _dragStart = null;
            _dragShape = null;
            _rectTool.IsChecked = false;
            _circleTool.IsChecked = false;
            if (x1 - x0 >= 0.01 && y1 - y0 >= 0.01)
            {
                int id = _aois.Count == 0 ? 1 : _aois.Max(a => a.Id) + 1;
                _aois.Add(new AoiItem
                {
                    Id = id, Name = $"AOI {id}", IsCircle = circle, X = x0, Y = y0, Width = x1 - x0, Height = y1 - y0,
                    ColorHex = GazeAnalysis.Palette[(id - 1) % GazeAnalysis.Palette.Length],
                });
                Step = 2;
            }
            RefreshFigure();
            RefreshNumbers();
        }

        private void SaveAois()
        {
            if (_aois.Count == 0) { _status.Text = "保存する AOI がありません。"; return; }
            var dlg = new SaveFileDialog { Title = "AOI を保存", Filter = "AOI セット (*.aoi.json)|*.aoi.json|JSON|*.json", FileName = "AOI.aoi.json" };
            if (AppSettingsStore.Current.LastAoiFolder is string f && Directory.Exists(f)) dlg.InitialDirectory = f;
            if (dlg.ShowDialog(Main) != true) return;
            try
            {
                AoiPersistence.Save(dlg.FileName, _aois);
                AppSettingsStore.Current.LastAoiFolder = System.IO.Path.GetDirectoryName(dlg.FileName);
                AppSettingsStore.Save();
                _status.Text = "AOI を保存しました: " + dlg.FileName;
            }
            catch (Exception ex) { _status.Text = "保存できませんでした: " + ex.Message; }
        }

        private void LoadAois()
        {
            var dlg = new OpenFileDialog { Title = "AOI を読み込む", Filter = "AOI セット (*.json)|*.json|すべてのファイル|*.*" };
            if (AppSettingsStore.Current.LastAoiFolder is string f && Directory.Exists(f)) dlg.InitialDirectory = f;
            if (dlg.ShowDialog(Main) != true) return;
            try
            {
                var loaded = AoiPersistence.Load(dlg.FileName);
                _aois.Clear();
                _aois.AddRange(loaded);
                AppSettingsStore.Current.LastAoiFolder = System.IO.Path.GetDirectoryName(dlg.FileName);
                AppSettingsStore.Save();
                _status.Text = $"AOI を {loaded.Count} 個読み込みました。";
                Step = 2;
            }
            catch (Exception ex) { _status.Text = "読み込めませんでした: " + ex.Message; }
            RefreshFigure();
            RefreshNumbers();
        }

        private void SaveFigure()
        {
            if (_info == null) { _status.Text = "先に計測を選んでください。"; return; }
            var dlg = new SaveFileDialog
            {
                Title = "図を画像で保存", Filter = "PNG 画像 (*.png)|*.png",
                FileName = $"{_info.StartedAt:yyyyMMdd_HHmmss}_{_info.KindLabel}_図.png".Replace(' ', '_'),
                InitialDirectory = System.IO.Path.GetDirectoryName(_info.InfoPath),
            };
            if (dlg.ShowDialog(Main) != true) return;
            try
            {
                const double scale = 2;
                var rtb = new RenderTargetBitmap((int)(_figure.Width * scale), (int)(_figure.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                // 画面の拡大縮小に左右されないよう、図だけを元の大きさで描き直してから写す
                var size = new Size(_figure.Width, _figure.Height);
                _figure.Measure(size);
                _figure.Arrange(new Rect(size));
                rtb.Render(_figure);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using (var fs = File.Create(dlg.FileName)) enc.Save(fs);
                _status.Text = "図を保存しました: " + dlg.FileName;
            }
            catch (Exception ex) { _status.Text = "保存できませんでした: " + ex.Message; }
            finally { _figure.InvalidateMeasure(); }
        }

        // ---- タイムライン ----

        private void RefreshTimeline()
        {
            _timeline.Children.Clear();
            if (_data == null || _data.Points.Count < 2 || _aois.Count == 0) return;
            double width = _timeline.ActualWidth;
            if (width <= 0) return;
            double t0 = _data.Points[0].TimeSec, t1 = _data.Points[^1].TimeSec;
            double span = Math.Max(1e-6, t1 - t0);
            const double labelW = 110;
            double lane = Math.Max(14, Math.Min(26, (_timeline.Height - 18) / _aois.Count));
            var segments = GazeAnalysis.Timeline(_data, _aois, _aspect);
            for (int k = 0; k < _aois.Count; k++)
            {
                var a = _aois[k];
                double y = k * lane + 2;
                var name = new TextBlock { Text = a.Name, Foreground = BrushOf(a.ColorHex), FontSize = 13, Width = labelW - 6, TextTrimming = TextTrimming.CharacterEllipsis };
                Canvas.SetLeft(name, 4);
                Canvas.SetTop(name, y);
                _timeline.Children.Add(name);
                foreach (var s in segments.Where(s => s.AoiId == a.Id))
                {
                    double x0 = labelW + (s.StartTime - t0) / span * (width - labelW - 6);
                    double x1 = labelW + (s.EndTime - t0) / span * (width - labelW - 6);
                    var r = new Rectangle { Width = Math.Max(1, x1 - x0), Height = lane - 4, Fill = BrushOf(a.ColorHex) };
                    Canvas.SetLeft(r, x0);
                    Canvas.SetTop(r, y + 1);
                    _timeline.Children.Add(r);
                }
            }
            var axis = new TextBlock { Text = $"0 秒 〜 {span:0} 秒", Foreground = Ui.DimBrush, FontSize = 12 };
            Canvas.SetLeft(axis, labelW);
            Canvas.SetTop(axis, _timeline.Height - 16);
            _timeline.Children.Add(axis);
        }

        // ================= 数字 =================

        private List<AoiResult> CurrentAoiResults() =>
            _data == null ? new List<AoiResult>() : GazeAnalysis.AoiResults(_data, _aois, _aspect);

        private void RefreshNumbers()
        {
            bool detail = _detail.IsChecked == true;
            var ci = CultureInfo.InvariantCulture;
            if (_info?.SotaLookingRatio is double look && _data == null)
                _stats.Text = $"Sota を見ていた割合: {look:P0}\n計測時間: {_info.ActualSec:0} 秒";
            else if (_data == null)
                _stats.Text = "計測を選ぶと出ます。";
            else
            {
                var s = GazeAnalysis.Stats(_data);
                var lines = new List<string>
                {
                    $"有効な点の数: {s.ValidPoints}(全 {s.TotalRows} 行の {(s.TotalRows > 0 ? (double)s.ValidPoints / s.TotalRows : 0):P0})",
                    $"平均の位置: 横 {s.MeanX.ToString("0.000", ci)} / 縦 {s.MeanY.ToString("0.000", ci)}(画面の左上 0、右下 1)",
                };
                if (detail)
                {
                    lines.Add($"分散: 横 {s.VarX.ToString("0.000000", ci)} / 縦 {s.VarY.ToString("0.000000", ci)}");
                    lines.Add($"標準偏差: 横 {s.SdX.ToString("0.0000", ci)} / 縦 {s.SdY.ToString("0.0000", ci)}");
                    lines.Add($"共分散(横・縦): {s.Cov.ToString("0.000000", ci)}");
                    lines.Add($"計測の長さ: {s.DurationSec:0.0} 秒 / 点の間隔(中央値): {_data.MedianIntervalSec * 1000:0} ms");
                }
                _stats.Text = string.Join("\n", lines);
            }

            _aoiRows.Children.Clear();
            var results = CurrentAoiResults();
            if (_aois.Count == 0)
                _aoiRows.Children.Add(Ui.Text("まだ AOI がありません。図の上の「□ 四角を描く」「○ 円を描く」を押してから、図の上をドラッグしてください。", 16, Ui.DimBrush));
            foreach (var a in _aois)
            {
                var res = results.FirstOrDefault(r => r.Aoi.Id == a.Id);
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
                var del = new Button { Content = "✕", Width = 36, Height = 34, FontSize = 16, Margin = new Thickness(6, 0, 0, 0), Cursor = Cursors.Hand };
                var item = a;
                del.Click += (_, _) => { _aois.Remove(item); RefreshFigure(); RefreshNumbers(); };
                DockPanel.SetDock(del, Dock.Right);
                row.Children.Add(del);
                var swatch = new Border { Width = 16, Height = 16, Background = BrushOf(a.ColorHex), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(swatch, Dock.Left);
                row.Children.Add(swatch);
                var name = new TextBox { Text = a.Name, Width = 130, FontSize = 16 };
                name.LostFocus += (_, _) =>
                {
                    string n = name.Text.Trim();
                    if (n.Length > 0 && n != item.Name) { item.Name = n; RefreshFigure(); RefreshNumbers(); }
                };
                DockPanel.SetDock(name, Dock.Left);
                row.Children.Add(name);
                row.Children.Add(new TextBlock
                {
                    Text = res != null ? $"  {res.DwellSec:0.0} 秒 / {res.Rate:P0}" : "  —",
                    Foreground = Brushes.White, FontSize = 18, VerticalAlignment = VerticalAlignment.Center,
                });
                _aoiRows.Children.Add(row);
            }
            if (_aois.Count > 0)
                _aoiRows.Children.Add(Ui.Text("滞在時間 = 視線の点が AOI の中にあった時間 / 滞在率 = 有効な点のうち AOI の中にあった割合", 14, Ui.DimBrush));
            RefreshCompare(results);
        }

        // ================= 保存・比べる =================

        /// <summary>結果を書く患者 ID(計測の情報にあればその ID、無ければいまの患者)。</summary>
        private string? BookPatient() =>
            _info != null && !string.IsNullOrWhiteSpace(_info.PatientId) && PatientStore.Validate(_info.PatientId) == null ? _info.PatientId : Main.PatientId;

        private static string AoiDwellHeader(string name) => $"「{name}」滞在時間(秒)";
        private static string AoiRateHeader(string name) => $"「{name}」滞在率(%)";

        private void SaveExcel()
        {
            if (_info == null || _data == null) { _status.Text = "先に、視線データのある計測を選んでください。"; return; }
            string? id = BookPatient();
            if (id == null) { _status.Text = "患者 ID が決まっていません。"; return; }
            var s = GazeAnalysis.Stats(_data);
            var cols = new List<GameSummary.Column>
            {
                new("計測日時", _info.StartedAt),
                new("種類", _info.KindLabel),
                new("分析日時", DateTime.Now),
                new("有効な点の数", (double)s.ValidPoints),
                new("全体の行の数", (double)s.TotalRows),
                new("平均X", Round(s.MeanX, 4)),
                new("平均Y", Round(s.MeanY, 4)),
                new("分散X", Round(s.VarX, 6)),
                new("分散Y", Round(s.VarY, 6)),
                new("標準偏差X", Round(s.SdX, 4)),
                new("標準偏差Y", Round(s.SdY, 4)),
                new("共分散XY", Round(s.Cov, 6)),
            };
            foreach (var r in CurrentAoiResults())
            {
                cols.Add(new(AoiDwellHeader(r.Aoi.Name), Round(r.DwellSec, 2)));
                cols.Add(new(AoiRateHeader(r.Aoi.Name), Round(r.Rate * 100, 1)));
            }
            cols.Add(new("視線データ", _info.GazePath));
            string? err = ResultBook.Append(id, AnalysisSheet, cols);
            _status.Text = err == null ? $"✅ 成績_{id}.xlsx の「{AnalysisSheet}」に保存しました。" : "⚠ " + err;
            _status.Foreground = err == null ? Ui.OkBrush : Ui.WarnBrush;
            if (err == null) Step = 2;
            RefreshCompare(CurrentAoiResults());
        }

        private static object? Round(double v, int digits) => double.IsFinite(v) ? Math.Round(v, digits) : null;

        /// <summary>同じ患者・同じ種類の、前に保存した分析(新しい順に最大 5 回)と、今の値を並べる。</summary>
        private void RefreshCompare(List<AoiResult> current)
        {
            if (_info == null) { _compare.Text = "計測を選ぶと出ます。"; return; }
            string? id = BookPatient();
            if (id == null) { _compare.Text = ""; return; }
            var rows = ResultBook.Read(id, AnalysisSheet)
                .Where(r => r.TryGetValue("種類", out var k) && k as string == _info.KindLabel)
                .Where(r => !(r.TryGetValue("計測日時", out var d) && d is DateTime dt && Math.Abs((dt - _info.StartedAt).TotalSeconds) < 1))
                .Where(r => r.TryGetValue("計測日時", out var d) && d is DateTime dt && dt < _info.StartedAt)
                .OrderByDescending(r => (DateTime)r["計測日時"]!)
                .Take(5)
                .ToList();
            if (rows.Count == 0) { _compare.Text = "前の計測の分析がまだありません(「Excel に保存」した分析と比べます)。"; return; }

            var sb = new System.Text.StringBuilder();
            var prev = rows[0];
            if (current.Count == 0)
            {
                sb.AppendLine("AOI を描く(または読み込む)と、滞在率の変化を出します。");
            }
            foreach (var r in current)
            {
                double now = r.Rate * 100;
                double? before = ResultBook.Number(prev, AoiRateHeader(r.Aoi.Name));
                sb.AppendLine(before is double b
                    ? $"「{r.Aoi.Name}」滞在率: 前回 {b:0.0}% → 今回 {now:0.0}%({(now - b >= 0 ? "+" : "")}{now - b:0.0})"
                    : $"「{r.Aoi.Name}」滞在率: 今回 {now:0.0}%(前回は同じ名前の AOI がありません)");
            }
            sb.AppendLine();
            sb.AppendLine("これまでの計測:");
            foreach (var row in rows)
            {
                string when = row["計測日時"] is DateTime dt ? dt.ToString("yyyy/MM/dd HH:mm") : "?";
                var parts = current.Select(c => ResultBook.Number(row, AoiRateHeader(c.Aoi.Name)) is double v ? $"{c.Aoi.Name} {v:0.0}%" : null)
                                   .Where(x => x != null);
                double? valid = ResultBook.Number(row, "有効な点の数"), total = ResultBook.Number(row, "全体の行の数");
                string validText = valid is double vv && total is double tt && tt > 0 ? $"有効な点 {vv / tt:P0}" : "";
                sb.AppendLine($"・{when}  {validText}  {string.Join("  ", parts)}");
            }
            _compare.Text = sb.ToString().TrimEnd();
        }

        /// <summary>
        /// <summary>患者に見せる AOI の呼び名。名前を付けていない「AOI 1」などは、専門の言葉を出さずに「囲んだ所」にする。</summary>
        private static string PatientAoiName(string name) =>
            System.Text.RegularExpressions.Regex.IsMatch(name.Trim(), @"^AOI\s*\d*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "囲んだ所" : $"「{name}」";

        /// 患者に見せる結果画面。AOI があれば最初の AOI を見ていた割合、無ければ画面を見ていた割合(視線が取れた割合)を大きく出し、
        /// 前回(保存した分析)からの変化を添える。
        /// </summary>
        private void ShowPatient()
        {
            if (_info == null) { _status.Text = "先に計測を選んでください。"; return; }
            string? id = BookPatient();
            var prev = id == null ? null : ResultBook.Read(id, AnalysisSheet)
                .Where(r => r.TryGetValue("種類", out var k) && k as string == _info.KindLabel)
                .Where(r => r.TryGetValue("計測日時", out var d) && d is DateTime dt && dt < _info.StartedAt.AddSeconds(-1))
                .OrderByDescending(r => (DateTime)r["計測日時"]!)
                .FirstOrDefault();
            if (_data == null && _info.SotaLookingRatio is double look)
            {
                PatientScreen.ShowResultOn(Main, "おつかれさまでした", $"Sota を見ていた割合\n{look * 100:0} %", null);
                return;
            }
            if (_data == null) return;
            var results = CurrentAoiResults();
            if (results.Count > 0)
            {
                var r = results[0];
                double now = r.Rate * 100;
                PatientScreen.ShowResultOn(Main, "おつかれさまでした", $"{PatientAoiName(r.Aoi.Name)}を見ていた割合\n{now:0} %",
                    PatientResultText.Change(now, ResultBook.Number(prev, AoiRateHeader(r.Aoi.Name)), true, " %"));
            }
            else
            {
                double now = _data.TotalRows > 0 ? 100.0 * _data.Points.Count / _data.TotalRows : 0;
                double? before = ResultBook.Number(prev, "有効な点の数") is double v && ResultBook.Number(prev, "全体の行の数") is double t && t > 0 ? 100 * v / t : null;
                PatientScreen.ShowResultOn(Main, "おつかれさまでした", $"画面を見ていた割合\n{now:0} %", PatientResultText.Change(now, before, true, " %"));
            }
        }
    }
}
