namespace Glide.Core;

/// Smaller screenshots for a task inside one window: the canvas is cropped to the front window.
///
/// The cropped canvas keeps the display canvas's scale and sits on whole pixels of it, so its picture is exactly
/// a rectangle cut out of the display picture, and ToScreen maps every canvas point back to the same screen
/// point. Used only when it saves a real share of the picture and every listed element (menu bar aside) lies
/// inside the window: an open menu hanging over the edge would otherwise be cut off.
public static class WindowCrop
{
    /// The crop must leave out at least this share of the display canvas's pixels.
    public const double MinSavedFraction = 0.25;
    /// Smaller windows (in canvas pixels) are not cropped to: too little context around a tiny panel.
    public static readonly SizeD MinimumSize = new(320, 200);

    /// The canvas for `window` (screen pixels) inside `display` (a whole-display canvas), or null when there is
    /// no window, it is off the display, too small, or covers so much that cropping saves little.
    public static Canvas? Canvas(RectD? window, Canvas display)
    {
        if (display.Region != CanvasRegion.Display || window is not { } w || PixelRect(w, display) is not { } pixels) return null;
        if (pixels.Width < MinimumSize.Width || pixels.Height < MinimumSize.Height) return null;
        double all = display.Size.Width * display.Size.Height;
        if (all <= 0 || pixels.Width * pixels.Height > all * (1 - MinSavedFraction)) return null;
        double scale = display.Scale;
        var frame = new RectD(display.DisplayFrame.MinX + pixels.X / scale, display.DisplayFrame.MinY + pixels.Y / scale,
            pixels.Width / scale, pixels.Height / scale);
        return new Canvas(frame, new SizeD(pixels.Width, pixels.Height), CanvasRegion.FrontWindow);
    }

    /// The whole-pixel rectangle of the display canvas that covers `window` (clipped to the display), or null
    /// when the window is not on it. Edges round outward, so the window is never cut.
    public static RectD? PixelRect(RectD window, Canvas display)
    {
        var standard = new RectD(Math.Min(window.X, window.X + window.Width), Math.Min(window.Y, window.Y + window.Height),
            Math.Abs(window.Width), Math.Abs(window.Height));
        var visible = standard.Intersection(display.DisplayFrame);
        if (visible.Width < 1 || visible.Height < 1) return null;
        double scale = display.Scale;
        double minX = Math.Max(0, Math.Floor((visible.MinX - display.DisplayFrame.MinX) * scale));
        double minY = Math.Max(0, Math.Floor((visible.MinY - display.DisplayFrame.MinY) * scale));
        double maxX = Math.Min(display.Size.Width, Math.Ceiling((visible.MaxX - display.DisplayFrame.MinX) * scale));
        double maxY = Math.Min(display.Size.Height, Math.Ceiling((visible.MaxY - display.DisplayFrame.MinY) * scale));
        return maxX > minX && maxY > minY ? new RectD(minX, minY, maxX - minX, maxY - minY) : null;
    }

    /// Where a cropped canvas lies in the display canvas's picture, in that picture's pixels.
    public static RectD CropRect(Canvas window, Canvas display)
    {
        var origin = display.ToCanvas(new PointD(window.DisplayFrame.X, window.DisplayFrame.Y));
        return new RectD(Core.Canvas.Round(origin.X), Core.Canvas.Round(origin.Y), window.Size.Width, window.Size.Height);
    }

    /// True when every element but the menu bar's has its center inside `canvas` (1 px of slack).
    public static bool Covers(IEnumerable<UIElementInfo> elements, Canvas canvas)
    {
        var region = canvas.DisplayFrame.Inflate(1);
        return elements.All(e => e.IsMenuBarItem || region.Contains(e.Frame.Center));
    }

    /// The window crop when `window` allows one and it shows every element, else the display canvas.
    public static Canvas Choose(Canvas display, Canvas? window, IEnumerable<UIElementInfo> elements) =>
        window is not null && Covers(elements, window) ? window : display;
}
