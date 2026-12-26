using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Glide.Core;

/// The model backend for OpenCode: runs `opencode serve` in the background and talks to it over its local
/// HTTP API. Every Send produces exactly one Result, in order, even on failure; sends during a turn queue;
/// Interrupt aborts the running turn (Result subtype "interrupted"); Restart / Shutdown drop everything
/// silently; every tool permission request is rejected.
///
/// OpenCode keeps the conversation (one OpenCode session per Glide conversation). The config's `Model` is an
/// OpenCode model id; its system prompt and example become the "glide" agent's prompt (a changed prompt
/// relaunches the server). OpenCode's own retries are not waited for: the turn fails at once.
///
/// Public API is UI-thread only; awaits resume there.
public sealed class OpenCodeSession : IModelSession
{
    public Action<ModelEvent>? EventHandler { get; set; }
    /// Never called: a server that exits fails the running turn and is relaunched by the next one.
    public Action<string?>? TerminationHandler { get; set; }
    public bool IsRunning { get; private set; }

    private readonly Func<HttpModelConfig?> configProvider;
    private readonly Func<Task<(string Executable, string[] LeadingArguments)?>> resolver;
    private readonly string supportDirectory;
    private readonly SynchronizationContext context = SynchronizationContext.Current ?? new SynchronizationContext();
    // UseProxy false: the server is on loopback, and a system or HTTP_PROXY proxy must not see it.
    private readonly HttpClient http = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly HttpClient streaming = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };

    private OpenCodeServerProcess? server;
    private CancellationTokenSource? launch, events;
    private Task eventsConnected = Task.CompletedTask;
    private string? sessionId;
    private int generation;

    private readonly List<(string Text, byte[]? Image)> queue = [];
    private ActiveTurn? active;
    private readonly Queue<ModelEvent> outbox = [];
    private bool isFlushing, flushScheduled;

    private sealed class ActiveTurn(HttpModelConfig config, string sessionId)
    {
        public HttpModelConfig Config { get; } = config;
        public OpenCodeTurnReader Reader { get; } = new(sessionId);
        public long StartedAt { get; } = Stopwatch.GetTimestamp();
        public CancellationTokenSource Prompt { get; } = new();
        public bool SawBusy, MessageStarted;
        public StringBuilder Text { get; } = new();
        public int? Input, Output, CacheRead;
        public string? Finish;
        /// Tools the model tried to call this turn (each one rejected).
        public List<string> RejectedTools { get; } = [];
        public int DurationMs => Milliseconds(StartedAt);
    }

    private static int Milliseconds(long since) => (int)Stopwatch.GetElapsedTime(since).TotalMilliseconds;

    public OpenCodeSession(Func<HttpModelConfig?> configProvider) : this(configProvider, null, null) { }

    internal OpenCodeSession(Func<HttpModelConfig?> configProvider,
        Func<Task<(string, string[])?>>? resolver, string? supportDirectory)
    {
        this.configProvider = configProvider;
        this.resolver = resolver ?? (async () => await OpenCodeCli.ResolveAsync() is { } path ? (path, Array.Empty<string>()) : null);
        this.supportDirectory = supportDirectory ?? OpenCodeCli.SupportDirectory();
    }

    public void Start()
    {
        if (IsRunning) return;
        ValidConfig();
        IsRunning = true;
        LaunchIfNeeded();
    }

    public void Send(string text, byte[]? imageJpeg) => Send(text, imageJpeg, null);

    public void Send(string text, byte[]? imageJpeg, MessagePriority? priority)
    {
        Start();
        queue.Add((text, imageJpeg));
        LaunchIfNeeded(); // The server may have exited since.
        if (priority == MessagePriority.Now && active is not null) Interrupt();
        else StartNextTurnIfIdle();
    }

    public void Interrupt()
    {
        if (active is not { } turn) return;
        active = null;
        turn.Prompt.Cancel();
        AbortOpenCodeSession();
        List<ModelEvent> ending = [];
        if (turn.MessageStarted) ending.Add(new ModelEvent.MessageStop());
        ending.Add(new ModelEvent.Result(new TurnResult
        {
            Subtype = "interrupted", Text = turn.Text.Length == 0 ? null : turn.Text.ToString(), DurationMs = turn.DurationMs,
            InputTokens = turn.Input, OutputTokens = turn.Output, CacheReadTokens = turn.CacheRead, TerminalReason = "interrupted",
        }));
        DeliverLater(ending);
        StartNextTurnIfIdle();
    }

    /// Drops the conversation and continues in a new OpenCode session (relaunching if the prompt changed).
    public void Restart()
    {
        DropTurns();
        try { ValidConfig(); }
        catch { IsRunning = false; throw; }
        IsRunning = true;
        sessionId = null;
        if (server is { IsRunning: true } && launch is null && server.AgentPrompt == CurrentAgentPrompt())
            _ = CreateSessionAsync(generation, server);
        else
        {
            StopServer();
            LaunchIfNeeded();
        }
    }

    public void Shutdown()
    {
        DropTurns();
        StopServer();
        IsRunning = false;
    }

    /// Starts the server ahead of the first task.
    public void WarmUp()
    {
        if (!IsRunning)
        {
            try { ValidConfig(); }
            catch (ModelSessionException) { return; }
        }
        IsRunning = true;
        LaunchIfNeeded();
    }

    private HttpModelConfig ValidConfig()
    {
        var config = configProvider() ?? throw new HttpModelSessionError.NotConfigured().ToException();
        if (config.Model.Trim().Length == 0) throw new HttpModelSessionError.MissingModel("OpenCode").ToException();
        return config;
    }

    private string CurrentAgentPrompt() => configProvider() is { } c
        ? OpenCodeCli.AgentPrompt(c.SystemPrompt, c.ExampleUser, c.ExampleReply) : "";

    private void LaunchIfNeeded()
    {
        if (launch is not null || server is { IsRunning: true }) return;
        launch = new CancellationTokenSource();
        _ = LaunchAsync(++generation, CurrentAgentPrompt(), launch.Token);
    }

    private async Task LaunchAsync(int gen, string prompt, CancellationToken ct)
    {
        try
        {
            await Task.Yield(); // Never fail from inside Start, before Send has queued its turn.
            var target = await resolver() ?? throw OpenCodeException.NotInstalled();
            if (gen != generation) return;
            var launched = await OpenCodeServerProcess.LaunchAsync(target.Executable, target.LeadingArguments, supportDirectory, prompt,
                detail => context.Post(_ => ServerExited(gen, detail), null), ct);
            if (gen != generation)
            {
                launched.Stop();
                return;
            }
            launch = null;
            server = launched;
            StartEventStream(launched, gen);
            await CreateSessionAsync(gen, launched);
        }
        catch (Exception e)
        {
            if (gen != generation) return;
            launch = null;
            FailQueued(e is OpenCodeException ? e.Message : "OpenCode didn't start.");
        }
    }

    private async Task CreateSessionAsync(int gen, OpenCodeServerProcess target)
    {
        try
        {
            // A prompt sent before the event stream is connected would lose its events.
            await Task.WhenAny(eventsConnected, Task.Delay(5000));
            var created = await PostAsync(target, "/session", new JsonObject { ["title"] = "Wlide" });
            if (gen != generation) return;
            sessionId = created.Str("id") ?? throw OpenCodeException.Failed("OpenCode didn't create a session.");
            DeliverLater([new ModelEvent.Initialized(sessionId, configProvider()?.Model ?? "")]);
            StartNextTurnIfIdle();
        }
        catch (Exception e)
        {
            if (gen != generation) return;
            StopServer(); // So that the next send starts over.
            FailQueued($"OpenCode: {e.Message}");
        }
    }

    private void StopServer()
    {
        generation++;
        launch?.Cancel();
        launch = null;
        events?.Cancel();
        events = null;
        server?.Stop();
        server = null;
        sessionId = null;
    }

    private void ServerExited(int gen, string detail)
    {
        if (generation != gen) return;
        var last = OpenCodeServerProcess.LastLine(detail);
        StopServer();
        if (active is { } turn) Fail(turn, $"OpenCode stopped unexpectedly{(last.Length == 0 ? "" : ": " + last)}.");
        else if (queue.Count > 0) LaunchIfNeeded();
        FlushOutbox();
    }

    private void StartEventStream(OpenCodeServerProcess target, int gen)
    {
        events?.Cancel();
        events = new CancellationTokenSource();
        var connected = new TaskCompletionSource();
        eventsConnected = connected.Task;
        _ = ReadEventsAsync(target, gen, connected, events.Token);
    }

    private async Task ReadEventsAsync(OpenCodeServerProcess target, int gen, TaskCompletionSource connected, CancellationToken ct)
    {
        try
        {
            using var request = Request(HttpMethod.Get, target, "/event");
            request.Headers.Accept.ParseAdd("text/event-stream");
            using var response = await streaming.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            connected.TrySetResult();
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct), Encoding.UTF8);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (true)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(60)); // The server sends a heartbeat every 10 s.
                if (await reader.ReadLineAsync(idle.Token) is not { } line) break;
                if (gen != generation) return;
                Receive(line);
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException) { }
        connected.TrySetResult();
        if (gen != generation || ct.IsCancellationRequested) return;
        // The stream ended while the server should be up: the running turn can't finish.
        if (active is { } turn)
        {
            // Stop OpenCode's run too, so a tool request nobody sees can't keep the session busy.
            AbortOpenCodeSession(target, turn.Reader.SessionId);
            Fail(turn, "Lost the connection to OpenCode.");
        }
        FlushOutbox();
        await Task.Delay(200);
        if (gen == generation && !ct.IsCancellationRequested && target.IsRunning) StartEventStream(target, gen);
    }

    private void Receive(string line)
    {
        if (active is not { } turn)
        {
            // A tool request after its turn ended: reject it anyway, or OpenCode's session waits forever and
            // later prompts queue behind it.
            if (sessionId is { } id && line.Contains("permission", StringComparison.Ordinal))
                foreach (var asked in new OpenCodeTurnReader(id).Read(line).OfType<OpenCodeTurnSignal.PermissionAsked>())
                    _ = RejectPermissionAsync(asked.RequestId, id, false);
            return;
        }
        if (line.Contains("\"session.status\"", StringComparison.Ordinal) && line.Contains("\"busy\"", StringComparison.Ordinal)
            && line.Contains(turn.Reader.SessionId, StringComparison.Ordinal)) turn.SawBusy = true;
        foreach (var signal in turn.Reader.Read(line))
        {
            if (active != turn) break;
            switch (signal)
            {
                case OpenCodeTurnSignal.Text text:
                    if (!turn.MessageStarted)
                    {
                        turn.MessageStarted = true;
                        outbox.Enqueue(new ModelEvent.MessageStart());
                    }
                    turn.Text.Append(text.Value);
                    outbox.Enqueue(new ModelEvent.TextDelta(text.Value));
                    break;
                case OpenCodeTurnSignal.Usage usage:
                    turn.Input = usage.Input ?? turn.Input;
                    turn.Output = usage.Output ?? turn.Output;
                    turn.CacheRead = usage.CacheRead ?? turn.CacheRead;
                    turn.Finish = usage.Finish ?? turn.Finish;
                    break;
                case OpenCodeTurnSignal.Idle:
                    // An idle from an aborted run before this one arrives before this turn's "busy".
                    if (turn.SawBusy) Complete(turn);
                    break;
                case OpenCodeTurnSignal.PermissionAsked asked:
                    turn.RejectedTools.Add(asked.Permission);
                    // Only the first rejection carries a message: it lets the model answer with commands in the
                    // same turn; later ones end OpenCode's loop instead of letting it call tools forever.
                    _ = RejectPermissionAsync(asked.RequestId, turn.Reader.SessionId, turn.RejectedTools.Count == 1);
                    break;
                case OpenCodeTurnSignal.Failed failed:
                    AbortOpenCodeSession();
                    Fail(turn, UserMessage(failed.Message));
                    break;
                case OpenCodeTurnSignal.Retrying retrying:
                    AbortOpenCodeSession();
                    Fail(turn, UserMessage(retrying.Message));
                    break;
            }
        }
        FlushOutbox();
    }

    private void StartNextTurnIfIdle()
    {
        while (active is null && IsRunning && server is { IsRunning: true } target && sessionId is { } id && queue.Count > 0)
        {
            HttpModelConfig config;
            try { config = ValidConfig(); }
            catch (ModelSessionException e)
            {
                queue.RemoveAt(0);
                DeliverLater(FailureEvents(e.Message, 0));
                continue;
            }
            if (target.AgentPrompt != CurrentAgentPrompt())
            {
                // Custom instructions changed: relaunch with the new prompt, then run this turn.
                StopServer();
                LaunchIfNeeded();
                return;
            }
            var next = queue[0];
            queue.RemoveAt(0);
            var turn = active = new ActiveTurn(config, id);
            _ = PromptAsync(turn, target, id, next.Text, next.Image);
        }
    }

    private async Task PromptAsync(ActiveTurn turn, OpenCodeServerProcess target, string id, string text, byte[]? image)
    {
        var parts = new JsonArray();
        if (image is not null && turn.Config.SendsImages)
            parts.Add((JsonNode)new JsonObject
            {
                ["type"] = "file", ["mime"] = "image/jpeg", ["filename"] = "screen.jpg",
                ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(image),
            });
        parts.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = text });
        var model = OpenCodeCli.Split(turn.Config.Model);
        var body = new JsonObject
        {
            ["agent"] = OpenCodeCli.AgentName,
            ["model"] = new JsonObject { ["providerID"] = model.ProviderId, ["modelID"] = model.ModelId },
            ["parts"] = parts,
        };
        try { await PostAsync(target, $"/session/{id}/prompt_async", body, turn.Prompt.Token); }
        catch (Exception e)
        {
            if (active != turn || turn.Prompt.IsCancellationRequested) return;
            Fail(turn, $"OpenCode didn't accept the message: {e.Message}");
            FlushOutbox();
        }
    }

    private void Complete(ActiveTurn turn)
    {
        // The model called a tool instead of writing commands. The placeholder can't parse as a command, so
        // the agent loop asks for commands instead of ending the task on an "empty reply".
        if (turn.Text.Length == 0 && turn.RejectedTools.Count > 0) turn.Text.Append(ToolCallPlaceholder(turn.RejectedTools[0]));
        if (turn.Text.Length == 0)
        {
            Fail(turn, $"OpenCode returned an empty reply from {turn.Config.Model}. Try again, or pick another model in Wlide Settings.");
            return;
        }
        active = null;
        var text = turn.Text.ToString();
        bool cutOffMidLine = turn.Finish == "length" && !text.EndsWith('\n');
        if (turn.MessageStarted && !cutOffMidLine) outbox.Enqueue(new ModelEvent.MessageStop());
        outbox.Enqueue(new ModelEvent.Assistant(text, false));
        outbox.Enqueue(new ModelEvent.Result(new TurnResult
        {
            Subtype = "success", Text = text, DurationMs = turn.DurationMs, InputTokens = turn.Input, OutputTokens = turn.Output,
            CacheReadTokens = turn.CacheRead, TerminalReason = cutOffMidLine ? TurnResult.OutputLimitReason : "completed",
        }));
        StartNextTurnIfIdle();
    }

    private void Fail(ActiveTurn turn, string message)
    {
        if (active != turn) return;
        active = null;
        turn.Prompt.Cancel();
        Log.Info("opencode", $"Turn failed ({turn.Config.Model}): {message}");
        foreach (var e in FailureEvents(message, turn.DurationMs)) outbox.Enqueue(e);
        StartNextTurnIfIdle();
    }

    private void FailQueued(string message)
    {
        int waiting = queue.Count;
        queue.Clear();
        if (active is { } turn) Fail(turn, message);
        for (int i = 0; i < waiting; i++)
            foreach (var e in FailureEvents(message, 0)) outbox.Enqueue(e);
        FlushOutboxLater();
    }

    private static ModelEvent[] FailureEvents(string message, int durationMs) =>
    [
        new ModelEvent.Assistant(message, true),
        new ModelEvent.Result(new TurnResult
        {
            IsError = true, Subtype = "error", Text = message, DurationMs = durationMs, TerminalReason = TurnResult.ModelApiErrorReason,
        }),
    ];

    /// OpenCode's message as the user sees it, naming OpenCode.
    internal static string UserMessage(string message)
    {
        var trimmed = message.Trim();
        var lowered = trimmed.ToLowerInvariant();
        if (lowered.Contains("free usage") || lowered.Contains("free limit") || lowered.Contains("free tier"))
            return "OpenCode's free usage limit is reached for now. Try again later, pick another provider in Wlide Settings, or subscribe to OpenCode Go.";
        if (lowered.Contains("opencode")) return trimmed;
        return "OpenCode: " + (trimmed.Length == 0 ? "the request failed." : trimmed);
    }

    /// The reply for a turn in which the model only called a tool. It starts with "#", so the command parser
    /// reports it as invalid (a line starting with a letter would pass as prose and end the task).
    internal static string ToolCallPlaceholder(string tool) => $"#tool-call {tool}: no tools exist here; write Wlide commands as plain lines\n";

    internal const string ToolRejection = "No tools are available. Reply only with Wlide commands, one per line, as plain text.";

    /// Answers a permission request with "reject", falling back to the older endpoint. A 404 means it was
    /// already answered. Any other failure aborts the run; an unanswered request never runs the tool.
    private async Task RejectPermissionAsync(string requestId, string id, bool withMessage)
    {
        if (server is not { } target) return;
        var body = new JsonObject { ["reply"] = "reject" };
        if (withMessage) body["message"] = ToolRejection;
        try
        {
            await PostAsync(target, $"/permission/{requestId}/reply", body);
        }
        catch (Exception e) when (!IsNotFound(e))
        {
            try { await PostAsync(target, $"/session/{id}/permissions/{requestId}", new JsonObject { ["response"] = "reject" }); }
            catch (Exception again) when (!IsNotFound(again))
            {
                Log.Info("opencode", "Couldn't reject a tool permission request; aborting the run");
                AbortOpenCodeSession(target, id);
            }
            catch (OpenCodeException) { }
        }
        catch (OpenCodeException) { }
    }

    private static bool IsNotFound(Exception e) => e is OpenCodeException && e.Message.StartsWith("HTTP 404", StringComparison.Ordinal);

    private void AbortOpenCodeSession()
    {
        if (server is { } target && sessionId is { } id) AbortOpenCodeSession(target, id);
    }

    private async void AbortOpenCodeSession(OpenCodeServerProcess target, string id)
    {
        try { await PostAsync(target, $"/session/{id}/abort", new JsonObject()); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or OpenCodeException or IOException) { }
    }

    private void DropTurns()
    {
        if (active is { } turn)
        {
            AbortOpenCodeSession();
            turn.Prompt.Cancel();
        }
        active = null;
        queue.Clear();
        outbox.Clear();
    }

    private static HttpRequestMessage Request(HttpMethod method, OpenCodeServerProcess target, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(target.Url, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", target.Authorization);
        return request;
    }

    private async Task<JsonElement?> PostAsync(OpenCodeServerProcess target, string path, JsonObject body, CancellationToken ct = default)
    {
        using var request = Request(HttpMethod.Post, target, path);
        request.Content = new StringContent(body.ToJsonString(CliJson.Relaxed), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            var head = text.Length <= 300 ? text : text[..(char.IsHighSurrogate(text[299]) ? 299 : 300)];
            throw OpenCodeException.Failed($"HTTP {(int)response.StatusCode}{(head.Length == 0 ? "" : ": " + head)}");
        }
        return CliJson.ParseObject(text);
    }

    private void DeliverLater(IEnumerable<ModelEvent> items)
    {
        foreach (var e in items) outbox.Enqueue(e);
        FlushOutboxLater();
    }

    private void FlushOutboxLater()
    {
        if (flushScheduled) return;
        flushScheduled = true;
        context.Post(_ =>
        {
            flushScheduled = false;
            FlushOutbox();
        }, null);
    }

    private void FlushOutbox()
    {
        if (isFlushing) return;
        isFlushing = true;
        try { while (outbox.TryDequeue(out var e)) EventHandler?.Invoke(e); }
        finally { isFlushing = false; }
    }

    /// Runs one tiny turn and reports whether it worked and how fast (Settings' Test button). Starts its own
    /// server, which it stops afterwards.
    public static Task<ModelConnectionTest> TestConnection(HttpModelConfig config) => TestConnection(config, null, null);

    internal static async Task<ModelConnectionTest> TestConnection(HttpModelConfig config,
        Func<Task<(string, string[])?>>? resolver, string? supportDirectory)
    {
        var probe = config with { SystemPrompt = "Reply with exactly the word: done", ExampleUser = "", ExampleReply = "" };
        var session = new OpenCodeSession(() => probe, resolver, supportDirectory);
        long started = Stopwatch.GetTimestamp();
        int? firstToken = null;
        var done = new TaskCompletionSource<TurnResult>();
        session.EventHandler = e =>
        {
            if (e is ModelEvent.TextDelta) firstToken ??= Milliseconds(started);
            else if (e is ModelEvent.Result r) done.TrySetResult(r.Turn);
        };
        TurnResult result;
        try
        {
            session.Send("Say done.", null);
            result = await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (ModelSessionException e) { result = new TurnResult { IsError = true, Subtype = "error", Text = e.Message }; }
        catch (TimeoutException) { result = new TurnResult { IsError = true, Subtype = "error", Text = "OpenCode didn't answer within 60 seconds." }; }
        session.Shutdown();
        int total = Milliseconds(started);
        if (result.IsError) return new ModelConnectionTest(false, firstToken, total, result.Text ?? "OpenCode didn't answer.");
        var seconds = ((firstToken ?? total) / 1000.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        return new ModelConnectionTest(true, firstToken, total, $"Works: first reply after {seconds} s (includes starting OpenCode).");
    }
}
