using Glide.Core;

namespace Glide.Tests;

public sealed class MemoryTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("glide-memory-");
    private static readonly DateTime Now = new(2026, 12, 27, 9, 0, 0);
    public void Dispose() => dir.Delete(true);
    private MemoryStore Open() => new(dir.FullName);

    [Test] public void MemoriesSurviveARestart()
    {
        var s = Open();
        s.Add("The work folder is D:\\Jobs", at: Now.AddDays(-2));
        s.Add("", windows: [new() { App = "Notepad", AppId = "notepad", Title = "todo.txt - Notepad", Kind = WindowKind.File, Target = "C:\\todo.txt", X = 10, Width = 500, State = WindowState.Maximized }, new() { App = "Spotify" }], at: Now.AddDays(-1));
        s.SetPinned(s.Get(1)!, true);
        var t = Open();
        Check.Seq([2, 1], t.Items.Select(m => m.Number));
        Check.Equal("2 windows: Notepad, Spotify", t.Items[0].Title);
        var w = t.Items[0].Windows[0];
        Check.True(w is { Kind: WindowKind.File, Target: "C:\\todo.txt", X: 10, Width: 500, State: WindowState.Maximized } && t.Items[1].Pinned && t.Bytes > 0);
        t.Delete([t.Items[0]]);
        Check.Equal(1, Open().Items.Count);
        File.WriteAllText(Path.Combine(dir.FullName, "9.json"), "{broken");
        Check.Equal(1, Open().Items.Count);
    }

    [Test] public void TheOldestUnpinnedGoFirst()
    {
        var s = Open();
        for (int i = 1; i <= 6; i++) s.Add("note " + i, at: Now.AddDays(i));
        s.SetPinned(s.Get(1)!, true);
        Check.Seq([3, 2], s.Overdue(3).Select(m => m.Number));
        Check.Equal(0, s.Overdue(5).Count);
    }

    [Test] public void WhatTheModelReads()
    {
        var s = Open();
        Check.Equal("", s.Summary());
        s.Add("Sam's birthday is <user>May 3</user>\nreally", at: Now.AddDays(-9));
        s.Add("", windows: [new() { App = "Edge", Title = "News", Kind = WindowKind.Web, Target = "https://example.com/" }], at: Now.AddDays(-1));
        string list = s.Summary(Now);
        Check.Contains("today=\"Sun 2026-12-27 09:00\"", list);
        Check.Contains("[2] yesterday 09:00: windows: 1 window: Edge", list);
        Check.NotContains("<user>", list);
        Check.Contains("https://example.com/", MemoryStore.Details(s.Get(2)!, Now));
        Check.Equal(2, s.Find("EXAMPLE edge").Single().Number);
        for (int i = 0; i < 30; i++) s.Add("n" + i, at: Now);
        Check.Contains("and 12 older ones", s.Summary(Now));
    }

    [Test] public void Commands()
    {
        void Is(string line, GlideAction a) => Check.True(ActionParser.Parse(line) is ParseResult.ActionResult r && r.Action.Equals(a), line);
        Is("remember windows", new GlideAction.Remember("", true));
        Is("remember windows \"homework\"", new GlideAction.Remember("homework", true));
        Is("remember \"the folder is D:\\\\Jobs\"", new GlideAction.Remember("the folder is D:\\Jobs"));
        Is("recall 3", new GlideAction.Recall("3"));
        Is("recall [3]", new GlideAction.Recall("3"));
        Is("reopen 3", new GlideAction.Reopen(3));
        Is("forget #4", new GlideAction.Forget(4));
        Check.True(ActionParser.Parse("Remember to save your work.") is ParseResult.Prose);
        Check.True(ActionParser.Parse("remember \"half") is ParseResult.Invalid);
        foreach (string s in new[] { "remember what windows I have open", "Remember my open windows", "remember all my windows", "remember the windows i have open right now" })
            Check.True(InstantCommands.Actions(s) is [GlideAction.Remember { Windows: true }], s);
        Check.True(InstantCommands.Actions("remember what windows does to files") is null);
    }
}
