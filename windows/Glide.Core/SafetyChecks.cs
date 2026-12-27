namespace Glide.Core;

/// What an executor does with the rest of a batch once one of its commands failed or was declined. The model plans a
/// batch as a whole: after a failed `click #12` the queued `type "…\n"` would land wherever focus happens to be.
public sealed class BatchDrop
{
    private const int ListedCommands = 5;
    private string? failed;
    private readonly List<string> dropped = [];

    public bool IsDropping { get; private set; }
    public IReadOnlyList<string> Dropped => dropped;

    /// Failures of `say`, `wait` and drawings don't drop the rest: nothing later depends on them.
    public static bool FailureDropsRest(GlideAction action) => action.TouchesUI;

    /// Starts dropping; failedCommand null = the user declined. The first reason is kept.
    public void Start(string? failedCommand, IEnumerable<GlideAction> queued)
    {
        if (!IsDropping) { IsDropping = true; failed = failedCommand; }
        foreach (var a in queued) Drop(a);
    }

    /// Questions don't count: the risk gate adds its own, which the model never wrote.
    public void Drop(GlideAction action)
    {
        if (!action.IsControl && action is not GlideAction.Confirm) dropped.Add(action.ShortDescription);
    }

    /// The feedback line about what was dropped (null when nothing was), and stops dropping.
    public string? TakeNote()
    {
        string? note = null;
        if (IsDropping && dropped.Count > 0)
            note = failed is null ? $"skipped {dropped.Count} later command(s) after the user declined"
                : $"skipped {dropped.Count} later command(s) because “{failed}” failed; don't repeat a step that may have worked. Skipped: "
                  + string.Join("; ", dropped.Take(ListedCommands)) + (dropped.Count > ListedCommands ? "; …" : "");
        IsDropping = false;
        failed = null;
        dropped.Clear();
        return note;
    }
}

/// Decides whether a `done` written in the same turn as UI commands can be trusted: the screen must have changed after
/// a click or Enter, and an app the batch opened (as its last UI command) must be in front. Screens the element
/// tree can't describe well are never refused. `set` and `type` are left out: a field's value may not show in the tree.
public static class DoneCheck
{
    public static bool NeedsCheck(GlideAction? last, string? openedApp, UIElementInfo? focused = null)
        => IsCommitting(last, focused) || (openedApp is not null && IsAppName(openedApp));

    /// Why the done should not be accepted yet, or null when nothing speaks against it.
    public static string? Refusal(GlideAction? last, int? before, ScreenObservation after, string? openedApp, int? openedPid,
                                  UIElementInfo? focused, int sparseThreshold)
    {
        if (openedApp is not null && IsAppName(openedApp) && after.AppName.Length > 0
            && !(openedPid is { } pid && pid != 0 && pid == after.Pid) && !SameApp(openedApp, after.AppName, after.AppId))
            return $"“{openedApp}” is not in front ({after.AppName} is)";
        if (last is null || !IsCommitting(last, focused) || before is null || after.Truncated
            || after.Elements.Count(e => !e.IsMenuBarItem) < sparseThreshold || ScreenFingerprint.Of(after) != before) return null;
        return $"the screen didn't change after “{last.ShortDescription}”";
    }

    /// A click on a listed element, or a key press with Enter. In a text area a plain (or Shift+) Enter types a newline.
    public static bool IsCommitting(GlideAction? action, UIElementInfo? focused = null) => action switch
    {
        GlideAction.Click { Target: Target.Element } => true,
        GlideAction.Key k => k.Combos.Any(c => c.Key is "return" or "keypadenter"
            && !(focused?.Role == "AXTextArea" && c.Modifiers.All(m => m == KeyModifier.Shift))),
        _ => false,
    };

    /// Whether an `open` target names an app (not a URL, path, file or domain).
    public static bool IsAppName(string target)
    {
        string n = Normalized(target);
        return n.Length > 0 && n.IndexOfAny([':', '/', '\\', '.', '%']) < 0 && n[0] != '~';
    }

    /// Lenient app-name match: either name inside the other ("Chrome" is "Google Chrome"), or the executable's name.
    /// File Explorer in front also counts: opening a folder or file often leaves it there.
    public static bool SameApp(string opened, string front, string? appId = null)
    {
        string a = Normalized(opened), b = Normalized(front);
        if (a.Length == 0 || b.Length == 0 || a.Contains(b) || b.Contains(a) || b == "file explorer") return true;
        string compact = string.Concat(a.Where(c => !char.IsWhiteSpace(c)));
        if (appId is null || compact.Length < 3) return false;
        string id = appId.ToLowerInvariant();
        return id.Contains(compact) || (id.Length >= 4 && compact.Contains(id));
    }

    private static string Normalized(string name)
    {
        string n = name.Trim(' ', '\t', '\r', '\n', '"', '\'', '“', '”', '‘', '’').ToLowerInvariant();
        return n.EndsWith(".exe") ? n[..^4] : n;
    }
}

/// Checks a command's element ids against the screen the model was shown, the moment its line is parsed, so a made-up
/// id stops the batch before anything after it runs.
public static class ElementTargetCheck
{
    public static string? Problem(GlideAction action, ScreenObservation? screen)
    {
        if (screen is null) return null;
        foreach (int id in ElementIds(action))
            if (!screen.Elements.Any(e => e.Id == id)) return $"no #{id} in the latest screen; use only listed ids";
        return null;
    }

    private static IEnumerable<int> ElementIds(GlideAction action)
    {
        Target?[] targets = action switch
        {
            GlideAction.Click a => [a.Target], GlideAction.Move a => [a.Target], GlideAction.SetText a => [a.Target],
            GlideAction.Drag a => [a.From, .. a.Via, a.To], GlideAction.Hold a => [a.At], GlideAction.Scroll a => [a.Target], _ => [],
        };
        return targets.OfType<Target.Element>().Select(t => t.Id);
    }
}

/// Decides whether keys may go out now: an app that `open` launched may still be coming to the front, and the keys
/// planned for it must not land in the previous app; and a system prompt the model never saw must not get them.
public static class KeyboardTarget
{
    public enum Verdict { Proceed, Wait, Refuse }

    /// The app an `open` launched that was not in front when `open` returned. Ends with the next observation, a
    /// cancelled queue (generation), or after Lifetime.
    public sealed record Hold(int Pid, string Name, DateTime? ObservationStamp, int Generation, long SetAtMs)
    {
        public const long LifetimeMs = 30_000;
        /// A keyboard action was already refused: later ones in the batch are refused without waiting again.
        public bool Refused { get; init; }
        public bool IsStale(DateTime? stamp, int generation, long nowMs)
            => stamp != ObservationStamp || generation != Generation || nowMs - SetAtMs >= LifetimeMs;
    }

    /// Glide's own process and an unreadable front app count as "not yet", never as a match.
    public static Verdict Decide(int? pending, int? front, int ownPid, bool deadlinePassed)
        => pending is null || (front is { } f && f == pending && f != ownPid) ? Verdict.Proceed : deadlinePassed ? Verdict.Refuse : Verdict.Wait;

    public static string RefusalMessage(string? front, string expected) => $"keys not sent: {front ?? "another app"} is in front, not {expected}; look again";

    /// Windows prompts that come up on their own: UAC, SmartScreen, and the Windows Security credential prompt.
    private static readonly HashSet<string> SystemPromptIds = ["consent", "smartscreen", "credentialuibroker"];

    public static bool IsUnseenSystemPrompt(string? frontId, string? observedId)
        => frontId is not null && SystemPromptIds.Contains(frontId.ToLowerInvariant()) && !string.Equals(frontId, observedId, StringComparison.OrdinalIgnoreCase);

    public static string SystemPromptMessage(string? front) => $"keys not sent: a system dialog ({front ?? "Windows"}) came to the front; look again";
}

/// Decides whether `set` may select all and type: the keyboard focus must be on the target. If the click lands on a
/// label or a page that is still loading, focus stays where it was, and Ctrl+A plus typing would replace a whole document.
public static class SetFocusCheck
{
    /// How the focused element relates to the target: the same; inside it (the inner field of a combo box); around it
    /// (a combo box around the inner field, but also a web page that kept the focus); something else; or unreadable.
    public enum Relation { Same, Inside, Around, Different, Unknown }

    /// Refusal null and Wait false: proceed.
    public readonly record struct Decision(bool Wait, string? Refusal)
    {
        public bool Proceed => !Wait && Refusal is null;
    }

    private static readonly HashSet<string> NonTextRoles =
    [
        "AXButton", "AXLink", "AXCheckBox", "AXRadioButton", "AXPopUpButton", "AXMenuButton", "AXMenuItem", "AXMenuBarItem", "AXTab", "AXSwitch",
        "AXToggle", "AXDisclosureTriangle", "AXSlider", "AXIncrementor", "AXStepper", "AXColorWell", "AXStaticText", "AXImage",
    ];
    /// Focus on one of these after a click means the click missed the field.
    private static readonly HashSet<string> ContainerRoles = ["AXWebArea", "AXList", "AXOutline", "AXTable", "AXBrowser", "AXScrollArea"];

    /// A refusal when element `#id` never takes text, checked before anything moves.
    public static string? Preflight(string? role, int id)
        => role is not null && NonTextRoles.Contains(role) ? $"#{id} is {WithArticle(role)}, not a text field; nothing was typed" : null;

    public static bool FocusLanded(string? focusedRole, Relation relation) => relation switch
    {
        Relation.Same => true,
        Relation.Inside => focusedRole is null || (!ContainerRoles.Contains(focusedRole) && !NonTextRoles.Contains(focusedRole)),
        Relation.Around => focusedRole is not null && UIElementInfo.TextInputRoles.Contains(focusedRole),
        _ => false,
    };

    /// The decision after clicking the target, for one focus reading. Another element waits until the deadline (Chrome
    /// briefly reports the page as focused right after a click), then refuses. An unknown focus proceeds.
    public static Decision Decide(bool targetIsElement, string? focusedRole, Relation relation, bool deadlinePassed, string targetName)
    {
        bool blocked = targetIsElement ? relation != Relation.Unknown && !FocusLanded(focusedRole, relation)
            : focusedRole is not null && (ContainerRoles.Contains(focusedRole) || NonTextRoles.Contains(focusedRole));
        if (!blocked) return default;
        if (!deadlinePassed) return new(true, null);
        string place = focusedRole is null ? "another element" : WithArticle(focusedRole);
        return new(false, $"{targetName} did not take keyboard focus (focus is in {place}); nothing was typed. Look again, or click it and use type");
    }

    private static string WithArticle(string role)
    {
        string name = role == "AXStaticText" ? "label" : ObservationFormatter.RoleName(role);
        return ("aeiou".Contains(char.ToLowerInvariant(name.FirstOrDefault('x'))) ? "an " : "a ") + name;
    }
}

/// Decides whether Ctrl+L put the focus in the browser's address bar. Anything else means the page opens in a new tab:
/// a duplicate tab is better than typing a URL into a page. `inWebArea` null = the parent walk couldn't finish.
public static class AddressBarCheck
{
    public static bool Accepts(string? role, bool? inWebArea, bool pidMatches)
        => role is "AXTextField" or "AXComboBox" && pidMatches && inWebArea == false;
}

/// Keys and targets that always need approval, with a question Glide writes itself (a model `confirm` doesn't count).
public static class GuardedActions
{
    public static string? KeyQuestion(KeyCombo c, string appName)
    {
        if (c.Key == "f4" && c.Modifiers.Contains(KeyModifier.Alt)) return $"Close {appName} (Alt+F4)? Unsaved work may be lost.";
        if (c.Key == "q" && c.HasExactly(KeyModifier.Control)) return $"Quit {appName} (Ctrl+Q)? Unsaved work may be lost.";
        if (c.Key == "l" && c.HasExactly(KeyModifier.Win)) return "Lock this PC (Win+L)?";
        return null;
    }

    private static readonly HashSet<string> RunnableExtensions =
        [".exe", ".msi", ".msix", ".appx", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".jse", ".wsf", ".hta", ".scr", ".com", ".pif", ".reg", ".cpl", ".msc", ".lnk", ".url", ".jar", ".py"];

    /// Opening files and non-web addresses asks first; running a program or script says so.
    public static string? OpenQuestion(string target)
    {
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase)) return null;
        string shown = target.TruncatedForDisplay(80);
        bool path = target.Contains('\\') || target.Contains('/') || target.StartsWith('~') || target.StartsWith('%') || (target.Length > 1 && target[1] == ':');
        int dot = target.LastIndexOf('.');
        if (dot > 0 && RunnableExtensions.Contains(target[dot..].Trim('"', ' ').ToLowerInvariant()) && path) return $"Run “{shown}”? It is a program or script.";
        if (path) return $"Open the file or folder “{shown}”?";
        return target.Contains(':') ? $"Open “{shown}”? It isn't a web address." : null;
    }
}
