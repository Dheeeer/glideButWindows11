using System.Text;
using System.Text.Json.Nodes;
using Glide.Core;

namespace Glide.Tests;

public sealed class HttpModelParsingTests
{
    private static List<HttpStreamEvent> Decode(IEnumerable<byte[]> chunks)
    {
        var splitter = new HttpLineSplitter();
        var parser = new SseParser();
        var events = new List<HttpStreamEvent>();
        foreach (var chunk in chunks)
            foreach (var line in splitter.Push(chunk))
                if (parser.Feed(line) is { } m) events.AddRange(AnthropicStreamDecoder.Decode(m));
        if (parser.Finish() is { } last) events.AddRange(AnthropicStreamDecoder.Decode(last));
        return events;
    }

    [Test]
    public void SseAcrossArbitraryChunkBoundaries()
    {
        var body = Sse.Start(321, 300) + ": keep-alive\n\n" + Sse.Thinking("secret plan") + Sse.BlockStart
            + Sse.Text("click #3\n") + "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"café ✓ 日本🙂\"}}\n\n" + Sse.End(17);
        var expected = Decode([Encoding.UTF8.GetBytes(body)]);
        Check.Equal("click #3\ncafé ✓ 日本🙂", string.Concat(expected.OfType<HttpStreamEvent.Text>().Select(t => t.Value)));
        Check.True(expected[0] is HttpStreamEvent.Started && expected[^1] is HttpStreamEvent.Finished);
        Check.True(expected.Contains(new HttpStreamEvent.Usage(new(321, 1, 300))));
        Check.True(expected.Contains(new HttpStreamEvent.StopReason("end_turn")));
        var random = new Random(42);
        foreach (var variant in new[] { body, body.Replace("\n", "\r\n") })
        {
            var data = Encoding.UTF8.GetBytes(variant);
            Check.Seq(expected, Decode(data.Chunk(1)));
            for (int i = 0; i < 40; i++)
            {
                var chunks = new List<byte[]>();
                for (int at = 0; at < data.Length;)
                {
                    int size = Math.Min(random.Next(1, 20), data.Length - at);
                    chunks.Add(data[at..(at + size)]);
                    at += size;
                }
                Check.Seq(expected, Decode(chunks));
            }
        }
    }

    [Test]
    public void SseFieldRules()
    {
        var p = new SseParser();
        foreach (var line in new[] { ": comment", "event: a", "data:one", "data: two", "id: 7", "retry: 100" }) Check.Null(p.Feed(line));
        Check.Equal(new SseMessage("a", "one\ntwo"), p.Feed("")!);
        Check.Null(p.Feed(""));
        Check.Null(p.Feed("data: x"));
        Check.Equal(new SseMessage(null, "x"), p.Feed("event: b")!);
        Check.Null(p.Feed("data: y"));
        Check.Equal(new SseMessage("b", "y"), p.Finish()!);
        Check.Null(p.Finish());
        var splitter = new HttpLineSplitter();
        Check.Seq(["a", ""], splitter.Push("a\r\n\nb"u8));
        Check.Equal("b", splitter.Finish());
        Check.Null(splitter.Finish());
    }

    [Test]
    public void DecodersIgnoreNonTextAndThrowOnErrors()
    {
        static List<HttpStreamEvent> D(string json, string? name = null) => AnthropicStreamDecoder.Decode(new(name, json));
        foreach (var quiet in new[]
        {
            """{"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"hmm"}}""",
            """{"type":"content_block_delta","delta":{"type":"input_json_delta","partial_json":"{"}}""",
            """{"type":"content_block_start","content_block":{"type":"thinking","thinking":""}}""", """{"type":"ping"}""", "[DONE]",
        }) Check.Equal(0, D(quiet).Count);
        var e = Check.Throws<HttpModelException>(() => D("""{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""));
        Check.Equal(new HttpModelFailure.Api(null, "overloaded_error", "Overloaded", null), e.Failure);
        Check.Throws<HttpModelException>(() => D("""{"error":{"type":"api_error","message":"boom"}}""", "error"));

        Check.Equal(0, OllamaStreamDecoder.Decode(Ndjson.Chunk("", "let me think")).Count);
        Check.Seq([new HttpStreamEvent.Text("click #1\n")], OllamaStreamDecoder.Decode(Ndjson.Chunk("click #1\n")));
        Check.Seq([new HttpStreamEvent.Usage(new(50, 5)), new HttpStreamEvent.StopReason("stop"), new HttpStreamEvent.Finished()],
            OllamaStreamDecoder.Decode(Ndjson.Done(50, 5)));
        var o = Check.Throws<HttpModelException>(() => OllamaStreamDecoder.Decode("""{"error":"model 'x' not found"}"""));
        Check.Equal(new HttpModelFailure.Api(null, null, "model 'x' not found", null), o.Failure);
    }
}

public sealed class HttpModelConfigAndHistoryTests
{
    private const string Key = "mm-test-KEY-0123456789abcdef";
    private static HttpChatMessage U(string text) => HttpChatMessage.User(new HttpBlock.Text(text));
    private static HttpChatMessage A(string text) => HttpChatMessage.Assistant(text);
    private static string Screen(int count) => "<screen time=\"1\">\napp: Mail\nelements:\n"
        + string.Join("\n", Enumerable.Range(1, count).Select(i => $"#{i} button \"Button number {i}\" 10,{7 * i}")) + "\n</screen>";

    [Test]
    public void Presets()
    {
        var m = ModelPreset.MiniMax;
        Check.Equal("https://api.minimax.io/anthropic", m.BaseUrl.AbsoluteUri);
        Check.Seq(["DeepSeek-Flash", "MiniMax-M3.1-Flash", "MiniMax-M3"], m.Models);
        Check.Equal("claude-haiku-5-5", ModelPreset.Anthropic.DefaultModel);
        Check.Equal("qwen3.6:27b-q4_K_M", ModelPreset.Ollama.DefaultModel);
        Check.Seq(["opencode", "minimax", "deepseek", "kimi", "openrouter", "openai", "gemini", "groq", "anthropic", "ollama", "lmstudio", "custom", "custom-openai"],
            ModelPreset.All.Select(p => p.Id));
        Check.Equal(m, ModelPreset.Preset(new Uri("https://api.minimax.io/anthropic/"), ModelBackend.AnthropicApi));
        Check.Equal(ModelPreset.Custom, ModelPreset.Preset(new Uri("https://gateway.example.org"), ModelBackend.AnthropicApi));
        var c = m.MakeConfig(apiKey: Key, systemPrompt: "S");
        Check.True(c is { Model: "DeepSeek-Flash", DisableThinking: true, MaxTokens: 1024, Temperature: null, PromptCaching: false, CompactOlderScreens: false });
        Check.Equal(TimeSpan.FromSeconds(60), c.RequestTimeout);
        Check.Equal("MiniMax", c.ProviderName);
        Check.Equal("", ModelPreset.Ollama.MakeConfig(apiKey: "ignored").ApiKey);
        Check.True(ModelPreset.Ollama.MakeConfig() is { CompactOlderScreens: true, OllamaContextLength: 16384 });
        Check.True(ModelPreset.Anthropic.MakeConfig(apiKey: Key).PromptCaching);
        Check.False(HttpModelConfig.DefaultPromptCaching(ModelBackend.AnthropicApi, new Uri("https://anthropic.example.com")));
        Check.Equal(c, c with { });
        Check.False(c.Equals(c with { Model = "x" }));
    }

    [Test]
    public void ValidationAndNoKeyInDescriptions()
    {
        Check.Null(ModelPreset.MiniMax.MakeConfig(apiKey: Key).ValidationError());
        Check.Equal(new HttpModelSessionError.MissingApiKey("MiniMax"), ModelPreset.MiniMax.MakeConfig(apiKey: "  \n").ValidationError()!);
        Check.Null(ModelPreset.Ollama.MakeConfig().ValidationError());
        Check.Equal(new HttpModelSessionError.MissingModel("api.example.com"), ModelPreset.Custom.MakeConfig(apiKey: Key).ValidationError()!);
        var c = ModelPreset.MiniMax.MakeConfig(apiKey: Key);
        Check.Equal(new HttpModelSessionError.UnsupportedBackend(), (c with { Backend = ModelBackend.ClaudeCode }).ValidationError()!);
        Check.Equal(new HttpModelSessionError.InvalidBaseUrl("x.y"), ModelPreset.MiniMax.MakeConfig(apiKey: Key, baseUrl: new Uri("ftp://x.y")).ValidationError()!);
        Check.True((c with { BaseUrl = new Uri("not a url", UriKind.Relative) }).ValidationError() is HttpModelSessionError.InvalidBaseUrl);
        Check.NotContains("0123456789", c.ToString());
        Check.Contains("DeepSeek-Flash", c.ToString());
        Check.NotContains("0123456789", System.Text.Json.JsonSerializer.Serialize(c));
    }

    [Test]
    public void EndpointNormalization()
    {
        static string M(string s) => HttpModelWire.AnthropicMessagesUrl(new Uri(s)).AbsoluteUri;
        Check.Equal("https://api.minimax.io/anthropic/v1/messages", M("https://api.minimax.io/anthropic/"));
        Check.Equal("https://api.anthropic.com/v1/messages", M("https://api.anthropic.com"));
        Check.Equal("https://gw.example.org/v1/messages", M("https://gw.example.org/v1"));
        Check.Equal("https://gw.example.org/v1/messages", M("https://gw.example.org/v1/messages/"));
        foreach (var s in new[] { "http://localhost:11434", "http://localhost:11434/", "http://localhost:11434/v1/", "http://localhost:11434/api" })
            Check.Equal("http://localhost:11434/api/chat", HttpModelWire.OllamaUrl(new Uri(s), "/api/chat").AbsoluteUri);
    }

    [Test]
    public void NoThinkingSettingsPerModel()
    {
        Check.Equal("disabled", HttpModelWire.NoThinkingSettings("DeepSeek-Flash").Thinking);
        Check.Equal("between_tools", HttpModelWire.NoThinkingSettings("claude-sonnet-5-5").Thinking);
        HttpChatMessage[] messages = [U("hi")];
        var config = ModelPreset.Anthropic.MakeConfig("claude-opus-5-5", Key, "S");
        JsonObject Body() => HttpModelWire.AnthropicBody(new(config, messages));
        Check.Null(Body()["thinking"]);
        Check.Equal("low", (string?)Body()["output_config"]!["effort"]);
        config.DisableThinking = false;
        Check.True(Body()["output_config"] is null && Body()["temperature"] is null);
        config.Temperature = 0.2;
        Check.Equal(0.2, (double)Body()["temperature"]!);
        config.Temperature = double.NaN;
        Check.Null(Body()["temperature"]);
        var ollama = ModelPreset.Ollama.MakeConfig();
        Check.Equal(false, (bool)HttpModelWire.OllamaBody(new(ollama, messages))["think"]!);
        ollama.DisableThinking = false;
        Check.Null(HttpModelWire.OllamaBody(new(ollama, messages))["think"]);
    }

    [Test]
    public void HistoryScreenshotsMergingAndTrimming()
    {
        byte[] a = [1, 2, 3], b = [4, 5, 6];
        var note = new HttpBlock.Text(HttpModelHistory.OmittedScreenshotNote);
        var h = HttpModelHistory.AppendingUser([new HttpBlock.Jpeg(a), new HttpBlock.Text("A")], [], false);
        h.Add(A("click #1\n"));
        h = HttpModelHistory.AppendingUser([new HttpBlock.Jpeg(b), new HttpBlock.Text("B")], h, false);
        Check.Seq([HttpChatMessage.User(note, new HttpBlock.Text("A")), A("click #1\n"), HttpChatMessage.User(new HttpBlock.Jpeg(b), new HttpBlock.Text("B"))], h);
        h = HttpModelHistory.AppendingUser([new HttpBlock.Jpeg(a), new HttpBlock.Text("C")], h, false);
        Check.Equal(3, h.Count);
        Check.Equal(HttpChatMessage.User(note, new HttpBlock.Text("B"), new HttpBlock.Jpeg(a), new HttpBlock.Text("C")), h[2]);

        var long_ = Enumerable.Range(1, 61).SelectMany(i => new[] { U($"u{i}"), A($"a{i}") }).Append(U("u62")).ToList();
        Check.Equal(120, HttpModelHistory.Trimmed(long_.Take(120).ToList(), 60, 50).Count);
        var t = HttpModelHistory.Trimmed(long_, 60, 50);
        Check.Equal(50, t.Count(m => m.Role == HttpRole.User));
        Check.Equal(U("u13"), t[0]);
        Check.Equal(U("u62"), t[^1]);
    }

    [Test]
    public void BudgetCompactsOlderScreensBeforeDroppingTurns()
    {
        var x = new string('x', 3000);
        var h = Enumerable.Range(1, 20).SelectMany(i => new[] { U($"u{i} {x}"), A($"a{i}") }).Append(U("latest " + x)).ToList();
        Check.Seq(h, HttpModelHistory.Fitted(h, 100_000));
        var fitted = HttpModelHistory.Fitted(h, 10_000);
        Check.True(HttpModelHistory.EstimatedTokens(fitted) <= 7_500 && fitted[0].Role == HttpRole.User && fitted[^1] == h[^1]);
        Check.Seq([h[^1]], HttpModelHistory.Fitted(h, 10));

        h = [U(Screen(110) + "\n<user>email Sam</user>")];
        for (int i = 1; i <= 6; i++) h.AddRange([A($"click #{i}\nlook\n"), U(Screen(110))]);
        int size = HttpModelHistory.EstimatedTokens(h);
        Check.Seq(h, HttpModelHistory.Budgeted(h, size));
        var b = HttpModelHistory.Budgeted(h, size / 2);
        Check.Equal(h.Count, b.Count);
        Check.True(HttpModelHistory.EstimatedTokens(b) <= size / 2 && b[^1] == h[^1]);
        Check.True(b[0].JoinedText.EndsWith("<user>email Sam</user>"));
        Check.NotContains("#50 button", b[0].JoinedText);
        var tight = HttpModelHistory.Budgeted(h, HttpModelHistory.EstimatedTokens([h[^1]]) + 50);
        Check.True(tight.Count < h.Count && tight[0].Role == HttpRole.User && tight[^1] == h[^1]);

        Check.Equal(120_000, ModelPreset.MiniMax.MakeConfig(apiKey: Key).EffectiveHistoryTokenBudget);
        var ollama = ModelPreset.Ollama.MakeConfig(systemPrompt: new string('s', 3000));
        Check.Equal(16384 - 1024 - 1001 - 256, ollama.EffectiveHistoryTokenBudget);
        Check.Equal(5000, (ollama with { HistoryTokenBudget = 5000 }).EffectiveHistoryTokenBudget);
    }

    [Test]
    public void CompactingKeepsHeaderFeedbackAndInstruction()
    {
        var text = "<screen time=\"1\">\napp: Safari  window: \"Apple\"\nelements:\n#7 button \"Go\"\nmenu: #31 File\nrunning apps: Safari, Mail\nresults of your last commands:\n- clicked #3 'Go'\n</screen>\n<user>open apple.com</user>";
        var compact = HttpModelHistory.CompactScreens(text);
        Check.Equal("<screen time=\"1\">\napp: Safari  window: \"Apple\"\n" + HttpModelHistory.OmittedElementsNote
            + "\nresults of your last commands:\n- clicked #3 'Go'\n</screen>\n<user>open apple.com</user>", compact);
        Check.Equal(compact, HttpModelHistory.CompactScreens(compact));
        Check.Equal("no screen here #1", HttpModelHistory.CompactScreens("no screen here #1"));
    }

    [Test]
    public void ErrorMessagesNeverContainTheApiKey()
    {
        var config = ModelPreset.MiniMax.MakeConfig(apiKey: $"  {Key}\n");
        string[] echoes =
        [
            $$$"""{"type":"error","error":{"type":"invalid_request_error","message":"bad key {{{Key}}}"}}""",
            """{"error":{"message":"key mm-test-KEY-01234… is not valid"}}""",
            $"plain text with the key {Key} in it",
            $$$"""{"base_resp":{"status_code":2013,"status_msg":"invalid params, key={{{Key}}}"}}""",
        ];
        foreach (var status in new[] { 400, 401, 403, 404, 429, 500, 529 })
            foreach (var body in echoes)
            {
                var message = HttpModelErrors.Message(HttpModelErrors.Failure(status, body), config);
                Check.NotContains("mm-test-KEY", message);
                Check.NotContains("KEY-0123456", message);
            }
        Check.Equal("x [redacted] y", HttpModelErrors.Redacted($"x {Key} y", Key));
        Check.Null(HttpModelErrors.Redacted("x mm-test-KEY-0123 y", Key));
        Check.Null(HttpModelErrors.SanitizedDetail("<html><body>502</body></html>", Key));
        Check.Equal(240, HttpModelErrors.SanitizedDetail(new string('a', 500), Key)!.Length);
        Check.False(char.IsSurrogate(HttpModelErrors.SanitizedDetail(new string('a', 238) + "🙂🙂", Key)![^2]));
    }

    [Test]
    public void ErrorMessageMapping()
    {
        var mm = ModelPreset.MiniMax.MakeConfig(apiKey: Key);
        var ollama = ModelPreset.Ollama.MakeConfig();
        static HttpModelFailure Api(int? status, string? type = null, string? message = null, int? code = null) =>
            new HttpModelFailure.Api(status, type, message, code);
        static HttpModelFailure T(TransportError code) => new HttpModelFailure.Transport(code);
        var auth = HttpModelErrors.Message(Api(401, "authentication_error", "invalid x-api-key"), mm);
        Check.Equal("MiniMax rejected the API key (invalid api key). Check it in Glide Settings.", auth);
        Check.True(new TurnResult { IsError = true, Text = auth }.LooksLikeAuthError);
        Check.Equal(auth, HttpModelErrors.Message(Api(null, message: "login fail", code: 1004), mm));
        (HttpModelFailure, HttpModelConfig, string)[] cases =
        [
            (Api(429, "rate_limit_error", "slow down"), mm, "rate limiting requests (429)"),
            (Api(500, "api_error"), mm, "server error (HTTP 500)"),
            (Api(null, "overloaded_error", "Overloaded"), mm, "MiniMax is overloaded right now"),
            (Api(404, "not_found_error", "model: nope"), mm, "couldn't find the model \"DeepSeek-Flash\""),
            (Api(null, message: "insufficient balance", code: 1008), mm, "can't pay for DeepSeek-Flash"),
            (T(TransportError.TimedOut), mm, "MiniMax didn't respond within 60 s"),
            (T(TransportError.Offline), mm, "You're offline"),
            (T(TransportError.CannotFindHost), mm, "Couldn't find api.minimax.io"),
            (T(TransportError.ConnectionLost), mm, "connection to MiniMax was lost"),
            (new HttpModelFailure.Truncated(), mm, "closed the connection before the reply finished"),
            (new HttpModelFailure.EmptyReply("max_tokens"), mm, "used up its 1024 output tokens"),
            (Api(404, message: "model 'qwen3.6:27b-q4_K_M' not found"), ollama, "Ollama doesn't have qwen3.6:27b-q4_K_M. Run: ollama pull qwen3.6:27b-q4_K_M"),
            (T(TransportError.CannotConnect), ollama, "Ollama isn't running. Open the Ollama app or run: ollama serve"),
            (T(TransportError.TimedOut), ollama, "Ollama didn't respond within 60 s"),
            (Api(null, message: "model runner has unexpectedly stopped"), ollama, "Ollama couldn't run qwen3.6:27b-q4_K_M. Details: model runner has unexpectedly stopped"),
            (T(TransportError.CannotConnect), ollama with { BaseUrl = new Uri("http://gpu-box.lan:11434") }, "gpu-box.lan:11434"),
        ];
        foreach (var (failure, config, expected) in cases)
        {
            var text = HttpModelErrors.Message(failure, config);
            Check.Contains(expected, text);
            Check.False(new TurnResult { IsError = true, Text = text }.LooksLikeAuthError, text);
        }
    }
}

public sealed class HttpModelSessionTests : HttpSessionTestBase
{
    [Test]
    public async Task StreamingTurnDeliversOrderedEventsAndOneResult()
    {
        Server.Enqueue(Stub.Sse(Sse.Start(321, 300) + Sse.Thinking("secret") + Sse.BlockStart + Sse.Text("click #3\n")
            + Sse.Text("done") + Sse.End(17), chunk: 5));
        Session.Send("hello", null);
        Check.True(Session.IsRunning);
        Check.Equal(0, Events.Count);
        await WaitResults(1);
        await Settle();
        Check.True(Events[0] is ModelEvent.Initialized { Model: "DeepSeek-Flash", SessionId.Length: > 0 });
        Check.Seq([new ModelEvent.MessageStart(), new ModelEvent.TextDelta("click #3\n"), new ModelEvent.TextDelta("done"),
            new ModelEvent.MessageStop(), new ModelEvent.Assistant("click #3\ndone", false)], TurnEvents.Take(5));
        var r = Results.Single();
        Check.True(r is { IsError: false, Subtype: "success", Text: "click #3\ndone", InputTokens: 321, OutputTokens: 17, CacheReadTokens: 300 });
        Check.NotNull(r.DurationMs?.ToString());
    }

    [Test]
    public async Task RequestHeadersAndBody()
    {
        await Turn("open safari", Jpeg1);
        var r = Server.Chats[0];
        Check.Equal("https://api.minimax.io/anthropic/v1/messages", r.Url.AbsoluteUri);
        Check.Equal(Key, r.Header("x-api-key"));
        Check.Equal("2023-06-01", r.Header("anthropic-version"));
        Check.Equal("application/json", r.Header("content-type"));
        Check.Null(r.Header("authorization"));
        var j = r.Json;
        Check.True((int)j["max_tokens"]! == 1024 && (bool)j["stream"]! && (string)j["system"]! == "SYSTEM PROMPT");
        Check.Equal("disabled", (string?)j["thinking"]!["type"]);
        Check.NotContains("cache_control", r.Body);
        var content = r.Messages.Single()!["content"]!.AsArray();
        Check.Equal("image", (string?)content[0]!["type"]);
        Check.Equal(Convert.ToBase64String(Jpeg1), (string?)content[0]!["source"]!["data"]);
        Check.Equal("open safari", (string?)content[1]!["text"]);
    }

    [Test]
    public async Task ExampleExchangeAndOnlyTheNewestImage()
    {
        Config!.ExampleUser = "EXAMPLE TASK";
        Config.ExampleReply = "look";
        Server.Enqueue(Stub.Sse(Sse.Reply("look\n")));
        await Turn("A", Jpeg1);
        await Turn("B", Jpeg2);
        var last = Server.Chats[1];
        Check.Seq(["user", "assistant", "user", "assistant", "user"], Roles(last));
        Check.Seq(["EXAMPLE TASK", "look", HttpModelHistory.OmittedScreenshotNote + "|A", "look\n", "B"], Texts(last));
        Check.NotContains(Convert.ToBase64String(Jpeg1), last.Body);
        Check.Equal(4, Session.HistorySnapshot.Count);
    }

    [Test]
    public async Task QueuedSendsRunOneAtATimeAndFailuresStillProduceAResult()
    {
        var gate = new Gate();
        Server.Enqueue(Stub.Sse(Sse.Start() + Sse.Text("first\n"), gate, Sse.End()),
            Stub.Json(500, """{"type":"error","error":{"type":"api_error","message":"Internal server error"}}"""),
            Stub.Sse(Sse.Reply("three")));
        foreach (var t in new[] { "1", "2", "3" }) Session.Send(t, null);
        await Check.Eventually(() => Deltas == "first\n");
        await Settle();
        Check.Equal(1, Server.Chats.Count);
        Check.Equal(2, Session.QueuedTurnCount);
        gate.Open();
        await WaitResults(3);
        await Settle();
        Check.Seq([false, true, false], Results.Select(r => r.IsError));
        Check.Contains("server error (HTTP 500)", Results[1].Text);
        Check.Equal("three", Results[2].Text);
        Check.Seq(["1", "first\n", "2|3"], Texts(Server.Chats[2]));
    }

    [Test]
    public async Task InterruptMidStreamKeepsThePartialText()
    {
        var gate = new Gate();
        Server.Enqueue(Stub.Sse(Sse.Start() + Sse.Text("click #1\n") + Sse.Text("cli"), gate, Sse.Text("ck #2\n") + Sse.End()));
        Session.Send("A", null);
        await Check.Eventually(() => Deltas == "click #1\ncli");
        int before = Events.Count;
        Session.Interrupt();
        Check.Equal(before, Events.Count);
        Check.False(Session.HasActiveTurn);
        await WaitResults(1);
        Check.Equal(before + 2, Events.Count);
        Check.True(Events[before] is ModelEvent.MessageStop);
        Check.True(Results[0] is { IsError: false, Subtype: "interrupted", TerminalReason: "interrupted", Text: "click #1\ncli" });
        gate.Open();
        await Settle(80);
        Check.Equal(before + 2, Events.Count);
        await Turn("B");
        Check.Seq(["A", "click #1\ncli", "B"], Texts(Server.Chats[1]));
    }

    [Test]
    public async Task InterruptBeforeOutputMergesAndIdleInterruptIsSilent()
    {
        Session.Interrupt();
        await Settle();
        Check.Equal(0, Events.Count);
        Server.Enqueue(new Stub { Steps = [new Gate()] });
        Session.Send("A", Jpeg1);
        await Check.Eventually(() => Server.Chats.Count == 1);
        Session.Interrupt();
        await WaitResults(1);
        Check.Equal(1, TurnEvents.Count);
        await Turn("B", Jpeg2);
        Check.Seq([HttpModelHistory.OmittedScreenshotNote + "|A|B"], Texts(Server.Chats[1]));
    }

    [Test]
    public async Task ErrorStatusesAndStreamFailures()
    {
        Check.Equal("MiniMax rejected the API key (invalid api key). Check it in Glide Settings.",
            await FailingTurn(Stub.Json(401, $$$"""{"type":"error","error":{"type":"authentication_error","message":"{{{Key}}}"}}""")));
        Check.Equal("MiniMax is rate limiting requests (429). Wait a moment, then try again. Details: Too many requests",
            await FailingTurn(Stub.Json(429, """{"type":"error","error":{"type":"rate_limit_error","message":"Too many requests"}}""")));
        Check.Equal("MiniMax had a server error (HTTP 502). Try again in a moment.",
            await FailingTurn(Stub.Json(502, "<html><body>Bad gateway</body></html>")));
        Check.Equal("MiniMax didn't respond within 60 s. Check your internet connection and try again.", await FailingTurn(Stub.TimedOut()));
        Check.Equal("The connection to MiniMax was lost. Try again.", await FailingTurn(Stub.Lost(Sse.Start())));
        Check.Equal("MiniMax closed the connection before the reply finished. Try again.", await FailingTurn(Stub.Sse(Sse.Start())));
        Check.Equal("MiniMax rejected the API key (invalid api key). Check it in Glide Settings.",
            await FailingTurn(Stub.Json(200, """{"base_resp":{"status_code":1004,"status_msg":"login fail"}}""")));
        Check.Equal("DeepSeek-Flash used up its 1024 output tokens without replying. Try again.",
            await FailingTurn(Stub.Sse(Sse.Start() + Sse.Thinking("only") + Sse.End(reason: "max_tokens"))));
    }

    [Test]
    public async Task IdleTimeoutFailsAStalledStream()
    {
        Config!.RequestTimeout = TimeSpan.FromMilliseconds(150);
        Check.Contains("didn't respond within", await FailingTurn(new Stub { Steps = [new Gate()] }));
    }

    [Test]
    public async Task InStreamErrorKeepsPartialText()
    {
        Check.Equal("MiniMax is overloaded right now. Try again in a moment.",
            await FailingTurn(Stub.Sse(Sse.Start() + Sse.Text("click #1\n") + Sse.Error("overloaded_error", "Overloaded"))));
        Check.False(TurnEvents.Any(e => e is ModelEvent.MessageStop));
        Check.Seq([HttpChatMessage.User(new HttpBlock.Text("go")), HttpChatMessage.Assistant("click #1\n")], Session.HistorySnapshot);
    }

    [Test]
    public async Task NonStreamingJsonReplyIsAccepted()
    {
        Server.Enqueue(Stub.Json(200, """{"stop_reason":"end_turn","content":[{"type":"thinking","thinking":"x"},{"type":"text","text":"click #2\ndone"}],"usage":{"input_tokens":50,"output_tokens":6}}"""));
        var r = await Turn();
        Check.True(r is { IsError: false, Text: "click #2\ndone", InputTokens: 50 });
        Check.Equal("click #2\ndone", Deltas);
    }

    [Test]
    public async Task RejectedThinkingSettingIsRetriedAndRemembered()
    {
        Server.Enqueue(Stub.Json(400, """{"type":"error","error":{"type":"invalid_request_error","message":"thinking.type: 'disabled' is not supported"}}"""));
        Check.False((await Turn("1")).IsError);
        await Turn("2");
        Check.Seq([true, false, false], Server.Chats.Select(c => c.Json["thinking"] is not null));
    }

    [Test]
    public async Task PromptCachingMarksSystemAndLastUserBlock()
    {
        Config = ModelPreset.Anthropic.MakeConfig(apiKey: Key, systemPrompt: "SYS");
        await Turn("A");
        await Turn("B", Jpeg1);
        var r = Server.Chats[1];
        Check.Equal("https://api.anthropic.com/v1/messages", r.Url.AbsoluteUri);
        Check.Equal("ephemeral", (string?)r.Json["system"]![0]!["cache_control"]!["type"]);
        Check.Equal("ephemeral", (string?)r.Messages[2]!["content"]![1]!["cache_control"]!["type"]);
        Check.Equal(2, r.Body.Split("cache_control").Length - 1);
    }

    [Test]
    public async Task HistoryIsCappedAndBudgetStopsKeepingScreens()
    {
        Session.HistoryTurnLimit = 3;
        Session.HistoryTrimTarget = 2;
        for (int i = 1; i <= 4; i++)
        {
            Server.Enqueue(Stub.Sse(Sse.Reply($"r{i}")));
            await Turn($"u{i}");
        }
        Check.Equal(5, Server.Chats[2].Messages.Count);
        Check.Seq(["u3", "r3", "u4"], Texts(Server.Chats[3]));
        Check.True(((IModelSession)Session).KeepsEarlierScreens);
        Config!.HistoryTokenBudget = 20;
        Check.False(((IModelSession)Session).KeepsEarlierScreens);
    }

    [Test]
    public async Task RestartAndShutdownDropTurnsSilently()
    {
        var gate = new Gate();
        Server.Enqueue(Stub.Sse(Sse.Start() + Sse.Text("x"), gate, Sse.End()));
        Session.Send("A", null);
        Session.Send("A2", null);
        await Check.Eventually(() => Deltas == "x");
        Session.Restart();
        Check.True(Session.IsRunning && Session.HistorySnapshot.Count == 0 && Session.QueuedTurnCount == 0);
        await Settle();
        Check.Equal(0, Results.Count);
        Check.True(Events[^1] is ModelEvent.Initialized);
        await Turn("C");
        Check.Seq(["C"], Texts(Server.Chats[^1]));
        Session.Shutdown();
        Check.False(Session.IsRunning);
        await Turn("B");
        Check.True(Session.IsRunning);
        Check.Seq(["B"], Texts(Server.Chats[^1]));
    }

    [Test]
    public async Task StartValidatesTheConfiguration()
    {
        Config = ModelPreset.MiniMax.MakeConfig();
        var e = Check.Throws<ModelSessionException>(Session.Start);
        Check.Equal("Add your MiniMax API key in Glide Settings.", e.Message);
        Check.Equal(ModelSessionErrorKind.Configuration, e.Kind);
        Check.Throws<ModelSessionException>(() => Session.Send("x", null));
        Config = null;
        Check.Equal(new HttpModelSessionError.NotConfigured().Message, Check.Throws<ModelSessionException>(Session.Start).Message);
        Check.Throws<ModelSessionException>(Session.Restart);
        await Settle();
        Check.True(Server.Requests.Count == 0 && Events.Count == 0 && !Session.IsRunning);
    }

    [Test]
    public async Task KeyRemovedMidConversationFailsTheTurn()
    {
        Session.Start();
        Config!.ApiKey = "";
        var r = await Turn("x");
        Check.True(r is { IsError: true, Text: "Add your MiniMax API key in Glide Settings." });
        Check.Equal(0, Server.Chats.Count);
    }

    [Test]
    public async Task StartReportsInitAndWarmsUpOnce()
    {
        Session.Start();
        Check.Equal(0, Events.Count);
        await Check.Eventually(() => Events.Count == 1 && Server.Requests.Count == 1);
        var warm = Server.Requests[0];
        Check.True(warm.Method == "HEAD" && warm.Url.AbsoluteUri == "https://api.minimax.io/anthropic/v1/messages");
        Check.Null(warm.Header("x-api-key"));
        Session.WarmUp();
        Session.Start();
        await Settle(80);
        Check.Equal(1, Server.Requests.Count);
        Check.Equal(1, Events.Count);
        Session.WarmUpInterval = TimeSpan.Zero;
        Session.WarmUp();
        await Check.Eventually(() => Server.Requests.Count == 2);
        Check.Equal(0, Server.Chats.Count);
    }

    [Test]
    public async Task OllamaStreamingRequestAndWarmUp()
    {
        Config = ModelPreset.Ollama.MakeConfig(systemPrompt: "SYS");
        Server.Enqueue(Stub.Ndjson(Ndjson.Chunk("", "hmm") + Ndjson.Chunk("click ") + Ndjson.Chunk("#3\n") + Ndjson.Done(), chunk: 7));
        var r = await Turn("look", Jpeg1);
        Check.True(r is { IsError: false, Text: "click #3\n", InputTokens: 200, OutputTokens: 12 });
        Check.True(TurnEvents[0] is ModelEvent.MessageStart);
        var chat = Server.Chats[0];
        Check.Equal("http://localhost:11434/api/chat", chat.Url.AbsoluteUri);
        var j = chat.Json;
        Check.True((string)j["keep_alive"]! == "30m" && !(bool)j["think"]! && (int)j["options"]!["num_ctx"]! == 16384 && (int)j["options"]!["num_predict"]! == 1024);
        Check.Equal(Convert.ToBase64String(Jpeg1), (string?)chat.Messages[1]!["images"]![0]);
        await Check.Eventually(() => Server.Requests.Any(q => q.Url.AbsolutePath == "/api/generate"));
        var load = Server.Requests.First(q => q.Url.AbsolutePath == "/api/generate");
        Check.True(load.Method == "POST" && load.Json["prompt"] is null && (string)load.Json["model"]! == Config.Model);
    }

    [Test]
    public async Task OllamaErrors()
    {
        Config = ModelPreset.Ollama.MakeConfig(systemPrompt: "SYS");
        Check.Equal("Ollama doesn't have qwen3.6:27b-q4_K_M. Run: ollama pull qwen3.6:27b-q4_K_M",
            await FailingTurn(Stub.Json(404, """{"error":"model 'qwen3.6:27b-q4_K_M' not found"}""")));
        Check.Equal("Ollama isn't running. Open the Ollama app or run: ollama serve", await FailingTurn(Stub.Refused()));
        Check.Equal("Ollama couldn't run qwen3.6:27b-q4_K_M. Details: model runner has unexpectedly stopped",
            await FailingTurn(Stub.Ndjson(Ndjson.Chunk("click #1\n") + """{"error":"model runner has unexpectedly stopped"}""" + "\n")));
    }

    [Test]
    public async Task TestConnectionAndOllamaModels()
    {
        Server.Enqueue(Stub.Sse(Sse.Reply("ready")));
        var ok = await HttpModelSession.TestConnection(Config!, Server);
        Check.True(ok.Ok && ok.FirstTokenMs is not null && ok.TotalMs is not null, ok.Message);
        Check.True(ok.Message.StartsWith("Connected to MiniMax (DeepSeek-Flash). First token in "), ok.Message);
        Check.Equal(64, (int)Server.Chats[0].Json["max_tokens"]!);
        Server.Enqueue(Stub.Json(401, """{"type":"error","error":{"type":"authentication_error","message":"invalid"}}"""));
        Check.Equal("MiniMax rejected the API key (invalid api key). Check it in Glide Settings.",
            (await HttpModelSession.TestConnection(Config!, Server)).Message);
        Check.Equal("Add your MiniMax API key in Glide Settings.",
            (await HttpModelSession.TestConnection(Config! with { ApiKey = "" }, Server)).Message);
        Check.Equal(2, Server.Chats.Count);
        Server.Tags = """{"models":[{"name":"qwen3.6:27b"},{"model":"llama4:8b"}]}""";
        Check.Seq(["qwen3.6:27b", "llama4:8b"], await HttpModelSession.OllamaModels(new Uri("http://localhost:11434/v1/"), Server));
        Check.Equal("http://localhost:11434/api/tags", Server.Requests[^1].Url.AbsoluteUri);
        Server.Everything = Stub.Refused();
        Check.Equal(0, (await HttpModelSession.OllamaModels(new Uri("http://localhost:11434"), Server)).Count);
    }

    [Test]
    public async Task KeyNeverReachesLogsOrErrors()
    {
        var logged = new List<string>();
        var sink = Log.Sink;
        Log.Sink = (_, m) => { lock (logged) logged.Add(m); };
        try
        {
            await FailingTurn(Stub.Json(400, $$$"""{"error":{"message":"echo {{{Key}}}","type":"{{{Key}}}"}}"""));
            Config!.ApiKey = Key + "\nX: y";
            Check.Contains("couldn't build the request", await FailingTurn(Stub.Sse("")));
        }
        finally { Log.Sink = sink; }
        lock (logged) Check.True(logged.Count > 0 && !logged.Any(m => m.Contains("0123456789")));
    }
}
