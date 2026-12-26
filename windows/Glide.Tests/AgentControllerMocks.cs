using Glide.Core;

namespace Glide.Tests;

internal sealed class MockSession : IModelSession
{
    public Action<ModelEvent>? EventHandler { get; set; }
    public Action<string?>? TerminationHandler { get; set; }
    public bool IsRunning { get; set; }
    public ModelSessionException? StartError;
    public bool KeepsEarlierScreens { get; set; } = true;
    public readonly List<(string Text, byte[]? Image)> Sent = [];
    public int Interrupts, Restarts, Starts;

    public string Text(int i) => Sent[i].Text;

    public void Start()
    {
        if (StartError is { } e) throw e;
        if (!IsRunning) Starts++;
        IsRunning = true;
    }

    public void Send(string text, byte[]? imageJpeg)
    {
        Start();
        Sent.Add((text, imageJpeg));
    }

    public void Interrupt() => Interrupts++;

    public void Restart()
    {
        if (StartError is { } e) throw e;
        Restarts++;
        IsRunning = true;
    }

    public void Shutdown() => IsRunning = false;

    public void Push(params ModelEvent[] events)
    {
        foreach (var e in events) EventHandler?.Invoke(e);
    }

    /// A complete streamed reply: message_start, one delta, message_stop, assistant copy, result.
    public void Reply(string text, TurnResult? result = null)
        => Push(Events.Start, Events.Delta(text), Events.Stop, new ModelEvent.Assistant(text, false), new ModelEvent.Result(result ?? Events.Ok));
}

internal static class Events
{
    public static readonly TurnResult Ok = new() { Subtype = "success", Text = "", DurationMs = 10 };
    public static readonly TurnResult Interrupted = new() { IsError = true, Subtype = "error_during_execution", TerminalReason = "interrupted" };
    public static ModelEvent Start => new ModelEvent.MessageStart();
    public static ModelEvent Stop => new ModelEvent.MessageStop();
    public static ModelEvent Delta(string text) => new ModelEvent.TextDelta(text);
    public static ModelEvent Result(TurnResult r) => new ModelEvent.Result(r);
    public static ModelEvent WasInterrupted => new ModelEvent.Result(Interrupted);
}

internal sealed class MockPerception : IPerceiving
{
    public int ElementCount = 20, MenuItems, Pid;
    public Dictionary<int, string> Labels = [];
    public HashSet<int> Disabled = [];
    public bool AccessibilityAvailable = true, ScreenRecordingAvailable = true;
    public string AppName = "TestApp";
    /// When set, every observation has this title (so a screen can look unchanged).
    public string? FixedWindowTitle;
    /// The title of the nth observation (1-based).
    public Func<int, string>? WindowTitleForCall;
    /// `includeScreenshot` of every call.
    public readonly List<bool> Calls = [];
    /// `wholeDisplay` of every request from the controller.
    public readonly List<bool> WholeDisplayRequests = [];
    /// ObserveIf is one pass deciding after the read, as the real layer does; otherwise a second observation.
    public bool SinglePassScreenshotIf;
    public int CancelledCalls;
    /// The next observation suspends until Release().
    public bool HoldNext;
    private TaskCompletionSource? held;
    public bool IsHolding => held is not null;

    private async Task<ScreenObservation> Read(bool includeScreenshot, CancellationToken ct)
    {
        Calls.Add(includeScreenshot);
        int n = Calls.Count;
        if (HoldNext)
        {
            HoldNext = false;
            held = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await held.Task;
        }
        else await Task.Yield();
        if (ct.IsCancellationRequested) CancelledCalls++;
        var menu = Enumerable.Range(0, MenuItems).Select(i => new UIElementInfo
            { Id = 100 + i, Role = "AXMenuBarItem", Label = $"Menu{i}", Frame = new RectD(10 * i, 0, 10, 10), IsMenuBarItem = true });
        var rest = Enumerable.Range(1, ElementCount).Select(id => new UIElementInfo
        {
            Id = id, Role = "AXButton", Label = Labels.GetValueOrDefault(id) ?? $"Button {id}",
            Frame = new RectD(20, 30 * (id - 1), 40, 20), Enabled = !Disabled.Contains(id),
        });
        return new ScreenObservation
        {
            AppName = AppName, Pid = Pid, WindowTitle = WindowTitleForCall?.Invoke(n) ?? FixedWindowTitle ?? $"Window {n}",
            Canvas = Canvas.Unknown, Elements = [.. menu, .. rest],
            ScreenshotJpeg = includeScreenshot && ScreenRecordingAvailable ? [0xFF, 0xD8, 0xFF] : null,
            AccessibilityAvailable = AccessibilityAvailable, ScreenRecordingAvailable = ScreenRecordingAvailable,
        };
    }

    public Task<ScreenObservation> Observe(bool includeScreenshot, bool wholeDisplay = false, CancellationToken ct = default)
    {
        WholeDisplayRequests.Add(wholeDisplay);
        return Read(includeScreenshot, ct);
    }

    public async Task<ScreenObservation> ObserveIf(Func<ScreenObservation, bool> needsScreenshot, bool wholeDisplay = false, CancellationToken ct = default)
    {
        WholeDisplayRequests.Add(wholeDisplay);
        var o = await Read(false, ct);
        if (!ScreenRecordingAvailable || !needsScreenshot(o)) return o;
        if (!SinglePassScreenshotIf) return await Read(true, ct);
        Calls[^1] = true;
        return o with { ScreenshotJpeg = [0xFF, 0xD8, 0xFF] };
    }

    public void Release()
    {
        var h = held;
        held = null;
        h?.SetResult();
    }
}

internal sealed class MockExecutor : IActionExecuting
{
    public IActionExecutorDelegate? Delegate { get; set; }
    public bool IsPaused { get; set; }
    public readonly List<GlideAction> Enqueued = [], Performed = [];
    public int CancelCount;
    /// Asks a question inside Enqueue, as an executor that starts at once would.
    public bool AskAtOnce;
    private readonly Queue<GlideAction> queue = new();
    public List<string> PendingFeedback = [];
    public int? OpenedAppPid { get; set; }
    /// The next action that touches the UI fails with this, and the rest of the batch is dropped.
    public string? FailNext;
    private BatchDrop batchDrop = new();

    public void Enqueue(GlideAction action)
    {
        Enqueued.Add(action);
        if (AskAtOnce && action is GlideAction.Confirm c) { _ = Delegate!.ExecutorNeedsConfirmation(c.Question); return; }
        if (batchDrop.IsDropping) batchDrop.Drop(action);
        else queue.Enqueue(action);
    }

    public async Task Drain()
    {
        await Task.Yield();
        while (queue.TryDequeue(out var action))
        {
            Delegate?.ExecutorWillPerform(action, action.ShortDescription);
            if (action is GlideAction.Confirm c)
            {
                if (!(Delegate is { } d && await d.ExecutorNeedsConfirmation(c.Question))) { queue.Clear(); return; }
            }
            else if (action is GlideAction.Say s) Delegate?.ExecutorDidSay(s.Text);
            else if (action.TouchesUI && FailNext is { } message)
            {
                FailNext = null;
                PendingFeedback.Add(message);
                batchDrop.Start(action.ShortDescription, queue);
                queue.Clear();
                Delegate?.ExecutorDidFail(action, message);
                continue;
            }
            Performed.Add(action);
        }
    }

    public void CancelAll()
    {
        CancelCount++;
        queue.Clear();
        batchDrop = new();
    }

    public IReadOnlyList<string> TakeFeedback()
    {
        if (batchDrop.TakeNote() is { } note) PendingFeedback.Add(note);
        var result = PendingFeedback.ToList();
        PendingFeedback.Clear();
        return result;
    }
}

internal sealed class MockUI : IAgentUI
{
    public readonly List<AgentPhase> Phases = [];
    public readonly List<string?> Activities = [];
    public readonly List<string> Said = [], Errors = [], Tasks = [], Questions = [];
    public readonly List<TurnMetrics> Metrics = [];
    public bool ConfirmAnswer = true;

    public void AgentPhaseChanged(AgentPhase phase) => Phases.Add(phase);
    public void AgentActivity(string? text) => Activities.Add(text);
    public void AgentSaid(string text) => Said.Add(text);
    public void AgentError(string text) => Errors.Add(text);
    public Task<bool> AgentConfirm(string question)
    {
        Questions.Add(question);
        return Task.FromResult(ConfirmAnswer);
    }
    public void AgentMetrics(TurnMetrics metrics) => Metrics.Add(metrics);
    public void AgentTaskStarted(string instruction) => Tasks.Add(instruction);
}

/// Shared setup of the loop tests.
public abstract class AgentLoopTest
{
    private protected readonly MockSession session = new();
    private protected readonly MockPerception perception = new();
    private protected readonly MockExecutor executor = new();
    private protected readonly MockUI ui = new();
    private protected AgentSettings settings = new() { SettleDelayMs = 0, SparseElementThreshold = 5, InstantCommands = false };
    private protected readonly AgentController controller;

    protected AgentLoopTest()
    {
        controller = new AgentController(session, perception, executor, ui, () => settings);
        // Short looks again, so an unchanged screen doesn't cost a second per step.
        controller.SettleRechecks = [Ms(5), Ms(10)];
        controller.SettleQuiet = Ms(5);
        controller.SettleCap = controller.SettleCapAfterOpen = Ms(40);
    }

    private protected static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);
    private protected static GlideAction Click(int id) => new GlideAction.Click(new Target.Element(id));
    private protected static Task Until(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expr = null)
        => Check.Eventually(condition, 3000, expr);
    private protected Task Sent(int n) => Check.Eventually(() => session.Sent.Count == n, 3000, $"message {n}");
    private protected Task Idle() => Until(() => controller.Phase == AgentPhase.Idle);
    private protected static Task Pause(int ms = 30) => Task.Delay(ms);

    /// Submits a task and waits for its first message.
    private protected async Task StartTask(string text = "open safari")
    {
        controller.Submit(text);
        await Sent(1);
    }
}
