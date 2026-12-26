using Glide.Core;

namespace Glide.Tests;

public sealed class HttpModelRetryRuleTests
{
    private static readonly Uri GeminiBase = new("https://generativelanguage.googleapis.com/v1beta/openai");
    private static readonly HttpRetryPolicy Policy = new() { Jitter = () => 1 };
    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);
    private static HttpModelFailure Api(int? status, string? type = null, string? message = null) =>
        new HttpModelFailure.Api(status, type, message, null);
    private static HttpModelFailure T(TransportError code) => new HttpModelFailure.Transport(code);
    private static TimeSpan? Decide(HttpModelFailure f, TimeSpan? retryAfter = null, int attempt = 0, int elapsed = 0, bool local = false) =>
        Policy.Decision(f, retryAfter, attempt, Ms(elapsed), local);

    [Test]
    public void LadderAndGeminiStart()
    {
        Check.Equal("minimal", ReasoningEffortLadder.Next("NONE"));
        Check.Equal("low", ReasoningEffortLadder.Next("minimal"));
        foreach (var e in new[] { "low", "medium", null }) Check.Null(ReasoningEffortLadder.Next(e));
        string? Start(string model, string? configured = "none") => ReasoningEffortLadder.Start(model, configured, GeminiBase);
        Check.Equal("low", Start("gemini-3.10-flash"));
        Check.Equal("minimal", Start("gemini-3.5-flash-lite"));
        Check.Equal("low", Start("models/gemini-4.1-pro"));
        Check.Equal("none", Start("gemini-2.5-flash"));
        Check.Equal("none", Start("gemini-3-pro"));
        Check.Equal("low", Start("gemini-3.8-flash", "low"));
        Check.Null(Start("gemini-3.8-flash", null));
        Check.Equal("none", ReasoningEffortLadder.Start("gemini-3.8-flash", "none", new Uri("https://openrouter.ai/api/v1")));
        Check.Equal("minimal", ModelPreset.Gemini.MakeConfig("gemini-3.5-flash-lite", "k").ReasoningEffort);
        Check.Equal("low", ReasoningEffortLadder.Resolved("none", "low"));
        Check.Equal("none", ReasoningEffortLadder.Resolved("none", null));
        Check.Equal("low", ReasoningEffortLadder.Resolved("low", "minimal"));
        Check.Equal("high", ReasoningEffortLadder.Resolved("high", "low"));
        Check.Null(ReasoningEffortLadder.Resolved(null, "low"));
    }

    [Test]
    public void QuotedEffortAndStoreKey()
    {
        var config = ModelPreset.Gemini.MakeConfig("gemini-3-pro", "k");
        config.ReasoningEffort = "minimal";
        HttpChatMessage[] m = [HttpChatMessage.User(new HttpBlock.Text("hi"))];
        foreach (var text in new[] { "Unsupported value: 'minimal'", "Invalid value \"minimal\"" })
            Check.Equal(HttpModelFeature.ReasoningEffort, Api(400, message: text).RejectedFeature(new(config, m)));
        config.ReasoningEffort = "low";
        Check.Equal(null, Api(400, message: "Only 'low' is allowed for this field").RejectedFeature(new(config, m)));
        var custom = ModelPreset.CustomOpenAI.MakeConfig("m1", "sk-SECRET-123456789",
            baseUrl: new Uri("https://user:pw@API.example.com:8443/v1?key=sk-SECRET-123456789"));
        Check.Equal(ReasoningEffortStore.KeyPrefix + "https://api.example.com:8443/v1|m1", ReasoningEffortStore.Key(custom));
    }

    [Test]
    public void RetryDecisions()
    {
        foreach (var status in new[] { 500, 502, 503, 504, 529 }) Check.Equal(Ms(400), Decide(Api(status)));
        Check.Equal(Ms(400), Decide(Api(null, "overloaded_error")));
        Check.Equal(Ms(400), Decide(Api(null, "UNAVAILABLE")));
        Check.Equal(Ms(1200), Decide(Api(529), attempt: 1));
        Check.Equal(Ms(400), Decide(new HttpModelFailure.Truncated()));
        Check.Equal(Ms(0), Decide(T(TransportError.ConnectionLost)));
        foreach (var c in new[] { TransportError.CannotConnect, TransportError.SecureConnectionFailed, TransportError.DnsLookupFailed })
            Check.Equal(Ms(400), Decide(T(c)));
        foreach (var f in new[] { Api(400), Api(401), Api(402), Api(403), Api(404), Api(413), Api(null, "authentication_error"),
            T(TransportError.TimedOut), T(TransportError.Offline), new HttpModelFailure.Redirected("x"), new HttpModelFailure.InvalidRequest(),
            new HttpModelFailure.InvalidResponse(), new HttpModelFailure.EmptyReply(null) })
            Check.Equal(null, Decide(f));
        Check.Equal(null, Decide(T(TransportError.CannotConnect), local: true));
        Check.Equal(null, Decide(Api(429)));
        Check.Equal(null, Decide(Api(429), Ms(30_000)));
        Check.Equal(Ms(1000), Decide(Api(429), Ms(1000)));
        Check.Equal(Ms(3000), Decide(Api(429), Ms(3000)));
        Check.Equal(null, Decide(Api(503), attempt: 2));
        Check.Equal(null, Decide(Api(503), elapsed: 5_700));
        Check.Equal(Ms(400), Decide(Api(503), elapsed: 5_500));
        Check.Equal(null, Decide(Api(429), Ms(2000), elapsed: 5000));
        Check.Equal(null, HttpRetryPolicy.None.Decision(Api(503), null, 0, TimeSpan.Zero));
        Check.Equal(Ms(480), (Policy with { Jitter = () => 1.2 }).Decision(Api(503), null, 0, TimeSpan.Zero));
    }

    [Test]
    public void RetryAfterAndParameterRejection()
    {
        Check.Equal(Ms(2000), HttpRetryPolicy.RetryAfter("2"));
        Check.Equal(Ms(1500), HttpRetryPolicy.RetryAfter(" 1.5 "));
        foreach (var bad in new[] { "Wed, 21 Oct 2026 07:28:00 GMT", "-1", null }) Check.Equal(null, HttpRetryPolicy.RetryAfter(bad));
        foreach (var huge in new[] { "99999999999999999999", "1e300" }) Check.Equal(TimeSpan.FromDays(1), HttpRetryPolicy.RetryAfter(huge));
        foreach (var yes in new[] { "Unrecognized request argument supplied: reasoning_effort", "Unsupported parameter: 'reasoning_effort'",
            "Unknown name \"reasoning_effort\": Cannot find field.", "reasoning_effort: Extra inputs are not permitted" })
            Check.True(Api(400, message: yes).RejectsParameterItself);
        foreach (var no in new[] { "Budget 0 is invalid.", "Unsupported value: 'minimal'", "Unsupported value: 'reasoning_effort' does not support 'none'." })
            Check.False(Api(400, message: no).RejectsParameterItself);
    }
}

public sealed class HttpModelRetrySessionTests : HttpSessionTestBase
{
    private readonly InMemoryEffortPersistence saved = new();
    private readonly List<TimeSpan> sleeps = [];

    private HttpModelSession Retrying(Func<TimeSpan, CancellationToken, Task>? sleep = null)
    {
        var s = MakeSession(new ReasoningEffortStore(saved));
        s.RetryPolicy = new() { Jitter = () => 1 };
        s.RetrySleep = sleep ?? ((d, _) => { lock (sleeps) sleeps.Add(d); return Task.CompletedTask; });
        return s;
    }

    private static Stub Busy(int status, string type) =>
        Stub.Json(status, $$$"""{"type":"error","error":{"type":"{{{type}}}","message":"busy"}}""");
    private static Stub Rejected(string message) =>
        Stub.Json(400, $$$"""[{"error":{"code":400,"message":"{{{message}}}","status":"INVALID_ARGUMENT"}}]""");
    private string?[] Efforts => Server.Chats.Select(q => (string?)q.Json["reasoning_effort"]).ToArray();
    private void UseGeminiPro() => Config = ModelPreset.Gemini.MakeConfig("gemini-3-pro", Key, "S");

    [Test]
    public async Task RejectedEffortStepsDownAndIsRemembered()
    {
        UseGeminiPro();
        Retrying();
        Server.Enqueue(Rejected("Budget 0 is invalid. This model only works in thinking mode."), Rejected("Unsupported value: 'minimal'"));
        Check.False((await Turn("A")).IsError);
        Check.Seq(["none", "minimal", "low"], Efforts);
        Check.Equal(1024, (int)Server.Chats[0].Json["max_tokens"]!);
        Check.Equal(HttpModelRequestPlan.ReasoningOutputTokens, (int)Server.Chats[2].Json["max_tokens"]!);
        Check.Equal(0, sleeps.Count);
        await Turn("B");
        Check.Equal("low", Efforts[^1]);
        Check.Equal("low", saved.Get(ReasoningEffortStore.Key(Config!)));
        // The next launch starts there.
        Retrying();
        await Turn("C");
        Check.Equal(5, Server.Chats.Count);
        Check.Equal("low", Efforts[^1]);
    }

    [Test]
    public async Task RejectedLowDropsTheFieldAndForgets()
    {
        UseGeminiPro();
        saved.Set(ReasoningEffortStore.Key(Config!), "low");
        Retrying();
        Server.Enqueue(Rejected("reasoning_effort is not supported"));
        Check.False((await Turn()).IsError);
        Check.Seq(["low", null], Efforts);
        Check.Null(saved.Get(ReasoningEffortStore.Key(Config!)));
    }

    [Test]
    public async Task UnknownParameterSkipsTheLadder()
    {
        UseGeminiPro();
        Retrying();
        Server.Enqueue(Rejected("Unknown name reasoning_effort: Cannot find field."));
        Check.False((await Turn()).IsError);
        Check.Seq(["none", null], Efforts);
        Check.Null(saved.Get(ReasoningEffortStore.Key(Config!)));
    }

    [Test]
    public async Task FailureAfterAFinishedEmptyReplyIsNotRetried()
    {
        Server.Enqueue(Stub.Lost(Sse.Start() + Sse.End()));
        var plan = new HttpModelRequestPlan(Config!, [HttpChatMessage.User(new HttpBlock.Text("go"))]);
        var seen = new List<HttpStreamEvent>();
        try
        {
            await HttpModelTransport.Run(plan, HttpModelTransport.MakeClient(Server), seen.Add, new() { Jitter = () => 1 }, (_, _) => Task.CompletedTask);
            throw new AssertException("expected the dropped connection");
        }
        catch (HttpModelException e) { Check.Equal(new HttpModelFailure.Transport(TransportError.ConnectionLost), e.Failure); }
        Check.True(seen.Any(x => x is HttpStreamEvent.Finished));
        Check.Equal(1, Server.Chats.Count);
    }

    [Test]
    public async Task OverloadThenSuccess()
    {
        Retrying();
        Server.Enqueue(Busy(529, "overloaded_error"), Stub.Sse(Sse.Reply("click #3\n", "done")));
        Check.False((await Turn()).IsError);
        Check.Equal("click #3\ndone", Deltas);
        Check.Equal(2, Server.Chats.Count);
        Check.Seq([TimeSpan.FromMilliseconds(400)], sleeps);
    }

    [Test]
    public async Task InStreamOverloadBeforeTextAndDroppedConnectionAreRetried()
    {
        Retrying();
        Server.Enqueue(Stub.Sse(Sse.Start() + Sse.Error("overloaded_error", "Overloaded")));
        Check.Equal("done", (await Turn()).Text);
        Check.Equal(1, Events.Count(e => e is ModelEvent.MessageStart));
        sleeps.Clear();
        Server.Enqueue(Stub.Dropped());
        Check.False((await Turn()).IsError);
        Check.Equal(4, Server.Chats.Count);
        Check.Equal(0, sleeps.Count);
    }

    [Test]
    public async Task FailureAfterTextIsNeverRetried()
    {
        Retrying();
        Server.Enqueue(Stub.Lost(Sse.Start() + Sse.Text("click #3\n")));
        var r = await Turn();
        Check.Equal("The connection to MiniMax was lost. Try again.", r.Text);
        Check.Equal(1, Server.Chats.Count);
        Check.Equal("click #3\n", Deltas);
    }

    [Test]
    public async Task RateLimitAuthAndRetryCap()
    {
        Retrying();
        var limited = Busy(429, "rate_limit_error");
        limited.Headers["Retry-After"] = "30";
        Server.Enqueue(limited);
        Check.True((await Turn("A")).IsError);
        Check.Equal(1, Server.Chats.Count);
        var soon = Busy(429, "rate_limit_error");
        soon.Headers["Retry-After"] = "1";
        Server.Enqueue(soon);
        Check.False((await Turn("B")).IsError);
        Check.Seq([TimeSpan.FromSeconds(1)], sleeps);
        Server.Enqueue(Busy(401, "authentication_error"));
        Check.True((await Turn("C")).IsError);
        Check.Equal(4, Server.Chats.Count);
        sleeps.Clear();
        Server.Enqueue(Busy(503, "api_error"), Busy(503, "api_error"), Busy(503, "api_error"));
        Check.True((await Turn("D")).IsError);
        Check.Equal(7, Server.Chats.Count);
        Check.Seq([TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(1200)], sleeps);
    }

    [Test]
    public async Task InterruptDuringBackoffSendsNothingMore()
    {
        bool sleeping = false;
        var s = Retrying((_, ct) => { sleeping = true; return Task.Delay(30_000, ct); });
        Server.Enqueue(Busy(503, "api_error"));
        s.Send("go", null);
        await Check.Eventually(() => Volatile.Read(ref sleeping));
        s.Interrupt();
        await WaitResults(1);
        await Settle(80);
        Check.Equal("interrupted", Results.Single().Subtype);
        Check.Equal(1, Server.Chats.Count);
    }

    [Test]
    public async Task ConnectionTestNeverRetries()
    {
        Server.Enqueue(Busy(529, "overloaded_error"));
        var outcome = await HttpModelSession.TestConnection(Config!, Server);
        Check.Equal("MiniMax is overloaded right now. Try again in a moment.", outcome.Message);
        Check.Equal(1, Server.Chats.Count);
    }
}
