using System.Windows.Automation;
using Glide.App.Native;
using Glide.Core;

namespace Glide.App.Perception;

/// Live reads the executor makes right before it acts: the focus, a target's current state, and what a key would press.
internal static class LiveReader
{
    public enum Security { NotSecure, Secure, Unknown }
    public sealed record Field(AutomationElement? Element, string? Role, Security Security)
    {
        public int[] Id => Element is null ? [] : Uia.RuntimeId(Element);
        public bool IsSame(Field o) => Id.Length > 0 && Id.AsSpan().SequenceEqual(o.Id);
    }
    private static readonly Field NoField = new(null, null, Security.Unknown);

    public static Task<Field> FocusedField() => UiaThread.Run(() =>
    {
        var e = Uia.Focused();
        if (e is null) return NoField;
        string role = Uia.Role(e).Role;
        return new Field(e, role, role == "AXSecureTextField" ? Security.Secure : Security.NotSecure);
    }, NoField, 400);

    public static Task<SetFocusCheck.Relation> Relation(AutomationElement? focused, AutomationElement target) => UiaThread.Run(() =>
    {
        if (focused is null) return SetFocusCheck.Relation.Unknown;
        int[] f = Uia.RuntimeId(focused), t = Uia.RuntimeId(target);
        if (f.Length == 0 || t.Length == 0) return SetFocusCheck.Relation.Unknown;
        if (f.AsSpan().SequenceEqual(t)) return SetFocusCheck.Relation.Same;
        if (HasAncestor(focused, t)) return SetFocusCheck.Relation.Inside;
        return HasAncestor(target, f) ? SetFocusCheck.Relation.Around : SetFocusCheck.Relation.Different;
    }, SetFocusCheck.Relation.Unknown, 400);

    private static bool HasAncestor(AutomationElement e, int[] id, int levels = 6)
    {
        for (var p = Uia.Parent(e); p is not null && levels-- > 0; p = Uia.Parent(p)) if (Uia.RuntimeId(p).AsSpan().SequenceEqual(id)) return true;
        return false;
    }

    public static Task<bool> SetFocus(AutomationElement e) => UiaThread.Run(() => { e.SetFocus(); return true; }, false, 400);

    /// The element as it is now; null when it is gone or didn't answer.
    public static Task<UIElementInfo?> Refresh(AutomationElement e) => UiaThread.Run(() =>
    {
        var live = e.GetUpdatedCache(Uia.Cache);
        return Uia.Get(live, AutomationElement.IsOffscreenProperty, false) && Uia.Frame(live).IsEmpty ? null : Uia.Info(live);
    }, null, 500);

    /// The address of the page a browser window shows.
    public static Task<Uri?> WebAddress(nint window) => UiaThread.Run<Uri?>(() =>
    {
        var root = AutomationElement.FromHandle(window);
        foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document)))
            if (e.TryGetCurrentPattern(ValuePattern.Pattern, out object v) && Uri.TryCreate(((ValuePattern)v).Current.Value, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "file") return u;
        return null;
    }, null, 2500);

    /// What is under a point of the screen.
    public static Task<UIElementInfo?> At(PointD p) => UiaThread.Run(() =>
    {
        using (Uia.Cache.Activate()) return Uia.Info(AutomationElement.FromPoint(new(p.X, p.Y)));
    }, null, 500);

    /// Whether the address bar check's parent walk meets a web page. Null = couldn't tell.
    public static Task<bool?> IsInsideWebArea(AutomationElement e) => UiaThread.Run<bool?>(() =>
    {
        int levels = 40;
        for (var p = Uia.Parent(e); p is not null; p = Uia.Parent(p))
        {
            if (Uia.IsWebRoot(p)) return true;
            if (Uia.Get(p, AutomationElement.ControlTypeProperty, ControlType.Custom) == ControlType.Window) return false;
            if (levels-- <= 0) return null;
        }
        return false;
    }, null, 500);

    /// What Enter or Space would press: the focused element and, for Enter, the default button of the window.
    public static Task<LiveKeyCheck.LiveTarget?> KeyTarget(string key, nint window) => UiaThread.Run<LiveKeyCheck.LiveTarget?>(() =>
    {
        var f = Uia.Focused();
        var focused = f is null ? null : Uia.Info(f);
        bool dialog = TreeReader.IsDialog(window);
        UIElementInfo? defaultButton = null;
        List<string> texts = [];
        if (dialog && LiveKeyCheck.DefaultButtonCounts(key, focused))
        {
            using (Uia.Cache.Activate())
            {
                var root = AutomationElement.FromHandle(window);
                var kids = root.FindAll(TreeScope.Descendants, new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button), new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)));
                foreach (AutomationElement e in kids)
                {
                    var info = Uia.Info(e);
                    if (info.Role == "AXStaticText") { if (info.Label.Length > 0) texts.Add(info.Label); continue; }
                    nint h = Uia.Get(e, AutomationElement.NativeWindowHandleProperty, 0);
                    // BS_DEFPUSHBUTTON marks the default button of classic dialogs; task dialogs start with it focused.
                    if (defaultButton is null && info.Enabled && h != 0 && (Win32.GetWindowLongPtr(h, -16) & 0xF) is 1) defaultButton = info;
                }
            }
        }
        string? text = LiveKeyCheck.NeedsContainerText(key, focused, defaultButton) && dialog ? ElementLayers.DialogText(WindowTools.Title(window), texts) : null;
        return new(focused, defaultButton, text);
    }, null, 900);
}
