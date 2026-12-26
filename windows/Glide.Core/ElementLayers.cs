namespace Glide.Core;

/// Recognizes layers and gathers the text of a sheet or dialog. Pure; perception calls it while it walks the tree.
public static class ElementLayers
{
    /// Longest dialog text attached to an element.
    public const int DialogTextLimit = 200;

    /// The layer an element with this role and subrole opens, or null for an ordinary container.
    /// Web dialogs come as a group with an ARIA dialog subrole.
    public static ElementLayer? Layer(string role, string? subrole) => role switch
    {
        "AXMenu" => ElementLayer.Menu,
        "AXPopover" => ElementLayer.Popover,
        "AXSheet" => ElementLayer.Sheet,
        "AXDialog" or "AXSystemDialog" => ElementLayer.Dialog,
        _ => subrole is "AXDialog" or "AXSystemDialog" or "AXApplicationDialog" or "AXApplicationAlertDialog"
            ? ElementLayer.Dialog : null,
    };

    /// As above, for an element met while walking the tree. A dialog *window* counts only while it is the
    /// focused window: an unfocused one (a Settings or progress panel beside the window in use) is not on
    /// top of it and gets no keys, so it must not be listed first or tagged as on top.
    public static ElementLayer? Layer(string role, string? subrole, bool isFocusedWindow)
    {
        var layer = Layer(role, subrole);
        return layer == ElementLayer.Dialog && role == "AXWindow" && !isFocusedWindow ? null : layer;
    }

    /// The title, then the texts in reading order, whitespace collapsed, repeats dropped, capped at `limit`.
    /// Null when there is no text. The caller never passes text from under a password field.
    public static string? DialogText(string? title, IEnumerable<string> texts, int limit = DialogTextLimit)
    {
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int length = 0;
        foreach (var raw in texts.Prepend(title ?? ""))
        {
            string text = string.Join(" ", raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (text.Length == 0 || !seen.Add(text.ToLowerInvariant())) continue;
            parts.Add(text);
            length += text.Length + 1;
            if (length > limit) break;
        }
        return parts.Count == 0 ? null : ObservationFormatter.Truncate(string.Join(" ", parts), limit);
    }
}

/// Picks which elements fit the observation's element cap: layer elements first (a sheet's buttons must not
/// be cut for a long page behind it), then everything else; within each, the focused element, then controls,
/// then structure (rows, headings), then a limited number of texts.
public static class ElementSelection
{
    public enum Tier { Interactive, Structure, Text }

    /// One candidate, in the order it would be listed. Same label and rounded frame = duplicate, listed once.
    public sealed record Entry(bool Layered, bool Focused, Tier Tier, string Label, RectD Frame);

    /// `Chosen`: indices into the entries, in their original order.
    public sealed record Result(IReadOnlyList<int> Chosen, bool Truncated);

    /// `budget`: room left in the list. `layerBudget`: how much of it layer elements may take before the rest
    /// gets a turn (those past it still compete for what is left). `maxTexts`: most static texts, focused aside.
    public static Result Choose(IReadOnlyList<Entry> entries, int budget, int layerBudget, int maxTexts)
    {
        var chosen = new bool[entries.Count];
        var dedupe = new HashSet<(string, int, int, int, int)>();
        int texts = 0, used = 0;
        Func<Entry, bool>[] passes =
            [e => e.Focused, e => e.Tier == Tier.Interactive, e => e.Tier == Tier.Structure, e => e.Tier == Tier.Text];

        // False when it stopped for lack of room (or of text slots) with entries left.
        bool Fill(int limit, bool layeredOnly)
        {
            foreach (var pass in passes)
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    if (chosen[i] || (layeredOnly && !e.Layered) || !pass(e)) continue;
                    if (used >= limit) return false;
                    if (e.Tier == Tier.Text && !e.Focused && texts >= maxTexts) return false;
                    var key = (e.Label.ToLowerInvariant(), (int)Canvas.Round(e.Frame.X), (int)Canvas.Round(e.Frame.Y),
                        (int)Canvas.Round(e.Frame.Width), (int)Canvas.Round(e.Frame.Height));
                    if (!dedupe.Add(key)) continue;
                    chosen[i] = true;
                    used++;
                    if (e.Tier == Tier.Text) texts++;
                }
            return true;
        }

        budget = Math.Max(0, budget);
        Fill(Math.Min(budget, Math.Max(0, layerBudget)), layeredOnly: true);
        bool truncated = !Fill(budget, layeredOnly: false);
        return new Result(Enumerable.Range(0, entries.Count).Where(i => chosen[i]).ToList(), truncated);
    }
}
