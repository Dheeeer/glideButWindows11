using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Glide.Core;

/// A question for the user, and the words a model-written `confirm` must contain to stand in for it
/// (none: no confirm can stand in for it).
public sealed record RiskQuestion(string Text, IReadOnlySet<string> WaiverWords);

/// A safety net that doesn't depend on the model: the prompt asks for `confirm` right before anything
/// outward-facing or destructive, and when that line is missing the agent loop asks the user itself.
/// Labels are matched in English only; this backs up the model's own `confirm`, it doesn't replace it.
///
/// A model-written `confirm` waives the gate's question only when it names the same step (see Covers):
/// otherwise an injected `confirm "Open settings?"` before a click on "Delete account" would get the
/// harmless text approved and the deletion run unasked.
public static class RiskGate
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>();
    private static readonly IReadOnlySet<string> SendWord = new HashSet<string> { "send" };

    public static string? Question(GlideAction action, ScreenObservation? screen, string? openedApp)
        => RiskQuestionFor(action, screen, openedApp)?.Text;

    /// - screen: the observation the model is acting on (element ids refer to it).
    /// - openedApp: the target of an `open` earlier in the same batch: later keys and typing probably go there.
    public static RiskQuestion? RiskQuestionFor(GlideAction action, ScreenObservation? screen, string? openedApp)
    {
        string app = openedApp ?? screen?.AppName ?? "the app";
        switch (action)
        {
            case GlideAction.Click { Button: MouseButton.Left } click when screen is not null && ElementAt(click.Target, screen) is { } e:
                if (RiskyLabel(e) is { } label) return new($"Click “{label}” in {screen.AppName}?", WaiverWords(label));
                if (ConfirmsWarning(e, screen) is { } warning)
                    return new($"Click “{Clean(e.Label)}” in {screen.AppName}? The {(e.Dialog is null ? "screen" : "dialog")} says “{warning}”.", None);
                return null;

            case GlideAction.Drag drag when screen is not null && ElementAt(drag.To, screen, anyRole: true) is { } e && IsTrash(e.Label):
                return new($"Drag to “{Clean(e.Label)}” in {screen.AppName}? It deletes what you drop.", None);

            case GlideAction.TypeText t: return ForText(t.Text);
            case GlideAction.SetText t: return ForText(t.Text);
            case GlideAction.Key k: return ForKeys(k.Combos);
            // A long press clicks when it is let go.
            case GlideAction.Hold { Button: MouseButton.Left, At: { } at } h when RiskQuestionFor(new GlideAction.Click(at), screen, openedApp) is { } press: return press;
            case GlideAction.Hold h: return ForKeys(h.Combos);
            default: return null;
        }

        RiskQuestion? ForText(string text)
        {
            if (DangerousShellText(text) is { } command)
                return new($"Type “{command.TruncatedForDisplay(40)}” in {app}? It can change or delete files or settings.", None);
            if (!text.AsSpan().ContainsAny('\n', '\r') || !IsMessagingApp(screen, openedApp)) return null;
            return new($"Type “{text.TruncatedForDisplay(40)}” in {app}? Enter sends the message.", SendWord);
        }

        RiskQuestion? ForKeys(IReadOnlyList<KeyCombo> combos)
        {
            var focused = screen?.FocusedElement;
            // Enter or Space on a focused Send / Delete button presses it. This judges the screen the model saw;
            // the executor checks the live focus and the default button again right before the key.
            if (screen is not null && openedApp is null && combos.Any(LiveKeyCheck.IsGuarded) && focused is not null)
            {
                if (RiskyLabel(focused) is { } label)
                    return new($"Press “{label}” in {screen.AppName}? It's the focused button.", WaiverWords(label));
                if (focused.Dialog is not null && ConfirmsWarning(focused, null) is { } warning)
                    return new($"Press “{Clean(focused.Label)}” in {screen.AppName}? The dialog says “{warning}”.", None);
            }
            foreach (var c in combos.Where(c => c.Key is "return" or "keypadenter"))
            {
                if (c.Modifiers.Contains(KeyModifier.Control) || c.Modifiers.Contains(KeyModifier.Win))
                    return new($"Press {new KeyCombo(c.Modifiers, "return").DisplayName} in {app}? It usually sends or submits.", SendWord);
                if (!c.Modifiers.Contains(KeyModifier.Shift) && !c.Modifiers.Contains(KeyModifier.Alt) && IsMessagingApp(screen, openedApp))
                    return new($"Press Enter in {app}? It sends the message.", SendWord);
            }
            bool inMail = openedApp is not null ? MailAppNames.Contains(NormalizedAppName(openedApp)) : screen?.AppId is { } id && MailAppIds.Contains(id);
            if (inMail && combos.Any(c => c.Key == "s" && c.HasExactly(KeyModifier.Alt)))
                return new("Send the message (Alt+S)?", SendWord);
            // Delete in File Explorer or on the desktop removes files (Shift+Delete skips the Recycle Bin);
            // in a text field (the search or rename box) it only edits text.
            bool inExplorer = openedApp is not null
                ? NormalizedAppName(openedApp) is "explorer" or "file explorer" or "windows explorer" : screen?.AppId == "explorer";
            if (inExplorer && focused?.IsTextInput != true)
            {
                if (combos.Any(c => c.Key == "delete" && c.HasExactly(KeyModifier.Shift)))
                    return new("Permanently delete the selected files (Shift+Delete)? They won't go to the Recycle Bin.", None);
                if (combos.Any(c => (c.Key == "delete" && c.Modifiers.Count == 0) || (c.Key == "d" && c.HasExactly(KeyModifier.Control))))
                    return new("Delete the selected files?", new HashSet<string> { "delete" });
            }
            return null;
        }
    }

    // MARK: Model-written confirms

    private static readonly HashSet<string> WaiverStopwords = ["to", "the", "a", "an", "your", "my", "now", "this", "it"];

    /// The words of a risky label a confirm must repeat: all but the stopwords, without shortcut hints
    /// ("Send (Ctrl+Enter)" and "Send ⌘↩" need only "send").
    public static HashSet<string> WaiverWords(string label)
    {
        string core = WithoutShortcut(Regex.Replace(Visible(label), @"\([^)]*\)|\[[^\]]*\]", " "));
        var needed = Words(core).Except(WaiverStopwords).ToHashSet();
        return needed.Count > 0 ? needed : Words(label).Except(WaiverStopwords).ToHashSet();
    }

    private static string WithoutShortcut(string label)
        => Regex.Replace(label, @"(?i)([⌘⌥⇧⌃]|\b(ctrl|control|alt|shift|win)\s*\+).*$", " ", RegexOptions.Singleline);

    /// Whether a model-written `confirm` names the same step as the gate's question. A wrong "no" costs one extra
    /// prompt; a wrong "yes" skips a safety question, so this matches the target's own words, not synonyms.
    public static bool Covers(string confirmText, RiskQuestion question)
        => question.WaiverWords.Count > 0 && Words(confirmText).ToHashSet().IsSupersetOf(question.WaiverWords);

    // MARK: Buttons

    /// Roles that commit something when clicked. Text fields are left out: a chat field's placeholder
    /// ("Send a message") is not a send button.
    public static readonly IReadOnlySet<string> CommittingRoles = new HashSet<string> { "AXButton", "AXMenuItem", "AXMenuButton", "AXLink" };

    /// Label beginnings (whole words) of buttons that send, publish, pay or delete.
    private static readonly string[][] RiskyPhrases = Phrases(
        "send", "post", "publish", "submit", "reply", "tweet", "buy", "purchase", "pay", "place order", "place your order",
        "order now", "checkout", "check out", "proceed to checkout", "transfer", "delete", "remove", "erase", "discard",
        "empty trash", "empty bin", "empty recycle bin", "move to trash", "move to bin", "move to recycle bin", "uninstall",
        "sign out", "log out", "shut down", "restart", "run anyway", "reset this pc", "format");

    private static string[][] Phrases(params string[] p) => p.Select(x => x.Split(' ')).ToArray();
    private static bool StartsWithAny(List<string> words, string[][] phrases) => phrases.Any(p => words.Take(p.Length).SequenceEqual(p));

    /// The element a click lands on: by id, or the smallest committing element (any role with anyRole) under a point.
    public static UIElementInfo? ElementAt(Target target, ScreenObservation screen, bool anyRole = false)
    {
        if (target is Target.Element el) return screen.Elements.FirstOrDefault(e => e.Id == el.Id);
        var point = screen.Canvas.ToScreen(((Target.Point)target).P);
        return screen.Elements.Where(e => (anyRole || CommittingRoles.Contains(e.Role)) && e.Frame.Contains(point))
            .MinBy(e => e.Frame.Width * e.Frame.Height);
    }

    private static string Visible(string s)
        => string.Concat(s.EnumerateRunes().Where(r => Rune.GetUnicodeCategory(r) != UnicodeCategory.Format).Select(r => r.ToString()));
    private static string Clean(string s) => ObservationFormatter.Clean(s, 40);

    /// The words of a label, lowercased, with invisible characters removed ("Se\u200Bnd" is "send").
    public static List<string> Words(string label)
        => Regex.Matches(Visible(label).ToLowerInvariant(), @"[\p{L}\p{M}]+").Select(m => m.Value).ToList();

    /// The element's label (cleaned for display) when clicking it looks outward-facing or destructive.
    public static string? RiskyLabel(UIElementInfo e)
    {
        if (!CommittingRoles.Contains(e.Role) || e.IsTextInput) return null;
        // Short labels only: a long link text that merely mentions "delete" is not a Delete button. Shortcut hints
        // that Windows menus append ("Delete Del", "Send Ctrl+Enter") don't count toward the length.
        var words = Words(WithoutShortcut(Visible(e.Label)));
        return words.Count is > 0 and <= 5 && StartsWithAny(words, RiskyPhrases) ? Clean(e.Label) : null;
    }

    // MARK: Confirmation dialogs

    /// Generic confirm buttons: harmless alone, risky when they answer a warning.
    private static readonly HashSet<string> ConfirmLabels = ["ok", "yes", "continue", "confirm", "proceed", "agree", "allow", "i understand", "yes to all"];
    private static readonly string[] WarningPhrases =
    [
        "delete", "erase", "permanently", "cannot be undone", "can't be undone", "can not be undone", "can’t be undone",
        "remove", "discard", "overwrite", "replace the existing", "replace it", "will be lost", "send", "purchase", "pay",
        "empty the trash", "recycle bin", "uninstall", "factory reset", "sign out", "log out", "shut down", "already exists",
    ];
    private static readonly HashSet<string> ConfirmWords = ["yes", "ok", "continue", "confirm", "proceed"];
    private static readonly HashSet<string> CommittingVerbs =
        ["delete", "erase", "remove", "discard", "replace", "overwrite", "empty", "uninstall", "send", "pay", "purchase"];
    private static readonly string[][] BackOutPhrases = Phrases("cancel", "no", "not now", "close", "back", "go back", "dismiss", "keep", "don t", "do not", "skip");

    /// Whether a button with this label in a warning dialog accepts the warning. "Save", "Stop" or "Show details"
    /// don't; "Cancel", "Keep both" or "Don't delete" back out.
    public static bool AcceptsDialogWarning(string label)
    {
        var words = Words(label);
        if (words.Count == 0 || StartsWithAny(words, BackOutPhrases)) return false;
        return ConfirmLabels.Contains(string.Join(" ", words)) || ConfirmWords.Contains(words[0])
            || (words.Count <= 5 && words.Any(CommittingVerbs.Contains));
    }

    /// `text` (cleaned and shortened for a question) when it warns of deleting, sending or paying.
    public static string? Warning(string text)
    {
        string cleaned = ObservationFormatter.Clean(text, 200), lowered = cleaned.ToLowerInvariant();
        return WarningPhrases.Any(p => Regex.IsMatch(lowered, $@"\b{Regex.Escape(p)}\b")) ? cleaned.TruncatedForDisplay(60) : null;
    }

    /// The warning a click on `element` would accept, or null. When perception gave the element its dialog's text,
    /// only that text counts. Without it, only a generic confirm button asks, when any visible text or the window
    /// title warns (asking once too often is cheaper than confirming a deletion unasked).
    public static string? ConfirmsWarning(UIElementInfo e, ScreenObservation? screen)
    {
        if (!CommittingRoles.Contains(e.Role) || e.IsTextInput) return null;
        if (e.Dialog is not null) return AcceptsDialogWarning(e.Label) ? Warning(e.Dialog) : null;
        if (screen is null || !ConfirmLabels.Contains(string.Join(" ", Words(e.Label)))) return null;
        return screen.Elements.Where(x => x.Role is "AXStaticText" or "AXHeading").Select(x => $"{x.Label} {x.Value}")
            .Append(screen.WindowTitle ?? "").Select(Warning).FirstOrDefault(w => w is not null);
    }

    public static bool IsTrash(string label) => Words(label).Any(w => w is "trash" or "bin" or "delete");

    // MARK: Shell commands

    private const RegexOptions Shell = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Start = @"(^|[\s;&|(""'])";
    private static readonly Regex[] ShellPatterns = new[]
    {
        // cmd and PowerShell
        Start + @"(del|erase)\s+[^\n]*(/[sfq]\b|\*|-r|-fo)", Start + @"(rd|rmdir)\s+[^\n]*(/[sq]\b|-r)", Start + @"(remove-item|ri|clear-content|clear-recyclebin|clear-disk|format-volume|remove-partition|initialize-disk)\b",
        Start + @"rm\s+[^\n]*-[a-z]*[rf]", Start + @"format(\.com|\.exe)?\s+[a-z]:", Start + @"diskpart\b", Start + @"cipher\s+/w",
        Start + @"reg(\.exe)?\s+(delete|add|import)\b", Start + @"(remove-itemproperty|set-itemproperty|new-itemproperty)\b",
        Start + @"(bcdedit|bootrec|vssadmin|wbadmin|takeown|icacls)\b", Start + @"set-executionpolicy\b", Start + @"(set|add)-mppreference\b",
        Start + @"net(\.exe)?\s+(user|localgroup)\s+\S+\s+\S", Start + @"(shutdown|stop-computer|restart-computer)\b", Start + @"(schtasks|sc)(\.exe)?\s+(/?create|/?delete)\b",
        @"\b(iwr|irm|curl|wget|invoke-webrequest|invoke-restmethod|downloadstring)\b[^\n]*(\|\s*(iex|invoke-expression)|\biex\b)", Start + @"(iex|invoke-expression)\b",
        @"\b(powershell|pwsh)(\.exe)?\b[^\n]*\s-(e|ec|enc|encodedcommand)\s", Start + @"(mshta|regsvr32|rundll32|certutil|bitsadmin)(\.exe)?\s", Start + @"(winget|choco|scoop)\s+uninstall\b",
        // WSL, Git Bash, ssh
        Start + @"sudo\s", @"(curl|wget)[^\n|]*\|\s*(sudo\s+)?(ba|z)?sh\b", Start + @"mkfs", Start + @"dd\s+if=",
        @"chmod\s+-R\s", @"chown\s+-R\s", @":\(\)\s*\{", @"git\s+push\s+[^\n]*(-f\b|--force)", @"git\s+(reset\s+--hard|clean\s+-[a-z]*f)",
    }.Select(p => new Regex(p, Shell)).ToArray();

    /// Typed text that runs a command able to change or delete files or system settings. Returns the matching line.
    public static string? DangerousShellText(string text)
    {
        foreach (var pattern in ShellPatterns)
        {
            if (pattern.Match(text) is not { Success: true } m) continue;
            int at = m.Index;
            while (at < m.Index + m.Length && char.IsWhiteSpace(text[at])) at++;
            int from = text.LastIndexOfAny(['\n', '\r'], Math.Max(0, at - 1)) + 1, to = text.IndexOfAny(['\n', '\r'], at);
            return text[Math.Min(from, at)..(to < 0 ? text.Length : to)].Trim();
        }
        return null;
    }

    // MARK: Messaging and mail apps

    private static readonly HashSet<string> MailAppIds = ["outlook", "olk", "hxoutlook", "thunderbird"];
    private static readonly HashSet<string> MailAppNames = ["outlook", "microsoft outlook", "mail", "outlook (new)", "thunderbird"];
    private static readonly HashSet<string> MessagingAppIds =
    [
        "slack", "discord", "discordptb", "discordcanary", "whatsapp", "whatsapp.root", "telegram", "ms-teams", "teams", "msteams", "signal", "messenger",
        "line", "wechat", "weixin", "skype", "phoneexperiencehost", "element", "zoom", "steamwebhelper",
    ];
    private static readonly HashSet<string> MessagingAppNames =
        ["messages", "slack", "discord", "whatsapp", "telegram", "microsoft teams", "teams", "signal", "messenger", "line", "wechat", "skype", "phone link", "element"];

    public static bool IsMessagingApp(ScreenObservation? screen, string? openedApp)
    {
        if (openedApp is not null) return MessagingAppNames.Contains(NormalizedAppName(openedApp));
        return screen is not null && ((screen.AppId is { } id && MessagingAppIds.Contains(id)) || MessagingAppNames.Contains(NormalizedAppName(screen.AppName)));
    }

    private static string NormalizedAppName(string name)
    {
        string n = name.Trim().ToLowerInvariant();
        return n.EndsWith(".exe") ? n[..^4] : n;
    }
}

/// Checks the executor runs on an element right before acting on it.
public static class ElementCheck
{
    /// Whether an element's label changed in a way that matters for safety since the model saw it: one of the labels
    /// is a Send / Delete-style one and the other isn't, or both are and they start with different words.
    public static bool LabelChangeMatters(string role, string old, string @new)
    {
        var a = RiskGate.Words(old);
        var b = RiskGate.Words(@new);
        if (a.Count == 0 || b.Count == 0 || a.SequenceEqual(b)) return false;
        bool oldRisky = RiskGate.RiskyLabel(new UIElementInfo { Role = role, Label = old }) is not null;
        bool newRisky = RiskGate.RiskyLabel(new UIElementInfo { Role = role, Label = @new }) is not null;
        return oldRisky != newRisky || (oldRisky && newRisky && a[0] != b[0]);
    }

    private static readonly HashSet<string> EnabledStateRoles =
        ["AXButton", "AXCheckBox", "AXRadioButton", "AXPopUpButton", "AXMenuButton", "AXTextField", "AXTextArea", "AXComboBox", "AXMenuItem"];

    /// The refusal for clicking or setting `#id` when its live state says it is disabled. Unknown never refuses.
    public static string? DisabledRefusal(string? role, bool? enabled, int id, string label)
    {
        if (enabled != false || role is null || !EnabledStateRoles.Contains(role)) return null;
        string name = label.Trim(), shown = name.Length == 0 ? $"#{id}" : $"#{id} “{name.TruncatedForDisplay(30)}”";
        return $"{shown} is disabled (greyed out), so it would do nothing; do what enables it first (fill in a required field, select something) or look again";
    }

    /// How long a control that reads disabled gets to turn enabled (web forms validate a moment after typing).
    public static readonly TimeSpan EnabledWait = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan EnabledPoll = TimeSpan.FromMilliseconds(30);
}

/// The executor's check right before Enter or Space, against the live keyboard focus and the default button of the
/// window the keys go to. The risk gate judged the screen the model saw when the batch was sent, which misses a
/// dialog that an earlier command of the same batch opened (`click #7` then `key enter` presses its default "Delete").
public static class LiveKeyCheck
{
    /// ContainerText: the text of the dialog or window, null when it wasn't read (see NeedsContainerText).
    public sealed record LiveTarget(UIElementInfo? Focused, UIElementInfo? DefaultButton, string? ContainerText = null);

    public sealed record LiveQuestion(string Text, IReadOnlySet<string> WaiverWords)
    {
        /// Whether an approved `confirm` right before this key covers it: the same text, or one naming the button.
        public bool IsCovered(string confirm) => confirm == Text || RiskGate.Covers(confirm, new RiskQuestion(Text, WaiverWords));
    }

    /// Enter or Space without modifiers: keys that press a button.
    public static bool IsGuarded(KeyCombo c) => c.Modifiers.Count == 0 && c.Key is ("return" or "keypadenter" or "space");

    /// Enter presses the default button unless focus is in a text area (it types a newline there); Space never does.
    public static bool DefaultButtonCounts(string key, UIElementInfo? focused) => key != "space" && focused?.Role != "AXTextArea";

    private static IEnumerable<(UIElementInfo Element, bool IsDefault)> Candidates(string key, UIElementInfo? focused, UIElementInfo? defaultButton)
    {
        if (focused is not null && RiskGate.CommittingRoles.Contains(focused.Role) && !focused.IsTextInput) yield return (focused, false);
        if (DefaultButtonCounts(key, focused) && defaultButton is { Enabled: true }) yield return (defaultButton, true);
    }

    /// Whether the container's text could change the answer, so it is worth reading.
    public static bool NeedsContainerText(string key, UIElementInfo? focused, UIElementInfo? defaultButton)
        => Candidates(key, focused, defaultButton).Any(c => RiskGate.RiskyLabel(c.Element) is null && RiskGate.AcceptsDialogWarning(c.Element.Label));

    public static LiveQuestion? Question(string key, LiveTarget target, string appName)
    {
        foreach (var (element, isDefault) in Candidates(key, target.Focused, target.DefaultButton))
        {
            string label = ObservationFormatter.Clean(element.Label, 40);
            if (RiskGate.RiskyLabel(element) is { } risky)
                return new(isDefault ? $"Press Enter in {appName}? It clicks “{risky}”, the default button."
                    : $"Press “{risky}” in {appName}? It's the focused button.", RiskGate.WaiverWords(risky));
            if (target.ContainerText is null) continue;
            if (RiskGate.ConfirmsWarning(element with { Dialog = target.ContainerText }, null) is { } warning)
                return new(isDefault ? $"Press Enter in {appName}? It clicks “{label}”, and the dialog says “{warning}”."
                    : $"Press “{label}” in {appName}? The dialog says “{warning}”.", new HashSet<string>());
        }
        return null;
    }
}

/// Which approvals cover typing into a password field: only a confirm that says it is about a password.
public static class PasswordCheck
{
    public static bool ConfirmCovers(string message) => RiskGate.Words(message).Any(w => w is "password" or "passcode" or "passwords");
}
