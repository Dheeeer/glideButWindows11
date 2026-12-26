namespace Glide.Core;

/// The pieces of one `<screen>` block, so the same screen can be written in full or as a change list
/// against an earlier full one (ScreenListMemory).
public sealed class ScreenParts
{
    public const string TruncatedNote = "… (list truncated; scroll or take a screenshot to see more)";
    public const string UnavailableNote = "elements: unavailable (this window can't be read) — use screenshot coordinates";
    public const string NoneFoundNote = "elements: none found — use a screenshot (`look screenshot`) and click by coordinates";

    public readonly record struct Line(int Id, string Text);

    /// The element part of a screen.
    public sealed record ElementSection(string? MenuLine, IReadOnlyList<string> LayerHeaders, IReadOnlyList<Line> Lines, bool Truncated);

    private readonly List<string> head;
    /// The `app notes:` line, left out of change lists (the full list they build on has it).
    private readonly string? appNotes;
    public string Time { get; }
    /// Null when the window can't be read.
    public ElementSection? Section { get; }
    public string? RunningApps { get; }

    public ScreenParts(ScreenObservation obs)
    {
        Time = ObservationFormatter.TimeString(obs.Timestamp);
        head = [$"<screen time=\"{Time}\">"];
        string header = "app: " + Clean(obs.AppName, 60);
        if (!string.IsNullOrEmpty(obs.WindowTitle)) header += $"  window: \"{Clean(obs.WindowTitle, 80)}\"";
        head.Add(header);
        appNotes = AppNotes.Note(obs.AppId) is { } note ? "app notes: " + Clean(note, 300) : null;
        head.Add(ObservationFormatter.CanvasLine(obs));
        if (obs.ScreenshotJpeg is not null) head.Add("screenshot: attached (same coordinate space as the canvas)");

        if (obs.AccessibilityAvailable)
        {
            var menu = obs.Elements.Where(e => e.IsMenuBarItem).Select(e => $"#{e.Id} {Clean(e.Label, 24)}").ToList();
            var rest = obs.Elements.Where(e => !e.IsMenuBarItem).ToList();
            // When everything is in one layer (a dialog window), there's nothing behind to tell it from.
            bool showLayer = rest.Any(e => e.Layer is null) || rest.Select(e => e.Layer).Distinct().Count() > 1;
            Section = new ElementSection(menu.Count == 0 ? null : "menu: " + string.Join("  ", menu),
                ObservationFormatter.LayerHeaders(rest),
                rest.Select(e => new Line(e.Id, ObservationFormatter.Line(e, obs.Canvas, showLayer))).ToList(),
                obs.Truncated && rest.Count > 0);
        }
        if (obs.RunningApps.Count > 0)
            RunningApps = "running apps: " + string.Join(", ", obs.RunningApps.Take(30).Select(a => Clean(a, 60)));
    }

    private static string Clean(string s, int max) => ObservationFormatter.Clean(s, max);

    /// The element list in full, then the running apps.
    internal List<string> FullBody
    {
        get
        {
            var o = new List<string>();
            if (Section is { } section)
            {
                if (section.MenuLine is { } menu) o.Add(menu);
                o.AddRange(section.LayerHeaders);
                if (section.Lines.Count == 0) o.Add(NoneFoundNote);
                else
                {
                    o.Add("elements:");
                    o.AddRange(section.Lines.Select(l => l.Text));
                    if (section.Truncated) o.Add(TruncatedNote);
                }
            }
            else o.Add(UnavailableNote);
            if (RunningApps is not null) o.Add(RunningApps);
            return o;
        }
    }

    /// The whole block: head, app notes, `body`, the command results and the closing tag.
    internal string Assemble(IEnumerable<string> body, IReadOnlyList<string> feedback, bool includeAppNotes = true)
    {
        var o = new List<string>(head);
        if (includeAppNotes && appNotes is not null) o.Insert(2, appNotes);
        o.AddRange(body);
        if (feedback.Count > 0)
        {
            o.Add("results of your last commands:");
            o.AddRange(feedback.TakeLast(12).Select(f => "- " + Clean(f, 200)));
        }
        o.Add("</screen>");
        return string.Join("\n", o);
    }
}
