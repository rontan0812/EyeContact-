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
            _video.MediaFailed += (_, e) => VideoFailed?.Invoke(e.ErrorException?.Message ?? "理由が分かりません");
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

        /// <summary>動画を出す用意をする(Source を入れるだけ)。<see cref="PlayVideo"/> で再生する。
        /// 3・2・1 の間は黒い幕で隠れるので、前もって最初の絵を出しておく必要はない
        /// (前もって Play/Pause すると、再生が始まらないことがあった)。</summary>
        public void LoadVideo(string path)
        {
            _video.Source = new Uri(path);
            // 別のモニタ(別の GPU につながったモニタ)に出すと、WPF の動画が最初の絵で止まることがある。
            // 動画を出す窓だけ、GPU を使わずに描く(動画 1 本なら十分な速さで動く)。
            if (new WindowInteropHelper(this).Handle != IntPtr.Zero) UseSoftwareRendering();
            else SourceInitialized += (_, _) => UseSoftwareRendering();
        }

        private void UseSoftwareRendering()
        {
            try
            {
                if (PresentationSource.FromVisual(this) is HwndSource src && src.CompositionTarget is HwndTarget t)
                    t.RenderMode = RenderMode.SoftwareOnly;
            }
            catch (Exception) { }
        }

        /// <summary>動画を再生できなかった(形式に対応していないなど)。理由の文を渡す。</summary>
        public event Action<string>? VideoFailed;

        public void PlayVideo()
        {
            if (_video.Source == null) return;
            try { _video.Play(); }
            catch (Exception ex) { VideoFailed?.Invoke(ex.Message); return; }
            _ = WatchPlaybackAsync();
        }

        /// <summary>再生が進んでいるか確かめる。進んでいなければ 1 回だけかけ直し、それでも進まなければ知らせる。</summary>
        private async Task WatchPlaybackAsync()
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                TimeSpan before = _video.Position;
                await Task.Delay(1500);
                if (!IsVisible || _video.Source == null) return;
                if (_video.Position > before + TimeSpan.FromMilliseconds(300)) return;   // 進んでいる
                if (_video.NaturalDuration.HasTimeSpan && _video.Position >= _video.NaturalDuration.TimeSpan - TimeSpan.FromMilliseconds(500)) return;   // 終わった
                if (attempt == 0)
                {
                    try { _video.Stop(); _video.Play(); } catch (Exception) { }
                }
            }
            VideoFailed?.Invoke("再生が始まりませんでした(最初の絵で止まっています)。");
        }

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
