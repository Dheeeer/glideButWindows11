using System.Windows.Automation;
using Glide.App.Native;
using Glide.Core;

namespace Glide.App.Perception;

/// One listed element with the live object behind it.
internal sealed record ResolvedElement(UIElementInfo Info, AutomationElement Live, nint Window);

/// Reads UI Automation elements into the roles and values the rest of Glide uses. Call only on UiaThread.
internal static class Uia
{
    public static readonly CacheRequest Cache = MakeCache();

    private static CacheRequest MakeCache()
    {
        var c = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.Full, TreeFilter = Automation.ControlViewCondition };
        AutomationProperty[] props =
        [
            AutomationElement.ControlTypeProperty, AutomationElement.NameProperty, AutomationElement.BoundingRectangleProperty, AutomationElement.IsEnabledProperty,
            AutomationElement.HasKeyboardFocusProperty, AutomationElement.IsKeyboardFocusableProperty, AutomationElement.IsOffscreenProperty, AutomationElement.IsPasswordProperty,
            AutomationElement.ClassNameProperty, AutomationElement.AutomationIdProperty, AutomationElement.HelpTextProperty, AutomationElement.LocalizedControlTypeProperty,
            AutomationElement.RuntimeIdProperty, AutomationElement.ProcessIdProperty, AutomationElement.FrameworkIdProperty, AutomationElement.NativeWindowHandleProperty,
            AutomationElement.IsInvokePatternAvailableProperty, AutomationElement.IsTogglePatternAvailableProperty, AutomationElement.IsExpandCollapsePatternAvailableProperty,
            AutomationElement.IsSelectionItemPatternAvailableProperty, AutomationElement.IsValuePatternAvailableProperty, AutomationElement.IsRangeValuePatternAvailableProperty,
            ValuePattern.ValueProperty, ValuePattern.IsReadOnlyProperty, TogglePattern.ToggleStateProperty, SelectionItemPattern.IsSelectedProperty,
            RangeValuePattern.ValueProperty, WindowPattern.IsModalProperty,
        ];
        foreach (var p in props) c.Add(p);
        return c;
    }

    public static T Get<T>(AutomationElement e, AutomationProperty p, T fallback) => e.GetCachedPropertyValue(p, true) is T v ? v : fallback;
    private static bool Has(AutomationElement e, AutomationProperty p) => Get(e, p, false);

    public static RectD Frame(AutomationElement e)
    {
        var r = Get(e, AutomationElement.BoundingRectangleProperty, System.Windows.Rect.Empty);
        return r.IsEmpty || double.IsInfinity(r.X) || double.IsInfinity(r.Width) ? default : new RectD(r.X, r.Y, r.Width, r.Height);
    }

    public static bool IsWebRoot(AutomationElement e)
        => Get(e, AutomationElement.ControlTypeProperty, ControlType.Custom) == ControlType.Document && !IsEditableDocument(e);

    private static bool IsEditableDocument(AutomationElement e)
    {
        if (!Has(e, AutomationElement.IsKeyboardFocusableProperty)) return false;
        string cls = Get(e, AutomationElement.ClassNameProperty, "");
        if (cls.Contains("RichEdit", StringComparison.OrdinalIgnoreCase) || cls is "Edit" or "_WwG" or "Scintilla") return true;
        // A web page's document has its address as a read-only value.
        return Has(e, AutomationElement.IsValuePatternAvailableProperty) && !Get(e, ValuePattern.IsReadOnlyProperty, true);
    }

    public static (string Role, string? Subrole) Role(AutomationElement e)
    {
        var t = Get(e, AutomationElement.ControlTypeProperty, ControlType.Custom);
        string cls = Get(e, AutomationElement.ClassNameProperty, "");
        if (Has(e, AutomationElement.IsPasswordProperty)) return ("AXSecureTextField", null);
        if (t == ControlType.Button)
        {
            string id = Get(e, AutomationElement.AutomationIdProperty, "");
            if (id is "Close" or "CloseButton") return ("AXButton", "AXCloseButton");
            if (id is "Minimize" or "MinimizeButton") return ("AXButton", "AXMinimizeButton");
            if (id is "Maximize" or "Restore" or "MaximizeRestoreButton") return ("AXButton", "AXZoomButton");
            if (cls == "ToggleSwitch") return ("AXSwitch", null);
            return (Has(e, AutomationElement.IsExpandCollapsePatternAvailableProperty) ? "AXMenuButton" : "AXButton", null);
        }
        if (t == ControlType.Edit)
        {
            // One UI Automation type covers single-line and multi-line boxes; the height tells them apart well enough.
            var f = Frame(e);
            double scale = f.IsEmpty ? 1 : WindowTools.DisplayAt(f.Center).Scale;
            string kind = Get(e, AutomationElement.LocalizedControlTypeProperty, "");
            return f.Height > 56 * scale ? ("AXTextArea", null) : kind.Contains("search", StringComparison.OrdinalIgnoreCase) ? ("AXTextField", "AXSearchField") : ("AXTextField", null);
        }
        if (t == ControlType.Document) return (IsEditableDocument(e) ? "AXTextArea" : "AXWebArea", null);
        if (t == ControlType.ComboBox)
            return (Has(e, AutomationElement.IsValuePatternAvailableProperty) && !Get(e, ValuePattern.IsReadOnlyProperty, true) ? "AXComboBox" : "AXPopUpButton", null);
        if (t == ControlType.CheckBox) return ("AXCheckBox", null);
        if (t == ControlType.RadioButton) return ("AXRadioButton", null);
        if (t == ControlType.SplitButton) return ("AXMenuButton", null);
        if (t == ControlType.Hyperlink) return ("AXLink", null);
        if (t == ControlType.MenuItem) return ("AXMenuItem", null);
        if (t == ControlType.TabItem) return ("AXTab", null);
        if (t == ControlType.ListItem || t == ControlType.DataItem) return ("AXRow", null);
        if (t == ControlType.TreeItem) return ("AXOutlineRow", null);
        if (t == ControlType.HeaderItem) return ("AXButton", null);
        if (t == ControlType.Slider) return ("AXSlider", null);
        if (t == ControlType.Spinner) return ("AXIncrementor", null);
        if (t == ControlType.Text || t == ControlType.StatusBar || t == ControlType.ToolTip) return (Has(e, AutomationElement.IsInvokePatternAvailableProperty) && Has(e, AutomationElement.IsKeyboardFocusableProperty) ? "AXButton" : "AXStaticText", null);
        if (t == ControlType.Image) return (Has(e, AutomationElement.IsInvokePatternAvailableProperty) && Has(e, AutomationElement.IsKeyboardFocusableProperty) ? "AXButton" : "AXImage", null);
        if (t == ControlType.ProgressBar) return ("AXProgressIndicator", null);
        if (t == ControlType.Menu) return ("AXMenu", null);
        if (t == ControlType.List || t == ControlType.Tree) return ("AXList", null);
        if (t == ControlType.Table || t == ControlType.DataGrid) return ("AXTable", null);
        if (t == ControlType.Tab) return ("AXTabGroup", null);
        if (t == ControlType.ToolBar) return ("AXToolbar", null);
        if (t == ControlType.Window) return ("AXWindow", null);
        if (t == ControlType.Group || t == ControlType.Pane || t == ControlType.Custom)
        {
            // Custom-drawn controls and web elements with a click handler.
            if (Has(e, AutomationElement.IsInvokePatternAvailableProperty) && Get(e, AutomationElement.NameProperty, "").Length > 0) return ("AXButton", null);
            if (Has(e, AutomationElement.IsTogglePatternAvailableProperty)) return ("AXSwitch", null);
            string kind = Get(e, AutomationElement.LocalizedControlTypeProperty, "");
            if (kind is "dialog" or "alert dialog" or "alertdialog") return ("AXGroup", "AXDialog");
            if (Has(e, AutomationElement.IsValuePatternAvailableProperty) && Has(e, AutomationElement.IsKeyboardFocusableProperty) && !Get(e, ValuePattern.IsReadOnlyProperty, true))
                return ("AXTextArea", null);
        }
        return ("AXGroup", null);
    }

    public static string Label(AutomationElement e, string role)
    {
        string name = Get(e, AutomationElement.NameProperty, "").Trim();
        if (name.Length == 0) name = Get(e, AutomationElement.HelpTextProperty, "").Trim();
        // An unnamed control's id is often the only hint ("SearchBox"), unless it is just a number.
        if (name.Length == 0 && role is not ("AXGroup" or "AXStaticText" or "AXImage"))
        {
            string id = Get(e, AutomationElement.AutomationIdProperty, "");
            if (id.Length is > 2 and < 40 && id.Any(char.IsLetter) && !id.Contains('{')) name = id;
        }
        return name.Length > 300 ? name[..300] : name;
    }

    /// A password field's value is never read.
    public static (string? Value, int? Length) Value(AutomationElement e, string role)
    {
        if (role == "AXSecureTextField") return (null, null);
        if (role is "AXCheckBox" or "AXSwitch" || (role == "AXButton" && Has(e, AutomationElement.IsTogglePatternAvailableProperty)))
            return Has(e, AutomationElement.IsTogglePatternAvailableProperty) ? (Get(e, TogglePattern.ToggleStateProperty, ToggleState.Indeterminate) switch { ToggleState.On => "1", ToggleState.Off => "0", _ => null }, null) : (null, null);
        if (role == "AXRadioButton") return (Get(e, SelectionItemPattern.IsSelectedProperty, false) ? "1" : "0", null);
        if (role is "AXSlider" or "AXProgressIndicator" or "AXIncrementor" && Has(e, AutomationElement.IsRangeValuePatternAvailableProperty))
            return (Get(e, RangeValuePattern.ValueProperty, 0.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), null);
        if (role is "AXTextField" or "AXTextArea" or "AXComboBox" or "AXPopUpButton" or "AXRow" && Has(e, AutomationElement.IsValuePatternAvailableProperty))
        {
            string v = Get(e, ValuePattern.ValueProperty, "");
            return (Cap(v), v.Length);
        }
        // Editors (Notepad, Word, WordPad) offer their text as a document instead of a value.
        if (role == "AXTextArea")
        {
            try
            {
                if (e.TryGetCurrentPattern(TextPattern.Pattern, out object p)) { string v = ((TextPattern)p).DocumentRange.GetText(20_000); return (Cap(v), v.Length); }
            }
            catch (Exception x) when (x is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        return (null, null);
    }

    private static string Cap(string v) => v.Length > 400 ? v[..400] : v;

    public static UIElementInfo Info(AutomationElement e, ElementLayer? layer = null, string? dialog = null)
    {
        var (role, sub) = Role(e);
        var (value, length) = Value(e, role);
        return new UIElementInfo
        {
            Role = role, Subrole = sub, Label = Label(e, role), Value = value, ValueLength = length, Frame = Frame(e),
            Enabled = Get(e, AutomationElement.IsEnabledProperty, true), Focused = Get(e, AutomationElement.HasKeyboardFocusProperty, false),
            Selected = role is "AXRow" or "AXOutlineRow" or "AXTab" && Get(e, SelectionItemPattern.IsSelectedProperty, false),
            Layer = layer, Dialog = dialog,
        };
    }

    public static int[] RuntimeId(AutomationElement e) => Get<int[]>(e, AutomationElement.RuntimeIdProperty, []);

    public sealed class RuntimeIdComparer : IEqualityComparer<int[]>
    {
        public bool Equals(int[]? a, int[]? b) => a is { Length: > 0 } && b is { Length: > 0 } && a.AsSpan().SequenceEqual(b);
        public int GetHashCode(int[] a) { var h = new HashCode(); foreach (int i in a) h.Add(i); return h.ToHashCode(); }
    }

    public static AutomationElement? Focused()
    {
        using (Cache.Activate())
        {
            try { return AutomationElement.FocusedElement; } catch (Exception) { return null; }
        }
    }

    public static AutomationElement? Parent(AutomationElement e)
    {
        try { return TreeWalker.ControlViewWalker.GetParent(e, Cache); } catch (Exception) { return null; }
    }
}
