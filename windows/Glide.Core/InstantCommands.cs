using System.Text.Json;

namespace Glide.Core;

/// Requests simple enough to run without asking the model: "open Notepad", "scroll down", "new tab".
/// They still go through the risk gate and the executor's own checks. Anything this grammar doesn't
/// recognize exactly, or an `open` that fails, goes to the model as usual.
/// Windows port: ⌘ is Ctrl, and shortcuts are gated by app id (lowercase exe name without .exe).
public static class InstantCommands
{
    /// The commands for `instruction`, or null when it needs the model.
    /// - frontmostAppId: The app that will get the keys (null when unknown: app-specific shortcuts then go to the model).
    /// - frontIsSelf: Glide itself is in front (after Settings): every key shortcut would land in its own windows,
    ///   so they all go to the model, which hands activation back first. Scrolls and `open` stay instant.
    /// - lastScroll: The last instant scroll and when it ran, for "again" / "more". `now` and `At` must use the
    ///   same clock; `now` defaults to UtcNow.
    /// The user's own name for the app: "Jarvis, open Notepad".
    public static string AssistantName { get; set; } = "Wlide";

    public static IReadOnlyList<GlideAction>? Actions(string instruction, string? frontmostAppId = null, bool frontIsSelf = false,
        (DateTime At, int Dy)? lastScroll = null, DateTime? now = null)
    {
        string text = Normalized(instruction);
        if (text.Length is 0 or > 60) return null;
        if (frontIsSelf && (GlobalShortcuts.ContainsKey(text) || TabShortcuts.ContainsKey(text) || BrowserShortcuts.ContainsKey(text)))
            return null;
        if (GlobalShortcuts.TryGetValue(text, out var combo)) return [Press(combo)];
        // A gated phrase never falls through to `open` or `scroll` ("new tab" in Mail is not "open tab").
        if (TabShortcuts.TryGetValue(text, out combo)) return IsApp(frontmostAppId, KnownApps.TabbedAppIds) ? [Press(combo)] : null;
        if (BrowserShortcuts.TryGetValue(text, out combo)) return IsApp(frontmostAppId, KnownApps.BrowserAppIds) ? [Press(combo)] : null;
        if (RepeatScroll(text, lastScroll, now ?? DateTime.UtcNow) is { } repeated) return [repeated];
        if (System.Text.RegularExpressions.Regex.IsMatch(text, @"^remember (?:(?:what|which|all|the|my|all my|all the) )?(?:open )?windows(?: that)?(?: (?:i have|i ve|i've|are|i got))?(?: currently| right now)?(?: open| opened)?(?: right now| now)?$")) return [new GlideAction.Remember("", true)];
        if (Scroll(text) is { } scroll) return [scroll];
        if (Open(text, instruction) is { } open) return [open];
        return null;
    }

    // MARK: Grammar

    private static GlideAction Press(KeyCombo combo) => new GlideAction.Key(combo);
    private static bool IsApp(string? appId, HashSet<string> set) => appId is not null && set.Contains(appId);

    /// Shortcuts that mean the same in nearly every Windows app.
    private static readonly Dictionary<string, KeyCombo> GlobalShortcuts = new()
    {
        ["new window"] = new("n", KeyModifier.Control),
        ["open a new window"] = new("n", KeyModifier.Control),
        ["undo"] = new("z", KeyModifier.Control),
        ["redo"] = new("y", KeyModifier.Control),
        ["copy"] = new("c", KeyModifier.Control),
        ["copy that"] = new("c", KeyModifier.Control),
        ["paste"] = new("v", KeyModifier.Control),
        ["paste it"] = new("v", KeyModifier.Control),
        ["select all"] = new("a", KeyModifier.Control),
        ["save"] = new("s", KeyModifier.Control),
        ["save it"] = new("s", KeyModifier.Control),
        ["find"] = new("f", KeyModifier.Control),
        ["zoom in"] = new("=", KeyModifier.Control),
        ["zoom out"] = new("-", KeyModifier.Control),
        // A few safe Windows-key shortcuts. Minimize (Win+Down) is left out: it is unreliable.
        ["show desktop"] = new("d", KeyModifier.Win),
        ["show the desktop"] = new("d", KeyModifier.Win),
        ["start menu"] = new("win"),
        ["open start menu"] = new("win"),
        ["task view"] = new("tab", KeyModifier.Win),
    };

    /// Tab shortcuts, only for apps with tabs (`KnownApps.TabbedAppIds`).
    private static readonly Dictionary<string, KeyCombo> TabShortcuts = new()
    {
        ["new tab"] = new("t", KeyModifier.Control),
        ["open a new tab"] = new("t", KeyModifier.Control),
        ["open new tab"] = new("t", KeyModifier.Control),
        ["close tab"] = new("w", KeyModifier.Control),
        ["close this tab"] = new("w", KeyModifier.Control),
        ["close the tab"] = new("w", KeyModifier.Control),
        ["next tab"] = new("tab", KeyModifier.Control),
        ["previous tab"] = new("tab", KeyModifier.Control, KeyModifier.Shift),
    };

    /// Browser shortcuts, only for browsers (`KnownApps.BrowserAppIds`).
    private static readonly Dictionary<string, KeyCombo> BrowserShortcuts = new()
    {
        ["reload"] = new("r", KeyModifier.Control),
        ["reload the page"] = new("r", KeyModifier.Control),
        ["refresh"] = new("r", KeyModifier.Control),
        ["refresh the page"] = new("r", KeyModifier.Control),
        ["reopen closed tab"] = new("t", KeyModifier.Control, KeyModifier.Shift),
        ["go back"] = new("left", KeyModifier.Alt),
        ["go forward"] = new("right", KeyModifier.Alt),
    };

    /// How long after an instant scroll "again" or "more" repeats it.
    private const double RepeatScrollWindowSeconds = 15;

    /// Lines in a "page down".
    private const int PageLines = 25;

    /// "again" / "more" repeat the last instant scroll, "a little more" by half, shortly after it.
    private static GlideAction? RepeatScroll(string text, (DateTime At, int Dy)? last, DateTime now)
    {
        if (last is not { } ls || ls.Dy == 0 || (now - ls.At).TotalSeconds > RepeatScrollWindowSeconds) return null;
        return text switch
        {
            "again" or "more" => new GlideAction.Scroll(null, 0, ls.Dy),
            "a little more" or "a bit more" => new GlideAction.Scroll(null, 0, ls.Dy / 2 == 0 ? Math.Sign(ls.Dy) : ls.Dy / 2),
            _ => null,
        };
    }

    private static readonly (string Suffix, int Lines)[] ScrollAmounts =
        [("", 5), (" a bit", 2), (" a little", 2), (" a lot", 15), (" more", 5), (" a page", PageLines)];

    private static GlideAction? Scroll(string text)
    {
        foreach (var (direction, sign) in new[] { ("down", 1), ("up", -1) })
        {
            if (text == $"page {direction}") return new GlideAction.Scroll(null, 0, sign * PageLines);
            foreach (var (suffix, lines) in ScrollAmounts)
                if (text == $"scroll {direction}{suffix}") return new GlideAction.Scroll(null, 0, sign * lines);
        }
        return null;
    }

    private static readonly string[] OpenVerbs = ["open ", "launch ", "start ", "switch to ", "go to ", "open up "];

    private static readonly HashSet<string> BlockedWords =
    [
        "the", "my", "a", "an", "this", "that", "it", "new", "and", "then", "in", "on",
        "with", "for", "to", "from", "of", "all", "last", "latest", "first", "next",
        "previous", "settings", "preferences", "file", "folder", "tab", "window", "email",
        "message", "link", "page", "document",
    ];

    /// "open Notepad", "launch Notes", "switch to Slack", "go to github.com". Only a short name or address:
    /// "open the settings", "open Notepad and search for…" or "open my last email" need the model.
    private static GlideAction? Open(string text, string original)
    {
        string? verb = OpenVerbs.Where(v => text.StartsWith(v, StringComparison.Ordinal)).MaxBy(v => v.Length);
        if (verb is null) return null;
        string target = text[verb.Length..].Trim();
        string[] words = target.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (target.Length == 0 || words.Length > 3) return null;
        bool looksLikeAddress = IsAddress(target);
        if (verb == "go to " && !looksLikeAddress) return null; // "go to settings" is a place inside an app
        if (!looksLikeAddress)
        {
            if (words.Any(BlockedWords.Contains)
                || !target.All(c => char.IsLetter(c) || char.IsNumber(c) || c is ' ' or '-' or '.')) return null;
        }
        // The user's own spelling (the app name's case matters for display, not for launching).
        string originalTrimmed = StripPunctuation(original.Trim());
        string originalTarget = originalTrimmed.Length >= target.Length ? originalTrimmed[^target.Length..] : target;
        return new GlideAction.Open(originalTarget.ToLowerInvariant() == target ? originalTarget : target);
    }

    private static bool IsAddress(string target)
    {
        if (target.Contains(' ')) return false;
        if (target.StartsWith("http://", StringComparison.Ordinal) || target.StartsWith("https://", StringComparison.Ordinal)) return true;
        string[] parts = target.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        string tld = parts[^1];
        return tld.Length is >= 2 and <= 6 && tld.All(char.IsLetter);
    }

    // MARK: Normalizing

    private static string Normalized(string instruction)
    {
        string t = StripPunctuation(instruction.Trim()).ToLowerInvariant();
        foreach (string prefix in new[] { "please ", "can you ", "could you ", "hey glide ", "glide ", "hey wlide ", "wlide ", $"hey {AssistantName.ToLowerInvariant()} ", $"{AssistantName.ToLowerInvariant()} " })
            if (t.StartsWith(prefix, StringComparison.Ordinal)) t = t[prefix.Length..];
        foreach (string suffix in new[] { " please", " for me" })
            if (t.EndsWith(suffix, StringComparison.Ordinal)) t = t[..^suffix.Length];
        return string.Join(' ', t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string StripPunctuation(string s) => s.TrimEnd('.', '!', '?');
}

/// App ids of apps whose shortcuts instant commands rely on: the lowercase exe name without .exe.
/// Case-insensitive, like Windows file names.
public static class KnownApps
{
    /// Browsers: Ctrl+R reloads, Alt+Left and Alt+Right go back and forward, Ctrl+L focuses the address bar.
    /// The one list for both instant commands and loading pages in the current tab.
    public static readonly HashSet<string> BrowserAppIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "zen", "arc", "chromium",
    };

    /// Apps where Ctrl+T, Ctrl+W and Ctrl+Tab mean tabs: the browsers, File Explorer (Windows 11 has tabs) and
    /// Notepad. Windows Terminal is not here: Ctrl+W and Ctrl+T go to the shell there.
    public static readonly HashSet<string> TabbedAppIds = new(BrowserAppIds, StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "notepad",
    };
}

/// Short tips about an app's quirks, shown to the model while that app is in front.
/// Built in for common apps; `Custom` (from the user's AppNotes.json, keyed by app id) adds to or replaces them.
public static class AppNotes
{
    public static readonly IReadOnlyDictionary<string, string> BuiltIn = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Ctrl+L focuses the address bar; Ctrl+T opens a tab; type a URL then Enter to load it",
        ["msedge"] = "Ctrl+L focuses the address bar; Ctrl+T opens a tab; type a URL then Enter to load it",
        ["brave"] = "Ctrl+L focuses the address bar; Ctrl+T opens a tab; type a URL then Enter to load it",
        ["firefox"] = "Ctrl+L focuses the address bar; Ctrl+T opens a tab; type a URL then Enter to load it",
        ["explorer"] = "Ctrl+L focuses the path bar: type a path then Enter; F2 renames; Delete moves the selection to the Recycle Bin (destructive)",
        ["outlook"] = "Ctrl+N starts a message; Ctrl+Enter or Alt+S sends it (needs confirmation)",
        ["olk"] = "Ctrl+N starts a message; Ctrl+Enter or Alt+S sends it (needs confirmation)",
        ["slack"] = "Ctrl+K jumps to a channel or person; Enter sends a message; Shift+Enter adds a line break",
        ["discord"] = "Ctrl+K jumps to a channel or server; Enter sends a message; Shift+Enter adds a line break",
        ["ms-teams"] = "Ctrl+E searches; Enter sends a message",
        ["whatsapp"] = "Enter sends a message",
        ["telegram"] = "Enter sends a message",
        ["spotify"] = "Space plays or pauses; Ctrl+K or Ctrl+L searches",
        ["systemsettings"] = "Settings: type in the \"Find a setting\" box to find a setting by name",
        ["windowsterminal"] = "Enter runs the typed command: check commands before sending Enter; Ctrl+Shift+T opens a new tab",
        ["powershell"] = "Enter runs the typed command: check commands before sending Enter",
        ["pwsh"] = "Enter runs the typed command: check commands before sending Enter",
        ["cmd"] = "Enter runs the typed command: check commands before sending Enter",
        ["code"] = "Ctrl+Shift+P opens the command palette; Ctrl+P opens a file by name",
        ["notepad"] = "Ctrl+N makes a new document; Ctrl+S saves",
        ["winword"] = "Ctrl+S saves; Ctrl+F finds text",
        ["excel"] = "F2 edits a cell; Enter commits and moves down; Ctrl+G or the Name Box jumps to a cell",
        ["powerpnt"] = "F5 starts the slideshow from the first slide; Ctrl+S saves",
        ["steam"] = "Use the search box at the top to find a game; check before clicking Buy or Install",
    };

    private static readonly object Gate = new();
    private static Dictionary<string, string> custom = new(StringComparer.OrdinalIgnoreCase);

    /// Notes from the user, keyed by app id. An empty string hides a built-in note.
    public static IReadOnlyDictionary<string, string> Custom
    {
        get { lock (Gate) return new Dictionary<string, string>(custom, StringComparer.OrdinalIgnoreCase); }
        set
        {
            var copy = value is null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase);
            lock (Gate) custom = copy;
        }
    }

    public static string? Note(string? appId)
    {
        if (appId is null) return null;
        string? note = null;
        lock (Gate)
        {
            if (custom.TryGetValue(appId, out var userNote)) note = userNote;
            else if (BuiltIn.TryGetValue(appId, out var builtIn)) note = builtIn;
        }
        return string.IsNullOrEmpty(note) ? null : note;
    }

    /// Parses an AppNotes.json file: `{"chrome": "…"}`. Invalid files, or any non-string value, give no notes.
    public static Dictionary<string, string> Parse(byte[] json)
    {
        try
        {
            var notes = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return notes is null || notes.Values.Any(v => v is null) ? new() : notes;
        }
        catch (JsonException)
        {
            return new();
        }
    }
}
