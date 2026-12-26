using Glide.Core;

namespace Glide.Tests;

/// BatchDrop, ElementTargetCheck, DoneCheck and the prompt rules that go with them.
public sealed class LoopChecksTests
{
    private static GlideAction Click(int id) => new GlideAction.Click(new Target.Element(id));
    private static readonly GlideAction PointClick = new GlideAction.Click(new Target.Point(new PointD(5, 5)));
    private static GlideAction Type(string s) => new GlideAction.TypeText(s);
    private static GlideAction Key(string key, params KeyModifier[] m) => new GlideAction.Key(new KeyCombo(key, m));
    private static Target El(int id) => new Target.Element(id);
    private static readonly GlideAction Circle99 = new GlideAction.Annotate(new Annotation { Kind = AnnotationKind.Circle, Target = new Target.Element(99) });

    private static ScreenObservation Screen(string app = "Mail", int count = 20, string title = "Inbox") => new()
    {
        AppName = app, WindowTitle = title, Canvas = Canvas.Unknown,
        Elements = Enumerable.Range(1, count).Select(i => new UIElementInfo
            { Id = i, Role = "AXButton", Label = $"Button {i}", Frame = new RectD(0, 30 * i, 40, 20) }).ToList(),
    };

    [Test] public void AFailureDropsTheRestAndNamesIt()
    {
        var drop = new BatchDrop();
        Check.False(drop.IsDropping);
        Check.Null(drop.TakeNote());
        drop.Start("Click #1", [Type("x"), Key("return")]);
        Check.True(drop.IsDropping);
        drop.Drop(new GlideAction.Done()); // control commands aren't counted
        drop.Drop(new GlideAction.Say("Sent!"));
        drop.Start(null, []); // the first reason is kept
        Check.Equal("skipped 3 later command(s) because “Click #1” failed; don't repeat a step that may have worked. Skipped: Type “x”; Press Enter; Sent!",
            drop.TakeNote());
        Check.False(drop.IsDropping);
        Check.Null(drop.TakeNote());
    }

    [Test] public void TheNoteKeepsWhatMattersWithinTheFeedbackLimit()
    {
        var drop = new BatchDrop();
        drop.Start("Click #12", Enumerable.Repeat(Type(string.Concat(Enumerable.Repeat("word ", 30))), 6));
        Check.Contains("don't repeat a step that may have worked", ObservationFormatter.Format(Screen(), [drop.TakeNote()!]));
    }

    [Test] public void DeclineNoteGateQuestionsAndLongLists()
    {
        var drop = new BatchDrop();
        drop.Start("Click #1", [new GlideAction.Confirm("Click “Send” in Mail?"), Click(9)]);
        Check.Equal("skipped 1 later command(s) because “Click #1” failed; don't repeat a step that may have worked. Skipped: Click #9", drop.TakeNote());
        drop.Start(null, [Click(1)]);
        Check.Equal("skipped 1 later command(s) after the user declined", drop.TakeNote());
        drop.Start("Open Mail", Enumerable.Range(1, 7).Select(Click));
        Check.Contains("skipped 7 later command(s)", drop.TakeNote());
        drop.Start("Click #1", []);
        Check.Null(drop.TakeNote());
    }

    [Test] public void OnlyUiFailuresDropTheRest()
    {
        Check.True(BatchDrop.FailureDropsRest(Click(1)));
        Check.True(BatchDrop.FailureDropsRest(new GlideAction.Open("Mail")));
        Check.False(BatchDrop.FailureDropsRest(Circle99));
        Check.False(BatchDrop.FailureDropsRest(new GlideAction.Say("hi")));
        Check.False(BatchDrop.FailureDropsRest(new GlideAction.Wait(100)));
    }

    [Test] public void MissingIdsAreRefused()
    {
        var s = Screen(count: 5);
        Check.Null(ElementTargetCheck.Problem(Click(3), s));
        Check.Equal("no #99 in the latest screen; use only listed ids", ElementTargetCheck.Problem(Click(99), s));
        Check.Null(ElementTargetCheck.Problem(PointClick, s));
        Check.Null(ElementTargetCheck.Problem(new GlideAction.Drag(El(2), new Target.Point(default)), s));
        Check.Null(ElementTargetCheck.Problem(new GlideAction.Scroll(null, 0, 5), s));
        Check.Null(ElementTargetCheck.Problem(Circle99, s));
        Check.Null(ElementTargetCheck.Problem(Click(99), null));
        foreach (var a in new GlideAction[] { new GlideAction.Drag(El(2), El(42)), new GlideAction.Scroll(El(8), 0, 5),
            new GlideAction.SetText(El(6), "hi"), new GlideAction.Move(El(6)) })
            Check.True(ElementTargetCheck.Problem(a, s) is not null, a.ToString());
        var disabled = s with { Elements = s.Elements.Select(e => e with { Enabled = false }).ToList() };
        Check.Null(ElementTargetCheck.Problem(Click(3), disabled)); // may be enabled by an earlier command
    }

    private static string? Refusal(GlideAction? last, int? before, ScreenObservation after, string? opened = null, int? pid = null)
        => DoneCheck.Refusal(last, before, after, opened, pid, null, 12);

    [Test] public void UnchangedScreenAfterACommitRefusesDone()
    {
        var after = Screen();
        int? before = ScreenFingerprint.Of(after);
        Check.Equal("the screen didn't change after “Click #9”", Refusal(Click(9), before, after));
        Check.True(Refusal(new GlideAction.Click(El(9), MouseButton.Right), before, after) is not null);
        Check.True(Refusal(Key("return"), before, after) is not null);
        Check.True(Refusal(Key("return", KeyModifier.Control), before, after) is not null);
        foreach (var a in new[] { PointClick, new GlideAction.SetText(El(4), "hi"), Type("hi"), Key("tab") })
            Check.Null(Refusal(a, before, after));
        Check.Null(Refusal(Click(9), null, after));
        Check.Null(Refusal(Click(9), before, Screen(title: "Sent")));
        Check.Null(Refusal(Click(9), before, after with { Truncated = true }));
        var sparse = Screen(count: 5);
        Check.Null(Refusal(Click(2), ScreenFingerprint.Of(sparse), sparse));
    }

    [Test] public void OpenedAppMustBeInFront()
    {
        string? R(string opened, string front, string? appId = null, int? pid = null)
            => Refusal(new GlideAction.Open(opened), null, Screen(front) with { AppId = appId, Pid = 42 }, opened, pid);
        Check.Null(R("Chrome", "Google Chrome"));
        Check.Null(R("notepad.exe", "Notepad"));
        Check.Null(R("Mail", "File Explorer"));
        Check.Equal("“Mail” is not in front (Microsoft Edge is)", R("Mail", "Microsoft Edge"));
        foreach (var target in new[] { "https://x.com", "~/a.pdf", "github.com", "C:\\Users", "ms-settings:display" })
            Check.Null(R(target, "Microsoft Edge"));
        // A localized name matches by the executable's.
        Check.Null(R("Calculator", "Rechner", "calculatorapp"));
        Check.Null(R("Notepad", "Editor", "notepad"));
        Check.True(R("Notepad", "Microsoft Edge", "msedge") is not null);
        Check.True(R("Notepad", "Rechner") is not null);
        Check.Null(R("Messages", "Nachrichten", pid: 42));
        Check.True(R("Messages", "Nachrichten", pid: 7) is not null);
    }

    [Test] public void OnlyCommitsAndAppOpensNeedACheck()
    {
        var area = new UIElementInfo { Id = 1, Role = "AXTextArea", Focused = true };
        var field = new UIElementInfo { Id = 1, Role = "AXTextField", Focused = true };
        Check.False(DoneCheck.NeedsCheck(Key("return"), null, area));
        Check.False(DoneCheck.NeedsCheck(Key("return", KeyModifier.Shift), null, area));
        Check.True(DoneCheck.NeedsCheck(Key("return", KeyModifier.Control), null, area));
        Check.True(DoneCheck.NeedsCheck(Key("return"), null, field));
        Check.True(DoneCheck.NeedsCheck(Key("return"), null));
        Check.True(DoneCheck.NeedsCheck(Click(1), null));
        Check.True(DoneCheck.NeedsCheck(Type("x"), "Mail"));
        Check.False(DoneCheck.NeedsCheck(Type("x"), "https://apple.com"));
        Check.False(DoneCheck.NeedsCheck(new GlideAction.Scroll(null, 0, 5), null));
        Check.False(DoneCheck.NeedsCheck(null, null));
    }

    [Test] public void PromptRules()
    {
        foreach (var rule in new[] { "Use only ids from the latest <screen>; never guess one", "(disabled)",
            "you may still click one right after the command that enables it", "If a command fails, the rest of that reply, `done` included, is skipped",
            "lines after it are not run", "follows the user's language" })
            Check.Contains(rule, SystemPrompt.Base);
        Check.NotContains("can't be used yet", SystemPrompt.Base);
        Check.NotContains("after open)", SystemPrompt.Base);
    }
}

public sealed class SetFocusCheckTests
{
    private static SetFocusCheck.Decision Element(SetFocusCheck.Relation relation, string? role = "AXTextField", bool deadline = false)
        => SetFocusCheck.Decide(true, role, relation, deadline, "#12");
    private static SetFocusCheck.Decision Point(string? role, bool deadline = false)
        => SetFocusCheck.Decide(false, role, SetFocusCheck.Relation.Unknown, deadline, "640,412");
    private static void Proceeds(SetFocusCheck.Decision d) => Check.True(d.Proceed, d.ToString());
    private static void Waits(SetFocusCheck.Decision d) => Check.True(d is { Wait: true, Refusal: null }, d.ToString());
    private static string Refuses(SetFocusCheck.Decision d) => Check.NotNull(d.Refusal);

    [Test] public void NonTextControlsAreRefusedBeforeAnythingMoves()
    {
        foreach (var (role, id, what) in new[] { ("AXButton", 12, "a button"), ("AXLink", 3, "a link"), ("AXStaticText", 4, "a label"), ("AXImage", 5, "an image") })
            Check.Equal($"#{id} is {what}, not a text field; nothing was typed", SetFocusCheck.Preflight(role, id));
        Check.True(SetFocusCheck.Preflight("AXCheckBox", 1) is not null);
        Check.True(SetFocusCheck.Preflight("AXMenuItem", 1) is not null);
        foreach (var role in new[] { "AXTextField", "AXTextArea", "AXComboBox", "AXSearchField", "AXSecureTextField", "AXDateField", "AXCell", "AXGroup", "AXSomethingNew", "", null })
            Check.Null(SetFocusCheck.Preflight(role, 1));
    }

    [Test] public void ElementTargets()
    {
        Proceeds(Element(SetFocusCheck.Relation.Same));
        Proceeds(Element(SetFocusCheck.Relation.Inside));
        Proceeds(Element(SetFocusCheck.Relation.Inside, null));
        Proceeds(Element(SetFocusCheck.Relation.Same, deadline: true));
        foreach (var role in new[] { "AXComboBox", "AXTextField", "AXTextArea" }) Proceeds(Element(SetFocusCheck.Relation.Around, role));
        Waits(Element(SetFocusCheck.Relation.Around, "AXGroup"));
        Waits(Element(SetFocusCheck.Relation.Around, null));
        Waits(Element(SetFocusCheck.Relation.Around, "AXWebArea"));
        Waits(Element(SetFocusCheck.Relation.Around, "AXScrollArea"));
        Waits(Element(SetFocusCheck.Relation.Inside, "AXWebArea"));
        Waits(Element(SetFocusCheck.Relation.Inside, "AXButton"));
        Waits(Element(SetFocusCheck.Relation.Inside, "AXLink"));
        Waits(Element(SetFocusCheck.Relation.Different, "AXTextArea"));
        Proceeds(Element(SetFocusCheck.Relation.Unknown, null, true));
        Check.Contains("nothing was typed", Refuses(Element(SetFocusCheck.Relation.Around, "AXGroup", true)));
        Check.Contains("focus is in a webpage", Refuses(Element(SetFocusCheck.Relation.Around, "AXWebArea", true)));
        Check.Contains("focus is in another element", Refuses(Element(SetFocusCheck.Relation.Different, null, true)));
        Check.Equal("#12 did not take keyboard focus (focus is in a textarea); nothing was typed. Look again, or click it and use type",
            Element(SetFocusCheck.Relation.Different, "AXTextArea", true).Refusal);
    }

    [Test] public void PointTargets()
    {
        foreach (var role in new[] { "AXTextArea", "AXTextField", "AXComboBox", "AXGroup", "AXCell", null }) Proceeds(Point(role));
        foreach (var role in new[] { "AXWebArea", "AXList", "AXOutline", "AXTable", "AXBrowser", "AXScrollArea", "AXButton" })
        {
            Waits(Point(role));
            var message = Refuses(Point(role, true));
            Check.True(message.StartsWith("640,412 did not take keyboard focus"), message);
            Check.Contains("nothing was typed", message);
        }
    }

    [Test] public void FastPathNeedsAPositiveReading()
    {
        Check.True(SetFocusCheck.FocusLanded("AXTextField", SetFocusCheck.Relation.Same));
        Check.True(SetFocusCheck.FocusLanded("AXTextField", SetFocusCheck.Relation.Inside));
        Check.True(SetFocusCheck.FocusLanded("AXComboBox", SetFocusCheck.Relation.Around));
        Check.False(SetFocusCheck.FocusLanded("AXWebArea", SetFocusCheck.Relation.Inside));
        Check.False(SetFocusCheck.FocusLanded("AXGroup", SetFocusCheck.Relation.Around));
        Check.False(SetFocusCheck.FocusLanded("AXButton", SetFocusCheck.Relation.Inside));
        Check.False(SetFocusCheck.FocusLanded(null, SetFocusCheck.Relation.Unknown));
        Check.False(SetFocusCheck.FocusLanded("AXTextArea", SetFocusCheck.Relation.Different));
    }

    [Test] public void AddressBar()
    {
        Check.True(AddressBarCheck.Accepts("AXTextField", false, true));
        Check.True(AddressBarCheck.Accepts("AXComboBox", false, true));
        Check.False(AddressBarCheck.Accepts("AXTextField", true, true));
        Check.False(AddressBarCheck.Accepts("AXTextField", false, false));
        Check.False(AddressBarCheck.Accepts("AXWebArea", false, true));
        Check.False(AddressBarCheck.Accepts(null, false, true));
        Check.False(AddressBarCheck.Accepts("AXTextField", null, true));
    }
}

public sealed class KeyboardTargetTests
{
    private const int Own = 100;
    private static void Verdict(KeyboardTarget.Verdict expected, int? pending, int? front, bool deadline)
        => Check.Equal(expected, KeyboardTarget.Decide(pending, front, Own, deadline), $"{pending} {front} {deadline}");

    [Test] public void Verdicts()
    {
        Verdict(KeyboardTarget.Verdict.Proceed, null, 7, false);
        Verdict(KeyboardTarget.Verdict.Proceed, null, null, true);
        Verdict(KeyboardTarget.Verdict.Proceed, 42, 42, false);
        Verdict(KeyboardTarget.Verdict.Proceed, 42, 42, true);
        Verdict(KeyboardTarget.Verdict.Wait, Own, Own, false); // Glide's own process never counts as the target
        foreach (int? front in new int?[] { Own, 7, null })
        {
            Verdict(KeyboardTarget.Verdict.Wait, 42, front, false);
            Verdict(KeyboardTarget.Verdict.Refuse, 42, front, true);
        }
        Check.Equal("keys not sent: a terminal is in front, not Notes; look again", KeyboardTarget.RefusalMessage("a terminal", "Notes"));
        Check.Contains("another app is in front", KeyboardTarget.RefusalMessage(null, "Notes"));
    }

    [Test] public void HoldEndsAtTheNextObservationCancelOrLifetime()
    {
        var seen = new DateTime(2026, 1, 1);
        var hold = new KeyboardTarget.Hold(42, "Notes", seen, 3, 500);
        Check.False(hold.Refused);
        Check.False(hold.IsStale(seen, 3, 501));
        Check.True(hold.IsStale(seen.AddSeconds(2), 3, 501));
        Check.True(hold.IsStale(null, 3, 501));
        Check.True(hold.IsStale(seen, 4, 501));
        Check.True(hold.IsStale(seen, 3, 500 + KeyboardTarget.Hold.LifetimeMs));
        Check.False(new KeyboardTarget.Hold(42, "Notes", null, 0, 500).IsStale(null, 0, 501));
    }

    [Test] public void UnseenSystemDialogsAreRefused()
    {
        Check.True(KeyboardTarget.IsUnseenSystemPrompt("consent", "chrome"));
        Check.True(KeyboardTarget.IsUnseenSystemPrompt("CredentialUIBroker", "outlook"));
        Check.True(KeyboardTarget.IsUnseenSystemPrompt("smartscreen", null));
        Check.False(KeyboardTarget.IsUnseenSystemPrompt("consent", "Consent")); // the model saw it
        Check.False(KeyboardTarget.IsUnseenSystemPrompt("windowsterminal", "chrome"));
        Check.False(KeyboardTarget.IsUnseenSystemPrompt(null, "chrome"));
        Check.True(KeyboardTarget.SystemPromptMessage("consent").EndsWith("look again"));
        Check.True(KeyboardTarget.SystemPromptMessage(null).StartsWith("keys not sent"));
    }
}
