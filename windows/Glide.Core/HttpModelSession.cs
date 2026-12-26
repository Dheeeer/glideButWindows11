using System.Diagnostics;
using System.Globalization;

namespace Glide.Core;

/// The model backend for HTTP APIs: Anthropic-compatible, OpenAI-compatible or a local Ollama server.
///
/// Behaves like the persistent CLI process: every `Send` produces exactly one `Result`, in order; a `Send`
/// during a turn is queued; `Interrupt()` aborts the running turn (result "interrupted"); `Restart` /
/// `Shutdown` drop everything silently. Events never arrive from inside a call into the session: they are
/// posted to the UI context, in order. Replies are read off the UI thread on one long-lived `HttpClient`.
public sealed class HttpModelSession : IModelSession
{
    public Action<ModelEvent>? EventHandler { get; set; }
    /// Never called: there is no process that could exit.
    public Action<string?>? TerminationHandler { get; set; }
    public bool IsRunning { get; private set; }

    private readonly Func<HttpModelConfig?> configProvider;
    private readonly HttpClient client;
    private readonly ReasoningEffortStore effortStore;
    private readonly SynchronizationContext context;

    private List<HttpChatMessage> history = [];
    private readonly Queue<List<HttpBlock>> queue = new();
    private Turn? active;
    private readonly Queue<ModelEvent> outbox = new();
    private bool isFlushing, flushScheduled;
    private (string Key, long At)? lastWarmUp;
    /// Features a model's server rejected this session.
    private readonly HashSet<(HttpModelFeature, string)> rejectedFeatures = [];
    /// The `reasoning_effort` the ladder stepped down to, mirrored in `effortStore`.
    private readonly Dictionary<string, string> loweredEffort = [];

    // Tunables (internal so tests can lower them).
    internal TimeSpan WarmUpInterval { get; set; } = TimeSpan.FromSeconds(20);
    internal int HistoryTurnLimit { get; set; } = 60;
    internal int HistoryTrimTarget { get; set; } = 50;
    internal HttpRetryPolicy RetryPolicy { get; set; } = HttpRetryPolicy.Standard;
    internal Func<TimeSpan, CancellationToken, Task> RetrySleep { get; set; } = Task.Delay;

    private sealed class Turn(HttpModelConfig config, HashSet<HttpModelFeature> disabled)
    {
        public HttpModelConfig Config = config;
        public readonly HashSet<HttpModelFeature> Disabled = disabled;
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public readonly CancellationTokenSource Cancel = new();
        public bool MessageStarted;
        public string Text = "";
        public HttpUsage Usage = new();
        public string? StopReason;
        public int DurationMs => (int)Clock.ElapsedMilliseconds;
        /// With the output limit the request actually used, for error messages.
        public HttpModelConfig EffectiveConfig => Config with { MaxTokens = new HttpModelRequestPlan(Config, [], Disabled).OutputTokenLimit };
    }

    /// `configProvider` is read at Start, Restart, WarmUp and the start of every turn (keep it cheap); null
    /// means no provider is configured. `handler` is for tests.
    public HttpModelSession(Func<HttpModelConfig?> configProvider, HttpMessageHandler? handler = null,
        ReasoningEffortStore? effortStore = null)
    {
        this.configProvider = configProvider;
        this.effortStore = effortStore ?? new ReasoningEffortStore();
        client = HttpModelTransport.Client(handler);
        context = SynchronizationContext.Current ?? new SynchronizationContext();
    }

    public void Start()
    {
        if (IsRunning) return;
        var config = ValidConfig();
        IsRunning = true;
        DeliverLater(new ModelEvent.Initialized(Guid.NewGuid().ToString(), config.Model));
        WarmUp();
    }

    public void Send(string text, byte[]? imageJpeg)
    {
        Start();
        List<HttpBlock> blocks = imageJpeg is null ? [] : [new HttpBlock.Jpeg(imageJpeg)];
        blocks.Add(new HttpBlock.Text(text));
        queue.Enqueue(blocks);
        StartNextTurnIfIdle();
    }

    public void Interrupt()
    {
        if (active is not { } turn) return;
        active = null;
        turn.Cancel.Cancel();
        if (turn.Text.Length > 0) history.Add(HttpChatMessage.Assistant(turn.Text));
        List<ModelEvent> events = turn.MessageStarted ? [new ModelEvent.MessageStop()] : [];
        events.Add(new ModelEvent.Result(new TurnResult
        {
            Subtype = "interrupted", Text = turn.Text.Length == 0 ? null : turn.Text, DurationMs = turn.DurationMs,
            InputTokens = turn.Usage.Input, OutputTokens = turn.Usage.Output, CacheReadTokens = turn.Usage.CacheRead,
            TerminalReason = "interrupted",
        }));
        DeliverLater([.. events]);
        StartNextTurnIfIdle();
    }

    public void Restart()
    {
        DropEverything();
        HttpModelConfig current;
        try { current = ValidConfig(); }
        catch
        {
            IsRunning = false;
            throw;
        }
        IsRunning = true;
        DeliverLater(new ModelEvent.Initialized(Guid.NewGuid().ToString(), current.Model));
        WarmUp();
    }

    public void Shutdown()
    {
        DropEverything();
        IsRunning = false;
    }

    /// Opens the connection (for Ollama, loads the model) so the next turn doesn't pay for it. Free,
    /// fire-and-forget, at most once per 20 s for the same server and model.
    public void WarmUp()
    {
        if (configProvider() is not { } config || config.ValidationError() is not null
            || HttpModelWire.WarmUpRequest(config) is not { } request) return;
        var key = $"{config.Backend}|{config.BaseUrl.AbsoluteUri}|{config.Model}";
        var now = Environment.TickCount64;
        if (lastWarmUp is { } last && last.Key == key && now - last.At < WarmUpInterval.TotalMilliseconds) return;
        lastWarmUp = (key, now);
        var http = client;
        _ = Task.Run(async () =>
        {
            try { (await HttpModelTransport.Open(http, request, CancellationToken.None).ConfigureAwait(false)).Dispose(); }
            catch (Exception) { /* errors ignored: the turn itself reports them */ }
        });
    }

    /// Sends a tiny prompt and reports whether it worked and how fast, for Settings' Test button.
    public static async Task<ModelConnectionTest> TestConnection(HttpModelConfig config, HttpMessageHandler? handler = null)
    {
        if (config.ValidationError() is { } problem) return new(false, null, null, problem.Message);
        // Reasoning models spend output tokens before the first visible one; the plan raises this further
        // whenever reasoning may be on.
        var probe = config with
        {
            SystemPrompt = "You are a connection test. Reply with exactly one word.",
            MaxTokens = config.Backend == ModelBackend.OpenAI ? 512 : 64,
            DisableThinking = true, PromptCaching = false, CompactOlderScreens = false,
        };
        var plan = new HttpModelRequestPlan(probe, [HttpChatMessage.User(new HttpBlock.Text("Reply with the word: ready"))]);
        var clock = Stopwatch.StartNew();
        int? firstTokenMs = null;
        try
        {
            var http = HttpModelTransport.Client(handler);
            await Task.Run(() => HttpModelTransport.Run(plan, http, e =>
            {
                if (e is HttpStreamEvent.Text) firstTokenMs ??= (int)clock.ElapsedMilliseconds;
            }, HttpRetryPolicy.None));
        }
        catch (Exception e)
        {
            return new(false, firstTokenMs, (int)clock.ElapsedMilliseconds, HttpModelErrors.Message(e, config));
        }
        var message = $"Connected to {config.ProviderName} ({config.Model})"
            + (firstTokenMs is { } ms ? string.Create(CultureInfo.InvariantCulture, $". First token in {ms} ms.") : ", but the reply was empty.");
        return new(true, firstTokenMs, (int)clock.ElapsedMilliseconds, message);
    }

    /// One GET: the status and body.
    private static Task<(int Status, string Body)> Fetch(HttpModelRequest request, HttpMessageHandler? handler) =>
        Task.Run(() => HttpModelTransport.Guard(async () =>
        {
            using var response = await HttpModelTransport.Open(HttpModelTransport.Client(handler), request, CancellationToken.None).ConfigureAwait(false);
            return (response.Status, await response.ReadBody(8 * 1024 * 1024).ConfigureAwait(false));
        }, CancellationToken.None));

    /// Names of the models installed in Ollama; empty on any error.
    public static async Task<IReadOnlyList<string>> OllamaModels(Uri baseUrl, HttpMessageHandler? handler = null)
    {
        try
        {
            var request = new HttpModelRequest(HttpMethod.Get, HttpModelWire.OllamaUrl(baseUrl, "/api/tags"), TimeSpan.FromSeconds(5));
            var (status, body) = await Fetch(request, handler);
            if (status != 200 || Json.Object(body)?.Arr("models") is not { } models) return [];
            return models.EnumerateArray().Select(m => m.Str("name") ?? m.Str("model")).OfType<string>().ToList();
        }
        catch (Exception e) when (e is HttpModelException or InvalidOperationException or UriFormatException) { return []; }
    }

    /// The provider's models, sorted and deduplicated, for Settings' picker. `modelsUrl`: an OpenAI-format
    /// list; otherwise derived from the base URL. The model name may be empty. Throws `ModelListingException`
    /// with an actionable message (never containing the key).
    public static async Task<IReadOnlyList<string>> ListModels(HttpModelConfig config, Uri? modelsUrl = null,
        HttpMessageHandler? handler = null)
    {
        if (config.EndpointValidationError() is { } problem && (modelsUrl is null || problem is not HttpModelSessionError.MissingApiKey))
            throw new ModelListingException(problem.Message);
        int status;
        string body;
        HttpModelRequest request;
        try
        {
            request = HttpModelWire.ModelsRequest(config, modelsUrl);
            (status, body) = await Fetch(request, handler);
        }
        catch (Exception e) { throw new ModelListingException(HttpModelErrors.Message(e, config)); }
        if (status is < 200 or >= 300) throw new ModelListingException(HttpModelErrors.ListingMessage(status, body, request.Url, config));
        if (HttpModelWire.ModelNames(body) is not { } names)
            throw new ModelListingException($"{config.ProviderName} sent a model list Wlide couldn't read. Type the model name instead.");
        var order = CultureInfo.InvariantCulture.CompareInfo.GetStringComparer(CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
        return names.Distinct(StringComparer.Ordinal).OrderBy(n => n, order).ToList();
    }

    internal IReadOnlyList<HttpChatMessage> HistorySnapshot => history;
    internal int QueuedTurnCount => queue.Count;
    internal bool HasActiveTurn => active is not null;

    /// Change lists need the full element list they build on: false once the history passes 60% of its
    /// budget, well before older screens are compacted or dropped.
    public bool KeepsEarlierScreens => configProvider() is not { } config
        || HttpModelHistory.EstimatedTokens(history) < (long)config.EffectiveHistoryTokenBudget * 6 / 10;

    private HttpModelConfig ValidConfig()
    {
        if (configProvider() is not { } config) throw new HttpModelSessionError.NotConfigured().ToException();
        if (config.ValidationError() is { } problem) throw problem.ToException();
        return config;
    }

    private static string ModelKey(HttpModelConfig c) =>
        $"{c.Backend}|{(c.BaseUrl.IsAbsoluteUri ? c.BaseUrl.Host : "")}|{c.Model}";

    private void StartNextTurnIfIdle()
    {
        while (active is null && IsRunning && queue.Count > 0)
        {
            var next = queue.Dequeue();
            HttpModelConfig config;
            try { config = ValidConfig(); }
            catch (ModelSessionException e)
            {
                // The provider changed under us: this turn fails, the next one may still run.
                history = HttpModelHistory.AppendingUser(next, history, compactOlderScreens: false);
                DeliverLater(FailureEvents(e.Message, 0, new HttpUsage()));
                continue;
            }
            Begin(next, config);
        }
    }

    private void Begin(List<HttpBlock> next, HttpModelConfig original)
    {
        // The lower step the ladder reached earlier (this session or a previous launch).
        var remembered = loweredEffort.GetValueOrDefault(ModelKey(original)) ?? effortStore.Effort(original);
        var config = original with { ReasoningEffort = ReasoningEffortLadder.Resolved(original.ReasoningEffort, remembered) };
        var key = ModelKey(config);
        var disabled = rejectedFeatures.Where(r => r.Item2 == key).Select(r => r.Item1).ToHashSet();
        if (!config.SendsImages) disabled.Add(HttpModelFeature.Images);
        // A model that can't see images keeps the note in the history, not the screenshot.
        var blocks = disabled.Contains(HttpModelFeature.Images) ? HttpModelHistory.WithoutImages(next) : next;
        history = HttpModelHistory.AppendingUser(blocks, history, config.CompactOlderScreens);
        history = HttpModelHistory.Trimmed(history, HistoryTurnLimit, HistoryTrimTarget);
        history = HttpModelHistory.Budgeted(history, config.EffectiveHistoryTokenBudget);

        var turn = active = new Turn(config, disabled);
        var plan = new HttpModelRequestPlan(config, history.ToList(), disabled);
        var (http, retry, sleep, token) = (client, RetryPolicy, RetrySleep, turn.Cancel.Token);
        _ = Task.Run(async () =>
        {
            Exception? error = null;
            try
            {
                await HttpModelTransport.Run(plan, http, e => context.Post(_ => Receive(e, turn), null), retry, sleep, token).ConfigureAwait(false);
            }
            catch (Exception e) { error = e; }
            context.Post(_ => StreamEnded(turn, error), null);
        });
    }

    private void Receive(HttpStreamEvent e, Turn turn)
    {
        if (active != turn) return;
        var config = turn.Config;
        switch (e)
        {
            case HttpStreamEvent.Started:
                BeginMessage(turn);
                break;
            case HttpStreamEvent.Text t:
                BeginMessage(turn);
                turn.Text += t.Value;
                outbox.Enqueue(new ModelEvent.TextDelta(t.Value));
                break;
            case HttpStreamEvent.Usage u:
                turn.Usage = turn.Usage.Merge(u.Value);
                break;
            case HttpStreamEvent.StopReason r:
                turn.StopReason = r.Value;
                break;
            case HttpStreamEvent.FeatureRejected { Feature: var feature }:
                rejectedFeatures.Add((feature, ModelKey(config)));
                turn.Disabled.Add(feature);
                if (feature == HttpModelFeature.Images) history = HttpModelHistory.WithoutImages(history);
                if (feature == HttpModelFeature.ReasoningEffort)
                {
                    // Every step was rejected: the field is left out, and nothing is remembered.
                    loweredEffort.Remove(ModelKey(config));
                    effortStore.Forget(config);
                }
                Log.Info("model-http", $"{config.ProviderName} rejected {feature} for {config.Model}; sending without it");
                break;
            case HttpStreamEvent.EffortLowered { Effort: var effort }:
                loweredEffort[ModelKey(config)] = effort;
                effortStore.Remember(effort, config);
                turn.Config = config with { ReasoningEffort = effort };
                Log.Info("model-http", $"{config.ProviderName} rejected the reasoning effort for {config.Model}; trying {effort}");
                break;
            case HttpStreamEvent.Finished:
                Complete(turn);
                break;
        }
        Flush();
    }

    private void BeginMessage(Turn turn)
    {
        if (turn.MessageStarted) return;
        turn.MessageStarted = true;
        outbox.Enqueue(new ModelEvent.MessageStart());
    }

    private void StreamEnded(Turn turn, Exception? error)
    {
        if (active != turn) return;
        Fail(turn, error ?? new HttpModelFailure.Truncated().ToException());
        Flush();
    }

    private void Complete(Turn turn)
    {
        if (turn.Text.Length == 0)
        {
            Fail(turn, new HttpModelFailure.EmptyReply(turn.StopReason).ToException());
            return;
        }
        active = null;
        history.Add(HttpChatMessage.Assistant(turn.Text));
        // A reply cut off mid-line must not run its last line (`click #1` of `click #12`): no MessageStop
        // (which would parse it) and a reason saying why. Ollama reports the limit as "length".
        bool cutOff = turn.StopReason is "max_tokens" or "length" && !turn.Text.EndsWith('\n');
        if (turn.MessageStarted && !cutOff) outbox.Enqueue(new ModelEvent.MessageStop());
        outbox.Enqueue(new ModelEvent.Assistant(turn.Text, false));
        outbox.Enqueue(new ModelEvent.Result(new TurnResult
        {
            Subtype = "success", Text = turn.Text, DurationMs = turn.DurationMs, InputTokens = turn.Usage.Input,
            OutputTokens = turn.Usage.Output, CacheReadTokens = turn.Usage.CacheRead,
            TerminalReason = cutOff ? TurnResult.OutputLimitReason : "completed",
        }));
        // The stream's last bytes are left to drain so the connection stays reusable.
        StartNextTurnIfIdle();
    }

    private void Fail(Turn turn, Exception error)
    {
        active = null;
        turn.Cancel.Cancel();
        var message = HttpModelErrors.Message(error, turn.EffectiveConfig);
        // Never the server's message: it may echo the screen or the key.
        var what = error is HttpModelException { Failure: var f }
            ? f is HttpModelFailure.Api a ? $"api status={a.Status} code={a.Code}" : f.GetType().Name
            : error.GetType().Name;
        Log.Info("model-http", $"Turn failed ({turn.Config.ProviderName}, {turn.Config.Model}): {what}");
        // Partial output stays as the reply; with none, the next user message merges into this one.
        if (turn.Text.Length > 0) history.Add(HttpChatMessage.Assistant(turn.Text));
        foreach (var e in FailureEvents(message, turn.DurationMs, turn.Usage)) outbox.Enqueue(e);
        StartNextTurnIfIdle();
    }

    private static ModelEvent[] FailureEvents(string message, int durationMs, HttpUsage usage) =>
    [
        new ModelEvent.Assistant(message, true),
        new ModelEvent.Result(new TurnResult
        {
            IsError = true, Subtype = "error", Text = message, DurationMs = durationMs, InputTokens = usage.Input,
            OutputTokens = usage.Output, CacheReadTokens = usage.CacheRead, TerminalReason = TurnResult.ModelApiErrorReason,
        }),
    ];

    private void DropEverything()
    {
        active?.Cancel.Cancel();
        active = null;
        queue.Clear();
        outbox.Clear();
        history.Clear();
    }

    /// Queues events and delivers them on a later UI turn (never from inside the caller's call).
    private void DeliverLater(params ModelEvent[] events)
    {
        foreach (var e in events) outbox.Enqueue(e);
        if (flushScheduled) return;
        flushScheduled = true;
        context.Post(_ => { flushScheduled = false; Flush(); }, null);
    }

    /// Re-entrant calls (a handler calling back in) only queue; the outer loop delivers them.
    private void Flush()
    {
        if (isFlushing) return;
        isFlushing = true;
        try
        {
            while (outbox.TryDequeue(out var e)) EventHandler?.Invoke(e);
        }
        finally { isFlushing = false; }
    }
}

/// Why `HttpModelSession.ListModels` failed, as a message for the user.
public sealed class ModelListingException(string message) : Exception(message);
