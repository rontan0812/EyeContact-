using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace EyeContact
{
    /// <summary>
    /// 始める前の「3・2・1」。黒い画面に大きく数字を出し、1 つごとに短い音、最後に始まりの音を鳴らす
    /// (試用で「突然始まると驚く」と指摘されたため。計測とトレーニングで同じ物を使う)。
    /// 渡した Grid の上に、いちばん前に重ねて出し、数え終わったら外す。
    /// </summary>
    public static class Countdown
    {
        /// <summary>数える秒数。</summary>
        public const int Seconds = 3;

        /// <summary>
        /// host の上で数える。tick は数字が変わるたびに呼ぶ(操作の画面にも同じ数字を出すため。0 は「はじめ」)。
        /// cancel が true を返したら途中でやめて false を返す。
        /// </summary>
        public static async Task<bool> RunAsync(Grid host, Action<int>? tick = null, Func<bool>? cancel = null)
        {
            var number = new TextBlock
            {
                FontSize = 220, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            var overlay = new Grid { Background = Brushes.Black, Children = { new Viewbox { Child = number, Margin = new Thickness(80) } } };
            if (host.RowDefinitions.Count > 0) Grid.SetRowSpan(overlay, host.RowDefinitions.Count);
            if (host.ColumnDefinitions.Count > 0) Grid.SetColumnSpan(overlay, host.ColumnDefinitions.Count);
            Panel.SetZIndex(overlay, 10000);
            host.Children.Add(overlay);
            try
            {
                for (int n = Seconds; n >= 1; n--)
                {
                    if (cancel?.Invoke() == true) return false;
                    number.Text = n.ToString();
                    tick?.Invoke(n);
                    Chime.Tick();
                    await Task.Delay(1000);
                }
                if (cancel?.Invoke() == true) return false;
                tick?.Invoke(0);
                Chime.Start();
                return true;
            }
            finally
            {
                host.Children.Remove(overlay);
            }
        }
    }
}
