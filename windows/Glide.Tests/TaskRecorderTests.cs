using Glide.Core;

namespace Glide.Tests;

public sealed class TaskRecorderTests : AgentLoopTest, IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("wlide-trace").FullName;
    public void Dispose() => Directory.Delete(folder, true);
    private int limit = 20;
    private TaskRecorder New() => new(folder, () => limit);
    private static string Lines(TaskTrace t) => string.Join("\n", t.Entries.Select(e => $"{e.Kind} {e.Status} {e.Text} {e.Detail}"));

    [Test] public async Task RecordsATaskOfTheLoop()
    {
        var r = New();
        controller.Trace = r;
        controller.Submit("write a list please");
        await Sent(1);
        session.Reply("why \"The page is empty, so I can start.\"\nclick #1\nlook\n");
        await Sent(2);
        session.Reply("say \"All set.\"\ndone\n");
        await Idle();
        var t = r.Tasks.Single();
        string lines = Lines(t);
        Check.Equal("Done", t.Outcome);
        Check.Contains("Instruction None write a list please", lines);
        Check.Contains("Look None Looked at", lines);
        Check.Contains("Why None The page is empty, so I can start.", lines);
        Check.Contains("Say None All set.", lines);
        Check.False(executor.Enqueued.Any(a => a is GlideAction.Why));
        // Saved, and read back the same.
        Check.Equal(lines, Lines(New().Tasks.Single()));
        Check.True(r.Bytes > 200 && r.Bytes == Directory.GetFiles(folder).Sum(f => new FileInfo(f).Length));
    }

    [Test] public void NeverRecordsPasswords()
    {
        var r = New();
        r.Begin("log in", "haiku");
        var secret = new GlideAction.TypeText("hunter2 is a very long password, longer than the description");
        r.ActionStarted(secret, "Type into a password field");
        r.ActionFailed(secret, "no");
        r.ActionSkipped(secret);
        r.ActionSkipped(new GlideAction.SetText(new Target.Element(3), "hunter2"));
        r.ActionFailed(new GlideAction.SetText(new Target.Element(3), "hunter2"), "gone");
        r.End("Done");
        Check.NotContains("hunter2", File.ReadAllText(Directory.GetFiles(folder).Single()));
        r.Begin("write", "haiku");
        var text = new GlideAction.TypeText("a text that is longer than its short description");
        r.ActionStarted(text, "Type “a text that is longer than…”");
        r.ActionFinished(text);
        Check.Equal(text.Text, r.Current!.Entries[^1].Detail);
        Check.Equal(TraceStatus.Ok, r.Current.Entries[^1].Status);
    }

    [Test] public void KeepsOnlyTheNewest()
    {
        limit = 3;
        var r = New();
        for (int i = 0; i < 6; i++) { r.Begin($"task {i}", "m"); r.End("Done"); }
        Check.Seq(["task 5", "task 4", "task 3"], r.Tasks.Select(t => t.Title));
        Check.Equal(3, Directory.GetFiles(folder).Length);
        limit = 1;
        r.Prune();
        Check.Seq(["task 5"], r.Tasks.Select(t => t.Title));
        r.Begin("running", "m");
        r.DeleteAll();
        Check.Seq(["running"], r.Tasks.Select(t => t.Title));
    }

    [Test] public void SurvivesDamagedFiles()
    {
        File.WriteAllText(Path.Combine(folder, "bad.json"), "{");
        File.WriteAllText(Path.Combine(folder, "other.json"), "{\"Id\":\"..\\\\x\"}");
        Check.Equal(0, New().Tasks.Count);
    }

    [Test] public void WhyIsOnlyACommandInQuotes()
    {
        Check.True(ActionParser.Parse("why \"because\"") is ParseResult.ActionResult { Action: GlideAction.Why { Text: "because" } });
        Check.True(ActionParser.Parse("Why not try the other menu?") is not ParseResult.ActionResult { Action: GlideAction.Why });
        Check.Contains("why \"", SystemPrompt.Build("", true));
        Check.NotContains("why \"", SystemPrompt.Build(""));
    }
}
