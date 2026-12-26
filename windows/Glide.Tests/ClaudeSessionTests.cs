using System.Diagnostics;
using Glide.Core;

namespace Glide.Tests;

/// Runs `ClaudeSession` against Fixtures/fake-claude.py, a scripted stand-in for the CLI.
public sealed class ClaudeSessionTests : IDisposable
{
    private ClaudeSession? session;
    private readonly List<ModelEvent> events = [];
    private readonly List<string?> terminations = [];
    private ClaudeLaunchConfig? config = MakeConfig();

    private static ClaudeLaunchConfig MakeConfig(string model = "fake-model") =>
        new(ClaudeCliTests.Python, model, "low", SystemPrompt.Build(), Path.GetTempPath())
        {
            LeadingArguments = [Path.Combine(AppContext.BaseDirectory, "Fixtures", "fake-claude.py")],
        };

    private ClaudeSession Make(bool prewarm)
    {
        session = new ClaudeSession(() => config, prewarm, TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(30));
        session.EventHandler = events.Add;
        session.TerminationHandler = terminations.Add;
        return session;
    }

    public void Dispose() => session?.Shutdown();

    private IEnumerable<TurnResult> Results => events.OfType<ModelEvent.Result>().Select(r => r.Turn);
    private string Deltas(int after = 0) => string.Concat(events.Skip(after).OfType<ModelEvent.TextDelta>().Select(d => d.Text));
    private static bool IsAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }

    [Test] public async Task SpawnAndOrderedStreaming()
    {
        var s = Make(false);
        Check.False(s.IsRunning);
        s.Send("hello world", null);
        Check.True(s.IsRunning);
        await Check.Eventually(() => Results.Count() == 1);
        Check.Equal("say \"hello\"\ndone", Deltas());
        Check.Equal<ModelEvent>(new ModelEvent.Initialized($"fake-{s.ActivePid}", "fake-model"), events[0]);
        int Index<T>() => events.FindIndex(e => e is T);
        int[] order = [0, Index<ModelEvent.MessageStart>(), Index<ModelEvent.TextDelta>(), Index<ModelEvent.Assistant>(),
            Index<ModelEvent.MessageStop>(), Index<ModelEvent.Result>()];
        Check.Seq(order.Order(), order);
        Check.False(Results.First().IsError);
        Check.Null(s.StandbyPid);
        Check.Equal(0, terminations.Count);
    }

    [Test] public async Task MessagesStayInOrderAndImagesAndHugeLinesWork()
    {
        var s = Make(false);
        s.Send("BIG first", Enumerable.Range(0, 300_000).Select(i => (byte)i).ToArray());
        s.Send("second", null);
        await Check.Eventually(() => Results.Count() == 2);
        Check.True(events.Contains(new ModelEvent.Other("big_payload")));
        Check.Equal("say \"BIG +image\"\ndonesay \"second\"\ndone", Deltas());
    }

    [Test] public async Task Interrupt()
    {
        var s = Make(false);
        s.Send("SLOW please", null);
        await Check.Eventually(() => Deltas().Length > 0);
        s.Interrupt();
        await Check.Eventually(() => Results.Count() == 1);
        Check.Equal("interrupted", Results.First().TerminalReason);
        Check.Equal("error_during_execution", Results.First().Subtype);
        Check.True(events.OfType<ModelEvent.ControlResponse>().Any(c => c.Success));
        Check.NotContains("step 39", Deltas());
        Check.True(s.IsRunning);
    }

    [Test] public async Task ControlRequestsAreDeclinedAndForwarded()
    {
        Make(false).Send("CONTROL", null);
        await Check.Eventually(() => Results.Count() == 1);
        Check.True(events.Contains(new ModelEvent.ControlRequest("req-1", "can_use_tool")));
        Check.Equal("say \"got error\"\ndone", Deltas());
    }

    [Test] public async Task RestartPromotesTheWarmStandby()
    {
        var s = Make(true);
        s.Start();
        await Check.Eventually(() => s.StandbyIsInitialized);
        int first = s.ActivePid!.Value, spare = s.StandbyPid!.Value;
        Check.True(first != spare);
        Check.Equal(1, events.OfType<ModelEvent.Initialized>().Count());
        int mark = events.Count;
        s.Restart();
        Check.Equal<int?>(spare, s.ActivePid);
        await Check.Eventually(() => events.Count > mark);
        Check.Equal<ModelEvent>(new ModelEvent.Initialized($"fake-{spare}", "fake-model"), events[mark]);
        await Check.Eventually(() => !IsAlive(first));
        s.Send("promoted", null);
        await Check.Eventually(() => Results.Count() == 1);
        Check.Equal("say \"promoted\"\ndone", Deltas(mark));
        await Check.Eventually(() => s.StandbyPid is { } p && p != spare);
        Check.Equal(0, terminations.Count);
    }

    [Test] public async Task RestartWithDifferentConfigLaunchesFresh()
    {
        var s = Make(true);
        s.Start();
        await Check.Eventually(() => s.StandbyIsInitialized);
        int spare = s.StandbyPid!.Value;
        config = MakeConfig("other-model");
        s.Restart();
        Check.True(s.ActivePid != spare);
        await Check.Eventually(() => !IsAlive(spare));
        await Check.Eventually(() => events.Contains(new ModelEvent.Initialized($"fake-{s.ActivePid}", "other-model")));
        Check.Equal(0, terminations.Count);
    }

    [Test] public async Task ShutdownTerminatesEverything()
    {
        var s = Make(true);
        s.Start();
        await Check.Eventually(() => s.StandbyIsInitialized);
        int[] pids = [s.ActivePid!.Value, s.StandbyPid!.Value];
        s.Shutdown();
        Check.False(s.IsRunning);
        Check.Null(s.StandbyPid);
        await Check.Eventually(() => pids.All(p => !IsAlive(p)));
        await Task.Delay(50);
        Check.Equal(0, terminations.Count);
    }

    [Test] public async Task UnexpectedExitReportsStderrAndRelaunches()
    {
        var s = Make(false);
        s.Send("CRASH now", null);
        await Check.Eventually(() => terminations.Count == 1);
        Check.Contains("fake crash: something went wrong", terminations[0]);
        Check.False(s.IsRunning);
        s.Send("again", null);
        await Check.Eventually(() => Results.Count() == 1);
        Check.False(Results.First().IsError);
    }

    [Test] public void MissingCli()
    {
        config = null;
        var s = Make(false);
        Check.Equal(ModelSessionErrorKind.CliNotFound, Check.Throws<ModelSessionException>(() => s.Send("hi", null)).Kind);
        Check.Throws<ModelSessionException>(s.Restart);
        var bad = MakeConfig() with { ExecutablePath = "/nonexistent/claude" };
        Check.Equal(ModelSessionErrorKind.LaunchFailed, Check.Throws<ModelSessionException>(() => s.Restart(bad)).Kind);
        Check.False(s.IsRunning);
        s.Interrupt();
    }
}
