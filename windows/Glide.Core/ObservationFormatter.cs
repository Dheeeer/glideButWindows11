using System.Globalization;
using System.Text;

namespace Glide.Core;

/// Renders an observation as the compact text block the model reads.
public static class ObservationFormatter
{
    /// Longest sheet or dialog text in the screen header.
    public const int LayerHeaderLimit = 120;

    /// Short role names keep the element list small.
    public static string RoleName(string role, string? subrole = null) => subrole switch
    {
        "AXSearchField" => "search",
        "AXSecureTextField" => "password",
        "AXTabButton" => "tab",
        "AXCloseButton" => "close-button",
        "AXMinimizeButton" => "minimize-button",
        "AXFullScreenButton" or "AXZoomButton" => "zoom-button",
        _ => role switch
        {
            "AXButton" => "button",
            "AXTextField" => "field",
            "AXTextArea" => "textarea",
            "AXSecureTextField" => "password",
            "AXCheckBox" => "checkbox",
            "AXRadioButton" => "radio",
            "AXPopUpButton" => "popup",
            "AXComboBox" => "combobox",
            "AXMenuButton" => "menubutton",
            "AXLink" => "link",
            "AXMenuItem" => "menuitem",
            "AXMenuBarItem" => "menu",
            "AXStaticText" => "text",
            "AXHeading" => "heading",
            "AXImage" => "image",
            "AXSlider" => "slider",
            "AXIncrementor" or "AXStepper" => "stepper",
            "AXCell" => "cell",
            "AXRow" or "AXOutlineRow" => "row",
            "AXDisclosureTriangle" => "disclosure",
            "AXTab" => "tab",
            "AXTabGroup" => "tabs",
            "AXColorWell" => "color",
            "AXDateField" => "date",
            "AXSwitch" => "switch",
            "AXToolbar" => "toolbar",
            "AXGroup" => "group",
            "AXList" => "list",
            "AXTable" => "table",
            "AXScrollArea" => "scroll",
            "AXWebArea" => "webpage",
            "AXSheet" => "sheet",
            "AXDialog" => "dialog",
            "AXWindow" => "window",
            _ => Clean((role.StartsWith("AX", StringComparison.Ordinal) ? role[2..] : role).ToLowerInvariant(), 40),
        },
    };

    /// One element line, e.g. `#7 field "Search" ="cats" @640,52 520x28 (focused)`.
    /// `showLayer` adds ` (in sheet)` and the like for an element in a layer.
    public static string Line(UIElementInfo e, Canvas canvas, bool showLayer = true)
    {
        var s = new StringBuilder($"#{e.Id} {RoleName(e.Role, e.Subrole)}");
        string label = Clean(e.Label, 70);
        if (label.Length > 0) s.Append($" \"{label}\"");
        if (e.Value is { } v && !e.IsSecure)
        {
            string value = Clean(v, 90);
            if (e.Role is "AXCheckBox" or "AXRadioButton" or "AXSwitch")
                s.Append(value == "1" ? " (on)" : value == "0" ? " (off)" : "");
            else if (value.Length > 0 && value != label)
                s.Append($" =\"{value}\"");
        }
        var c = canvas.ToCanvas(e.Frame);
        s.Append($" @{Round(c.MidX)},{Round(c.MidY)}");
        if (e.IsTextInput || c.Width >= 160 || c.Height >= 80) s.Append($" {Round(c.Width)}x{Round(c.Height)}");
        if (e.Focused) s.Append(" (focused)");
        if (e.Selected) s.Append(" (selected)");
        if (!e.Enabled) s.Append(" (disabled)");
        if (showLayer && e.Layer is { } layer && !(layer == ElementLayer.Menu && e.Role == "AXMenuItem"))
            s.Append($" (in {Name(layer)})");
        return s.ToString();
    }

    private static int Round(double v) => (int)Canvas.Round(v);
    private static string Name(ElementLayer layer) => layer.ToString().ToLowerInvariant();

    /// `open sheet: "…"` for each distinct sheet, dialog or popover with text (at most two), so the model
    /// reads what the layer asks before its buttons.
    internal static List<string> LayerHeaders(IEnumerable<UIElementInfo> elements)
    {
        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in elements)
        {
            if (e.Layer is not { } layer || layer == ElementLayer.Menu || e.Dialog is not { } text || !seen.Add(text)) continue;
            lines.Add($"open {Name(layer)}: \"{Clean(text, LayerHeaderLimit)}\"");
            if (lines.Count == 2) break;
        }
        return lines;
    }

    /// The full `<screen>` block.
    public static string Format(ScreenObservation obs, IReadOnlyList<string>? feedback = null)
    {
        var parts = new ScreenParts(obs);
        return parts.Assemble(parts.FullBody, feedback ?? []);
    }

    /// The `canvas:` line. A canvas cropped to the front window says so, since the screenshot shows only it.
    internal static string CanvasLine(ScreenObservation obs)
    {
        var cur = obs.Canvas.ToCanvas(obs.Cursor);
        string region = obs.Canvas.Region == CanvasRegion.FrontWindow ? " (the front window; 0,0 is its top-left corner)" : "";
        return $"canvas: {(int)obs.Canvas.Size.Width}x{(int)obs.Canvas.Size.Height}{region}  cursor: {Round(cur.X)},{Round(cur.Y)}";
    }

    internal static string TimeString(DateTime date) => date.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// Makes screen text safe to quote on one line: line breaks, control characters and runs of spaces become
    /// one space, `"` becomes `'`, and a `<` that could open a tag becomes `‹`, so on-screen text can never
    /// look like the end of the `<screen>` block or a `<user>` message. Truncated to `max` characters.
    public static string Clean(string s, int max)
    {
        var o = new StringBuilder();
        bool pendingSpace = false;
        for (int i = 0; i < s.Length;)
        {
            Rune.DecodeFromUtf16(s.AsSpan(i), out var rune, out int used);
            i += used;
            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                    or UnicodeCategory.SpaceSeparator:
                    pendingSpace = o.Length > 0; // Leading and trailing spaces are dropped.
                    continue;
                case UnicodeCategory.Format:
                    // Invisible (zero-width space, joiners, direction marks): dropped, so "Se\u200Bnd" reads
                    // as "Send" to the model and to the risk gate.
                    continue;
            }
            if (pendingSpace) { o.Append(' '); pendingSpace = false; }
            if (rune.Value == '"') o.Append('\'');
            else if (rune.Value == '<' && i < s.Length && StartsTag(s.AsSpan(i))) o.Append('‹');
            else o.Append(rune.ToString());
        }
        return Truncate(o.ToString(), max);
    }

    /// Cuts to `max` UTF-16 units including the "…", never through a surrogate pair.
    internal static string Truncate(string t, int max)
    {
        if (t.Length <= max) return t;
        int end = Math.Max(0, max - 1);
        if (end > 0 && char.IsHighSurrogate(t[end - 1])) end--;
        return t[..end] + "…";
    }

    /// `<` followed by this could read as a tag (`<screen>`, `</user>`, `<!--`, `<?xml`).
    private static bool StartsTag(ReadOnlySpan<char> rest)
    {
        Rune.DecodeFromUtf16(rest, out var r, out _);
        return r.Value is '/' or '!' or '?' || Rune.IsLetter(r);
    }
}

/// A hash of what an observation shows, to notice that commands changed nothing. Null when the screen has
/// too few elements to tell. Stable within one process only.
public static class ScreenFingerprint
{
    public static int? Of(ScreenObservation observation)
    {
        if (!observation.AccessibilityAvailable || observation.Elements.Count < 3) return null;
        var h = new HashCode();
        h.Add(observation.AppName);
        h.Add(observation.WindowTitle);
        foreach (var e in observation.Elements)
        {
            h.Add(e.Role);
            h.Add(e.Label);
            h.Add(e.Value);
            h.Add(e.ValueLength);
            h.Add(e.Focused);
            h.Add(e.Selected);
            h.Add(e.Enabled);
            h.Add(e.Layer);
            h.Add((int)Canvas.Round(e.Frame.X));
            h.Add((int)Canvas.Round(e.Frame.Y));
            h.Add((int)Canvas.Round(e.Frame.Width));
            h.Add((int)Canvas.Round(e.Frame.Height));
        }
        return h.ToHashCode();
    }
}
