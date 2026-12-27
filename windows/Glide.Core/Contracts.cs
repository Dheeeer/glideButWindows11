namespace Glide.Core;

// Threading: everything in this file is used on one thread, the UI thread (or, in tests, the single-threaded
// SynchronizationContext of the test runner). Implementations do slow work in the background and come back by
// awaiting or by posting to the SynchronizationContext captured in their constructor.

public enum AgentPhaseKind { Idle, Starting, Thinking, Acting, Confirming, Paused, Error }

public readonly record struct AgentPhase(AgentPhaseKind Kind, string? Message = null)
{
    public static readonly AgentPhase Idle = new(AgentPhaseKind.Idle);
    public static readonly AgentPhase Starting = new(AgentPhaseKind.Starting);
    public static readonly AgentPhase Thinking = new(AgentPhaseKind.Thinking);
    public static readonly AgentPhase Acting = new(AgentPhaseKind.Acting);
    public static readonly AgentPhase Confirming = new(AgentPhaseKind.Confirming);
    public static readonly AgentPhase Paused = new(AgentPhaseKind.Paused);
    public static AgentPhase Error(string message) => new(AgentPhaseKind.Error, message);
    public bool IsBusy => Kind is not (AgentPhaseKind.Idle or AgentPhaseKind.Error);
}

public enum InputSource { Typed, Voice }
public enum ScreenshotPolicy { Auto, Always, Never }

/// A snapshot of the settings the agent loop needs, read at the start of each turn.
public sealed record AgentSettings
{
    public string Model { get; init; } = "haiku";
    public string Effort { get; init; } = "low";
    public int MaxStepsPerTask { get; init; } = 40;
    public ScreenshotPolicy ScreenshotPolicy { get; init; } = ScreenshotPolicy.Auto;
    public string CustomInstructions { get; init; } = "";
    /// Path to the Claude Code CLI; empty = auto-detect.
    public string ClaudePath { get; init; } = "";
    public int SettleDelayMs { get; init; } = 120;
    public int SparseElementThreshold { get; init; } = 12;
    public bool InstantCommands { get; init; } = true;
    /// The model gives a short reason with each set of commands, for the thought process window.
    public bool ExplainSteps { get; init; }
}

/// Latency numbers for the most recent model turn.
public sealed record TurnMetrics(int? FirstTokenMs = null, int? FirstActionMs = null, int? TurnMs = null, int? PerceptionMs = null, int? SettleMs = null);

public interface IPerceiving
{
    /// Snapshot of the front app. `wholeDisplay`: never crop the canvas to the front window.
    Task<ScreenObservation> Observe(bool includeScreenshot, bool wholeDisplay = false, CancellationToken ct = default);
    /// A snapshot that carries a screenshot only when `needsScreenshot` (pure, any thread) says the list isn't enough.
    Task<ScreenObservation> ObserveIf(Func<ScreenObservation, bool> needsScreenshot, bool wholeDisplay = false, CancellationToken ct = default);
}

/// Runs actions in order, one at a time. When a command that touches the UI fails, or the user declines a
/// confirmation, the rest of the queue and everything enqueued after it is dropped until TakeFeedback or CancelAll.
public interface IActionExecuting
{
    IActionExecutorDelegate? Delegate { get; set; }
    bool IsPaused { get; set; }
    void Enqueue(GlideAction action);
    /// Completes when every queued action has finished (or the queue was cancelled).
    Task Drain();
    void CancelAll();
    IReadOnlyList<string> TakeFeedback();
    /// The task is over: lets go of every key and button that was kept down.
    void ReleaseKept() { }
    /// Pid of the app the batch's last `open` brought to the front, until TakeFeedback or CancelAll.
    int? OpenedAppPid { get; }
}

public interface IActionExecutorDelegate
{
    void ExecutorWillPerform(GlideAction action, string description);
    void ExecutorDidFail(GlideAction action, string error);
    Task<bool> ExecutorNeedsConfirmation(string message);
    void ExecutorDidSay(string text);
    /// The action ran without a failure.
    void ExecutorDidFinish(GlideAction action) { }
    /// The action was dropped because an earlier one failed or was declined.
    void ExecutorDidSkip(GlideAction action) { }
}

/// The user-facing surface the agent loop reports to (the command bar).
public interface IAgentUI
{
    void AgentPhaseChanged(AgentPhase phase);
    void AgentActivity(string? text);
    void AgentSaid(string text);
    void AgentError(string text);
    Task<bool> AgentConfirm(string question);
    void AgentMetrics(TurnMetrics metrics);
    void AgentTaskStarted(string instruction);
}

/// A model backend: the local Claude Code CLI, an HTTP API, or OpenCode. Every Send produces exactly one
/// ModelEvent.Result, sends queue in order, Interrupt aborts the running turn (its Result still follows).
public interface IModelSession
{
    /// Called on the UI thread for every event, in order.
    Action<ModelEvent>? EventHandler { get; set; }
    /// Called on the UI thread when the process exits unexpectedly (message = last stderr lines).
    Action<string?>? TerminationHandler { get; set; }
    bool IsRunning { get; }
    /// Launch if not already running. Throws ModelSessionException.
    void Start();
    void Send(string text, byte[]? imageJpeg);
    void Interrupt();
    /// Drop the conversation and continue with a fresh one.
    void Restart();
    void Shutdown();
    /// Whether an earlier full element list is still in what the model reads on its next turn.
    bool KeepsEarlierScreens => true;
}

public enum ModelSessionErrorKind { CliNotFound, LaunchFailed, NotRunning, Configuration }

/// `Message` is shown to the user as is.
public sealed class ModelSessionException(ModelSessionErrorKind kind, string message) : Exception(message)
{
    public ModelSessionErrorKind Kind { get; } = kind;
    public static ModelSessionException CliNotFound() => new(ModelSessionErrorKind.CliNotFound,
        "Claude Code CLI not found. Install Claude Code, then run claude in a terminal and sign in.");
    public static ModelSessionException LaunchFailed(string reason) => new(ModelSessionErrorKind.LaunchFailed, $"Couldn't start Claude Code: {reason}");
    public static ModelSessionException NotRunning() => new(ModelSessionErrorKind.NotRunning, "Claude Code isn't running.");
}

/// The end of one model turn.
public sealed record TurnResult
{
    public const string ModelApiErrorReason = "model_api_error";
    public const string OutputLimitReason = "max_tokens";
    public bool IsError { get; init; }
    public string Subtype { get; init; } = "";
    public string? Text { get; init; }
    public int? DurationMs { get; init; }
    public int? ApiDurationMs { get; init; }
    public double? CostUsd { get; init; }
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public int? CacheReadTokens { get; init; }
    public int? CacheCreationTokens { get; init; }
    public string? TerminalReason { get; init; }

    /// Size of the whole conversation after this turn, or null if unknown.
    public int? ConversationTokens
    {
        get
        {
            int?[] parts = [InputTokens, CacheReadTokens, CacheCreationTokens, OutputTokens];
            return parts.All(p => p is null) ? null : parts.Sum(p => p ?? 0);
        }
    }

    public bool LooksLikeAuthError
    {
        get
        {
            string t = (Text ?? "").ToLowerInvariant();
            string[] signs = ["not logged in", "/login", "invalid api key", "authentication", "unauthorized", "oauth", "credit balance"];
            return signs.Any(t.Contains) || System.Text.RegularExpressions.Regex.IsMatch(t, "(?<![0-9])401(?![0-9])");
        }
    }
}

public abstract record ModelEvent
{
    public sealed record Initialized(string SessionId, string Model) : ModelEvent;
    public sealed record MessageStart : ModelEvent;
    public sealed record BlockStart(string Type) : ModelEvent;
    public sealed record TextDelta(string Text) : ModelEvent;
    public sealed record MessageStop : ModelEvent;
    /// A complete message. Synthetic = written by the CLI itself (an error notice), not by the model.
    public sealed record Assistant(string Text, bool Synthetic) : ModelEvent;
    public sealed record Result(TurnResult Turn) : ModelEvent;
    public sealed record ControlResponse(string? RequestId, bool Success, string? Error) : ModelEvent;
    public sealed record ControlRequest(string RequestId, string Subtype) : ModelEvent;
    public sealed record Other(string Type) : ModelEvent;
}

/// Minimal logging: the app points this at a rolling log file. Never log keys, screen text or typed text.
public static class Log
{
    public static Action<string, string> Sink { get; set; } = (_, _) => { };
    public static void Info(string category, string message) => Sink(category, message);
}
