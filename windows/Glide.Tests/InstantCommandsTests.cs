using Glide.Core;

namespace Glide.Tests;

public sealed class InstantCommandsTests
{
    static IReadOnlyList<GlideAction> Keys(string key, params KeyModifier[] mods) => [new GlideAction.Key(new KeyCombo(key, mods))];
    static IReadOnlyList<GlideAction> Scrolls(int dy) => [new GlideAction.Scroll(null, 0, dy)];
    static IReadOnlyList<GlideAction> Opens(string what) => [new GlideAction.Open(what)];

    static void Same(IReadOnlyList<GlideAction>? expected, IReadOnlyList<GlideAction>? actual, string? note = null)
    {
        if (expected is null ? actual is null : actual is not null && expected.SequenceEqual(actual)) return;
        throw new AssertException($"{note}\n    expected {Show(expected)}\n    actual   {Show(actual)}");
    }

    static string Show(IReadOnlyList<GlideAction>? list) => list is null ? "nil" : string.Join(" | ", list);

    [Test]
    public void OpenSimpleNames()
    {
        Same(Opens("Notepad"), InstantCommands.Actions("Open Notepad."));
        Same(Opens("Visual Studio Code"), InstantCommands.Actions("please launch Visual Studio Code"));
        Same(Opens("Slack"), InstantCommands.Actions("switch to Slack"));
        Same(Opens("github.com"), InstantCommands.Actions("go to github.com"));
        Same(Opens("https://example.com/a?b=1"), InstantCommands.Actions("open https://example.com/a?b=1"));
        Same(Opens("Notepad"), InstantCommands.Actions("Hey Glide open Notepad"), "glide prefix is stripped");
    }

    [Test]
    public void RequestsThatNeedTheModel()
    {
        foreach (string text in new[] {
            "open the settings", "open Notepad and search for cats", "open my last email", "go to settings",
            "open a new folder in Explorer", "send an email to Sam", "open", "scroll to the bottom", "open file.txt in Notes",
            "delete this", "open Notepad then write a list" })
        {
            Same(null, InstantCommands.Actions(text), text);
        }
    }

    [Test]
    public void ShortcutsGoToTheModelWhenGlideIsInFront()
    {
        foreach (string text in new[] { "paste", "undo", "select all", "save", "new tab", "reload" })
            Same(null, InstantCommands.Actions(text, "msedge", frontIsSelf: true), text);
        Same(Scrolls(5), InstantCommands.Actions("scroll down", frontIsSelf: true));
        Same(Opens("Notepad"), InstantCommands.Actions("open Notepad", frontIsSelf: true));
    }

    [Test]
    public void ShortcutsAndScrolling()
    {
        Same(null, InstantCommands.Actions("New tab"), "unknown app: Ctrl+T may not mean a tab");
        Same(Keys("t", KeyModifier.Control), InstantCommands.Actions("New tab", "msedge"));
        Same(Keys("z", KeyModifier.Control), InstantCommands.Actions("undo please"));
        Same(Keys("y", KeyModifier.Control), InstantCommands.Actions("redo"));
        Same(Keys("d", KeyModifier.Win), InstantCommands.Actions("show desktop"));
        Same(Keys("tab", KeyModifier.Win), InstantCommands.Actions("task view"));
        Same(null, InstantCommands.Actions("minimize"), "minimize is deliberately not mapped");
        Same(Scrolls(5), InstantCommands.Actions("scroll down"));
        Same(Scrolls(-15), InstantCommands.Actions("Scroll up a lot!"));
    }

    [Test]
    public void ShortcutsDependOnTheFrontmostApp()
    {
        var cases = new (string Text, string? App, IReadOnlyList<GlideAction>? Expected)[]
        {
            ("refresh", "outlook", null), // Ctrl+R is Reply in Outlook
            ("refresh", "code", null),
            ("refresh", null, null),
            ("refresh", "chrome", Keys("r", KeyModifier.Control)),
            ("reload the page", "msedge", Keys("r", KeyModifier.Control)),
            ("new tab", "explorer", Keys("t", KeyModifier.Control)),
            ("new tab", "notepad", Keys("t", KeyModifier.Control)),
            ("new tab", "winword", null),
            ("new tab", "outlook", null), // and never `open "tab"`
            ("close tab", "mspaint", null), // Ctrl+W would close the window
            ("close tab", "windowsterminal", null), // Ctrl+W goes to the shell
            ("close tab", "explorer", Keys("w", KeyModifier.Control)),
            ("undo", null, Keys("z", KeyModifier.Control)),
            ("copy", "outlook", Keys("c", KeyModifier.Control)),
            ("find", "outlook", Keys("f", KeyModifier.Control)),
            ("go back", "msedge", Keys("left", KeyModifier.Alt)),
            ("go back", "code", null), // Alt+Left is not back in an editor
            ("go forward", "firefox", Keys("right", KeyModifier.Alt)),
            ("go back to the inbox", "msedge", null),
            ("reopen closed tab", "explorer", null), // browsers only
            ("reopen closed tab", "chrome", Keys("t", KeyModifier.Control, KeyModifier.Shift)),
        };
        foreach (var (text, app, expected) in cases)
            Same(expected, InstantCommands.Actions(text, app), $"{text} in {app ?? "nil"}");

        Check.True(KnownApps.TabbedAppIds.IsSupersetOf(KnownApps.BrowserAppIds));
        Check.True(KnownApps.TabbedAppIds.Contains("explorer") && KnownApps.TabbedAppIds.Contains("notepad"));
        Check.False(KnownApps.TabbedAppIds.Contains("windowsterminal"));
        Check.True(KnownApps.BrowserAppIds.SetEquals(new[] {
            "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "zen", "arc", "chromium" }));
    }

    [Test]
    public void PageScrollsAndAgain()
    {
        Same(Scrolls(25), InstantCommands.Actions("page down"));
        Same(Scrolls(-25), InstantCommands.Actions("Page up."));
        Same(Scrolls(25), InstantCommands.Actions("scroll down a page"));
        var now = DateTime.UtcNow;
        var recent = (now.AddSeconds(-5), -15);
        Same(Scrolls(-15), InstantCommands.Actions("again", lastScroll: recent, now: now));
        Same(Scrolls(-15), InstantCommands.Actions("more", lastScroll: recent, now: now));
        Same(Scrolls(-7), InstantCommands.Actions("a little more", lastScroll: recent, now: now));
        Same(null, InstantCommands.Actions("again", lastScroll: (now.AddSeconds(-20), 5), now: now), "too long ago");
        Same(null, InstantCommands.Actions("again"), "no scroll to repeat");
        Same(Scrolls(5), InstantCommands.Actions("scroll down more"));
    }

    [Test]
    public void AppNotesAndParsing()
    {
        Check.Contains("Ctrl+L focuses the address bar", AppNotes.Note("chrome"));
        Check.Null(AppNotes.Note(null));
        Check.Null(AppNotes.Note("unknown-app"));
        try
        {
            AppNotes.Custom = new Dictionary<string, string> { ["msedge"] = "", ["myapp"] = "Use the sidebar <b>" };
            Check.Null(AppNotes.Note("msedge"), "an empty custom note hides the built-in one");
            Check.Contains("Ctrl+L", AppNotes.Note("chrome"));
            Check.Equal("Use the sidebar <b>", AppNotes.Note("myapp"));
        }
        finally
        {
            AppNotes.Custom = new Dictionary<string, string>();
        }

        var parsed = AppNotes.Parse("{\"a\": \"b\"}"u8.ToArray());
        Check.Equal(1, parsed.Count);
        Check.Equal("b", parsed["a"]);
        Check.Equal(0, AppNotes.Parse("not json"u8.ToArray()).Count);
        Check.Equal(0, AppNotes.Parse("{\"a\": 1}"u8.ToArray()).Count, "non-string values make the whole file invalid");
    }
}
