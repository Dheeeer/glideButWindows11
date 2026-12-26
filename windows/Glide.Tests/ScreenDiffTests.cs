using Glide.Core;

namespace Glide.Tests;

public sealed class ElementIDTrackerTests
{
    private readonly ElementIDTracker<string> tracker = new();

    private static UIElementInfo El(string label, double x, double y = 10, string role = "AXButton", string? value = null, bool menu = false) =>
        new() { Id = 0, Role = role, Label = label, Value = value, Frame = new RectD(x, y, 40, 20), IsMenuBarItem = menu };
    private IEnumerable<int> Ids(int pid, params UIElementInfo[] e) => tracker.Assign(e, [], pid).Select(x => x.Id);

    [Test] public void IdsStayStableAndAreNeverReused()
    {
        Check.Seq([1, 2, 3], Ids(1, El("A", 0), El("B", 50), El("C", 100)));
        Check.Equal(4, tracker.NextId);
        Check.Seq([3, 1, 2], Ids(1, El("C", 100), El("A", 0), El("B", 50)));
        Check.Seq([1, 3, 4], Ids(1, El("A", 0), El("C", 100), El("D", 150)));
        Check.Seq([1, 5, 3, 4], Ids(1, El("A", 0), El("B", 50), El("C", 100), El("D", 150)));
        tracker.Reset();
        Check.Seq([1], Ids(1, El("D", 150)));
    }

    [Test] public void ValueChangesKeepTheId()
    {
        Ids(1, El("To", 0, role: "AXTextField"), El("Send", 100));
        var typed = tracker.Assign([El("To", 0, role: "AXTextField", value: "sam@example.com"), El("Send", 100)], [], 1);
        Check.Seq([1, 2], typed.Select(e => e.Id));
        Check.Equal("sam@example.com", typed[0].Value);
    }

    [Test] public void SameAccessibilityObject()
    {
        tracker.Assign([El("Play", 0), El("Next", 50)], ["ax-play", "ax-next"], 1);
        Check.Seq([1, 2], tracker.Assign([El("Pause", 0), El("Next", 50)], ["ax-play", "ax-next"], 1).Select(e => e.Id));
        // As another kind of element it gets a new id.
        Check.Seq([3, 2], tracker.Assign([El("Pause", 0, role: "AXTextField"), El("Next", 50)], ["ax-play", "ax-next"], 1).Select(e => e.Id));
    }

    private sealed class RuntimeId : IEqualityComparer<int[]>
    {
        public bool Equals(int[]? a, int[]? b) => a!.SequenceEqual(b!);
        public int GetHashCode(int[] a) => a.Length;
    }

    [Test] public void IdentityComparerIsUsed()
    {
        var t = new ElementIDTracker<int[]>(new RuntimeId());
        t.Assign([El("Play", 0), El("Next", 50)], [[1, 2], [3]], 1);
        Check.Seq([2, 1], t.Assign([El("Skip", 50), El("Pause", 0)], [[3], [1, 2]], 1).Select(e => e.Id));
    }

    [Test] public void MovedAndSameLabelledElements()
    {
        Ids(1, El("Inbox", 0, 100), El("Sent", 0, 130));
        Check.Seq([1, 2], Ids(1, El("Inbox", 0, 400), El("Sent", 0, 430)));
        tracker.Reset();
        Ids(1, El("Reply", 0, 100), El("Reply", 0, 200));
        Check.Seq([2, 3, 1], Ids(1, El("Reply", 0, 205), El("Reply", 0, 600), El("Reply", 0, 105)));
    }

    [Test] public void AnotherAppOrScreenStartsOver()
    {
        Ids(1, El("A", 0), El("B", 50), El("C", 100));
        Check.Seq([1, 2], Ids(2, El("A", 0), El("X", 50)));
        Ids(1, Enumerable.Range(0, 30).Select(i => El($"Old {i}", i * 10)).ToArray());
        Check.Seq([1, 2], Ids(1, El("New", 0), El("Other", 50)));
    }

    [Test] public void AssigningWithoutKeepingLeavesTheTrackerAlone()
    {
        Ids(1, El("A", 0));
        var preview = tracker.Assigning([El("A", 0), El("B", 50)], [], 1);
        Check.Seq([1, 2], preview.Elements.Select(e => e.Id));
        Check.Equal(2, tracker.NextId);
        Check.Equal(3, preview.Tracker.NextId);
    }

    [Test] public void IdsStayUniqueThroughManyChangingLooks()
    {
        var rng = new Random(7);
        var labels = Enumerable.Range(0, 25).Select(i => $"L{i % 7}").ToList();
        for (int look = 0; look < 60; look++)
        {
            if (rng.Next(2) == 0) labels.RemoveAt(0);
            labels.Add($"L{rng.Next(9)}");
            var ids = Ids(1, labels.Select((l, i) => El(l, rng.Next(3), i * 25)).ToArray()).ToList();
            Check.Equal(ids.Count, ids.Distinct().Count());
            Check.True(ids.All(id => id >= 1 && id < tracker.NextId));
        }
    }

    [Test] public void MenuBarItemsAreMatchedApartFromTheWindow()
    {
        var menu = El("File", 0, role: "AXMenuBarItem", menu: true);
        Check.Seq([1, 2], Ids(1, menu, El("File", 0)));
        Check.Seq([2, 1], Ids(1, El("File", 0), menu));
    }
}

public sealed class ScreenListMemoryTests
{
    private readonly Canvas canvas = new(new RectD(0, 0, 1280, 800), new SizeD(1280, 800));
    private readonly ScreenListMemory memory = new();
    private static readonly DateTime Time = new(2026, 1, 1, 12, 0, 5);

    private static UIElementInfo Button(int id, string? label = null, double? y = null, bool enabled = true) =>
        new() { Id = id, Role = "AXButton", Label = label ?? $"Button {id}", Frame = new RectD(20, y ?? id * 30, 80, 20), Enabled = enabled };
    private static List<UIElementInfo> Buttons(int count = 30) => Enumerable.Range(1, count).Select(i => Button(i)).ToList();

    private ScreenObservation Screen(IReadOnlyList<UIElementInfo>? elements = null, string window = "Inbox", int pid = 7,
        Canvas? c = null, string[]? apps = null, string? appId = null) => new()
    {
        AppName = "Mail", AppId = appId, Pid = pid, WindowTitle = window, Canvas = c ?? canvas,
        Elements = elements ?? Buttons(), RunningApps = apps ?? ["Mail", "Safari"], Timestamp = Time,
    };

    private static Dictionary<int, string> FullLines(ScreenObservation obs) =>
        (new ScreenParts(obs).Section?.Lines ?? []).ToDictionary(l => l.Id, l => l.Text);
    private static bool Same(Dictionary<int, string> a, Dictionary<int, string> b) =>
        a.OrderBy(p => p.Key).SequenceEqual(b.OrderBy(p => p.Key));
    private void Reason(ScreenListMemory.FullReason expected, ScreenListMemory.Rendered r) =>
        Check.Equal<ScreenListMemory.FullReason?>(expected, r.Reason);

    [Test] public void FirstScreenIsFullThenUnchangedSaysSo()
    {
        var obs = Screen();
        var first = memory.Render(obs);
        Reason(ScreenListMemory.FullReason.NoBase, first);
        Check.Equal(ObservationFormatter.Format(obs), first.Text);
        var same = memory.Render(Screen(), ["clicked #3"]);
        Check.True(same.IsChangeList);
        Check.Contains("elements: same as the full list at 12:00:05 (no changes)", same.Text);
        Check.NotContains("#3 button", same.Text);
        Check.NotContains("running apps:", same.Text);
        Check.Contains("results of your last commands:\n- clicked #3", same.Text);
        Check.True(same.Text.StartsWith("<screen time=") && same.Text.EndsWith("</screen>"));
    }

    [Test] public void ChangedAddedAndRemovedRebuildTheScreen()
    {
        memory.Render(Screen());
        var elements = Buttons();
        elements[4] = Button(5, enabled: false);
        elements.RemoveAt(9);
        elements.Add(Button(31, "New", 700));
        var current = Screen(elements);
        var r = memory.Render(current);
        Check.True(r.IsChangeList, r.Text);
        Check.Contains("changed:\n#5 button \"Button 5\" @60,160 (disabled)", r.Text);
        Check.Contains("added:\n#31 button \"New\" @60,710", r.Text);
        Check.Contains("removed: #10", r.Text);
        Check.NotContains("#6 button", r.Text);
        Check.True(Same(ScreenListMemory.Apply(r.Text, memory.Base!), FullLines(current)));
    }

    [Test] public void ChangeListsAreAgainstTheFullList()
    {
        memory.Render(Screen());
        var elements = Buttons();
        elements[0] = Button(1, "First");
        memory.Render(Screen(elements));
        elements[1] = Button(2, "Second");
        var second = memory.Render(Screen(elements));
        Check.Contains("#1 button \"First\"", second.Text);
        Check.Contains("#2 button \"Second\"", second.Text);
        Check.True(Same(ScreenListMemory.Apply(second.Text, memory.Base!), FullLines(Screen(elements))));
        Check.Equal(2, memory.Base!.ChangeListsSent);
    }

    [Test] public void AnotherWindowAppOrCanvasGoesOutInFull()
    {
        memory.Render(Screen());
        Reason(ScreenListMemory.FullReason.OtherScreen, memory.Render(Screen(window: "Drafts")));
        Reason(ScreenListMemory.FullReason.OtherScreen, memory.Render(Screen(window: "Drafts", pid: 8)));
        var other = new Canvas(new RectD(0, 0, 1280, 800), new SizeD(1024, 640));
        Reason(ScreenListMemory.FullReason.OtherScreen, memory.Render(Screen(window: "Drafts", pid: 8, c: other)));
        Check.True(memory.Render(Screen(window: "Drafts", pid: 8, c: other)).IsChangeList);
    }

    [Test] public void ForcedInvisibleAndRefreshedFullLists()
    {
        memory.Render(Screen());
        var elements = Buttons();
        elements[0] = Button(1, "First");
        Reason(ScreenListMemory.FullReason.Requested, memory.Render(Screen(elements), forceFull: true));
        Check.Contains("(no changes)", memory.Render(Screen(elements)).Text);
        Reason(ScreenListMemory.FullReason.BaseNotVisible, memory.Render(Screen(elements), baseVisible: false));
        for (int i = 0; i < ScreenListMemory.MaxChangeListsPerBase; i++) Check.True(memory.Render(Screen(elements)).IsChangeList);
        Reason(ScreenListMemory.FullReason.Refresh, memory.Render(Screen(elements)));
        Check.True(memory.Render(Screen(elements)).IsChangeList);
        memory.Reset();
        Reason(ScreenListMemory.FullReason.NoBase, memory.Render(Screen()));
    }

    [Test] public void BigChangesGoOutInFull()
    {
        memory.Render(Screen());
        var elements = Enumerable.Range(1, 30).Select(i => Button(i, i <= 20 ? $"Renamed {i}" : null)).ToList();
        Reason(ScreenListMemory.FullReason.TooManyChanges, memory.Render(Screen(elements)));
        Check.True(memory.Render(Screen(elements)).IsChangeList);
    }

    [Test] public void NoElementListMeansNoBase()
    {
        memory.Render(Screen());
        Reason(ScreenListMemory.FullReason.NoElementList, memory.Render(Screen() with { AccessibilityAvailable = false }));
        Check.Null(memory.Base);
        Reason(ScreenListMemory.FullReason.NoBase, memory.Render(Screen()));
        Reason(ScreenListMemory.FullReason.NoElementList, memory.Render(Screen([])));
        Check.Null(memory.Base);
    }

    private static UIElementInfo Delete() => new()
        { Id = 41, Role = "AXButton", Label = "Delete", Frame = new RectD(500, 400, 80, 20), Layer = ElementLayer.Sheet, Dialog = "Delete 3 items?" };

    [Test] public void MenuLayersAndRunningAppsAreRepeatedOnlyWhenTheyChange()
    {
        var elements = Buttons();
        elements.Insert(0, new UIElementInfo { Id = 40, Role = "AXMenuBarItem", Label = "File", IsMenuBarItem = true });
        memory.Render(Screen(elements));
        var sheet = elements.Append(Delete()).ToList();
        sheet[0] = sheet[0] with { Label = "Fichier" };
        var opened = memory.Render(Screen(sheet, apps: ["Mail", "Safari", "Notes"]));
        Check.True(opened.IsChangeList, opened.Text);
        Check.Contains("menu: #40 Fichier", opened.Text);
        Check.Contains("open sheet: \"Delete 3 items?\"", opened.Text);
        Check.Contains("running apps: Mail, Safari, Notes", opened.Text);
        var closed = memory.Render(Screen(elements));
        Check.Contains("(no changes)", closed.Text);
        Check.NotContains("no sheet, dialog or popover", closed.Text);
        Check.Contains("menu: (none now)", memory.Render(Screen(elements.Skip(1).ToList())).Text);
    }

    [Test] public void AClosedSheetIsReportedAndTruncationRepeated()
    {
        memory.Render(Screen([.. Buttons(), Delete()]));
        var closed = memory.Render(Screen());
        Check.Contains("no sheet, dialog or popover is open now", closed.Text);
        Check.Contains("removed: #41", closed.Text);
        Check.Contains("list truncated", memory.Render(Screen() with { Truncated = true }).Text);
    }

    [Test] public void AppNotesAreLeftOutOfChangeLists()
    {
        Check.True(AppNotes.Note("chrome") is not null);
        Check.Contains("app notes:", memory.Render(Screen(appId: "chrome")).Text);
        Check.NotContains("app notes:", memory.Render(Screen(appId: "chrome")).Text);
    }

    [Test] public void AChangeListIsMuchSmallerThanTheFullList()
    {
        var full = memory.Render(Screen(Buttons(120))).Text;
        var elements = Buttons(120);
        elements[3] = elements[3] with { Value = "typed" };
        var change = memory.Render(Screen(elements)).Text;
        Check.True(change.Length * 5 < full.Length, $"{change.Length} vs {full.Length}");
    }
}

public sealed class WindowCropTests
{
    /// A 1512x982 display shown at 1280 px wide (scale ~0.847).
    private readonly Canvas display = Canvas.Fitting(new RectD(0, 0, 1512, 982), 1280);

    private Canvas Crop(RectD window, Canvas? on = null) => Check.NotNull(WindowCrop.Canvas(window, on ?? display));
    private static void Near(double a, double b, double eps = 1e-6) => Check.True(Math.Abs(a - b) <= eps, $"{a} vs {b}");

    [Test] public void LongEdgeCap()
    {
        Check.Equal(new SizeD(1280, 831), display.Size);
        Check.Equal(new SizeD(720, 1280), Canvas.Fitting(new RectD(0, 0, 1080, 1920), 1280).Size);
        Check.Equal(new SizeD(800, 600), Canvas.Fitting(new RectD(0, 0, 800, 600), 1280).Size);
    }

    [Test] public void AWindowCanvasKeepsTheScaleAndMapsBackExactly()
    {
        var window = new RectD(301.3, 120.7, 800, 600);
        var cropped = Crop(window);
        Check.Equal(CanvasRegion.FrontWindow, cropped.Region);
        Near(display.Scale, cropped.Scale, 1e-9);
        Check.Equal(Math.Round(cropped.Size.Width), cropped.Size.Width);
        Check.Equal(Math.Round(cropped.Size.Height), cropped.Size.Height);
        Check.True(cropped.DisplayFrame.Inflate(0.01).Contains(window));
        var crop = WindowCrop.CropRect(cropped, display);
        Check.Equal(cropped.Size, new SizeD(crop.Width, crop.Height));
        Check.Equal(Math.Round(crop.X), crop.X);
        foreach (var p in new PointD[] { new(0, 0), new(123.5, 77), new(cropped.Size.Width, cropped.Size.Height) })
        {
            var a = cropped.ToScreen(p);
            var b = display.ToScreen(new PointD(p.X + crop.MinX, p.Y + crop.MinY));
            Near(a.X, b.X); Near(a.Y, b.Y);
            var back = cropped.ToCanvas(a);
            Near(p.X, back.X); Near(p.Y, back.Y);
        }
    }

    [Test] public void SecondAndPartlyOffDisplays()
    {
        var second = Canvas.Fitting(new RectD(1512, -200, 2560, 1440), 1280);
        var corner = Crop(new RectD(1600, -100, 1000, 700), second).ToScreen(new PointD(0, 0));
        Near(1600, corner.X, 1); Near(-100, corner.Y, 1);
        Check.True(corner.X <= 1600);
        var clipped = Crop(new RectD(-300, 200, 900, 600));
        Near(0, clipped.ToScreen(new PointD(0, 0)).X);
        Check.True(clipped.Size.Width <= Math.Ceiling(600 * display.Scale));
    }

    [Test] public void NoCropWhenItWouldNotHelp()
    {
        Check.Null(WindowCrop.Canvas(null, display));
        Check.Null(WindowCrop.Canvas(new RectD(0, 25, 1512, 957), display));
        Check.Null(WindowCrop.Canvas(new RectD(100, 100, 200, 150), display));
        Check.Null(WindowCrop.Canvas(new RectD(3000, 100, 800, 600), display));
        Check.Null(WindowCrop.Canvas(new RectD(100, 100, 600, 400), Crop(new RectD(100, 100, 800, 600))));
    }

    [Test] public void ElementsOutsideTheWindowKeepTheWholeDisplay()
    {
        var cropped = Crop(new RectD(100, 100, 800, 600));
        var inside = new UIElementInfo { Id = 1, Role = "AXButton", Label = "OK", Frame = new RectD(120, 120, 40, 20) };
        var menuBar = new UIElementInfo { Id = 2, Role = "AXMenuBarItem", Frame = new RectD(40, 0, 30, 24), IsMenuBarItem = true };
        var over = new UIElementInfo { Id = 3, Role = "AXMenuItem", Frame = new RectD(880, 300, 120, 20), Layer = ElementLayer.Menu };
        Check.Equal(cropped, WindowCrop.Choose(display, cropped, [inside, menuBar]));
        Check.Equal(display, WindowCrop.Choose(display, cropped, [inside, over]));
        Check.Equal(display, WindowCrop.Choose(display, null, [inside]));
    }

    [Test] public void CanvasLineAndCoordinatesFollowTheCrop()
    {
        var cropped = Crop(new RectD(100, 100, 800, 600));
        var text = ObservationFormatter.Format(new ScreenObservation { AppName = "Notes", Canvas = cropped, Cursor = new PointD(100, 100) });
        Check.Contains($"canvas: {(int)cropped.Size.Width}x{(int)cropped.Size.Height} (the front window; 0,0 is its top-left corner)  cursor: ", text);
        Check.Contains("canvas: 1280x831  cursor:", ObservationFormatter.Format(new ScreenObservation { AppName = "Notes", Canvas = display }));
        var button = new UIElementInfo { Id = 1, Role = "AXButton", Label = "OK", Frame = new RectD(480, 380, 40, 40) };
        var on = display.ToCanvas(button.Frame.Center);
        var inWindow = cropped.ToCanvas(button.Frame.Center);
        var crop = WindowCrop.CropRect(cropped, display);
        Near(on.X, inWindow.X + crop.MinX); Near(on.Y, inWindow.Y + crop.MinY);
        Check.Contains($"@{(int)Canvas.Round(inWindow.X)},{(int)Canvas.Round(inWindow.Y)}", ObservationFormatter.Line(button, cropped));
    }
}
