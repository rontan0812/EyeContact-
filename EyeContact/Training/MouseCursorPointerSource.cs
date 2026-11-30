using System.Windows;
using System.Windows.Input;
using GazeTrainingCore;

namespace EyeContact
{
    /// <summary>
    /// IPointerSourceのマウス実装。マウスカーソル位置を指定要素(通常は課題を表示するCanvas)の
    /// 大きさで正規化して返す。据え置き型アイトラッカー導入後は、この実装を視線版に差し替えるだけで
    /// SustainedAttentionTask側のコードは一切変更不要(入力抽象化の目的そのもの)。
    /// </summary>
    public class MouseCursorPointerSource : IPointerSource
    {
        private readonly FrameworkElement _relativeTo;

        public MouseCursorPointerSource(FrameworkElement relativeTo)
        {
            _relativeTo = relativeTo;
        }

        public (double X, double Y)? GetCurrent()
        {
            if (_relativeTo.ActualWidth <= 0 || _relativeTo.ActualHeight <= 0) return null;

            Point p = Mouse.GetPosition(_relativeTo);
            double x = p.X / _relativeTo.ActualWidth;
            double y = p.Y / _relativeTo.ActualHeight;

            // 表示領域外(ウィンドウ端の外にカーソルがある等)は視線ロストと同様に扱いnullを返す。
            if (x < 0 || x > 1 || y < 0 || y > 1) return null;

            return (x, y);
        }
    }
}
