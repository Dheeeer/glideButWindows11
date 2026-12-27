using System.Diagnostics;

namespace Glide.Core;

/// The agent loop: observe the screen → send it to the model → run each streamed command the moment its line arrives →
/// observe again, until the model writes `done` (or answers, or the user stops it).
///
/// Everything runs on the UI thread. Asynchronous steps are tagged with a task *generation*; Stop, steering and errors
/// bump it, so work belonging to an older task can never act on a newer one.
public sealed class AgentController : IActionExecutorDelegate
{
    private AgentPhase phase = AgentPhase.Idle;
    public AgentPhase Phase
    {
        get => phase;
        private set
        {
            if (phase == value) return;
            phase = value;
            ui.AgentPhaseChanged(value);
            OnPhaseChange?.Invoke(value);
        }
    }
    public Action<AgentPhase>? OnPhaseChange { get; set; }
    public TurnMetrics? LastMetrics { get; private set; }

    private readonly IModelSession session;
    private readonly IPerceiving perception;
    private readonly IActionExecuting executor;
    private readonly IAgentUI ui;
    private readonly Func<AgentSettings> settings;
    /// Records the task for the thought process window.
    public TaskRecorder? Trace { get; set; }

    private sealed record Failure(string Command, string Error);

    // Task state
    private int generation, stepCount, formatRetries, repeatStreak, consecutiveFailedTurns, doneRefusals;
    private int? lastScreenFingerprint;
    private List<GlideAction> lastBatch = [], pendingBatch = [];
    /// The task's first message, until it has been sent (a steer before then folds into it).
    private string? unsentTaskInstruction, pendingSteer;
    /// A steer is waiting for the interrupted turn's result before it is sent.
    private bool steerAwaitsInterruptedResult;
    private CancellationTokenSource? steerTimeout, look;
    private AgentPhase? phaseBeforeConfirm;
    private bool resolvingCli, taskAwaitsCli;
    /// The screen the live turn's commands refer to (for the risk gate; no screenshot kept).
    private ScreenObservation? screenForGate;
    /// The first command of the live turn that failed or was refused; the rest of the batch is dropped and a `done` in
    /// that turn doesn't count.
    private Failure? batchFailure, lastFailure, drainedFailure;
    private (DateTime At, int Dy)? lastInstantScroll;
    private readonly ScreenListMemory screenLists = new();
    private bool nextScreenInFull, instantRunFailed;

    // Stream events always belong to the oldest turn that has no result yet. Interrupted turns stay counted until their
    // result arrives; while the oldest outstanding turn is an ignored one, every stream event is dropped.
    private int outstandingTurns, ignoredTurns;
    private bool TurnInFlight => outstandingTurns > ignoredTurns;
    private bool AcceptingStream => outstandingTurns > 0 && ignoredTurns == 0;
    private readonly StreamingActionParser parser = new();
    private TurnState turn = new();

    /// The latest instruction came from the microphone.
    private bool spoken;

    // Conversation state
    private int conversationTurns, contextTokens;
    private bool lastTaskHitStepLimit, needsRestart;
    private DateTime? lastActivity;
    private AgentSettings? launchSettings;

    private static readonly TimeSpan StaleConversation = TimeSpan.FromMinutes(15);
    /// Every turn re-reads the whole conversation, so a new task starts a fresh one past these limits.
    internal const int MaxConversationTurns = 20, MaxConversationTokens = 50_000, HardConversationTokens = 150_000;
    internal const int MaxFailedTurns = 3;
    /// Past this size a CLI may compact the conversation, so change lists stop.
    internal const int ChangeListTokenLimit = 100_000;
    internal TimeSpan SteerResultTimeout = Ms(1500), DoneCheckTimeout = Ms(1500), DoneCheckInterval = Ms(150);
    internal TimeSpan[] SettleRechecks = [Ms(150), Ms(250), Ms(500)];
    internal TimeSpan SettleQuiet = Ms(100), SettleCap = Ms(1000), SettleCapAfterOpen = Ms(1500);

    /// The app that would get an instant command's keys (null when unknown or Glide itself is in front).
    public Func<string?> FrontmostAppId { get; set; } = () => null;
    public Func<bool> FrontmostIsSelf { get; set; } = () => false;
    /// The list of what the user asked to remember, for the start of a task ("" = nothing).
    public Func<string> Memories { get; set; } = () => "";
    /// Finds the CLI off the UI thread; returns whether it was found.
    public Func<AgentSettings, Task<bool>> LocateCli { get; set; } = _ => Task.FromResult(false);

    internal const string TakeoverFeedback = "The user took over the mouse and keyboard: your commands that hadn't run yet were dropped, "
        + "and the screen may have changed. Check it before you continue.";

    public AgentController(IModelSession session, IPerceiving perception, IActionExecuting executor, IAgentUI ui, Func<AgentSettings> settings)
    {
        (this.session, this.perception, this.executor, this.ui, this.settings) = (session, perception, executor, ui, settings);
        executor.Delegate = this;
        session.EventHandler = Handle;
        session.TerminationHandler = SessionTerminated;
    }

    // ---- Public API

    /// Starts the backend ahead of the first task (costs no tokens).
    public void Prewarm()
    {
        if (session.IsRunning) return;
        try { StartPrewarmed(); }
        catch (ModelSessionException e) when (e.Kind == ModelSessionErrorKind.CliNotFound) { ResolveCliInBackground(); }
        catch (Exception e) { Log.Info("agent", "Prewarm failed: " + e.Message); }
    }

    private void StartPrewarmed()
    {
        session.Start();
        ResetConversation();
        launchSettings = settings();
        needsRestart = false;
    }

    /// A new task when idle; otherwise steers the running task toward the new instruction.
    public void Submit(string instruction, InputSource source = InputSource.Typed)
    {
        string text = instruction.Trim();
        if (text.Length == 0) return;
        spoken = source == InputSource.Voice;
        if (Phase.IsBusy) Steer(text); else StartTask(text);
    }

    public void Stop()
    {
        Trace?.End("Stopped");
        generation++;
        CancelLook();
        executor.CancelAll();
        executor.TakeFeedback(); // Results of the stopped batch must not reach the next task's first screen.
        executor.IsPaused = false;
        batchFailure = null;
        ClearSteer();
        unsentTaskInstruction = null;
        taskAwaitsCli = false;
        phaseBeforeConfirm = null;
        InterruptLiveTurn();
        Phase = AgentPhase.Idle;
        ui.AgentActivity(null);
    }

    private void Say(string text)
    {
        Trace?.Add(TraceKind.Say, text);
        ui.AgentSaid(text);
    }

    private void InterruptLiveTurn()
    {
        if (!TurnInFlight) return;
        ignoredTurns++;
        session.Interrupt();
    }

    public void NewConversation()
    {
        Stop();
        RestartSession("Restart");
        needsRestart = false;
    }

    private void RestartSession(string why)
    {
        try
        {
            session.Restart();
            launchSettings = settings();
        }
        catch (Exception e)
        {
            session.Shutdown(); // Never keep the old conversation alive by accident; the next task launches anew.
            launchSettings = null;
            Log.Info("agent", $"{why} failed: {e.Message}");
        }
        ResetConversation();
    }

    /// The user grabbed the mouse/keyboard. Everything queued or still streaming was planned for the screen as it was, so
    /// it is dropped, and the task carries on from a fresh look in UserResumed().
    public void UserTookOver()
    {
        if (!Phase.IsBusy || Phase.Kind is AgentPhaseKind.Paused or AgentPhaseKind.Confirming) return;
        generation++;
        CancelLook();
        executor.CancelAll();
        executor.IsPaused = true;
        batchFailure = drainedFailure = null;
        InterruptLiveTurn();
        steerAwaitsInterruptedResult = false;
        CancelSteerTimeout();
        nextScreenInFull = true;
        Trace?.Add(TraceKind.Note, "Paused: you used the mouse or keyboard");
        Phase = AgentPhase.Paused;
    }

    public void UserResumed()
    {
        if (Phase.Kind != AgentPhaseKind.Paused) return;
        executor.IsPaused = false;
        if (taskAwaitsCli)
        {
            Phase = AgentPhase.Starting;
            return;
        }
        Outgoing o = unsentTaskInstruction is not null ? new Outgoing.Task() : pendingSteer is not null ? new Outgoing.Steer()
            : new Outgoing.Continuation([TakeoverFeedback]);
        Phase = session.IsRunning ? AgentPhase.Thinking : AgentPhase.Starting;
        StartLook(ct => ObserveAndSend(o, false, ct));
    }

    /// Settings that don't affect the backend process take effect on the next turn without dropping the conversation.
    public void SettingsChanged()
    {
        var current = settings();
        if (launchSettings is { } launched && SameLaunchSettings(launched, current)) { needsRestart = false; return; }
        if (Phase.IsBusy) { needsRestart = true; return; }
        needsRestart = false;
        if (session.IsRunning) RestartSession("Restart after settings change");
    }

    // ---- IActionExecutorDelegate

    public void ExecutorWillPerform(GlideAction action, string description)
    {
        Trace?.ActionStarted(action, description);
        ui.AgentActivity(description);
    }

    public void ExecutorDidFinish(GlideAction action) => Trace?.ActionFinished(action);
    public void ExecutorDidSkip(GlideAction action) => Trace?.ActionSkipped(action);

    public void ExecutorDidFail(GlideAction action, string error)
    {
        Trace?.ActionFailed(action, error);
        instantRunFailed = true;
        if (BatchDrop.FailureDropsRest(action)) batchFailure ??= new(action.ShortDescription, error);
        string what = action.ShortDescription;
        ui.AgentActivity($"Couldn't {char.ToLowerInvariant(what[0])}{what[1..]}: {error}");
    }

    public async Task<bool> ExecutorNeedsConfirmation(string message)
    {
        int gen = generation;
        if (Phase.Kind != AgentPhaseKind.Confirming) phaseBeforeConfirm = Phase;
        Phase = AgentPhase.Confirming;
        var asked = Trace?.Add(TraceKind.Question, message, null, TraceStatus.Running);
        bool approved = await ui.AgentConfirm(message);
        if (asked is { Status: TraceStatus.Running }) Trace?.Update(asked, approved ? TraceStatus.Approved : TraceStatus.Declined);
        if (gen != generation) return false;
        var restored = phaseBeforeConfirm ?? AgentPhase.Acting;
        phaseBeforeConfirm = null;
        if (!approved)
        {
            Stop(); // Ends the task now, even if the model is still streaming more commands.
            Say("Okay, I stopped there.");
            return false;
        }
        Phase = restored;
        return true;
    }

    public void ExecutorDidSay(string text) => Say(text);

    // ---- Starting and steering

    /// Runs a request the instant-command grammar understood, without a model turn. If any command fails, the request
    /// goes to the model with that feedback.
    private void RunInstant(IReadOnlyList<GlideAction> actions, string instruction)
    {
        generation++;
        CancelLook();
        int gen = generation;
        ResetProgress();
        ClearSteer();
        phaseBeforeConfirm = null;
        executor.IsPaused = false;
        instantRunFailed = false;
        executor.TakeFeedback(); // Ends any dropping left from a task that ended on a failure.
        Trace?.Begin(instruction, "");
        Trace?.Add(TraceKind.Note, "Simple request, done right away without asking the AI");
        ui.AgentTaskStarted(instruction);
        Phase = AgentPhase.Acting;
        foreach (var action in actions)
        {
            if (RiskGate.Question(action, screenForGate, null) is { } q) executor.Enqueue(new GlideAction.Confirm(q));
            if (gen != generation) return;
            executor.Enqueue(action);
        }
        int? scrolled = actions.All(a => a is GlideAction.Scroll) ? (actions[^1] as GlideAction.Scroll)?.Dy : null;
        Run(async () =>
        {
            await executor.Drain();
            if (gen != generation) return;
            if (instantRunFailed)
            {
                StartTask(instruction, allowInstant: false);
                return;
            }
            executor.TakeFeedback();
            lastInstantScroll = scrolled is { } dy ? (DateTime.UtcNow, dy) : null;
            FinishTask();
        });
    }

    private void StartTask(string instruction, bool allowInstant = true)
    {
        if (allowInstant && settings().InstantCommands
            && InstantCommands.Actions(instruction, FrontmostAppId(), FrontmostIsSelf(), lastInstantScroll) is { } actions)
        {
            RunInstant(actions, instruction);
            return;
        }
        lastInstantScroll = null;
        generation++;
        CancelLook();
        stepCount = formatRetries = 0;
        ResetProgress();
        ClearSteer();
        phaseBeforeConfirm = null;
        taskAwaitsCli = false;
        executor.IsPaused = false;
        unsentTaskInstruction = instruction;
        // After a failed instant run the same task goes on with the model.
        if (allowInstant || Trace?.Current is null) Trace?.Begin(instruction, settings().Model);
        ui.AgentTaskStarted(instruction);
        Phase = session.IsRunning ? AgentPhase.Thinking : AgentPhase.Starting;
        try { LaunchForTask(settings()); }
        catch (ModelSessionException e) when (e.Kind == ModelSessionErrorKind.CliNotFound)
        {
            taskAwaitsCli = true; // The first message goes out once the CLI is found.
            ResolveCliInBackground();
            return;
        }
        catch (Exception e) { EndTaskWithError(e.Message); return; }
        if (TurnInFlight)
        {
            ignoredTurns = outstandingTurns; // Not expected, but never mix two turns' output.
            session.Interrupt();
        }
        StartLook(ct => ObserveAndSend(new Outgoing.Task(), false, ct));
    }

    /// Launches the backend, or restarts it for a fresh conversation when the current one is stale, too long, or runs with
    /// other launch settings.
    private void LaunchForTask(AgentSettings current)
    {
        bool wasRunning = session.IsRunning;
        bool stale = lastActivity is { } at && DateTime.Now - at > StaleConversation;
        bool launchedDifferently = launchSettings is { } l && !SameLaunchSettings(l, current);
        // After the step limit "keep going" needs the history: start over only before the context would overflow.
        bool tooLong = lastTaskHitStepLimit ? contextTokens > HardConversationTokens
            : conversationTurns > MaxConversationTurns || contextTokens > MaxConversationTokens;
        if (wasRunning && (needsRestart || stale || launchedDifferently || tooLong))
        {
            session.Restart();
            ResetConversation();
        }
        else
        {
            if (!wasRunning) ResetConversation();
            session.Start();
        }
        needsRestart = false;
        launchSettings = current;
        lastTaskHitStepLimit = false;
    }

    private void ResolveCliInBackground()
    {
        if (resolvingCli) return;
        resolvingCli = true;
        var current = settings();
        Run(async () =>
        {
            bool found;
            try { found = await LocateCli(current); }
            finally { resolvingCli = false; }
            CliResolved(found);
        });
    }

    private void CliResolved(bool found)
    {
        if (!taskAwaitsCli)
        {
            if (!found || Phase.IsBusy || session.IsRunning) return;
            try { StartPrewarmed(); } catch (Exception e) { Log.Info("agent", "Prewarm failed: " + e.Message); }
            return;
        }
        taskAwaitsCli = false;
        if (!Phase.IsBusy || unsentTaskInstruction is null) return;
        try
        {
            if (!found) throw ModelSessionException.CliNotFound();
            LaunchForTask(settings());
        }
        catch (Exception e) { EndTaskWithError(e.Message); return; }
        if (Phase.Kind != AgentPhaseKind.Paused) StartLook(ct => ObserveAndSend(new Outgoing.Task(), false, ct));
    }

    private void ResetProgress()
    {
        lastScreenFingerprint = null;
        lastBatch = [];
        pendingBatch = [];
        repeatStreak = consecutiveFailedTurns = doneRefusals = 0;
        batchFailure = lastFailure = drainedFailure = null;
    }

    /// Feedback about progress for the next message, and whether to stop: compares the new screen with the one the last
    /// commands acted on.
    internal (List<string> Notes, bool Stop) ProgressNotes(ScreenObservation observation, List<GlideAction> batch)
    {
        int? fingerprint = ScreenFingerprint.Of(observation), previous = lastScreenFingerprint;
        lastScreenFingerprint = fingerprint;
        var before = lastBatch;
        if (batch.Count > 0) lastBatch = batch;
        if (fingerprint is null || previous is null || batch.Count == 0 || fingerprint != previous)
        {
            repeatStreak = 0;
            return ([], false);
        }
        repeatStreak = batch.SequenceEqual(before) ? repeatStreak + 1 : 0;
        if (repeatStreak >= 2) return ([], true);
        List<string> notes = ["the screen looks the same as before your last commands: they may not have worked"];
        if (repeatStreak == 1) notes.Add("you repeated the same commands and nothing changed: don't repeat them; try another way or say what is blocking you");
        return (notes, false);
    }

    /// Counts a failed turn when it made no progress: it failed the same way as the turn before, or the screen still
    /// matches the one it acted on. Returns whether the task should stop.
    private bool FailedTurnsExhausted(Failure failure, ScreenObservation observation)
    {
        drainedFailure = null;
        bool repeated = lastFailure == failure;
        bool unchanged = ScreenFingerprint.Of(observation) is not { } f || f == lastScreenFingerprint;
        lastFailure = failure;
        consecutiveFailedTurns = repeated || unchanged ? consecutiveFailedTurns + 1 : 0;
        return consecutiveFailedTurns >= MaxFailedTurns;
    }

    private void Steer(string instruction)
    {
        CancelLook();
        executor.CancelAll();
        if (Phase.Kind == AgentPhaseKind.Paused) executor.IsPaused = false;
        phaseBeforeConfirm = null;
        generation++;
        stepCount = formatRetries = 0;
        ResetProgress();
        Trace?.Add(TraceKind.Instruction, instruction);
        if (unsentTaskInstruction is not null)
        {
            // The task's first message hasn't gone out yet: fold the new words into it.
            unsentTaskInstruction += "; " + instruction;
            Phase = taskAwaitsCli ? AgentPhase.Starting : AgentPhase.Thinking;
            if (!taskAwaitsCli) StartLook(ct => ObserveAndSend(new Outgoing.Task(), false, ct));
            return;
        }
        Phase = AgentPhase.Thinking;
        pendingSteer = pendingSteer is null ? instruction : $"{pendingSteer}; {instruction}";
        if (TurnInFlight)
        {
            InterruptLiveTurn();
            steerAwaitsInterruptedResult = true;
            ScheduleSteerTimeout();
        }
        else if (!steerAwaitsInterruptedResult) StartLook(ct => ObserveAndSend(new Outgoing.Steer(), false, ct));
        // Otherwise the combined steer goes out when the interrupted turn's result arrives.
    }

    /// Safety net in case the interrupted turn's result never shows up.
    private void ScheduleSteerTimeout()
    {
        if (steerTimeout is not null) return;
        var cts = steerTimeout = new CancellationTokenSource();
        Run(async () =>
        {
            await Task.Delay(SteerResultTimeout, cts.Token);
            if (cts.IsCancellationRequested) return;
            steerTimeout = null;
            if (steerAwaitsInterruptedResult) SendPendingSteer();
        });
    }

    private void SendPendingSteer()
    {
        steerAwaitsInterruptedResult = false;
        CancelSteerTimeout();
        if (pendingSteer is not null) StartLook(ct => ObserveAndSend(new Outgoing.Steer(), false, ct));
    }

    private void CancelSteerTimeout() { steerTimeout?.Cancel(); steerTimeout = null; }
    private void CancelLook() { look?.Cancel(); look = null; }
    private void ClearSteer() { pendingSteer = null; steerAwaitsInterruptedResult = false; CancelSteerTimeout(); }

    private void StartLook(Func<CancellationToken, Task> body)
    {
        look?.Cancel();
        var cts = look = new CancellationTokenSource();
        Run(() => body(cts.Token));
    }

    /// Runs a background step. A cancelled one belongs to an abandoned task; anything unexpected ends the live task
    /// with an error instead of leaving it hanging.
    private async void Run(Func<Task> body)
    {
        int gen = generation;
        try { await body(); }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            Log.Info("agent", "Step failed: " + e);
            if (gen == generation && Phase.IsBusy) EndTaskWithError("Something went wrong: " + e.Message);
        }
    }

    // ---- Observing and sending

    private abstract record Outgoing
    {
        public sealed record Task : Outgoing;
        public sealed record Steer : Outgoing;
        public sealed record Continuation(IReadOnlyList<string> ExtraFeedback) : Outgoing;
        public sealed record FormatReminder(IReadOnlyList<string> Problems) : Outgoing;
    }

    /// Observes and sends. With `settle`, a continuation looks again while the screen still matches the one its batch
    /// acted on, so a slow app isn't reported as unchanged. Throws OperationCanceledException when abandoned.
    private async Task ObserveAndSend(Outgoing outgoing, bool wantScreenshot, CancellationToken ct, (SettleTracker.Plan Plan, long BatchEnded)? settle = null)
    {
        var current = settings();
        long started = Stopwatch.GetTimestamp(), readStarted = started;
        var observation = await ObserveOnce(current, wantScreenshot, ct);
        int? settleMs = null;
        if (settle is { } s && outgoing is Outgoing.Continuation && pendingBatch.Count > 0)
        {
            var settled = await Settle(s.Plan, lastScreenFingerprint, s.BatchEnded, (observation, started), ct, null,
                o => NeedsScreenshot(current.ScreenshotPolicy, wantScreenshot, o, current.SparseElementThreshold), wantScreenshot);
            if (settled.Reads > 1)
            {
                observation = settled.Observation;
                readStarted = settled.LastReadStarted;
                settleMs = (int)Stopwatch.GetElapsedTime(started, readStarted).TotalMilliseconds;
            }
        }
        Send(outgoing, observation, ElapsedMs(readStarted), settleMs);
    }

    private async Task<ScreenObservation> ObserveOnce(AgentSettings current, bool modelAsked, CancellationToken ct)
    {
        bool upFront = current.ScreenshotPolicy == ScreenshotPolicy.Always || (current.ScreenshotPolicy == ScreenshotPolicy.Auto && modelAsked);
        var o = upFront || current.ScreenshotPolicy == ScreenshotPolicy.Never
            ? await perception.Observe(upFront, modelAsked, ct)
            : await perception.ObserveIf(c => NeedsScreenshot(current.ScreenshotPolicy, false, c, current.SparseElementThreshold), false, ct);
        ct.ThrowIfCancellationRequested();
        return current.ScreenshotPolicy == ScreenshotPolicy.Never ? o with { ScreenshotJpeg = null } : o;
    }

    private sealed record Settled(ScreenObservation Observation, int Reads, long LastReadStarted);

    /// Looks at the screen on the plan's schedule until it shows the batch's effect (or `goal` is met) or the plan runs out.
    private async Task<Settled> Settle(SettleTracker.Plan plan, int? baseline, long batchEnded, (ScreenObservation O, long Started)? first,
        CancellationToken ct, Func<ScreenObservation, bool>? goal = null, Func<ScreenObservation, bool>? screenshotIf = null, bool wholeDisplay = false)
    {
        var tracker = new SettleTracker(baseline, plan);
        long started = first?.Started ?? Stopwatch.GetTimestamp();
        var observation = first?.O ?? await perception.Observe(false, false, ct);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var step = tracker.Record(ScreenFingerprint.Of(observation), Stopwatch.GetElapsedTime(batchEnded), goal?.Invoke(observation));
            if (step is not SettleTracker.Step.Wait wait) return new(observation, tracker.Reads, started);
            await Task.Delay(wait.Duration, ct);
            started = Stopwatch.GetTimestamp();
            observation = screenshotIf is not null ? await perception.ObserveIf(screenshotIf, wholeDisplay, ct)
                : await perception.Observe(false, wholeDisplay, ct);
        }
    }

    private string ScreenText(ScreenObservation o, IReadOnlyList<string> feedback, bool forceFull)
    {
        bool full = forceFull || nextScreenInFull;
        nextScreenInFull = false;
        return screenLists.Render(o, feedback, full, session.KeepsEarlierScreens && contextTokens < ChangeListTokenLimit).Text;
    }

    private void Send(Outgoing outgoing, ScreenObservation observation, int perceptionMs, int? settleMs = null)
    {
        string text;
        switch (outgoing)
        {
            case Outgoing.Task:
                if (unsentTaskInstruction is null) return;
                lastScreenFingerprint = ScreenFingerprint.Of(observation);
                text = TurnMessage.Task(unsentTaskInstruction, ScreenText(observation, executor.TakeFeedback(), true), spoken, Memories());
                break;
            case Outgoing.Steer:
                if (pendingSteer is null) return;
                lastScreenFingerprint = ScreenFingerprint.Of(observation);
                text = TurnMessage.Steer(pendingSteer, ScreenText(observation, executor.TakeFeedback(), true), spoken);
                break;
            case Outgoing.Continuation c:
                // A step failed or was refused: the model may have misread the screen, so it gets the whole list.
                bool stepFailed = drainedFailure is not null;
                if (drainedFailure is { } failure && FailedTurnsExhausted(failure, observation))
                {
                    pendingBatch = [];
                    Say($"I stopped: commands kept failing. The last one, “{failure.Command}”, failed: {failure.Error}");
                    FinishTask();
                    return;
                }
                var (notes, stop) = ProgressNotes(observation, pendingBatch);
                pendingBatch = [];
                if (stop)
                {
                    Say("I stopped: the same steps kept repeating without changing anything.");
                    FinishTask();
                    return;
                }
                text = TurnMessage.Continuation(ScreenText(observation, [.. executor.TakeFeedback(), .. c.ExtraFeedback, .. notes], stepFailed));
                break;
            case Outgoing.FormatReminder f:
                lastScreenFingerprint = ScreenFingerprint.Of(observation);
                text = TurnMessage.FormatReminder(ScreenText(observation, executor.TakeFeedback(), true), f.Problems);
                break;
            default: return;
        }
        try { session.Send(text, observation.ScreenshotJpeg); }
        catch (Exception e)
        {
            screenLists.Reset(); // The model never got this screen.
            EndTaskWithError(e.Message);
            return;
        }
        screenForGate = observation with { ScreenshotJpeg = null };
        Trace?.Add(TraceKind.Look, $"Looked at {observation.AppName}" + (string.IsNullOrWhiteSpace(observation.WindowTitle) || observation.WindowTitle == observation.AppName ? "" : $": {observation.WindowTitle.TruncatedForDisplay(80)}"),
            !observation.AccessibilityAvailable ? "This window can't be read" + (observation.ScreenshotJpeg is null ? "" : ", so it took a screenshot")
                : $"{observation.Elements.Count} items on screen" + (observation.ScreenshotJpeg is null ? "" : ", plus a screenshot"), ms: perceptionMs);
        if (outgoing is Outgoing.Task) unsentTaskInstruction = null;
        if (outgoing is Outgoing.Steer) pendingSteer = null;
        parser.Reset();
        turn = new TurnState { SentAt = Stopwatch.GetTimestamp(), PerceptionMs = perceptionMs, SettleMs = settleMs };
        batchFailure = null;
        outstandingTurns++;
        conversationTurns++;
        lastActivity = DateTime.Now;
        SetWorkingPhase(AgentPhase.Thinking);
    }

    /// `.Auto`: when the model asked, the window can't be read, or the element list (menu bar excluded) is too sparse,
    /// typical of games, canvases and some web apps.
    internal static bool NeedsScreenshot(ScreenshotPolicy policy, bool modelAsked, ScreenObservation o, int sparseThreshold) => policy switch
    {
        ScreenshotPolicy.Always => true,
        ScreenshotPolicy.Never => false,
        _ => modelAsked || !o.AccessibilityAvailable || o.Elements.Count(e => !e.IsMenuBarItem) < sparseThreshold,
    };

    // ---- Stream events

    private sealed class TurnState
    {
        public long SentAt;
        public int? PerceptionMs, SettleMs, FirstTokenMs, FirstActionMs;
        /// Text deltas arrived for the current message (so its full copy must not run again).
        public bool DeltasInMessage;
        public bool SawDone, SawLook, WantScreenshot, SawUIAction, HadValidOutput;
        public List<string> Invalid = [];
        public string? SyntheticText;
        public bool Traced;
        /// The text of a `confirm` that is the latest command touching the UI: it stands in for the risk gate's question
        /// about the next command when it names the same step.
        public string? LastConfirm;
        /// `done` or `look` ended the batch: later lines are not run.
        public string? ClosedBy;
        public int IgnoredAfterEnd;
        /// A line was refused before it ran: later lines are not run, since they were planned on it.
        public bool Halted;
        public List<string> NotRun = [];
        public string? OpenedApp;
        /// No command touching the UI came after that `open` (a later click may hand off to another app on purpose).
        public bool OpenIsLastUI;
        public string? DoneCheckApp => OpenIsLastUI ? OpenedApp : null;
        public List<GlideAction> UIActions = [];
    }

    private void Handle(ModelEvent e)
    {
        if (e is ModelEvent.Result r) { HandleResult(r.Turn); return; }
        if (!AcceptingStream) return;
        switch (e)
        {
            case ModelEvent.MessageStart:
                parser.Reset();
                turn.DeltasInMessage = false;
                break;
            case ModelEvent.TextDelta d:
                turn.DeltasInMessage = true;
                turn.FirstTokenMs ??= ElapsedMs(turn.SentAt);
                Process(parser.Feed(d.Text));
                break;
            case ModelEvent.MessageStop:
                Process(parser.Finish());
                break;
            case ModelEvent.Assistant { Synthetic: true } a:
                turn.SyntheticText = a.Text;
                break;
            case ModelEvent.Assistant a when !turn.DeltasInMessage && a.Text.Length > 0:
                // Partial messages are missing: run the complete message instead.
                turn.FirstTokenMs ??= ElapsedMs(turn.SentAt);
                Process(parser.Feed(a.Text));
                Process(parser.Finish());
                break;
        }
    }

    private void Process(IEnumerable<ParseResult> results)
    {
        foreach (var result in results)
        {
            if (!AcceptingStream) return; // A callback may have stopped or steered us.
            if (!turn.Traced)
            {
                turn.Traced = true;
                Trace?.Add(TraceKind.Thought, "Decided what to do", ms: ElapsedMs(turn.SentAt));
            }
            if (result is ParseResult.ActionResult { Action: GlideAction.Why why })
            {
                Trace?.Add(TraceKind.Why, why.Text);
                continue;
            }
            if (turn.ClosedBy is not null) { turn.IgnoredAfterEnd++; continue; }
            switch (result)
            {
                case ParseResult.ActionResult { Action: GlideAction.Done }:
                    turn.HadValidOutput = turn.SawDone = true;
                    turn.ClosedBy = "done";
                    break;
                case ParseResult.ActionResult { Action: GlideAction.Look l }:
                    turn.HadValidOutput = turn.SawLook = true;
                    turn.WantScreenshot |= l.Screenshot;
                    turn.ClosedBy = "look";
                    break;
                case ParseResult.ActionResult { Action: var action }:
                    if (turn.Halted)
                    {
                        turn.NotRun.Add(action.ShortDescription);
                        Trace?.ActionSkipped(action);
                    }
                    else if (batchFailure is null && ElementTargetCheck.Problem(action, screenForGate) is { } problem)
                    {
                        turn.HadValidOutput = true; // A command, just not one that can run: no format reminder.
                        turn.Invalid.Add($"could not run '{action.ShortDescription}': {problem}");
                        Trace?.ActionFailed(action, problem);
                        Halt(action.ShortDescription, problem);
                    }
                    else Enqueue(action);
                    break;
                case ParseResult.Prose p:
                    if (turn.Halted) turn.NotRun.Add(p.Text.TruncatedForDisplay(40)); else Enqueue(new GlideAction.Say(p.Text));
                    break;
                case ParseResult.Invalid i:
                    turn.Invalid.Add($"could not run '{i.Line}': {i.Reason}");
                    Trace?.Add(TraceKind.Action, $"A “{i.Line.Split(' ')[0].TruncatedForDisplay(20)}” command it wrote wrongly", i.Reason, TraceStatus.Failed);
                    // Later lines may depend on this one: a half-typed message must not be sent by the next `key enter`.
                    if (!turn.Halted && (turn.SawUIAction || i.Reason == ActionParser.UnterminatedQuoteReason)) Halt(i.Line.TruncatedForDisplay(40), i.Reason);
                    break;
            }
        }
    }

    private void Halt(string command, string error)
    {
        turn.Halted = true;
        batchFailure ??= new(command, error);
    }

    private void Enqueue(GlideAction action)
    {
        turn.HadValidOutput = true;
        if (action is GlideAction.Recall) turn.SawLook = true; // its answer comes with the next screen
        if (batchFailure is not null)
        {
            executor.Enqueue(action); // The executor drops it and reports it with the rest of the batch.
            return;
        }
        if (action.TouchesUI)
        {
            turn.SawUIAction = true;
            turn.UIActions.Add(action);
        }
        turn.FirstActionMs ??= ElapsedMs(turn.SentAt);
        // When the model left the `confirm` out, or its confirm names something else, ask the user anyway.
        if (RiskGate.RiskQuestionFor(action, screenForGate, turn.OpenedApp) is { } q && !(turn.LastConfirm is { } c && RiskGate.Covers(c, q)))
        {
            int gen = generation;
            executor.Enqueue(new GlideAction.Confirm(q.Text));
            if (gen != generation) return; // Declined already: the action must not follow its own question.
        }
        if (action is GlideAction.Confirm confirm) turn.LastConfirm = confirm.Question;
        else if (action.TouchesUI)
        {
            turn.LastConfirm = null;
            turn.OpenIsLastUI = action is GlideAction.Open;
            if (action is GlideAction.Open o) turn.OpenedApp = o.What;
        }
        executor.Enqueue(action);
        SetWorkingPhase(AgentPhase.Acting);
    }

    private void HandleResult(TurnResult result)
    {
        if (outstandingTurns <= 0) return;
        lastActivity = DateTime.Now;
        if (result.ConversationTokens is > 0 and var tokens) contextTokens = tokens;
        if (ignoredTurns > 0)
        {
            outstandingTurns--; // The result of a turn we interrupted.
            ignoredTurns--;
            if (ignoredTurns == 0 && steerAwaitsInterruptedResult) SendPendingSteer();
            return;
        }
        if (result.TerminalReason == TurnResult.OutputLimitReason)
        {
            // Running the last, cut-off line would run a wrong command (`click #1` of `click #12`).
            string cutOff = parser.Pending.Trim();
            parser.Reset();
            if (cutOff.Length > 0) turn.Invalid.Add($"your reply was cut off at the output limit, so its last line '{cutOff}' was not run; keep replies short");
        }
        else if (result.IsError) parser.Reset();
        else Process(parser.Finish());
        // A callback in Process may have stopped the task; then this turn is already counted as ignored.
        outstandingTurns--;
        if (ignoredTurns > 0) { ignoredTurns--; return; }
        var finished = turn;
        int gen = generation;
        bool onlyNotice = !string.IsNullOrEmpty(finished.SyntheticText) && !finished.HadValidOutput && finished.Invalid.Count == 0;
        if (result.IsError || onlyNotice) { FailTurn(result, finished.SyntheticText); return; }
        LastMetrics = new TurnMetrics(finished.FirstTokenMs, finished.FirstActionMs, ElapsedMs(finished.SentAt), finished.PerceptionMs, finished.SettleMs);
        ui.AgentMetrics(LastMetrics);
        Run(async () =>
        {
            await executor.Drain();
            if (gen == generation) TurnDrained(finished);
        });
    }

    /// Every command of the finished turn ran: decide whether to finish, pause or continue.
    private void TurnDrained(TurnState finished)
    {
        var failure = batchFailure;
        drainedFailure = null;
        if (failure is null && finished.SawUIAction)
        {
            consecutiveFailedTurns = 0;
            lastFailure = null;
        }
        if (finished.SawDone && failure is null)
        {
            if (finished.SawUIAction && DoneCheck.NeedsCheck(finished.UIActions.LastOrDefault(), finished.DoneCheckApp, screenForGate?.FocusedElement))
                VerifyDone(finished);
            else FinishTask();
            return;
        }
        List<string> problems = [.. finished.Invalid, .. SkippedLineNotes(finished, failure)];
        bool onlyInvalid = finished.Invalid.Count > 0 && !finished.HadValidOutput;
        if (!((failure is not null && !onlyInvalid) || finished.SawUIAction || finished.SawLook || (onlyInvalid && formatRetries < 1)))
        {
            if (onlyInvalid) Say("I couldn't turn the model's reply into commands, so I stopped.");
            FinishTask(); // Only say/annotations/prose: the model answered.
            return;
        }
        var current = settings();
        if (stepCount >= current.MaxStepsPerTask)
        {
            Say($"I paused after {stepCount} steps. Say \"keep going\" to continue.");
            lastTaskHitStepLimit = true;
            FinishTask(keepFeedback: true);
            return;
        }
        stepCount++;
        Outgoing outgoing;
        if (onlyInvalid)
        {
            formatRetries++;
            outgoing = new Outgoing.FormatReminder(problems);
        }
        else
        {
            outgoing = new Outgoing.Continuation(problems);
            drainedFailure = failure;
        }
        pendingBatch = finished.UIActions;
        long batchEnded = Stopwatch.GetTimestamp();
        int firstLookMs = finished.SawUIAction ? Math.Max(0, current.SettleDelayMs) : 0;
        // Look again while the screen looks unchanged, unless nothing in the batch would show or the tree can't show it.
        bool sparse = screenForGate is null || NeedsScreenshot(ScreenshotPolicy.Auto, false, screenForGate, current.SparseElementThreshold);
        bool settle = !onlyInvalid && failure is null && SettleTracker.ExpectsVisibleChange(finished.UIActions)
            && SettleTracker.TreeCanShowEffect(finished.UIActions, sparse);
        var plan = new SettleTracker.Plan(SettleRechecks, SettleQuiet, finished.UIActions.Any(a => a is GlideAction.Open) ? SettleCapAfterOpen : SettleCap);
        StartLook(async ct =>
        {
            if (firstLookMs > 0) await Task.Delay(firstLookMs, ct);
            await ObserveAndSend(outgoing, finished.WantScreenshot, ct, settle ? (plan, batchEnded) : null);
        });
    }

    private static List<string> SkippedLineNotes(TurnState finished, Failure? failure)
    {
        List<string> notes = [];
        if (finished.NotRun.Count > 0)
            notes.Add($"{finished.NotRun.Count} later line(s) were not run because an earlier one could not run: {string.Join("; ", finished.NotRun.Take(5))}");
        if (finished.IgnoredAfterEnd > 0 && finished.ClosedBy is { } closedBy)
            notes.Add($"{finished.IgnoredAfterEnd} line(s) after {closedBy} were not run" + (closedBy == "look" ? ": write commands after you see the new screen" : ""));
        if (finished.SawDone && failure is not null)
            notes.Add($"your done was not accepted because “{failure.Command}” did not run; check the screen: if the earlier commands already did the task, "
                + "reply with done alone; don't repeat a step that may have worked");
        return notes;
    }

    /// A `done` after a click, Enter or app `open`: look until the screen shows the effect (or a short timeout), then
    /// finish, or tell the model once why the done was not accepted.
    private void VerifyDone(TurnState finished)
    {
        var current = settings();
        int? before = lastScreenFingerprint;
        long batchEnded = Stopwatch.GetTimestamp();
        var last = finished.UIActions.LastOrDefault();
        string? openedApp = finished.DoneCheckApp;
        int? openedPid = openedApp is null ? null : executor.OpenedAppPid;
        var focused = screenForGate?.FocusedElement;
        string? Refusal(ScreenObservation o) => DoneCheck.Refusal(last, before, o, openedApp, openedPid, focused, current.SparseElementThreshold);
        StartLook(async ct =>
        {
            if (current.SettleDelayMs > 0) await Task.Delay(current.SettleDelayMs, ct);
            var check = await Settle(new SettleTracker.Plan([DoneCheckInterval], null, DoneCheckTimeout), before, batchEnded, null, ct, o => Refusal(o) is null);
            if (Refusal(check.Observation) is not { } refusal) { FinishTask(); return; }
            if (doneRefusals > 0)
            {
                Say("I'm not certain the last step worked.");
                FinishTask();
                return;
            }
            doneRefusals++;
            Trace?.Add(TraceKind.Note, "It said the task was done, but " + refusal + ", so it was told to check again");
            stepCount++;
            pendingBatch = []; // The refusal already says nothing changed.
            var outgoing = new Outgoing.Continuation(
            [
                $"You wrote done, but {refusal}. Look at the screen: if the task already took effect, reply with done alone; otherwise try another way. "
                + "Don't repeat a send or submit that may have worked.", .. finished.Invalid, .. SkippedLineNotes(finished, null),
            ]);
            if (NeedsScreenshot(current.ScreenshotPolicy, false, check.Observation, current.SparseElementThreshold)) await ObserveAndSend(outgoing, false, ct);
            else Send(outgoing, check.Observation, ElapsedMs(check.LastReadStarted));
        });
    }

    /// Ends the task. Leftover feedback is dropped so it can't reach an unrelated next task, unless "keep going" continues it.
    private void FinishTask(bool keepFeedback = false)
    {
        executor.ReleaseKept();
        Trace?.End("Done");
        if (!keepFeedback) executor.TakeFeedback();
        executor.IsPaused = false;
        Phase = AgentPhase.Idle;
        ui.AgentActivity(null);
    }

    // ---- Failures

    private void FailTurn(TurnResult result, string? syntheticText)
    {
        string synthetic = syntheticText?.Trim() ?? "", text = result.Text?.Trim() ?? "";
        string any = text.Length > 0 ? text : synthetic;
        // An API model's message names the provider and what to fix: it must not turn into a Claude Code sign-in error.
        if (result.TerminalReason == TurnResult.ModelApiErrorReason)
        {
            EndTaskWithError(any.Length > 0 ? any : "The model returned an error");
            return;
        }
        string lowered = synthetic.ToLowerInvariant();
        bool isAuth = result.LooksLikeAuthError || lowered.Contains("login") || lowered.Contains("log in") || lowered.Contains("auth");
        string? apiKeyText = new[] { text, synthetic }.FirstOrDefault(t => t.Contains("api key", StringComparison.OrdinalIgnoreCase));
        EndTaskWithError(isAuth ? apiKeyText ?? "Claude Code rejected its sign-in. Open a terminal, run claude, and sign in again."
            : any.Length > 0 ? any : "Claude returned an error");
    }

    private void EndTaskWithError(string message)
    {
        executor.ReleaseKept();
        generation++;
        CancelLook();
        executor.CancelAll();
        executor.TakeFeedback();
        executor.IsPaused = false;
        ClearSteer();
        unsentTaskInstruction = null;
        taskAwaitsCli = false;
        phaseBeforeConfirm = null;
        Trace?.Add(TraceKind.Error, message);
        Trace?.End("Failed");
        ui.AgentError(message);
        Phase = AgentPhase.Error(message);
        ui.AgentActivity(null);
    }

    private void SessionTerminated(string? stderrTail)
    {
        ResetConversation();
        launchSettings = null;
        if (!Phase.IsBusy) return;
        string tail = stderrTail?.Trim() ?? "";
        EndTaskWithError("The model's local process stopped unexpectedly." + (tail.Length > 0 ? " " + tail[^Math.Min(400, tail.Length)..] : ""));
    }

    // ---- Helpers

    private void ResetConversation()
    {
        screenLists.Reset();
        nextScreenInFull = lastTaskHitStepLimit = false;
        conversationTurns = contextTokens = outstandingTurns = ignoredTurns = 0;
        lastActivity = null;
    }

    /// Sets a working phase, or records it to restore after a confirmation. A pause stays until UserResumed.
    private void SetWorkingPhase(AgentPhase p)
    {
        if (Phase.Kind == AgentPhaseKind.Paused) return;
        if (Phase.Kind == AgentPhaseKind.Confirming) phaseBeforeConfirm = p; else Phase = p;
    }

    internal static bool SameLaunchSettings(AgentSettings a, AgentSettings b)
        => a.ExplainSteps == b.ExplainSteps && a.Model == b.Model && a.Effort == b.Effort && a.CustomInstructions == b.CustomInstructions && a.ClaudePath == b.ClaudePath;

    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);
    private static int ElapsedMs(long since) => (int)Stopwatch.GetElapsedTime(since).TotalMilliseconds;
}
