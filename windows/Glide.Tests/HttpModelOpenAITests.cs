using System.Text;
using System.Text.Json.Nodes;
using Glide.Core;

namespace Glide.Tests;

public sealed class HttpModelOpenAIConfigTests
{
    private const string Key = "sk-test-KEY-0123456789abcdef";
    private static HttpChatMessage U(string text) => HttpChatMessage.User(new HttpBlock.Text(text));
    private static HttpModelRequest Request(HttpModelConfig c, params HttpChatMessage[] m) =>
        HttpModelWire.ChatRequest(new(c, m.Length > 0 ? m : [U("hi")]));
    private static JsonNode Body(HttpModelRequest r) => JsonNode.Parse(Encoding.UTF8.GetString(r.Body!))!;
    private static string? H(HttpModelRequest r, string name) => r.Headers.GetValueOrDefault(name);

    [Test]
    public void EveryPresetBuildsTheExpectedEndpointAndAuth()
    {
        var expected = new Dictionary<string, (string Url, bool XKey, bool Bearer)>
        {
            ["minimax"] = ("https://api.minimax.io/anthropic/v1/messages", true, false),
            ["deepseek"] = ("https://api.deepseek.com/anthropic/v1/messages", true, false),
            ["kimi"] = ("https://api.moonshot.ai/anthropic/v1/messages", false, true),
            ["openrouter"] = ("https://openrouter.ai/api/v1/messages", false, true),
            ["openai"] = ("https://api.openai.com/v1/chat/completions", false, true),
            ["gemini"] = ("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions", false, true),
            ["groq"] = ("https://api.groq.com/openai/v1/chat/completions", false, true),
            ["anthropic"] = ("https://api.anthropic.com/v1/messages", true, false),
            ["ollama"] = ("http://localhost:11434/api/chat", false, false),
            ["lmstudio"] = ("http://localhost:1234/v1/chat/completions", false, true),
            ["custom"] = ("https://api.example.com/anthropic/v1/messages", true, true),
            ["custom-openai"] = ("https://api.example.com/v1/chat/completions", false, true),
        };
        var presets = ModelPreset.All.Where(p => p.Backend != ModelBackend.OpenCode).ToList();
        Check.True(presets.Select(p => p.Id).ToHashSet().SetEquals(expected.Keys));
        foreach (var p in presets)
        {
            var model = p.DefaultModel.Length == 0 ? "test-model" : p.DefaultModel;
            var config = p.MakeConfig(model, Key, "S");
            Check.Null(config.ValidationError());
            Check.Equal(p, ModelPreset.Preset(p.Id)!);
            Check.True(p.SetupNote.Length > 0 && (p.Models.Count == 0 || p.Models.Contains(p.DefaultModel)), p.Id);
            if (p.NeedsApiKey && !p.AllowsCustomBaseUrl) Check.NotNull(p.KeyHelpUrl);
            var (url, xKey, bearer) = expected[p.Id];
            var r = Request(config);
            Check.Equal(url, r.Url.AbsoluteUri);
            Check.Equal(HttpMethod.Post, r.Method);
            Check.Equal(xKey ? Key : null, H(r, "x-api-key"), p.Id);
            Check.Equal(bearer ? $"Bearer {Key}" : null, H(r, "Authorization"), p.Id);
            Check.Equal(model, (string?)Body(r)["model"]);
            Check.NotNull(HttpModelWire.WarmUpRequest(config));
        }
    }

    [Test]
    public void AuthHeaderRules()
    {
        foreach (var style in Enum.GetValues<ApiKeyHeader>())
        {
            var c = ModelPreset.Anthropic.MakeConfig(apiKey: Key);
            c.ApiKeyHeader = style;
            c.ExtraHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer smuggled", ["X-Title"] = "Wlide" };
            var r = Request(c);
            Check.True(H(r, "Authorization") is null && H(r, "x-api-key") == Key && H(r, "X-Title") == "Wlide");
        }
        var openAiStyle = new HttpModelConfig(ModelBackend.OpenAI, new Uri("https://api.anthropic.com/v1/"), "claude-haiku-5-5", Key);
        Check.Null(H(Request(openAiStyle), "Authorization"));
        var list = HttpModelWire.ModelsRequest(ModelPreset.Anthropic.MakeConfig(apiKey: Key), null);
        Check.True(H(list, "Authorization") is null && H(list, "x-api-key") == Key);

        var gateway = new Uri("https://gw.example.org/anthropic");
        foreach (var (style, x, bearer) in new[] { (ApiKeyHeader.XApiKey, Key, null), (ApiKeyHeader.Bearer, null, $"Bearer {Key}"), (ApiKeyHeader.Both, Key, $"Bearer {Key}") })
        {
            var r = Request(new HttpModelConfig(ModelBackend.AnthropicApi, gateway, "m", $"  {Key}\n", apiKeyHeader: style));
            Check.Equal(x, H(r, "x-api-key"));
            Check.Equal(bearer, H(r, "Authorization"));
        }
        Check.Equal(ApiKeyHeader.Both, HttpModelConfig.DefaultApiKeyHeader(gateway));
        var keyless = Request(ModelPreset.LMStudio.MakeConfig("qwen"));
        Check.True(H(keyless, "Authorization") is null && H(keyless, "x-api-key") is null);

        var router = ModelPreset.OpenRouter.MakeConfig(apiKey: Key);
        router.ExtraHeaders = new Dictionary<string, string>(router.ExtraHeaders) { ["Authorization"] = "Bearer other", ["content-type"] = "text/plain", ["X-Custom"] = "1" };
        var q = Request(router);
        Check.True(H(q, "Authorization") == $"Bearer {Key}" && H(q, "content-type") == "application/json" && H(q, "X-Custom") == "1"
            && H(q, "HTTP-Referer") == "https://github.com/kendrekaran/glide" && H(q, "x-api-key") is null);
        router.ExtraHeaders = new Dictionary<string, string> { ["X-Secret"] = "header-secret-value" };
        Check.NotContains("header-secret-value", router.ToString());
    }

    [Test]
    public void EndpointNormalization()
    {
        static string C(string s) => HttpModelWire.OpenAIChatUrl(new Uri(s)).AbsoluteUri;
        Check.Equal("https://api.openai.com/v1/chat/completions", C("https://api.openai.com/v1/"));
        Check.Equal("https://api.openai.com/v1/chat/completions", C("https://api.openai.com/v1/chat/completions/"));
        Check.Equal("http://localhost:1234/v1/chat/completions", C("http://localhost:1234"));
        static string M(string s) => HttpModelWire.OpenAIModelsUrl(new Uri(s)).AbsoluteUri;
        Check.Equal("https://api.openai.com/v1/models", M("https://api.openai.com/v1/chat/completions"));
        Check.Equal("http://127.0.0.1:1234/v1/models", M("http://127.0.0.1:1234/"));
        static string N(string s) => HttpModelWire.AnthropicModelsUrl(new Uri(s)).AbsoluteUri;
        Check.Equal("https://api.anthropic.com/v1/models", N("https://api.anthropic.com"));
        Check.Equal("https://gw.example.org/v1/models", N("https://gw.example.org/v1/messages"));
    }

    [Test]
    public void BodyPerProvider()
    {
        HttpChatMessage[] m = [U("A"), HttpChatMessage.Assistant("look\n"), U("B")];
        var openai = Body(Request(ModelPreset.OpenAI.MakeConfig(apiKey: Key, systemPrompt: "SYS"), m));
        Check.Equal(HttpModelRequestPlan.ReasoningOutputTokens, (int)openai["max_completion_tokens"]!);
        Check.True(openai["max_tokens"] is null && openai["temperature"] is null && openai["thinking"] is null);
        Check.True((bool)openai["stream_options"]!["include_usage"]!);
        Check.Equal("low", (string?)openai["reasoning_effort"]);
        Check.Seq(["SYS", "A", "look\n", "B"], openai["messages"]!.AsArray().Select(x => (string)x!["content"]!));
        var groq = Body(Request(ModelPreset.Groq.MakeConfig(apiKey: Key), m));
        Check.True(groq["max_tokens"] is not null && groq["max_completion_tokens"] is null && groq["stream_options"] is null);
        Check.Equal("low", (string?)Body(Request(ModelPreset.Gemini.MakeConfig(apiKey: Key), m))["reasoning_effort"]);
        var local = ModelPreset.LMStudio.MakeConfig("qwen3-8b");
        local.Temperature = 0.3;
        var lm = Body(Request(local, m));
        Check.True(lm["reasoning_effort"] is null && (double)lm["temperature"]! == 0.3);
        local.Temperature = double.PositiveInfinity;
        Check.Null(Body(Request(local, m))["temperature"]);
    }

    [Test]
    public void ImagePartsAndTextOnlyModels()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0x09];
        var message = HttpChatMessage.User(new HttpBlock.Jpeg(jpeg), new HttpBlock.Text("open safari"));
        var parts = Body(Request(ModelPreset.OpenAI.MakeConfig(apiKey: Key, systemPrompt: "SYS"), message))["messages"]![1]!["content"]!.AsArray();
        Check.Equal("data:image/jpeg;base64," + Convert.ToBase64String(jpeg), (string?)parts[0]!["image_url"]!["url"]);
        Check.Equal("open safari", (string?)parts[1]!["text"]);
        var groq = ModelPreset.Groq.MakeConfig(apiKey: Key, systemPrompt: "SYS");
        Check.False(groq.SendsImages);
        Check.False(ModelPreset.Groq.MakeConfig("OpenAI/GPT-OSS-20B", Key).SendsImages);
        Check.False(ModelPreset.DeepSeek.MakeConfig(apiKey: Key).SendsImages);
        Check.True(ModelPreset.Groq.MakeConfig("meta-models/muse-spark-open", Key).SendsImages);
        Check.Equal(HttpModelHistory.ImageUnsupportedNote + "\n\nopen safari", (string?)Body(Request(groq, message))["messages"]![1]!["content"]);
        var deepseek = Encoding.UTF8.GetString(Request(ModelPreset.DeepSeek.MakeConfig(apiKey: Key), message).Body!);
        Check.NotContains("\"image\"", deepseek);
        Check.Contains("can't see images", deepseek);
        var ollama = ModelPreset.Ollama.MakeConfig(systemPrompt: "S") with { SendsImages = false };
        Check.Null(Body(Request(ollama, message))["messages"]![1]!["images"]);
    }

    [Test]
    public void PresetLookupFlagsAndProviderNames()
    {
        static string P(string url, ModelBackend b) => ModelPreset.Preset(new Uri(url), b).Id;
        Check.Equal("groq", P("https://api.groq.com/openai/v1/", ModelBackend.OpenAI));
        Check.Equal("lmstudio", P("http://127.0.0.1:1234/v1", ModelBackend.OpenAI));
        Check.Equal("custom-openai", P("http://localhost:8000/v1", ModelBackend.OpenAI));
        Check.Equal("custom", P("https://api.moonshot.cn/anthropic", ModelBackend.AnthropicApi));
        Check.Equal("openrouter", P("https://openrouter.ai/api", ModelBackend.AnthropicApi));
        Check.Equal("openai", P("https://api.openai.com./v1", ModelBackend.OpenAI));
        Check.Equal("ollama", P("http://gpu-box.lan:11434", ModelBackend.Ollama));
        Check.Seq(["ollama", "lmstudio", "custom", "custom-openai"], ModelPreset.All.Where(p => p.AllowsCustomBaseUrl).Select(p => p.Id));
        Check.Seq(["ollama", "lmstudio"], ModelPreset.All.Where(p => p.IsLocal).Select(p => p.Id));
        Check.Seq(["opencode", "ollama", "lmstudio", "custom-openai"], ModelPreset.All.Where(p => !p.NeedsApiKey).Select(p => p.Id));
        Check.Seq(["openai", "gemini", "groq"], ModelPreset.All.Where(p => p.ReasoningEffort is not null).Select(p => p.Id));
        Check.Equal(ApiKeyHeader.Bearer, ModelPreset.Kimi.ApiKeyHeader);
        Check.Equal("https://api.moonshot.ai/v1/models", ModelPreset.Kimi.ModelsUrl!.AbsoluteUri);
        Check.Equal("lm-token", ModelPreset.LMStudio.MakeConfig("m", "lm-token").ApiKey);
        Check.True(ModelPreset.LMStudio.MakeConfig("m").EffectiveHistoryTokenBudget < 16_384);
        foreach (var (url, b, name) in new[]
        {
            ("https://api.deepseek.com/anthropic", ModelBackend.AnthropicApi, "DeepSeek"), ("https://api.moonshot.cn/anthropic", ModelBackend.AnthropicApi, "Kimi"),
            ("https://generativelanguage.googleapis.com/v1beta/openai", ModelBackend.OpenAI, "Google Gemini"),
            ("http://localhost:1234/v1", ModelBackend.OpenAI, "LM Studio"), ("http://127.0.0.1:11434/v1", ModelBackend.OpenAI, "Ollama"),
            ("https://api.together.xyz/v1", ModelBackend.OpenAI, "api.together.xyz"),
        }) Check.Equal(name, new HttpModelConfig(b, new Uri(url), "m").ProviderName);
    }

    [Test]
    public void ValidationForOpenAICompatibleBackends()
    {
        static HttpModelSessionError Missing(string p) => new HttpModelSessionError.MissingApiKey(p);
        Check.Equal(Missing("OpenAI"), ModelPreset.OpenAI.MakeConfig().ValidationError()!);
        Check.Equal(Missing("Google Gemini"), ModelPreset.Gemini.MakeConfig(apiKey: " ").ValidationError()!);
        Check.Null(ModelPreset.LMStudio.MakeConfig("qwen3-8b").ValidationError());
        Check.Equal(new HttpModelSessionError.MissingModel("LM Studio"), ModelPreset.LMStudio.MakeConfig().ValidationError()!);
        foreach (var host in new[] { "http://192.168.1.20:8000/v1", "http://10.0.0.5:8000", "http://gpu-box.local:8000/v1", "http://172.20.1.1/v1" })
            Check.Null(ModelPreset.CustomOpenAI.MakeConfig("m", baseUrl: new Uri(host)).ValidationError());
        Check.Equal(Missing("172.40.1.1"), ModelPreset.CustomOpenAI.MakeConfig("m", baseUrl: new Uri("http://172.40.1.1/v1")).ValidationError()!);
    }

    [Test]
    public void Decoder()
    {
        var splitter = new HttpLineSplitter();
        var parser = new SseParser();
        var events = new List<HttpStreamEvent>();
        foreach (var line in splitter.Push(Encoding.UTF8.GetBytes(Oai.Role + Oai.Reasoning("secret") + Oai.Text("click #3\n") + Oai.Finish() + Oai.Usage(321, 17, 300) + Oai.Done)))
            if (parser.Feed(line) is { } m) events.AddRange(OpenAIStreamDecoder.Decode(m));
        Check.Seq(["click #3\n"], events.OfType<HttpStreamEvent.Text>().Select(t => t.Value));
        Check.True(events[0] is HttpStreamEvent.Started && events[^1] is HttpStreamEvent.Finished);
        Check.True(events.Contains(new HttpStreamEvent.StopReason("end_turn")) && events.Contains(new HttpStreamEvent.Usage(new(321, 17, 300))));

        static List<HttpStreamEvent> D(string json) => OpenAIStreamDecoder.Decode(new(null, json));
        HttpStreamEvent started = new HttpStreamEvent.Started();
        Check.Seq([new HttpStreamEvent.Finished()], D(" [DONE] "));
        Check.Equal(0, D(": not json").Count);
        Check.Seq([started, new HttpStreamEvent.StopReason("max_tokens")], D("""{"choices":[{"index":0,"delta":{"content":null},"finish_reason":"length"}]}"""));
        Check.Seq([started, new HttpStreamEvent.StopReason("refusal")], D("""{"choices":[{"delta":{},"finish_reason":"content_filter"}]}"""));
        Check.Seq([started, new HttpStreamEvent.Text("ab")], D("""{"choices":[{"delta":{"content":[{"type":"text","text":"a"},{"type":"text","text":"b"}]}}],"error":null}"""));
        Check.Seq([started, new HttpStreamEvent.Usage(new(5, 2, 4))], D("""{"choices":[],"usage":{"prompt_tokens":5,"completion_tokens":2,"prompt_cache_hit_tokens":4}}"""));
        var e = Check.Throws<HttpModelException>(() => D("""{"error":{"message":"Upstream overloaded","code":502}}"""));
        Check.Equal(new HttpModelFailure.Api(null, null, "Upstream overloaded", 502), e.Failure);
    }

    [Test]
    public void OpenAIAndGeminiErrorMessages()
    {
        var openai = ModelPreset.OpenAI.MakeConfig(apiKey: Key);
        var gemini = ModelPreset.Gemini.MakeConfig(apiKey: Key);
        var router = ModelPreset.OpenRouter.MakeConfig(apiKey: Key);
        static string M(int status, string body, HttpModelConfig c) => HttpModelErrors.Message(HttpModelErrors.Failure(status, body), c);
        Check.Equal("OpenAI rejected the API key (invalid api key). Check it in Wlide Settings.",
            M(401, $$$"""{"error":{"message":"Incorrect API key provided: {{{Key}}}.","type":"invalid_request_error","code":"invalid_api_key"}}""", openai));
        Check.Equal("Google Gemini rejected the API key (invalid api key). Check it in Wlide Settings.",
            M(400, """[{"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT"}}]""", gemini));
        foreach (var (status, body, config, expected) in new[]
        {
            (404, """{"error":{"message":"does not exist","type":"invalid_request_error","code":"model_not_found"}}""", openai, "OpenAI couldn't find the model \"gpt-5.4-mini\" (404)"),
            (429, """{"error":{"message":"Rate limit","type":"requests","code":"rate_limit_exceeded"}}""", openai, "OpenAI is rate limiting requests (429)"),
            (429, """{"error":{"message":"quota","type":"insufficient_quota","code":"insufficient_quota"}}""", openai, "can't pay for gpt-5.4-mini"),
            (503, """[{"error":{"code":503,"message":"overloaded","status":"UNAVAILABLE"}}]""", gemini, "Google Gemini is temporarily unavailable (503)"),
            (402, """{"error":{"code":402,"message":"Insufficient credits"}}""", router, "OpenRouter says the account can't pay"),
            (403, """{"error":{"code":403,"message":"PERMISSION_DENIED","status":"PERMISSION_DENIED"}}""", gemini, "Google Gemini rejected the API key"),
        }) Check.Contains(expected, M(status, body, config));
        Check.Contains("OpenRouter had a server error (HTTP 502)", HttpModelErrors.Message(new HttpModelFailure.Api(null, null, "Upstream", 502), router));
        Check.Equal("Couldn't connect to LM Studio at localhost:1234. Start its local server (in LM Studio: Developer tab, Start Server) and check the base URL in Wlide Settings.",
            HttpModelErrors.TransportMessage(TransportError.CannotConnect, ModelPreset.LMStudio.MakeConfig("m")));
    }

    [Test]
    public void RejectedFeatureDetection()
    {
        HttpChatMessage[] image = [HttpChatMessage.User(new HttpBlock.Jpeg([0xFF, 0xD8]), new HttpBlock.Text("x"))];
        var openai = new HttpModelRequestPlan(ModelPreset.OpenAI.MakeConfig(apiKey: Key), image);
        static HttpModelFeature? R(int status, string message, HttpModelRequestPlan plan) =>
            new HttpModelFailure.Api(status, "invalid_request_error", message, null).RejectedFeature(plan);
        Check.Equal(HttpModelFeature.ReasoningEffort, R(400, "Unrecognized request argument supplied: reasoning_effort", openai));
        Check.Equal(HttpModelFeature.Images, R(400, "Invalid content type. image_url is only supported by certain models.", openai));
        Check.Equal(HttpModelFeature.Images, R(422, "This model does not support vision", openai));
        Check.Equal(HttpModelFeature.Images, R(404, "No endpoints found that support image input", openai));
        Check.Equal(HttpModelFeature.ReasoningEffort, R(400, "thinking is not supported", openai));
        Check.Equal(null, R(401, "image not allowed", openai));
        Check.Equal(null, R(500, "reasoning failed", openai));
        Check.Equal(null, R(400, "image_url unsupported", new(openai.Config, [U("x")])));
        Check.Equal(null, R(400, "reasoning_effort image", new(openai.Config, image, [HttpModelFeature.ReasoningEffort, HttpModelFeature.Images])));
        var kimi = new HttpModelRequestPlan(ModelPreset.Kimi.MakeConfig(apiKey: Key), image);
        Check.Equal(HttpModelFeature.ThinkingSetting, R(400, "reasoning_effort is invalid", kimi));
        Check.Equal(null, R(400, "temperature is invalid", kimi));
    }

    [Test]
    public void ModelNamesInListBodies()
    {
        Check.Seq(["gpt-5.4-mini", "gpt-5.4-nano"], HttpModelWire.ModelNames("""{"data":[{"id":"gpt-5.4-mini"},{"id":" gpt-5.4-nano "}]}""")!);
        Check.Seq(["gemini-3.8-flash"], HttpModelWire.ModelNames("""{"data":[{"id":"models/gemini-3.8-flash"}]}""")!);
        Check.Seq(["a:1", "b:2"], HttpModelWire.ModelNames("""{"models":[{"name":"a:1"},{"model":"b:2"}]}""")!);
        Check.Seq(["a", "b"], HttpModelWire.ModelNames("""["a",{"id":"b"},{"id":""},3]""")!);
        Check.Null(HttpModelWire.ModelNames("""{"error":{"message":"nope"}}"""));
        Check.Null(HttpModelWire.ModelNames("<html>"));
    }
}

public sealed class HttpModelOpenAISessionTests : HttpSessionTestBase
{
    public HttpModelOpenAISessionTests() => Config = ModelPreset.OpenAI.MakeConfig(apiKey: Key, systemPrompt: "SYSTEM PROMPT");

    [Test]
    public async Task StreamingTurnAndRequest()
    {
        Server.Enqueue(Stub.Sse(Oai.Role + Oai.Reasoning("secret") + Oai.Text("click #3\n") + Oai.Text("done") + Oai.Finish()
            + Oai.Usage(321, 17, 300) + Oai.Done, chunk: 7));
        var r = await Turn("hello", Jpeg1);
        Check.True(r is { IsError: false, Text: "click #3\ndone", InputTokens: 321, OutputTokens: 17, CacheReadTokens: 300, TerminalReason: "completed" });
        Check.Equal("click #3\ndone", Deltas);
        Check.True(TurnEvents[0] is ModelEvent.MessageStart);
        Check.Equal(1, TurnEvents.Count(e => e is ModelEvent.MessageStart));
        var q = Server.Chats[0];
        Check.Equal("https://api.openai.com/v1/chat/completions", q.Url.AbsoluteUri);
        Check.Equal($"Bearer {Key}", q.Header("authorization"));
        Check.True(q.Header("x-api-key") is null && q.Header("anthropic-version") is null);
        Check.Equal("text/event-stream", q.Header("accept"));
        Check.Seq(["system", "user"], Roles(q));
        Check.Equal("hello", TextOf(q.Messages[1]));
    }

    [Test]
    public async Task MissingDoneAndInStreamError()
    {
        Server.Enqueue(Stub.Sse(Oai.Role + Oai.Text("done") + Oai.Finish()));
        Check.True(await Turn("A") is { IsError: false, Text: "done" });
        Check.Equal("OpenAI closed the connection before the reply finished. Try again.",
            await FailingTurn(Stub.Sse(Oai.Role + Oai.Text("click #1\n"))));
        Check.Equal(HttpChatMessage.Assistant("click #1\n"), Session.HistorySnapshot[^1]);
        Check.Equal("OpenAI had a server error (HTTP 502). Try again in a moment. Details: Upstream provider error",
            await FailingTurn(Stub.Sse(Oai.Role + Oai.Text("x") + """data: {"error":{"message":"Upstream provider error","code":502}}""" + "\n\n" + Oai.Done)));
    }

    [Test]
    public async Task FinishReasonLength()
    {
        Server.Enqueue(Stub.Sse(Oai.Role + Oai.Text("click #1\nclick #") + Oai.Finish("length") + Oai.Done));
        var r = await Turn("A");
        Check.True(r is { IsError: false, TerminalReason: TurnResult.OutputLimitReason });
        Check.False(Events.Any(e => e is ModelEvent.MessageStop));
        Server.Enqueue(Stub.Sse(Oai.Role + Oai.Text("click #1\n") + Oai.Finish("length") + Oai.Done));
        Check.Equal("completed", (await Turn("B")).TerminalReason);
        Check.True(Events.Any(e => e is ModelEvent.MessageStop));
        Check.Equal($"gpt-5.4-mini used up its {HttpModelRequestPlan.ReasoningOutputTokens} output tokens without replying. Try again.",
            await FailingTurn(Stub.Sse(Oai.Role + Oai.Reasoning("long") + Oai.Finish("length") + Oai.Done)));
    }

    [Test]
    public async Task HttpErrorsAndGeminiKey()
    {
        var html = Stub.Json(502, "<html><body>Bad gateway</body></html>");
        html.Headers["Content-Type"] = "text/html";
        Check.Equal("OpenAI had a server error (HTTP 502). Try again in a moment.", await FailingTurn(html));
        Check.Equal("OpenAI rejected the request (400). Details: Invalid model",
            await FailingTurn(Stub.Json(200, """{"error":{"message":"Invalid model","type":"invalid_request_error"}}""")));
        Config = ModelPreset.Gemini.MakeConfig(apiKey: Key);
        Check.Equal("Google Gemini rejected the API key (invalid api key). Check it in Wlide Settings.",
            await FailingTurn(Stub.Json(400, """[{"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT"}}]""")));
        Check.Equal(3, Server.Chats.Count);
    }

    [Test]
    public async Task NonStreamingJsonReply()
    {
        Server.Enqueue(Stub.Json(200, """{"object":"chat.completion","choices":[{"index":0,"message":{"content":"done","reasoning_content":"hmm"},"finish_reason":"stop"}],"usage":{"prompt_tokens":9,"completion_tokens":1}}"""));
        var r = await Turn("A");
        Check.True(r is { IsError: false, Text: "done", InputTokens: 9 });
        Check.True(TurnEvents[0] is ModelEvent.MessageStart);
    }

    [Test]
    public async Task TextOnlyModelGetsANote()
    {
        Config = ModelPreset.Groq.MakeConfig(apiKey: Key, systemPrompt: "S");
        await Turn("A", Jpeg1);
        await Turn("B", Jpeg2);
        foreach (var q in Server.Chats) Check.NotContains("image_url", q.Body);
        Check.Equal(HttpModelHistory.ImageUnsupportedNote + "\n\nB", TextOf(Server.Chats[1].Messages[^1]));
        Check.Equal(HttpChatMessage.User(new HttpBlock.Text(HttpModelHistory.ImageUnsupportedNote), new HttpBlock.Text("A")), Session.HistorySnapshot[0]);
    }

    [Test]
    public async Task ImageRejectionIsRetriedAndRemembered()
    {
        Server.Enqueue(Stub.Json(400, """{"error":{"message":"Invalid content type. image_url is only supported by certain models.","type":"invalid_request_error","code":null}}"""));
        Check.False((await Turn("A", Jpeg1)).IsError);
        Check.Equal(HttpChatMessage.User(new HttpBlock.Text(HttpModelHistory.ImageUnsupportedNote), new HttpBlock.Text("A")), Session.HistorySnapshot[0]);
        await Turn("B", Jpeg2);
        Check.Seq([true, false, false], Server.Chats.Select(q => q.Body.Contains("image_url")));
    }

    [Test]
    public async Task ImageRejectionOnTheAnthropicPath()
    {
        Config = ModelPreset.OpenRouter.MakeConfig("moonshotai/kimi-k3", Key, "S");
        Server.Enqueue(Stub.Json(404, """{"error":{"code":404,"message":"No endpoints found that support image input"}}"""));
        Check.False((await Turn("A", Jpeg1)).IsError);
        Check.Seq([true, false], Server.Chats.Select(q => q.Body.Contains("\"image\"")));
        var q = Server.Chats[1];
        Check.True(q.Header("authorization") == $"Bearer {Key}" && q.Header("x-api-key") is null && q.Header("X-Title") == "Wlide");
    }

    [Test]
    public async Task ReasoningEffortRejectionIsDroppedAndRemembered()
    {
        Config = ModelPreset.Groq.MakeConfig("meta-models/muse-spark-open", Key, "S");
        Server.Enqueue(Stub.Json(400, """{"error":{"message":"`reasoning_effort` is not supported with this model","type":"invalid_request_error"}}"""));
        await Turn("1", Jpeg1);
        Check.Contains("image_url", Server.Chats[1].Body);
        await Turn("2");
        Check.Seq(["low", null, null], Server.Chats.Select(q => (string?)q.Json["reasoning_effort"]));
    }

    [Test]
    public async Task TestConnectionForEveryBackend()
    {
        var ok = await HttpModelSession.TestConnection(Config!, Server);
        Check.True(ok.Ok && ok.Message.StartsWith("Connected to OpenAI (gpt-5.4-mini). First token in "), ok.Message);
        Check.Equal(HttpModelRequestPlan.ReasoningOutputTokens, (int)Server.Chats[^1].Json["max_completion_tokens"]!);
        foreach (var c in new[] { ModelPreset.Kimi.MakeConfig(apiKey: Key), ModelPreset.LMStudio.MakeConfig("qwen3-8b"), ModelPreset.Ollama.MakeConfig() })
            Check.True((await HttpModelSession.TestConnection(c, Server)).Ok);
        Server.Enqueue(Stub.Json(400, """{"error":{"message":"Unrecognized request argument supplied: reasoning_effort","type":"invalid_request_error"}}"""));
        Check.True((await HttpModelSession.TestConnection(ModelPreset.Gemini.MakeConfig(apiKey: Key), Server)).Ok);
        Check.Equal("Add your Groq API key in Wlide Settings.", (await HttpModelSession.TestConnection(ModelPreset.Groq.MakeConfig(), Server)).Message);
        Check.Equal(6, Server.Chats.Count);
    }

    [Test]
    public async Task ListModelsInAllFormats()
    {
        Server.Gets["/v1/models"] = Stub.Json(200, """{"data":[{"id":"gpt-10"},{"id":"gpt-9"},{"id":"gpt-9"}]}""");
        Check.Seq(["gpt-9", "gpt-10"], await HttpModelSession.ListModels(Config!, handler: Server));
        var q = Server.Requests[^1];
        Check.True(q.Method == "GET" && q.Url.AbsoluteUri == "https://api.openai.com/v1/models" && q.Header("authorization") == $"Bearer {Key}");
        await HttpModelSession.ListModels(ModelPreset.Anthropic.MakeConfig(apiKey: Key), handler: Server);
        q = Server.Requests[^1];
        Check.True(q.Header("x-api-key") == Key && q.Header("anthropic-version") == "2023-06-01" && q.Header("authorization") is null);
        Server.Tags = """{"models":[{"name":"qwen3.6:27b"},{"name":"gemma4:12b"}]}""";
        Check.Seq(["gemma4:12b", "qwen3.6:27b"], await HttpModelSession.ListModels(ModelPreset.Ollama.MakeConfig(), handler: Server));
        Server.Gets["/api/v1/models"] = Stub.Json(200, """{"data":[{"id":"moonshotai/kimi-k3"}]}""");
        await HttpModelSession.ListModels(ModelPreset.OpenRouter.MakeConfig(), ModelPreset.OpenRouter.ModelsUrl, Server);
        q = Server.Requests[^1];
        Check.True(q.Header("authorization") is null && q.Header("X-Title") == "Wlide");
    }

    [Test]
    public async Task ListModelsErrors()
    {
        async Task<string> Error(HttpModelConfig c, Uri? url = null)
        {
            try
            {
                await HttpModelSession.ListModels(c, url, Server);
                return "";
            }
            catch (ModelListingException e) { return e.Message; }
        }
        Server.Gets["/v1/models"] = Stub.Json(401, """{"error":{"message":"Incorrect API key provided","type":"invalid_request_error","code":"invalid_api_key"}}""");
        Check.Equal("OpenAI rejected the API key (invalid api key). Check it in Wlide Settings.", await Error(Config!));
        Check.Equal("MiniMax doesn't offer a model list at /anthropic/v1/models (404). Type the model name instead.",
            await Error(ModelPreset.MiniMax.MakeConfig(apiKey: Key)));
        Server.Gets["/models"] = Stub.Json(401, """{"error":{"message":"Authentication Fails"}}""");
        Check.Equal("Add your DeepSeek API key in Wlide Settings.", await Error(ModelPreset.DeepSeek.MakeConfig(), ModelPreset.DeepSeek.ModelsUrl));
        int before = Server.Requests.Count;
        Check.Equal("Add your Groq API key in Wlide Settings.", await Error(ModelPreset.Groq.MakeConfig()));
        Check.Equal(before, Server.Requests.Count);
        Server.Gets["/v1/models"] = Stub.Json(200, "<html>hello</html>");
        Check.Equal("OpenAI sent a model list Wlide couldn't read. Type the model name instead.", await Error(Config!));
        Server.Everything = Stub.Refused();
        Check.Contains("Couldn't connect to LM Studio at localhost:1234.", await Error(ModelPreset.LMStudio.MakeConfig()));
        Check.Equal("Ollama isn't running. Open the Ollama app or run: ollama serve", await Error(ModelPreset.Ollama.MakeConfig()));
    }
}
