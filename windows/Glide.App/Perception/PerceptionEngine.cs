using System.Diagnostics;
using System.Windows.Automation;
using Glide.App.Native;
using Glide.Core;

namespace Glide.App.Perception;

/// Builds observations of the front window, and remembers the live element behind each id for the executor.
internal sealed class PerceptionEngine(Func<int> screenshotWidth) : IPerceiving
{
    private const int WalkBudgetMs = 700, WalkTimeoutMs = 2500;
    private readonly ElementIDTracker<int[]> ids = new(new Uia.RuntimeIdComparer());
    private Dictionary<int, ResolvedElement> resolved = [];
    private nint lastWindow;

    public ScreenObservation? Last { get; private set; }
    public Canvas Canvas => Last?.Canvas ?? Canvas.Unknown;
    public ResolvedElement? Resolve(int id) => resolved.GetValueOrDefault(id);

    public Task<ScreenObservation> Observe(bool includeScreenshot, bool wholeDisplay = false, CancellationToken ct = default) => Observe(_ => includeScreenshot, wholeDisplay, ct);
    public Task<ScreenObservation> ObserveIf(Func<ScreenObservation, bool> needsScreenshot, bool wholeDisplay = false, CancellationToken ct = default) => Observe(needsScreenshot, wholeDisplay, ct);

    private async Task<ScreenObservation> Observe(Func<ScreenObservation, bool> needsScreenshot, bool wholeDisplay, CancellationToken ct)
    {
        long started = Stopwatch.GetTimestamp();
        nint hwnd = WindowTools.Target();
        var (app, running) = await Task.Run(() => (WindowTools.Describe(hwnd), RunningApps()), ct);
        var display = hwnd != 0 ? WindowTools.DisplayOf(hwnd) : WindowTools.DisplayAt(WindowTools.Cursor);
        var displayCanvas = Canvas.Fitting(display.Bounds, screenshotWidth());
        TreeReader.Result? tree = null;
        if (app is { Elevated: false })
        {
            tree = await UiaThread.Run(() => TreeReader.Read(app, WalkBudgetMs), null, WalkTimeoutMs);
            // Chromium builds its accessibility tree only once somebody asks: the first look at a browser can be nearly empty.
            if (tree is not null && hwnd != lastWindow && tree.Elements.Count < 12 && WindowTools.ClassName(hwnd).StartsWith("Chrome_WidgetWin"))
            {
                await Task.Delay(350, ct);
                tree = await UiaThread.Run(() => TreeReader.Read(app, WalkBudgetMs), tree, WalkTimeoutMs);
            }
        }
        ct.ThrowIfCancellationRequested();
        lastWindow = hwnd;
        IReadOnlyList<UIElementInfo> elements = [];
        if (tree is not null)
        {
            elements = ids.Assign([.. tree.Elements.Select(e => e.Info)], [.. tree.Elements.Select(e => (int[]?)Uia.RuntimeId(e.Live))], app!.Pid);
            resolved = elements.Zip(tree.Elements).ToDictionary(p => p.First.Id, p => p.Second with { Info = p.First });
        }
        else resolved = [];
        var windowCanvas = tree is null || wholeDisplay ? null : WindowCrop.Canvas(tree.WindowFrame, displayCanvas);
        var o = new ScreenObservation
        {
            AppName = app?.Name ?? "Desktop", AppId = app?.AppId, Pid = app?.Pid ?? 0, WindowTitle = app?.Title,
            Canvas = WindowCrop.Choose(displayCanvas, windowCanvas, elements), Elements = elements, Cursor = WindowTools.Cursor, RunningApps = running,
            Truncated = tree?.Truncated ?? false, AccessibilityAvailable = tree is not null || app is null, Timestamp = DateTime.Now,
        };
        if (needsScreenshot(o))
        {
            byte[]? jpeg = await Task.Run(() => ScreenCapture.Capture(o.Canvas), ct);
            o = o with { ScreenshotJpeg = jpeg, ScreenRecordingAvailable = jpeg is not null };
        }
        ct.ThrowIfCancellationRequested();
        return Last = o with { CaptureMilliseconds = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds };
    }

    private static List<string> RunningApps()
        => [.. WindowTools.AppWindows().Select(WindowTools.Describe).OfType<WindowApp>().Select(a => a.Name).Distinct().Take(20)];
}
