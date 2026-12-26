using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Glide.App.Actuation;
using Glide.App.Native;
using Glide.Core;

namespace Glide.App.UI;

/// Everything Glide draws over your apps: the orange badge beside the pointer it moves, click ripples, and the
/// circles, arrows and notes that point things out. All of it lets the mouse through.
internal sealed class Overlay(Func<bool> hideFromCapture) : IOverlay
{
    private Window? badge;
    private readonly Dictionary<nint, (Window Window, System.Windows.Controls.Canvas Canvas, WindowTools.Display Display)> sheets = [];
    private readonly List<(FrameworkElement[] Parts, RectD Area, nint Sheet)> drawings = [];
    private DispatcherTimer? hover;
    private Window? remover;
    private int hovered = -1;
    private EventHandler? follow;

    // ---- The badge beside the pointer

    public bool Working
    {
        set
        {
            if (value && badge is null)
            {
                badge = Layer(34, 34, new Border
                {
                    Width = 22, Height = 22, CornerRadius = new(4, 11, 11, 11), Background = Theme.AccentFill, BorderBrush = Brushes.White, BorderThickness = new(2),
                    Effect = new DropShadowEffect { BlurRadius = 8, ShadowDepth = 1, Opacity = 0.35 },
                });
                badge.Show();
                follow = (_, _) => FollowPointer();
                CompositionTarget.Rendering += follow;
            }
            else if (!value && badge is not null)
            {
                CompositionTarget.Rendering -= follow;
                badge.Close();
                badge = null;
            }
        }
    }

    private PointD lastBadge;
    private void FollowPointer()
    {
        var p = WindowTools.Cursor;
        if (badge is null || p == lastBadge) return;
        lastBadge = p;
        Win32.SetWindowPos(Theme.Handle(badge), -1, (int)p.X + 14, (int)p.Y + 16, 0, 0, 0x0001 | 0x0010);
    }

    public void MoveAgentCursor(PointD to, double seconds) => Working = true;

    public void ClickRipple(PointD at)
    {
        if (Theme.ReduceMotion) return;
        var ring = new Ellipse { Stroke = Theme.AccentFill, StrokeThickness = 3, Width = 44, Height = 44, RenderTransformOrigin = new(0.5, 0.5), RenderTransform = new ScaleTransform(0.3, 0.3) };
        var w = Layer(52, 52, ring);
        w.Show();
        double half = 26 * WindowTools.DisplayAt(at).Scale;
        Win32.SetWindowPos(Theme.Handle(w), -1, (int)(at.X - half), (int)(at.Y - half), 0, 0, 0x0001 | 0x0010);
        var t = TimeSpan.FromMilliseconds(320);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ring.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, t) { EasingFunction = ease });
        ring.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, t) { EasingFunction = ease });
        var fade = new DoubleAnimation(1, 0, t);
        fade.Completed += (_, _) => w.Close();
        ring.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private Window Layer(double width, double height, UIElement content, bool clickThrough = true)
    {
        var w = new Window
        {
            Title = "Wlide drawing", WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false, ShowActivated = false, Topmost = true,
            ResizeMode = ResizeMode.NoResize, Width = width, Height = height, Left = -10000, Top = -10000, Content = content, Focusable = false, IsHitTestVisible = !clickThrough,
        };
        Theme.MakeAuxiliary(w, clickThrough, hideFromCapture());
        return w;
    }

    // ---- Drawings

    private (Window Window, System.Windows.Controls.Canvas Canvas, WindowTools.Display Display) Sheet(WindowTools.Display d)
    {
        if (sheets.TryGetValue(d.Handle, out var s)) return s;
        var canvas = new System.Windows.Controls.Canvas();
        // Placed by pixels, so WPF picks up that display's scale; the scale transform undoes any difference.
        var w = Layer(d.Bounds.Width / d.Scale, d.Bounds.Height / d.Scale, canvas);
        w.Show();
        Win32.SetWindowPos(Theme.Handle(w), -1, (int)d.Bounds.X, (int)d.Bounds.Y, (int)d.Bounds.Width, (int)d.Bounds.Height, 0x0010);
        return sheets[d.Handle] = (w, canvas, d);
    }

    public void Show(AnnotationKind kind, RectD? rect, IReadOnlyList<PointD> points, string? label, string? color)
    {
        var brush = Theme.B(color ?? "#F76B15");
        PointD anchor = rect?.Center ?? (points.Count > 0 ? points[0] : WindowTools.DisplayAt(WindowTools.Cursor).Work.Center);
        var (window, canvas, display) = Sheet(WindowTools.DisplayAt(anchor));
        double scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
        Point P(PointD p) => new((p.X - display.Bounds.X) / scale, (p.Y - display.Bounds.Y) / scale);
        Rect R(RectD r) => new(P(new(r.X, r.Y)), new Size(r.Width / scale, r.Height / scale));
        double W = display.Bounds.Width / scale, H = display.Bounds.Height / scale;
        var parts = new List<FrameworkElement>();
        var target = rect is { } t ? R(t) : Rect.Empty;
        Rect labelNear = target;

        void Add(FrameworkElement e, double x = 0, double y = 0) { System.Windows.Controls.Canvas.SetLeft(e, x); System.Windows.Controls.Canvas.SetTop(e, y); canvas.Children.Add(e); parts.Add(e); }
        Shape Stroke(Shape s) { s.Stroke = brush; s.StrokeThickness = 4; s.StrokeLineJoin = PenLineJoin.Round; s.StrokeStartLineCap = s.StrokeEndLineCap = PenLineCap.Round; s.Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 0, Opacity = 0.45 }; return s; }

        switch (kind)
        {
            case AnnotationKind.Circle when !target.IsEmpty:
                target.Inflate(Math.Max(10, target.Width * 0.12), Math.Max(10, target.Height * 0.25));
                Add(Stroke(new Ellipse { Width = target.Width, Height = target.Height }), target.X, target.Y);
                break;
            case AnnotationKind.Box when !target.IsEmpty:
                target.Inflate(6, 6);
                Add(Stroke(new Rectangle { Width = target.Width, Height = target.Height, RadiusX = 8, RadiusY = 8 }), target.X, target.Y);
                break;
            case AnnotationKind.Highlight when !target.IsEmpty:
                target.Inflate(3, 3);
                Add(new Rectangle { Width = target.Width, Height = target.Height, RadiusX = 6, RadiusY = 6, Fill = brush, Opacity = 0.32 }, target.X, target.Y);
                break;
            case AnnotationKind.Arrow when !target.IsEmpty:
            {
                // From the side with the most room, ending just short of the target.
                Point c = new(target.X + target.Width / 2, target.Y + target.Height / 2);
                var dir = new Vector(W / 2 - c.X, H / 2 - c.Y);
                if (dir.Length < 40) dir = new Vector(-1, 1);
                dir.Normalize();
                double reach = Math.Min(Math.Abs(dir.X) < 0.01 ? 1e9 : target.Width / 2 / Math.Abs(dir.X), Math.Abs(dir.Y) < 0.01 ? 1e9 : target.Height / 2 / Math.Abs(dir.Y)) + 8;
                Point tip = c + dir * reach, tail = tip + dir * 110;
                Vector Turn(double deg) { double a = deg * Math.PI / 180; return new(dir.X * Math.Cos(a) - dir.Y * Math.Sin(a), dir.X * Math.Sin(a) + dir.Y * Math.Cos(a)); }
                var g = new PathGeometry([new PathFigure(tail, [new LineSegment(tip, true)], false), new PathFigure(tip + Turn(32) * 24, [new LineSegment(tip, true), new LineSegment(tip + Turn(-32) * 24, true)], false)]);
                Add(Stroke(new Path { Data = g }));
                labelNear = new Rect(tail, new Size(1, 1));
                target = Rect.Union(target, new Rect(tip, tail));
                break;
            }
            case AnnotationKind.Path when points.Count > 1:
                Add(Stroke(new Polyline { Points = new PointCollection(points.Select(P)) }));
                target = new Rect(P(points[0]), new Size(1, 1));
                foreach (var p in points) target.Union(P(p));
                labelNear = target;
                break;
        }
        if (kind != AnnotationKind.Arrow && kind != AnnotationKind.Path) labelNear = target;

        if (!string.IsNullOrWhiteSpace(label))
        {
            var bubble = new Border
            {
                Background = Theme.B(Theme.Dark ? "#FF26272B" : "#FFFFFFFF"), BorderBrush = brush, BorderThickness = new(2), CornerRadius = new(10), Padding = new(12, 7, 12, 8), MaxWidth = 320,
                Child = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontFamily = Theme.Font, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Theme.Text },
                Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.3 },
            };
            bubble.Measure(new Size(320, 600));
            var s = bubble.DesiredSize;
            double x, y;
            if (labelNear.IsEmpty) (x, y) = ((W - s.Width) / 2, H * 0.3);
            else
            {
                x = labelNear.X + labelNear.Width / 2 - s.Width / 2;
                y = labelNear.Bottom + 10;
                if (y + s.Height > H - 50) y = labelNear.Top - s.Height - 10;
            }
            x = Math.Clamp(x, 8, Math.Max(8, W - s.Width - 8));
            y = Math.Clamp(y, 8, Math.Max(8, H - s.Height - 8));
            Add(bubble, x, y);
            target.Union(new Rect(x, y, s.Width, s.Height));
        }
        if (parts.Count == 0) return;
        if (!Theme.ReduceMotion) foreach (var e in parts) e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, e.Opacity, TimeSpan.FromMilliseconds(160)));
        drawings.Add(([.. parts], new RectD(display.Bounds.X + target.X * scale, display.Bounds.Y + target.Y * scale, target.Width * scale, target.Height * scale), display.Handle));
        StartHoverWatch();
    }

    public void ClearAnnotations()
    {
        drawings.Clear();
        foreach (var s in sheets.Values) s.Window.Close();
        sheets.Clear();
        hover?.Stop();
        CloseRemover();
    }

    // ---- The X that appears when you rest the pointer on a drawing

    private void StartHoverWatch()
    {
        if (hover is null)
        {
            hover = new() { Interval = TimeSpan.FromMilliseconds(120) };
            hover.Tick += (_, _) => WatchHover();
        }
        hover.Start();
    }

    private void WatchHover()
    {
        var p = WindowTools.Cursor;
        int over = drawings.FindLastIndex(d => d.Area.Inflate(10).Contains(p));
        // A running task owns the pointer: no button then.
        if (over == hovered || (over < 0 && remover?.IsMouseOver == true)) return;
        CloseRemover();
        if (over < 0 || badge is not null) return;
        hovered = over;
        var d = drawings[over];
        var button = new Border { Width = 24, Height = 24, CornerRadius = new(12), Background = Theme.B("#FF2B2C30"), BorderBrush = Brushes.White, BorderThickness = new(1.5), ToolTip = "Remove this drawing",
            Child = new TextBlock { Text = "\uE8BB", FontFamily = Theme.Icons, FontSize = 9, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
        button.MouseLeftButtonUp += (_, _) => Remove(over);
        remover = Layer(26, 26, button, clickThrough: false);
        remover.Show();
        double s = WindowTools.DisplayAt(d.Area.Center).Scale;
        Win32.SetWindowPos(Theme.Handle(remover), -1, (int)(d.Area.MaxX - 13 * s), (int)(d.Area.MinY - 13 * s), 0, 0, 0x0001 | 0x0010);
    }

    private void Remove(int i)
    {
        CloseRemover();
        if (i >= drawings.Count) return;
        if (sheets.TryGetValue(drawings[i].Sheet, out var s)) foreach (var e in drawings[i].Parts) s.Canvas.Children.Remove(e);
        drawings.RemoveAt(i);
        if (drawings.Count == 0) ClearAnnotations();
    }

    private void CloseRemover() { remover?.Close(); remover = null; hovered = -1; }
}
