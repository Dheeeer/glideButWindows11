using System.Diagnostics;
using System.Windows.Automation;
using Glide.App.Native;
using Glide.Core;
using static Glide.App.Native.Win32;

namespace Glide.App.Perception;

/// Walks the front window (and the menus and popups over it) within a time budget. Call on UiaThread.
internal sealed class TreeReader
{
    public const int MaxElements = 220, MaxLayerElements = 120, MaxTexts = 70;
    private const int MaxDepth = 60, MaxVisited = 4000;

    private sealed record Found(UIElementInfo Info, AutomationElement Live, nint Window, ElementSelection.Tier Tier);

    private readonly List<Found> found = [];
    private long deadline;
    private int visited;
    private bool cut;

    public sealed record Result(List<ResolvedElement> Elements, bool Truncated, RectD WindowFrame);

    public static Result Read(WindowApp app, int budgetMs)
    {
        var r = new TreeReader { deadline = Stopwatch.GetTimestamp() + budgetMs * Stopwatch.Frequency / 1000 };
        using (Uia.Cache.Activate())
        {
            // Popups first: a menu's items must not be cut for a long page behind it.
            foreach (var (hwnd, layer) in Popups(app)) r.Window(hwnd, layer);
            bool dialog = IsDialog(app.Hwnd);
            r.Window(app.Hwnd, dialog ? ElementLayer.Dialog : null);
        }
        // A focused row's list reports the focus too: keep only the innermost one.
        int last = r.found.FindLastIndex(f => f.Info.Focused);
        for (int i = 0; i < last; i++) if (r.found[i].Info.Focused) r.found[i] = r.found[i] with { Info = r.found[i].Info with { Focused = false } };
        var frame = WindowTools.Frame(app.Hwnd);
        var picked = ElementSelection.Choose([.. r.found.Select(f => new ElementSelection.Entry(f.Info.Layer is not null, f.Info.Focused, f.Tier, f.Info.Label, f.Info.Frame))],
            MaxElements, MaxLayerElements, MaxTexts);
        return new([.. picked.Chosen.Select(i => new ResolvedElement(r.found[i].Info, r.found[i].Live, r.found[i].Window))], picked.Truncated || r.cut, frame);
    }

    /// Message boxes, file dialogs and other windows that block their owner.
    public static bool IsDialog(nint hwnd)
    {
        if (WindowTools.ClassName(hwnd) == "#32770") return true;
        nint owner = GetWindow(hwnd, GW_OWNER);
        return owner != 0 && IsWindowVisible(owner) && !IsWindowEnabled(owner);
    }

    /// Menus, dropdowns and flyouts are windows of their own on Windows, above the app's window.
    private static List<(nint, ElementLayer)> Popups(WindowApp app)
    {
        var list = new List<(nint, ElementLayer)>();
        GetWindowThreadProcessId(app.Hwnd, out int hostPid);
        EnumWindows((h, _) =>
        {
            if (h == app.Hwnd) return false; // z-order: everything below the front window is behind it
            if (!IsWindowVisible(h) || WindowTools.IsCloaked(h)) return true;
            string cls = WindowTools.ClassName(h);
            GetWindowThreadProcessId(h, out int pid);
            if (cls != "#32768" && pid != app.Pid && pid != hostPid) return true;
            var f = WindowTools.Frame(h);
            if (f.Width < 8 || f.Height < 8 || cls is "tooltips_class32" or "IME" or "MSCTFIME UI" || cls.Contains("Shadow")) return true;
            bool menu = cls == "#32768" || cls.Contains("Menu", StringComparison.OrdinalIgnoreCase);
            list.Add((h, menu ? ElementLayer.Menu : ElementLayer.Popover));
            return list.Count < 4;
        }, 0);
        return list;
    }

    private bool OutOfTime
    {
        get
        {
            if (visited < MaxVisited && Stopwatch.GetTimestamp() < deadline) return false;
            return cut = true;
        }
    }

    private void Window(nint hwnd, ElementLayer? layer)
    {
        AutomationElement root;
        try { root = AutomationElement.FromHandle(hwnd).GetUpdatedCache(Uia.Cache); } catch (Exception) { return; }
        var clip = WindowTools.Frame(hwnd);
        // XAML popups and Chromium's menus: a Menu element right below the window makes it a menu.
        Children(root, clip, layer, hwnd, 0, false, layer is null ? null : new DialogScope(layer is ElementLayer.Menu ? null : WindowTools.Title(hwnd)));
    }

    /// Collects a layer's text; elements get it once the layer has been walked.
    private sealed class DialogScope(string? title) { public string? Title = title; public List<string> Texts = []; }

    private void Children(AutomationElement parent, RectD clip, ElementLayer? layer, nint window, int depth, bool inControl, DialogScope? scope)
    {
        int first = found.Count;
        bool ownsScope = scope is not null;
        Walk(parent, clip, layer, window, depth, inControl, scope);
        if (!ownsScope || layer is null or ElementLayer.Menu) return;
        string? text = ElementLayers.DialogText(scope!.Title, scope.Texts);
        if (text is null) return;
        for (int i = first; i < found.Count; i++)
            if (found[i].Info is { Dialog: null, Layer: not null } info) found[i] = found[i] with { Info = info with { Dialog = text } };
    }

    private void Walk(AutomationElement parent, RectD clip, ElementLayer? layer, nint window, int depth, bool inControl, DialogScope? scope)
    {
        if (depth > MaxDepth || OutOfTime) return;
        AutomationElementCollection kids;
        var parentType = Uia.Get(parent, AutomationElement.ControlTypeProperty, ControlType.Custom);
        bool inRow = parentType == ControlType.ListItem || parentType == ControlType.DataItem;
        try { kids = parent.FindAll(TreeScope.Children, Condition.TrueCondition); } catch (Exception) { return; }
        foreach (AutomationElement e in kids)
        {
            if (OutOfTime) return;
            visited++;
            var type = Uia.Get(e, AutomationElement.ControlTypeProperty, ControlType.Custom);
            if (type == ControlType.ScrollBar || type == ControlType.Separator || type == ControlType.Thumb) continue;
            var frame = Uia.Frame(e);
            // Offscreen parts of long pages and lists are left out; containers without a size may still have visible children.
            bool visible = !frame.IsEmpty && frame.Intersects(clip) && !Uia.Get(e, AutomationElement.IsOffscreenProperty, false);
            if (!visible && !frame.IsEmpty) continue;
            var info = Uia.Info(e, layer);
            // The cells of a list row (name, date, size) are read-only boxes: the row itself is enough.
            if (inRow && type == ControlType.Edit && !info.Focused && Uia.Get(e, ValuePattern.IsReadOnlyProperty, true)) continue;
            var (nextLayer, nextScope, nextClip) = (layer, scope, clip);
            if (type == ControlType.Menu && layer is null && !IsMenuBar(e, frame, clip)) nextLayer = ElementLayer.Menu;
            else if (info.Subrole == "AXDialog" || (type == ControlType.Window && depth > 0 && Uia.Get(e, WindowPattern.IsModalProperty, false)))
                (nextLayer, nextScope) = (ElementLayer.Dialog, new DialogScope(info.Label));
            if (type is var c && (c == ControlType.List || c == ControlType.Tree || c == ControlType.DataGrid || c == ControlType.Document || c == ControlType.Pane) && !frame.IsEmpty)
                nextClip = clip.Intersection(frame);
            if (visible)
            {
                if (info.Role == "AXMenuItem" && type == ControlType.MenuItem && layer is null && nextLayer is null) info = info with { Role = "AXMenuBarItem", IsMenuBarItem = true };
                if (Tier(info) is { } tier && !(tier == ElementSelection.Tier.Text && inControl)) found.Add(new(info, e, window, tier));
                if (scope is not null && info.Role is "AXStaticText" or "AXHeading" && info.Label.Length > 0) scope.Texts.Add(info.Label);
            }
            if (info.IsSecure || info.Role is "AXTextField" or "AXTextArea" or "AXSlider" or "AXProgressIndicator") continue; // nothing to click inside
            // The text inside a button or link repeats its label.
            bool insideControl = info.Role is "AXButton" or "AXLink" or "AXMenuItem" or "AXMenuBarItem" or "AXTab" or "AXCheckBox" or "AXRadioButton" or "AXMenuButton" or "AXPopUpButton" && info.Label.Length > 0;
            if (nextScope != scope) Children(e, nextClip, nextLayer, window, depth + 1, insideControl, nextScope);
            else Walk(e, nextClip, nextLayer, window, depth + 1, inControl || insideControl, nextScope);
        }
    }

    private static bool IsMenuBar(AutomationElement e, RectD frame, RectD window) => frame.Height < 60 * WindowTools.DisplayAt(frame.Center).Scale && frame.Width > frame.Height * 2;

    /// Which elements are worth a line, and how much.
    private static ElementSelection.Tier? Tier(UIElementInfo e)
    {
        bool named = e.Label.Length > 0;
        return e.Role switch
        {
            "AXButton" or "AXMenuButton" or "AXLink" or "AXMenuItem" or "AXMenuBarItem" or "AXTab" or "AXSwitch" => named || e.Focused ? ElementSelection.Tier.Interactive : null,
            "AXTextField" or "AXTextArea" or "AXSecureTextField" or "AXComboBox" or "AXPopUpButton" or "AXCheckBox" or "AXRadioButton" or "AXSlider" or "AXIncrementor" => ElementSelection.Tier.Interactive,
            "AXRow" or "AXOutlineRow" => named ? ElementSelection.Tier.Structure : null,
            "AXHeading" => ElementSelection.Tier.Structure,
            "AXStaticText" or "AXProgressIndicator" => named ? ElementSelection.Tier.Text : null,
            "AXImage" => named && e.Frame.Width >= 24 ? ElementSelection.Tier.Text : null,
            _ => e.Focused ? ElementSelection.Tier.Structure : null,
        };
    }
}
