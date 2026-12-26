namespace Glide.Core;

/// Screen coordinates throughout Glide for Windows are physical pixels of the virtual desktop: origin at the
/// top-left of the primary monitor, y grows downward (monitors to the left or above have negative values).
/// The app is per-monitor DPI aware, so UI Automation, SendInput and screen capture all agree on this space.
public readonly record struct PointD(double X, double Y);

public readonly record struct SizeD(double Width, double Height);

public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    public double MinX => X;
    public double MinY => Y;
    public double MaxX => X + Width;
    public double MaxY => Y + Height;
    public double MidX => X + Width / 2;
    public double MidY => Y + Height / 2;
    public PointD Center => new(MidX, MidY);
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public bool Contains(PointD p) => p.X >= MinX && p.X < MaxX && p.Y >= MinY && p.Y < MaxY;
    public bool Contains(RectD r) => r.MinX >= MinX && r.MinY >= MinY && r.MaxX <= MaxX && r.MaxY <= MaxY;
    public bool Intersects(RectD r) => r.MinX < MaxX && r.MaxX > MinX && r.MinY < MaxY && r.MaxY > MinY;
    public RectD Inflate(double d) => new(X - d, Y - d, Width + 2 * d, Height + 2 * d);
    public RectD Intersection(RectD r)
    {
        double x = Math.Max(MinX, r.MinX), y = Math.Max(MinY, r.MinY);
        double w = Math.Min(MaxX, r.MaxX) - x, h = Math.Min(MaxY, r.MaxY) - y;
        return w <= 0 || h <= 0 ? default : new RectD(x, y, w, h);
    }
}

/// What a `Canvas` covers: the whole display, or only the front window (see WindowCrop).
public enum CanvasRegion { Display, FrontWindow }

/// The coordinate space the model works in: one display (or window) scaled to a fixed-size "canvas".
/// Screenshots are rendered at exactly the canvas size and element positions are in canvas pixels.
public sealed record Canvas(RectD DisplayFrame, SizeD Size, CanvasRegion Region = CanvasRegion.Display)
{
    public static readonly Canvas Unknown = new(new RectD(0, 0, 1440, 900), new SizeD(1280, 800));

    public static double Round(double v) => Math.Round(v, MidpointRounding.AwayFromZero);

    /// A canvas `maxWidth` pixels wide (never upscaled) with the display's aspect ratio.
    public static Canvas FittingWidth(RectD display, int maxWidth)
    {
        double width = Math.Max(1, Math.Min(maxWidth, Round(display.Width)));
        double scale = display.Width > 0 ? width / display.Width : 1;
        return new Canvas(display, new SizeD(width, Math.Max(1, Round(display.Height * scale))));
    }

    /// A canvas whose longer edge is at most `maxLongEdge` pixels (never upscaled).
    public static Canvas Fitting(RectD display, int maxLongEdge)
    {
        if (display.Height <= display.Width || display.Height <= 0) return FittingWidth(display, maxLongEdge);
        double height = Math.Max(1, Math.Min(maxLongEdge, Round(display.Height)));
        return FittingWidth(display, (int)Math.Max(1, Round(display.Width * height / display.Height)));
    }

    /// Canvas pixels per screen pixel.
    public double Scale => DisplayFrame.Width > 0 ? Size.Width / DisplayFrame.Width : 1;
    public PointD ToCanvas(PointD p) => new((p.X - DisplayFrame.MinX) * Scale, (p.Y - DisplayFrame.MinY) * Scale);
    public PointD ToScreen(PointD p) => new(DisplayFrame.MinX + p.X / Scale, DisplayFrame.MinY + p.Y / Scale);
    public RectD ToCanvas(RectD r)
    {
        var o = ToCanvas(new PointD(r.X, r.Y));
        return new RectD(o.X, o.Y, r.Width * Scale, r.Height * Scale);
    }
    public RectD ToScreen(RectD r)
    {
        var o = ToScreen(new PointD(r.X, r.Y));
        return new RectD(o.X, o.Y, r.Width / Scale, r.Height / Scale);
    }
    /// True if a canvas point lies inside the canvas (inclusive edges, small tolerance).
    public bool ContainsCanvasPoint(PointD p) => p.X >= -1 && p.Y >= -1 && p.X <= Size.Width + 1 && p.Y <= Size.Height + 1;
}
