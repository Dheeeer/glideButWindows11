using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Glide.App.Native;
using Microsoft.Win32;

namespace Glide.App.UI;

/// Colors of the command bar, following the Windows light or dark app theme.
internal static class Theme
{
    public static bool ForceDark, ForceLight;
    public static bool Dark => ForceDark || (!ForceLight && Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0);
    public static bool ReduceMotion => !SystemParameters.ClientAreaAnimation;

    public static Brush Surface => B(Dark ? "#F7202124" : "#FAFBFBFA");
    public static Brush Raised => B(Dark ? "#FF2C2D31" : "#FFF0F0EE");
    public static Brush Hover => B(Dark ? "#FF3A3B40" : "#FFE4E4E1");
    public static Brush Border => B(Dark ? "#33FFFFFF" : "#22000000");
    public static Brush Text => B(Dark ? "#FFF3F3F1" : "#FF1B1B1A");
    public static Brush Muted => B(Dark ? "#FFA9AAAE" : "#FF62625E");
    public static Brush Accent => B(Dark ? "#FFFF8A3D" : "#FFC8500A");
    public static Brush AccentFill => B("#FFD9560B");
    public static Brush Danger => B("#FFD13438");
    public static Brush DangerText => B(Dark ? "#FFFF9A9D" : "#FFB3261E");

    public static Brush B(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }
    public static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI");
    public static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    public static nint Handle(Window w) => new WindowInteropHelper(w).EnsureHandle();

    /// For ordinary windows such as Settings: lets clicks through while the agent clicks something behind them. The layered
    /// style has to be there from the start, because adding it later flickers.
    public static void PrepareLetThrough(Window w, bool hideFromCapture)
    {
        nint h = Handle(w);
        Win32.SetWindowLongPtr(h, Win32.GWL_EXSTYLE, Win32.GetWindowLongPtr(h, Win32.GWL_EXSTYLE) | 0x80000); // WS_EX_LAYERED
        Win32.SetLayeredWindowAttributes(h, 0, 255, 2);
        Win32.SetWindowDisplayAffinity(h, hideFromCapture ? Win32.WDA_EXCLUDEFROMCAPTURE : 0);
    }

    /// Makes every window of ours that covers one of the points let the mouse through until the result is disposed.
    public static IDisposable? LetThrough(IEnumerable<Window?> windows, IReadOnlyList<Glide.Core.PointD> points)
    {
        var changed = new List<nint>();
        foreach (var w in windows)
        {
            if (w is not { IsVisible: true }) continue;
            nint h = Handle(w);
            if (Win32.IsIconic(h) || !points.Any(WindowTools.Frame(h).Contains)) continue;
            Win32.SetWindowLongPtr(h, Win32.GWL_EXSTYLE, Win32.GetWindowLongPtr(h, Win32.GWL_EXSTYLE) | Win32.WS_EX_TRANSPARENT);
            changed.Add(h);
        }
        return changed.Count == 0 ? null : new Undo(() => { foreach (nint h in changed) Win32.SetWindowLongPtr(h, Win32.GWL_EXSTYLE, Win32.GetWindowLongPtr(h, Win32.GWL_EXSTYLE) & ~Win32.WS_EX_TRANSPARENT); });
    }
    private sealed class Undo(Action a) : IDisposable { public void Dispose() => a(); }

    /// Glide's windows stay out of Alt+Tab, and out of the screenshots the model gets.
    public static void MakeAuxiliary(Window w, bool clickThrough, bool hideFromCapture)
    {
        nint h = Handle(w);
        nint ex = Win32.GetWindowLongPtr(h, Win32.GWL_EXSTYLE) | Win32.WS_EX_TOOLWINDOW;
        if (clickThrough) ex |= Win32.WS_EX_TRANSPARENT | Win32.WS_EX_NOACTIVATE;
        Win32.SetWindowLongPtr(h, Win32.GWL_EXSTYLE, ex);
        Win32.SetWindowDisplayAffinity(h, hideFromCapture ? Win32.WDA_EXCLUDEFROMCAPTURE : 0);
    }
}
