using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using GazeTrainingCore;

namespace EyeContact
{
    /// <summary>
    /// 視線で課題を操作しているときに、課題の表示領域の上に重ねる表示(4 課題共通)。
    /// TrainingInputController.UpdateMarker から毎フレーム呼ばれる。
    ///
    /// - 視線の位置: 中を塗らない細い輪(刺激を隠さない)と、中心の小さな点。的と取り違えないよう、
    ///   刺激(緑・青)・進み具合(水色)・選ばれた印(緑)・一時停止(橙)のどれにも使っていない桃色にする。
    /// - 選んでいる途中: 輪は消して中心の点だけにする(的に重ねない)。進み具合は的そのものの表示 1 つだけ
    ///   (記号の輪・カードと手の塗り)。持続性注意課題は刺激のまわりに弧を描く。
    /// - 見失ったとき: 0.3 秒続いたら(課題は GazePipeline が止める)、表示領域を暗くして、真ん中の札に
    ///   「一時停止中」と、することを出す。最後に見ていた位置には点線の輪を残す。
    /// </summary>
    internal sealed class GazeOverlay
    {
        private static readonly Brush CursorBrush = Frozen(Color.FromArgb(235, 0xFF, 0x6E, 0xC7));
        private static readonly Brush CursorShadow = Frozen(Color.FromArgb(150, 0, 0, 0));
        // 進み具合の色は 4 課題でそろえる(記号の輪・カードと手の塗りと同じ水色)。
        private static readonly Brush ArcBrush = Frozen(Color.FromRgb(0x4F, 0xC3, 0xF7));
        // 選ばれた印は白: 正解(緑)・不正解(赤)のどちらとも、持続性注意の緑の刺激とも紛れないように。
        private static readonly Brush FlashBrush = Frozen(Color.FromRgb(0xEC, 0xEF, 0xF1));
        private static readonly Brush FlashLabelBg = Frozen(Color.FromArgb(240, 0x26, 0x2A, 0x30));
        private static readonly Brush BannerBg = Frozen(Color.FromArgb(235, 0x2A, 0x2A, 0x2E));
        private static readonly Brush BannerBorder = Frozen(Color.FromRgb(0xFF, 0xB7, 0x4D));
        private static readonly Brush BannerText = Frozen(Color.FromRgb(0xF2, 0xF2, 0xF2));
        private static readonly Brush BannerSub = Frozen(Color.FromRgb(0xC8, 0xC8, 0xC8));
        private static readonly Brush DimBrush = Frozen(Color.FromArgb(150, 0, 0, 0));

        private const double LostShowSec = 0.3;
        private const double CursorSize = 40;
        private const double FlashSec = 0.9;

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double? _lostSince;
        private Point? _lastSeen;

        private Canvas? _host;
        private Ellipse? _ringShadow, _ring, _dot, _lastRing;
        private Path? _arc;
        private Border? _banner;
        private Rectangle? _dim;

        // 選ばれた直後の表示(白い輪と「✓ 選びました」)
        private Ellipse? _flashRing;
        private Rectangle? _flashBox, _flashBoxShadow;   // 神経衰弱: カードを外から囲む角丸の枠(白いカードの上では白い輪が見えないため)
        private Size _flashBoxSize;
        private bool _flashCardBottom;  // 神経衰弱: 札をめくれたカードの下の端の内側に出す(数字は真ん中なので隠さない。下のカードにもかからない)
        private Border? _flashLabel;
        private StackPanel? _flashLabelStack;
        private double? _flashStart;
        private Point _flashAt;
        private double _flashHalf;    // 選ばれた的の半分の大きさ(DIP)。輪と札を的の外に出すのに使う
        private bool _flashInside;    // 札を的の上に重ねて出す(記号抹消: 消した記号のますは空になり、上下の段とのすき間が札より狭いため)
        private bool _flashNoRing;    // 輪を出さない(じゃんけん: 選んだ手の枠を課題の画面が正誤の色で囲むので、輪と重ねない)
        private int? _lastSelCount;
        private object? _lastTask;
        private HashSet<int>? _lastDownCards;
        private HashSet<int>? _lastPresentCells;

        /// <summary>毎フレーム呼ぶ。gaze は表示領域の左上からの DIP(見失いは null)。</summary>
        public void Update(Canvas canvas, Point? gaze, object? task, bool showCursor)
        {
            EnsureBuilt(canvas);
            double now = _clock.Elapsed.TotalSeconds;

            if (gaze != null)
            {
                _lostSince = null;
                _lastSeen = gaze;
            }
            else
            {
                _lostSince ??= now;
            }
            bool lost = _lostSince != null && now - _lostSince.Value >= LostShowSec;

            // 視線の位置の輪と点。見つめている途中は輪を消し、点だけにする(的に重ねない)。
            double? frac = DwellFraction(task);
            bool dwelling = frac is double f0 && f0 > 0.02 && OnTarget(task);
            bool cursor = showCursor && gaze != null;
            // 選ばれた直後は、選ばれた的(めくれた数字・消した記号)を隠さないよう、的の上の輪と点を消す。
            bool flashing = _flashStart is double fs0 && now - fs0 < FlashSec;
            bool overFlash = flashing && gaze is Point gp && (gp - _flashAt).Length < _flashHalf + CursorSize;
            SetVisible(_ringShadow!, cursor && !dwelling && !overFlash);
            SetVisible(_ring!, cursor && !dwelling && !overFlash);
            SetVisible(_dot!, cursor && !overFlash);
            if (cursor)
            {
                Place(_ringShadow!, gaze!.Value, CursorSize + 2);
                Place(_ring!, gaze.Value, CursorSize);
                Place(_dot!, gaze.Value, 6);
            }

            // 持続性注意課題の「見ているかの輪」は TrainingView が刺激と一緒に描く(マウス・視線とも)。ここでは描かない。
            _arc!.Visibility = Visibility.Collapsed;

            UpdateFlash(canvas, task, now);

            // 見失ったとき: 暗くして、真ん中の札に出す(札には自分の背景があるので、下の絵と重なっても読める)。
            SetVisible(_dim!, lost);
            SetVisible(_banner!, lost);
            SetVisible(_lastRing!, lost && _lastSeen != null);
            if (lost)
            {
                _dim!.Width = canvas.ActualWidth;
                _dim.Height = canvas.ActualHeight;
                Canvas.SetLeft(_dim, 0);
                Canvas.SetTop(_dim, 0);
                _banner!.MaxWidth = Math.Min(Math.Max(canvas.ActualWidth - 40, 200), 780);
                _banner.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(_banner, Math.Max((canvas.ActualWidth - _banner.DesiredSize.Width) / 2, 10));
                Canvas.SetTop(_banner, Math.Max((canvas.ActualHeight - _banner.DesiredSize.Height) / 2, 10));
                if (_lastSeen != null) Place(_lastRing!, _lastSeen.Value, CursorSize);
            }
        }

        /// <summary>重ねた表示を隠す(マウスのとき・課題の外)。</summary>
        public void Hide()
        {
            foreach (var e in new UIElement?[] { _ringShadow, _ring, _dot, _arc, _banner, _lastRing, _dim, _flashRing, _flashBoxShadow, _flashBox, _flashLabel })
                if (e != null) e.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// 選ばれた直後に、選ばれた的のまわりに白い輪を出し、的の上(記号抹消は消したますの中)に「✓ 選びました」と 0.9 秒出す
        /// (見ているだけで選ばれたときに、何が選ばれたかが分かるように)。
        /// </summary>
        private void UpdateFlash(Canvas canvas, object? task, double now)
        {
            if (!ReferenceEquals(task, _lastTask)) { _lastTask = task; _lastSelCount = null; _lastDownCards = null; _lastPresentCells = null; }
            double w = canvas.ActualWidth, h = canvas.ActualHeight;
            Point? at = null;
            double half = 20;
            bool inside = false, noRing = false, card = false;
            Size box = default;
            switch (task)
            {
                case SustainedAttentionTask c:
                {
                    int n = c.Trials.Count(t => t.ResponseTimeSec.HasValue);
                    if (_lastSelCount is int m && n > m)
                    {
                        var t = c.Trials.Last(x => x.ResponseTimeSec.HasValue);
                        at = new Point(t.StimulusX * w, t.StimulusY * h);
                        half = t.SizeNorm * Math.Min(w, h) / 2;
                    }
                    _lastSelCount = n;
                    break;
                }
                case SymbolCancellationTask s:
                {
                    var present = s.Cells.Where(x => x.State == CancellationCellState.Present).Select(x => x.Index).ToHashSet();
                    // 記号の大きさは、上下の行の間の半分とみなす。
                    var rowsY = s.Cells.Select(x => x.CenterY).Distinct().OrderBy(y => y).Take(2).ToList();
                    half = rowsY.Count == 2 ? (rowsY[1] - rowsY[0]) * h / 2 : 20;
                    int n = s.FalseCancellationCount;
                    if (_lastPresentCells != null)
                    {
                        int gone = _lastPresentCells.FirstOrDefault(i => !present.Contains(i), -1);
                        if (gone >= 0) { at = new Point(s.Cells[gone].CenterX * w, s.Cells[gone].CenterY * h); inside = true; }
                        else if (_lastSelCount is int m && n > m && s.LastErrorCellIndex is int e)
                            at = new Point(s.Cells[e].CenterX * w, s.Cells[e].CenterY * h);
                    }
                    _lastPresentCells = present;
                    _lastSelCount = n;
                    break;
                }
                case MemoryMatchTask mm:
                {
                    var down = mm.Cards.Where(x => x.State == MemoryCardState.FaceDown).Select(x => x.Index).ToHashSet();
                    if (_lastDownCards != null)
                    {
                        int up = _lastDownCards.FirstOrDefault(i => !down.Contains(i), -1);
                        if (up >= 0)
                        {
                            var k = mm.Cards[up];
                            at = new Point((k.X + k.W / 2) * w, (k.Y + k.H / 2) * h);
                            half = k.H * h / 2;
                            card = true; noRing = true;
                            box = new Size(k.W * w + 12, k.H * h + 12);
                        }
                    }
                    _lastDownCards = down;
                    break;
                }
                case DelayedRpsTask r:
                {
                    int n = r.AnsweredCount;
                    if (_lastSelCount is int m && n > m)
                    {
                        var hand = r.Trials.LastOrDefault(x => x.ResponseHand.HasValue)?.ResponseHand;
                        var z = r.Zones.FirstOrDefault(x => x.Hand == hand);
                        if (z != null) { at = new Point((z.X + z.W / 2) * w, (z.Y + z.H / 2) * h); half = z.H * h / 2; noRing = true; }
                    }
                    _lastSelCount = n;
                    break;
                }
            }
            if (at != null) { _flashStart = now; _flashAt = at.Value; _flashHalf = Math.Max(half, 8); _flashInside = inside; _flashNoRing = noRing; _flashCardBottom = card; _flashBoxSize = box; }

            bool on = _flashStart is double fs && now - fs < FlashSec;
            SetVisible(_flashRing!, on && !_flashNoRing);
            SetVisible(_flashLabel!, on);
            SetVisible(_flashBox!, on && _flashCardBottom);
            SetVisible(_flashBoxShadow!, on && _flashCardBottom);
            if (!on) return;
            // 神経衰弱は札を 1 行にして、めくれたカードの下の端の内側に収める(数字は真ん中なので隠さない)。
            var wantOrient = _flashCardBottom ? Orientation.Horizontal : Orientation.Vertical;
            if (_flashLabelStack!.Orientation != wantOrient)
            {
                _flashLabelStack.Orientation = wantOrient;
                ((TextBlock)_flashLabelStack.Children[1]).Margin = _flashCardBottom ? new Thickness(10, 1, 0, 0) : new Thickness(0);
            }
            if (_flashCardBottom)
            {
                foreach (var b in new[] { _flashBoxShadow!, _flashBox! })
                {
                    b.Width = _flashBoxSize.Width;
                    b.Height = _flashBoxSize.Height;
                    Canvas.SetLeft(b, _flashAt.X - _flashBoxSize.Width / 2);
                    Canvas.SetTop(b, _flashAt.Y - _flashBoxSize.Height / 2);
                }
            }
            double k01 = (now - _flashStart!.Value) / FlashSec;
            // 輪は的の外側から少しだけ広げる(的にも、となりの的にも重ねない)。
            double r0 = 2 * _flashHalf + 14;
            Place(_flashRing!, _flashAt, r0 + 16 * k01);
            _flashRing!.Opacity = 1 - 0.7 * k01;
            _flashLabel!.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double lx = Math.Clamp(_flashAt.X - _flashLabel.DesiredSize.Width / 2, 4, Math.Max(w - _flashLabel.DesiredSize.Width - 4, 4));
            // 札は的の上(入らなければ下)の、的に重ならない所に出す。
            double gap = _flashHalf + 10;
            double ly = _flashAt.Y - gap - _flashLabel.DesiredSize.Height;
            if (ly < 4) ly = _flashAt.Y + gap;
            if (_flashInside) ly = _flashAt.Y - _flashLabel.DesiredSize.Height / 2;
            if (_flashCardBottom) ly = _flashAt.Y + _flashHalf - _flashLabel.DesiredSize.Height - 5;
            Canvas.SetLeft(_flashLabel, lx);
            Canvas.SetTop(_flashLabel, ly);
        }

        /// <summary>いま視線が的の上にあるか(累積注視で、外れても貯まりが残っているときは false)。</summary>
        public static bool OnTarget(object? task) => task switch
        {
            SustainedAttentionTask c => c.IsOnDwellTarget || !c.GazeCumulativeDwell,
            SymbolCancellationTask s => s.IsOnDwellTarget,
            MemoryMatchTask m => m.IsOnDwellTarget,
            DelayedRpsTask r => r.IsOnDwellTarget,
            _ => true,
        };

        public static double? DwellFraction(object? task) => task switch
        {
            SustainedAttentionTask c => c.CurrentDwellFraction,
            SymbolCancellationTask s => s.CurrentDwellFraction,
            MemoryMatchTask m => m.CurrentDwellFraction,
            DelayedRpsTask r => r.CurrentDwellFraction,
            _ => null,
        };

        // ---------------- 内部 ----------------

        private void EnsureBuilt(Canvas canvas)
        {
            if (_ring == null)
            {
                _ringShadow = new Ellipse { Stroke = CursorShadow, StrokeThickness = 6.5, Fill = Brushes.Transparent, IsHitTestVisible = false };
                _ring = new Ellipse { Stroke = CursorBrush, StrokeThickness = 3.5, Fill = Brushes.Transparent, IsHitTestVisible = false };
                _flashRing = new Ellipse { Stroke = FlashBrush, StrokeThickness = 4, Fill = Brushes.Transparent, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
                _flashBoxShadow = new Rectangle { Stroke = CursorShadow, StrokeThickness = 7, RadiusX = 12, RadiusY = 12, Fill = Brushes.Transparent,
                                                  IsHitTestVisible = false, Visibility = Visibility.Collapsed };
                _flashBox = new Rectangle { Stroke = FlashBrush, StrokeThickness = 3.5, RadiusX = 12, RadiusY = 12, Fill = Brushes.Transparent,
                                            IsHitTestVisible = false, Visibility = Visibility.Collapsed };
                _flashLabel = new Border
                {
                    Background = FlashLabelBg, BorderBrush = FlashBrush, BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 2, 8, 3), IsHitTestVisible = false, Visibility = Visibility.Collapsed,
                    Child = _flashLabelStack = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Text = "✓ 選びました", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = BannerText,
                                            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                            new TextBlock { Text = "ちがっても続けてOK", FontSize = 12, Foreground = BannerSub,
                                            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                                            Margin = new Thickness(0) },
                        },
                    },
                };
                _dot = new Ellipse { Fill = CursorBrush, Stroke = CursorShadow, StrokeThickness = 1, IsHitTestVisible = false };
                _arc = new Path
                {
                    Stroke = ArcBrush, StrokeThickness = 5, IsHitTestVisible = false,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                };
                _lastRing = new Ellipse
                {
                    Stroke = BannerBorder, StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 3, 3 },
                    Opacity = 0.7, IsHitTestVisible = false,
                };
                _dim = new Rectangle { Fill = DimBrush, IsHitTestVisible = false };
                _banner = new Border
                {
                    Background = BannerBg, BorderBrush = BannerBorder, BorderThickness = new Thickness(2),
                    CornerRadius = new CornerRadius(12), Padding = new Thickness(24, 14, 24, 14), IsHitTestVisible = false,
                    Child = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Text = "⏸ 一時停止中", FontSize = 30, FontWeight = FontWeights.Bold, Foreground = BannerText,
                                            HorizontalAlignment = HorizontalAlignment.Center },
                            new TextBlock
                            {
                                Text = "視線が届いていません。画面を見ると、続きから始まります。",
                                FontSize = 20, Foreground = BannerText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
                                TextAlignment = TextAlignment.Center,
                            },
                            new TextBlock
                            {
                                Text = "顔は画面の正面、50〜90 cm に。点線の輪が、最後に見ていた所です。",
                                FontSize = 17, Foreground = BannerSub, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
                                TextAlignment = TextAlignment.Center,
                            },
                        },
                    },
                };
            }
            if (!ReferenceEquals(_host, canvas) || !canvas.Children.Contains(_ring))
            {
                foreach (var e in new UIElement[] { _dim!, _lastRing!, _ringShadow!, _ring!, _dot!, _arc!, _flashRing!, _flashBoxShadow!, _flashBox!, _flashLabel!, _banner! })
                {
                    (VisualTreeHelper.GetParent(e) as Panel)?.Children.Remove(e);
                    canvas.Children.Add(e);
                    Panel.SetZIndex(e, 10000);
                }
                _host = canvas;
            }
        }

        private static void Place(FrameworkElement e, Point c, double size)
        {
            e.Width = size;
            e.Height = size;
            Canvas.SetLeft(e, c.X - size / 2);
            Canvas.SetTop(e, c.Y - size / 2);
        }

        private static void SetVisible(UIElement e, bool v)
        {
            var want = v ? Visibility.Visible : Visibility.Collapsed;
            if (e.Visibility != want) e.Visibility = want;
        }

        internal static Geometry BuildArc(double cx, double cy, double r, double fraction)
        {
            fraction = Math.Clamp(fraction, 0, 1);
            if (fraction >= 0.999) return new EllipseGeometry(new Point(cx, cy), r, r);
            double a0 = -Math.PI / 2, a1 = a0 + 2 * Math.PI * fraction;
            var fig = new PathFigure { StartPoint = new Point(cx + r * Math.Cos(a0), cy + r * Math.Sin(a0)), IsClosed = false };
            fig.Segments.Add(new ArcSegment
            {
                Point = new Point(cx + r * Math.Cos(a1), cy + r * Math.Sin(a1)),
                Size = new Size(r, r), IsLargeArc = fraction > 0.5, SweepDirection = SweepDirection.Clockwise,
            });
            var g = new PathGeometry();
            g.Figures.Add(fig);
            g.Freeze();
            return g;
        }

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
