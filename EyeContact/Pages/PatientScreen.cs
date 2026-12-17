using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace EyeContact
{
    /// <summary>
    /// 患者さんの画面(Eye Tracker 5 のモニタに最大化して出す黒い窓)。
    /// 計測の「3・2・1」・画像や動画の刺激・患者に見せる結果画面に使う。
    /// Esc キーで <see cref="StopRequested"/>(計測中なら止める)、結果画面のときは押す・Esc で閉じる。
    /// </summary>
    public sealed class PatientScreen : Window
    {
        private readonly Grid _root = new() { Background = Brushes.Black };
        private readonly Image _image = new() { Stretch = Stretch.Uniform };
        private readonly MediaElement _video = new() { Stretch = Stretch.Uniform, LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Stop };
        private bool _resultMode;

        /// <summary>計測中に Esc が押された(止めてよいか、操作の画面で決める)。</summary>
        public event Action? StopRequested;

        /// <param name="monitor">出すモニタ。null なら主の窓と同じモニタに最大化する。</param>
        public PatientScreen(TobiiEyetrackerAnalysis.Acquisition.ScreenMonitor? monitor, Window owner)
        {
            Owner = owner;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Background = Brushes.Black;
            ShowInTaskbar = false;
            Cursor = Cursors.None;
            Topmost = true;   // 較正などの手前に出る窓より前に出す(出し物が隠れないように)
            Title = "EyeContact(患者さんの画面)";
            _root.Children.Add(_image);
            _root.Children.Add(_video);
            Content = _root;
            if (monitor != null)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                SourceInitialized += (_, _) => ScreenMonitors.MoveMaximizedTo(this, monitor);
            }
            else
            {
                WindowStartupLocation = WindowStartupLocation.CenterOwner;
                WindowState = WindowState.Maximized;
            }
            KeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                if (_resultMode) Close();
                else StopRequested?.Invoke();
            };
            MouseLeftButtonUp += (_, _) => { if (_resultMode) Close(); };
            Closed += (_, _) => { try { _video.Stop(); _video.Close(); } catch (Exception) { } };
        }

        /// <summary>中身を黒にする。</summary>
        public void ShowBlack()
        {
            _image.Source = null;
            try { _video.Stop(); } catch (Exception) { }
            _video.Source = null;
        }

        /// <summary>画像を出す(縦横比を保って、画面いっぱいに)。読めなければ理由を返す。</summary>
        public string? ShowImage(string path)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                _image.Source = bmp;
                return null;
            }
            catch (Exception ex)
            {
                return "画像を読めませんでした: " + ex.Message;
            }
        }

        /// <summary>動画を用意する(最初の絵で止めておく)。<see cref="PlayVideo"/> で再生する。</summary>
        public void LoadVideo(string path)
        {
            _video.ScrubbingEnabled = true;
            _video.Source = new Uri(path);
            // 窓が出る前に Play/Pause しても効かないことがあるので、出てから最初の絵で止める
            if (_video.IsLoaded) ShowFirstFrame();
            else _video.Loaded += (_, _) => { if (!_playRequested) ShowFirstFrame(); else _video.Play(); };
        }

        private bool _playRequested;

        private void ShowFirstFrame()
        {
            try { _video.Play(); _video.Pause(); _video.Position = TimeSpan.Zero; } catch (Exception) { }
        }

        public void PlayVideo() { _playRequested = true; try { _video.Play(); } catch (Exception) { } }

        public void StopVideo() { try { _video.Pause(); } catch (Exception) { } }

        /// <summary>この画面で「3・2・1」と数える。tick は操作の画面にも同じ数字を出すため。</summary>
        public Task<bool> CountdownAsync(Action<int>? tick, Func<bool>? cancel) => Countdown.RunAsync(_root, tick, cancel);

        /// <summary>
        /// 患者に見せる結果画面にする。専門用語は使わず、大きな文字で 1〜2 個の数字と前回からの変化だけを出す。
        /// 押すか Esc で閉じる。
        /// </summary>
        public void ShowResult(string title, string main, string? change)
        {
            ShowBlack();
            _resultMode = true;
            Cursor = Cursors.Arrow;
            var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock { Text = title, FontSize = 64, FontWeight = FontWeights.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap });
            sp.Children.Add(new TextBlock { Text = main, FontSize = 104, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xE0, 0x82)), HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 40, 0, 0) });
            if (!string.IsNullOrWhiteSpace(change))
                sp.Children.Add(new TextBlock { Text = change, FontSize = 52, Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xE0, 0xA6)), HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 36, 0, 0) });
            var vb = new Viewbox { Child = sp, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(60) };
            _root.Children.Add(vb);
        }

        /// <summary>
        /// 患者さんの画面を出すモニタ。Eye Tracker 5 のモニタが分かっていて、操作の画面と違えばそこ。
        /// 同じ(モニタが 1 枚)なら null(操作の画面と同じモニタ)。
        /// </summary>
        public static TobiiEyetrackerAnalysis.Acquisition.ScreenMonitor? PatientMonitor(Window main, out bool sameAsMain)
        {
            var et5 = Et5Monitor.Current();
            var here = Et5Monitor.Of(main);
            sameAsMain = et5 == null || here == null || Et5Monitor.Same(et5, here);
            if (et5 != null && !sameAsMain) return et5;
            if (et5 == null)
            {
                // Eye Tracker 5 のモニタが分からないときは、操作の画面と違うモニタがあればそちら。
                try
                {
                    foreach (var m in ScreenMonitors.Enumerate())
                        if (here != null && !Et5Monitor.Same(m, here)) { sameAsMain = false; return m; }
                }
                catch (Exception) { }
            }
            return et5;
        }

        /// <summary>患者に見せる結果画面を出す(すぐ返る。閉じるのは患者さんの画面を押すか Esc)。</summary>
        public static void ShowResultOn(Window main, string title, string mainText, string? change)
        {
            var monitor = PatientMonitor(main, out _);
            var w = new PatientScreen(monitor, main);
            w.ShowResult(title, mainText, change);
            w.Show();
        }
    }
}
