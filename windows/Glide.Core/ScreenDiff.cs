using System.Globalization;

namespace Glide.Core;

/// Keeps element ids stable from one look to the next, so a `<screen>` can list only what changed.
///
/// Elements are matched to the previous look's: first by the accessibility object itself (`TIdentity`, with
/// the same role), then by role, subrole, label and layer at about the same place (or, when exactly one element
/// on each side has that key, anywhere, so a scrolled control keeps its id). A new element gets an id never
/// used before in this app, so an id the model saw can't come back as a different element. Ids start over from
/// 1 for another app, and when nothing at all matched.
public sealed class ElementIDTracker<TIdentity> where TIdentity : class
{
    /// Elements with centers this close (in screen pixels) and the same role and label are the same element.
    public const double NearDistance = 24;

    private readonly record struct Remembered(UIElementInfo Info, TIdentity? Identity);
    private readonly record struct MatchKey(string Role, string? Subrole, string Label, bool IsMenuBarItem, ElementLayer? Layer)
    {
        public static MatchKey Of(UIElementInfo e) => new(e.Role, e.Subrole, e.Label, e.IsMenuBarItem, e.Layer);
    }

    private readonly IEqualityComparer<TIdentity> comparer;
    private IReadOnlyList<Remembered> previous = [];
    private int? pid;
    /// The next fresh id.
    public int NextId { get; private set; } = 1;

    /// `identityComparer` compares accessibility objects (e.g. UI Automation runtime ids by content).
    public ElementIDTracker(IEqualityComparer<TIdentity>? identityComparer = null) =>
        comparer = identityComparer ?? EqualityComparer<TIdentity>.Default;

    /// Forget the previous look: the next one is numbered from 1.
    public void Reset()
    {
        previous = [];
        pid = null;
        NextId = 1;
    }

    /// `elements` (one look, in list order) with stable ids, and the tracker to keep if this look is the one
    /// that counts (perception publishes only the newest of overlapping looks). `identities` is in the same
    /// order, null or missing where unknown.
    public (IReadOnlyList<UIElementInfo> Elements, ElementIDTracker<TIdentity> Tracker) Assigning(
        IReadOnlyList<UIElementInfo> elements, IReadOnlyList<TIdentity?> identities, int pid)
    {
        var next = (ElementIDTracker<TIdentity>)MemberwiseClone();
        var ids = next.AssignIds(elements, identities, pid);
        var result = elements.Select((e, i) => e with { Id = ids[i] }).ToList();
        next.previous = result.Select((e, i) => new Remembered(e, i < identities.Count ? identities[i] : null)).ToList();
        next.pid = pid;
        return (result, next);
    }

    /// Assigns and keeps the result.
    public IReadOnlyList<UIElementInfo> Assign(IReadOnlyList<UIElementInfo> elements, IReadOnlyList<TIdentity?> identities, int pid)
    {
        var (result, next) = Assigning(elements, identities, pid);
        (previous, this.pid, NextId) = (next.previous, next.pid, next.NextId);
        return result;
    }

    private int[] AssignIds(IReadOnlyList<UIElementInfo> elements, IReadOnlyList<TIdentity?> identities, int pid)
    {
        if (pid != this.pid || previous.Count == 0) return FreshIds(elements.Count);
        var ids = new int?[elements.Count];
        var claimed = new bool[previous.Count];
        int matched = 0;

        // 1. The same accessibility object, still the same kind of element.
        var byIdentity = new Dictionary<TIdentity, int>(comparer);
        for (int i = 0; i < previous.Count; i++)
            if (previous[i].Identity is { } identity) byIdentity.TryAdd(identity, i);
        for (int i = 0; i < elements.Count; i++)
        {
            if (i >= identities.Count || identities[i] is not { } identity || !byIdentity.TryGetValue(identity, out int old)
                || claimed[old] || previous[old].Info.Role != elements[i].Role) continue;
            ids[i] = previous[old].Info.Id;
            claimed[old] = true;
            matched++;
        }

        // 2. Same key: nearest pairs first, within NearDistance, or a unique pair anywhere.
        var oldByKey = Enumerable.Range(0, previous.Count).Where(i => !claimed[i]).ToLookup(i => MatchKey.Of(previous[i].Info));
        foreach (var group in Enumerable.Range(0, elements.Count).Where(i => ids[i] is null).GroupBy(i => MatchKey.Of(elements[i])))
        {
            var news = group.ToList();
            var olds = oldByKey[group.Key].ToList();
            bool unique = news.Count == 1 && olds.Count == 1;
            var pairs = from n in news
                        from o in olds
                        let distance = Distance(elements[n].Frame, previous[o].Info.Frame)
                        where unique || distance <= NearDistance
                        orderby distance, n, o
                        select (n, o);
            foreach (var (n, o) in pairs)
            {
                if (ids[n] is not null || claimed[o]) continue;
                ids[n] = previous[o].Info.Id;
                claimed[o] = true;
                matched++;
            }
        }

        // 3. Nothing matched: a new screen, numbered afresh. Otherwise new elements get unused ids.
        if (matched == 0) return FreshIds(elements.Count);
        NextId = Math.Max(NextId, previous.Max(r => r.Info.Id) + 1);
        var assigned = new int[ids.Length];
        for (int i = 0; i < ids.Length; i++) assigned[i] = ids[i] ?? NextId++;
        return assigned;
    }

    private int[] FreshIds(int count)
    {
        NextId = count + 1;
        return Enumerable.Range(1, count).ToArray();
    }

    private static double Distance(RectD a, RectD b)
    {
        double dx = a.MidX - b.MidX, dy = a.MidY - b.MidY;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}

/// The full element list the model was last shown, kept to write the next screens as change lists.
public sealed class ScreenListBase
{
    /// The `time` of the `<screen>` that carried it.
    public required string Time { get; init; }
    internal string AppName { get; init; } = null!;
    internal int Pid { get; init; }
    internal string? WindowTitle { get; init; }
    internal Canvas Canvas { get; init; } = null!;
    internal ScreenParts.ElementSection Section { get; init; } = null!;
    internal string? RunningApps { get; init; }
    /// Element lines by id.
    internal IReadOnlyDictionary<int, string> Lines { get; init; } = null!;
    /// Change lists sent since this full list.
    public int ChangeListsSent { get; internal set; }
}

/// Writes each `<screen>` in full or, when the screen is mostly the one the model last saw in full, as a
/// compact change list. A change list always describes the difference from that one full list (not from the
/// previous change list), so the model needs only the full list and the newest change list.
///
/// The full list goes out instead when there is none to build on, the caller asks for one, the app, window or
/// canvas changed, the full list may no longer be in what the model reads, every MaxChangeListsPerBase screens,
/// or when the change list would be more than MaxChangeRatio of the full list.
public sealed class ScreenListMemory
{
    public const int MaxChangeListsPerBase = 8;
    public const double MaxChangeRatio = 0.6;

    /// Why a screen went out in full.
    public enum FullReason { NoBase, Requested, OtherScreen, BaseNotVisible, Refresh, TooManyChanges, NoElementList }

    /// One written `<screen>` block. `Reason` is null for a change list.
    public sealed record Rendered(string Text, FullReason? Reason)
    {
        public bool IsChangeList => Reason is null;
    }

    public ScreenListBase? Base { get; private set; }

    /// Forget the full list (a new conversation): the next screen goes out in full.
    public void Reset() => Base = null;

    /// Writes `obs` and remembers what the model now has. `baseVisible`: the full list sent earlier is still in
    /// what the model reads.
    public Rendered Render(ScreenObservation obs, IReadOnlyList<string>? feedback = null, bool forceFull = false,
        bool baseVisible = true)
    {
        feedback ??= [];
        var parts = new ScreenParts(obs);
        var reason = WhyFull(obs, parts, forceFull, baseVisible);
        if (reason is null && Base is { } b && ChangeBody(parts, b) is { } diff)
        {
            if (JoinedLength(diff) <= JoinedLength(parts.FullBody) * MaxChangeRatio)
            {
                b.ChangeListsSent++;
                return new Rendered(parts.Assemble(diff, feedback, includeAppNotes: false), null);
            }
            reason = FullReason.TooManyChanges;
        }
        Base = parts.Section is { Lines.Count: > 0 } section
            ? new ScreenListBase
            {
                Time = parts.Time, AppName = obs.AppName, Pid = obs.Pid, WindowTitle = obs.WindowTitle, Canvas = obs.Canvas,
                Section = section, RunningApps = parts.RunningApps,
                Lines = section.Lines.GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.Last().Text),
            }
            : null; // Nothing to build on.
        return new Rendered(parts.Assemble(parts.FullBody, feedback), reason ?? FullReason.OtherScreen);
    }

    private static int JoinedLength(IEnumerable<string> lines) => lines.Sum(l => l.Length + 1);

    private FullReason? WhyFull(ScreenObservation obs, ScreenParts parts, bool forceFull, bool baseVisible)
    {
        if (Base is not { } b) return FullReason.NoBase;
        if (forceFull) return FullReason.Requested;
        if (parts.Section is not { Lines.Count: > 0 }) return FullReason.NoElementList;
        if (b.Pid != obs.Pid || b.AppName != obs.AppName || b.WindowTitle != obs.WindowTitle || b.Canvas != obs.Canvas)
            return FullReason.OtherScreen;
        if (!baseVisible) return FullReason.BaseNotVisible;
        return b.ChangeListsSent >= MaxChangeListsPerBase ? FullReason.Refresh : null;
    }

    /// The change-list body (element part and running apps), or null without an element list.
    private static List<string>? ChangeBody(ScreenParts parts, ScreenListBase b)
    {
        if (parts.Section is not { } section) return null;
        var changed = new List<string>();
        var added = new List<string>();
        var present = new HashSet<int>();
        foreach (var line in section.Lines)
        {
            present.Add(line.Id);
            if (!b.Lines.TryGetValue(line.Id, out var old)) added.Add(line.Text);
            else if (old != line.Text) changed.Add(line.Text);
        }
        var removed = b.Section.Lines.Where(l => !present.Contains(l.Id)).Select(l => $"#{l.Id}").ToList();
        var o = new List<string>();
        if (section.MenuLine != b.Section.MenuLine) o.Add(section.MenuLine ?? "menu: (none now)");
        if (!section.LayerHeaders.SequenceEqual(b.Section.LayerHeaders))
        {
            if (section.LayerHeaders.Count == 0) o.Add("no sheet, dialog or popover is open now");
            else o.AddRange(section.LayerHeaders);
        }
        if (changed.Count == 0 && added.Count == 0 && removed.Count == 0)
            o.Add($"elements: same as the full list at {b.Time} (no changes)");
        else
        {
            o.Add($"elements: same window as the full list at {b.Time}; only changes are listed (every other element there is unchanged)");
            if (changed.Count > 0) { o.Add("changed:"); o.AddRange(changed); }
            if (added.Count > 0) { o.Add("added:"); o.AddRange(added); }
            if (removed.Count > 0) o.Add("removed: " + string.Join(" ", removed));
        }
        if (section.Truncated) o.Add(ScreenParts.TruncatedNote);
        if (parts.RunningApps != b.RunningApps && parts.RunningApps is { } apps) o.Add(apps);
        return o;
    }

    /// The element lines (id → line) the model has after reading `baseList` and then the change list `text`:
    /// for tests and checks, the inverse of the change-list body.
    public static Dictionary<int, string> Apply(string changeList, ScreenListBase baseList)
    {
        var lines = new Dictionary<int, string>(baseList.Lines);
        static bool Id(string s, out int id) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out id);
        foreach (var line in changeList.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("removed: ", StringComparison.Ordinal))
            {
                foreach (var token in line["removed: ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (Id(token[1..], out int id)) lines.Remove(id);
            }
            else if (line.StartsWith('#') && Id(new string(line.Skip(1).TakeWhile(char.IsAsciiDigit).ToArray()), out int id))
                lines[id] = line;
        }
        return lines;
    }
}
