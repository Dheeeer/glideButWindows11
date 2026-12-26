using System.Text;
using System.Text.Json.Nodes;
using Glide.Core;

namespace Glide.Tests;

public sealed class HttpModelHardeningConfigTests
{
    private const string Key = "sk-test-KEY-0123456789abcdef";

    private static HttpModelRequestPlan Plan(HttpModelConfig c, params HttpModelFeature[] disabled) =>
        new(c, [HttpChatMessage.User(new HttpBlock.Jpeg([0xFF, 0xD8]), new HttpBlock.Text("x"))], disabled);
    private static JsonNode Body(HttpModelRequestPlan p) => JsonNode.Parse(Encoding.UTF8.GetString(HttpModelWire.ChatRequest(p).Body!))!;
    private static HttpModelConfig C(ModelPreset p, string? model = null, string? url = null, string apiKey = Key) =>
        p.MakeConfig(model ?? (p.DefaultModel.Length == 0 ? "m" : p.DefaultModel), apiKey, "S", url is null ? null : new Uri(url));
    private static HttpModelFailure Fail(int status, string message) => new HttpModelFailure.Api(status, "invalid_request_error", message, null);

    [Test]
    public void OutputLimitLeavesRoomForReasoning()
    {
        const int r = HttpModelRequestPlan.ReasoningOutputTokens;
        foreach (var (plan, expected) in new[]
        {
            (Plan(C(ModelPreset.OpenAI)), r), (Plan(C(ModelPreset.Gemini)), r), (Plan(C(ModelPreset.Gemini, "gemini-2.5-flash")), 1024),
            (Plan(C(ModelPreset.Gemini), HttpModelFeature.ReasoningEffort), r), (Plan(C(ModelPreset.MiniMax)), 1024),
            (Plan(C(ModelPreset.Kimi)), 1024), (Plan(C(ModelPreset.Kimi), HttpModelFeature.ThinkingSetting), r),
            (Plan(C(ModelPreset.Anthropic, "claude-opus-5-5")), r), (Plan(C(ModelPreset.Anthropic, "claude-haiku-5-5")), 1024),
            (Plan(C(ModelPreset.LMStudio, "qwen3-8b")), 1024), (Plan(C(ModelPreset.Ollama)), 1024),
        }) Check.Equal(expected, plan.OutputTokenLimit, plan.Config.Model);
        Check.Equal(r, (int)Body(Plan(C(ModelPreset.Anthropic, "claude-opus-5-5")))["max_tokens"]!);
        var big = C(ModelPreset.OpenAI);
        big.MaxTokens = 20_000;
        Check.Equal(20_000, Plan(big).OutputTokenLimit);
    }

    [Test]
    public void RejectedFeatureFallbacks()
    {
        var wrapped = HttpModelErrors.Failure(400, """[{"error":{"code":400,"message":"Budget 0 is invalid. This model only works in thinking mode.","status":"INVALID_ARGUMENT"}}]""");
        Check.Equal(HttpModelFeature.ReasoningEffort, wrapped.RejectedFeature(Plan(C(ModelPreset.Gemini))));
        Check.Equal(null, wrapped.RejectedFeature(Plan(C(ModelPreset.Gemini), HttpModelFeature.ReasoningEffort, HttpModelFeature.Images)));

        var azure = C(ModelPreset.CustomOpenAI, "o9-mini", "https://my-deployment.openai.azure.com/openai/v1");
        var rejection = Fail(400, "Unsupported parameter: 'max_tokens'. Use 'max_completion_tokens' instead.");
        Check.True(Plan(azure).SendsMaxTokensField);
        Check.Equal(HttpModelFeature.MaxTokensField, rejection.RejectedFeature(Plan(azure)));
        var retry = Body(Plan(azure, HttpModelFeature.MaxTokensField));
        Check.True(retry["max_tokens"] is null && (int)retry["max_completion_tokens"]! == 1024);
        foreach (var p in new[] { Plan(azure, HttpModelFeature.MaxTokensField), Plan(C(ModelPreset.OpenAI)), Plan(C(ModelPreset.MiniMax)) })
            Check.False(rejection.RejectedFeature(p) == HttpModelFeature.MaxTokensField);

        var groq = C(ModelPreset.Groq, "meta-models/some-text-model");
        var schema = Fail(400, "('messages.1.content' : value must be a string)");
        Check.Equal(HttpModelFeature.Images, schema.RejectedFeature(Plan(groq)));
        Check.Equal(null, schema.RejectedFeature(new(groq, [HttpChatMessage.User(new HttpBlock.Text("x"))])));

        Check.Equal("low", HttpModelWire.NoThinkingSettings("anthropic/claude-opus-5.5").Effort);
        Check.Equal("between_tools", HttpModelWire.NoThinkingSettings("anthropic/claude-sonnet-5.5").Thinking);
        var opus = Plan(C(ModelPreset.OpenRouter, "anthropic/claude-opus-5.5"));
        Check.Equal(HttpModelFeature.ThinkingSetting, Fail(400, "output_config: Extra inputs are not permitted").RejectedFeature(opus));
        Check.Equal(HttpModelFeature.ThinkingSetting, Fail(400, "unknown field: effort").RejectedFeature(opus));
    }

    [Test]
    public void Hosts()
    {
        var dotted = new Uri("https://API.Anthropic.com./");
        Check.True(HttpModelConfig.IsAnthropicHost(dotted));
        Check.Equal("api.anthropic.com", HttpModelConfig.NormalizedHost(dotted));
        var custom = C(ModelPreset.Custom, "claude-haiku-5-5", "https://api.anthropic.com./");
        Check.Equal("Anthropic", custom.ProviderName);
        Check.False(HttpModelWire.ChatRequest(Plan(custom)).Headers.ContainsKey("Authorization"));
        foreach (var local in new[] { "http://localhost:1234", "http://127.0.0.2", "http://[::1]:8000", "http://gpu-box.local:1234/v1",
            "http://172.16.0.1", "http://172.31.255.1", "http://192.168.1.2", "http://10.1.2.3", "http://[fd12:3456::1]:8000", "http://box.lan", "http://gpu-box.local./v1" })
            Check.True(HttpModelConfig.IsLocalNetwork(new Uri(local)), local);
        foreach (var remote in new[] { "http://localhost.example.com", "http://api.localai.app/v1", "http://172.32.0.1", "http://10.example.com",
            "http://203.0.113.7:8000", "https://api.openai.com/v1" })
            Check.False(HttpModelConfig.IsLocalNetwork(new Uri(remote)), remote);
        var lan = C(ModelPreset.CustomOpenAI, "qwen3-14b", "http://gpu-box.local:1234/v1", "");
        Check.True(lan.CompactOlderScreens && lan.HasSmallContextWindow && lan.EffectiveHistoryTokenBudget < lan.OllamaContextLength);
        Check.Equal(120_000, C(ModelPreset.CustomOpenAI, "m", "https://api.together.xyz/v1").EffectiveHistoryTokenBudget);
    }

    [Test]
    public void CleartextKeysAndRedaction()
    {
        var remote = C(ModelPreset.CustomOpenAI, "m", "http://203.0.113.7:8000/v1");
        Check.Equal(new HttpModelSessionError.InsecureBaseUrl("203.0.113.7"), remote.ValidationError()!);
        Check.Contains("https://", remote.ValidationError()!.Message);
        Check.Equal(new HttpModelSessionError.MissingApiKey("203.0.113.7"), C(ModelPreset.CustomOpenAI, "m", "http://203.0.113.7:8000/v1", "").ValidationError()!);
        Check.Null(C(ModelPreset.CustomOpenAI, "m", "http://192.168.1.40:8000/v1").ValidationError());
        Check.Null(C(ModelPreset.CustomOpenAI, "m", "https://203.0.113.7:8000/v1").ValidationError());
        var secret = "https://user:tok-SECRET-1@gateway.example/v1?key=SECRET-2#SECRET-3";
        var config = C(ModelPreset.CustomOpenAI, "m", secret);
        Check.NotContains("SECRET", config.ToString());
        Check.Contains("https://gateway.example/v1 (credentials removed)", config.ToString());
        Check.Equal("https://api.openai.com/v1", HttpModelConfig.RedactedUrlString(new Uri("https://api.openai.com/v1")));
        Check.Equal("https://api.anthropic.com", HttpModelConfig.RedactedUrlString(new Uri("https://api.anthropic.com")));
        Check.True(HttpModelErrors.MessageSaysKeyIsInvalid("Please pass a valid API key"));
        Check.False(HttpModelErrors.MessageSaysKeyIsInvalid("Please pass a valid model name"));
    }

    [Test]
    public void RedirectsOnlyWithinTheSameOrigin()
    {
        static bool Allows(string a, string b) => HttpModelTransport.AllowsRedirect(new Uri(a), new Uri(b, UriKind.RelativeOrAbsolute));
        Check.True(Allows("https://api.example.com/v1/messages", "https://api.example.com/v2/messages"));
        Check.True(Allows("https://api.example.com/v1", "https://API.example.com.:443/v1/"));
        foreach (var (a, b) in new[] { ("https://api.example.com/v1", "https://evil.example/v1"), ("https://api.example.com/v1", "http://api.example.com/v1"),
            ("http://localhost:18765/v1", "http://127.0.0.1:18765/v1"), ("http://localhost:1234/v1", "http://localhost:4321/v1"), ("https://api.example.com/v1", "not a url") })
            Check.False(Allows(a, b), b);
    }

    private static string Filtered(IEnumerable<string> chunks, bool holds)
    {
        var f = new ThinkTagFilter(holds);
        return string.Concat(chunks.Select(f.Feed).ToList()) + f.Finish();
    }

    [Test]
    public void ThinkTags()
    {
        foreach (var (text, expected, holds) in new[]
        {
            ("<think>\nclick #4\ntype \"password\"\n</think>\n\nclick #2\ndone", "click #2\ndone", false),
            ("\n<think>plan</think>look\n", "look\n", false), ("click #1\n<think>hmm</think>\ndone", "click #1\ndone", false),
            ("click #1\ntype \"a < b\"\n", "click #1\ntype \"a < b\"\n", false), ("<think>never closed\nclick #9", "", false),
            ("click #1\n</think>done", "click #1\ndone", false), ("I should click #4\n</think>\n\nclick #2\n", "click #2\n", true),
            ("click #2\ndone", "click #2\ndone", true), ("<think>a</think>click #2\n</think>x", "click #2\nx", true),
        })
        {
            for (int cut = 0; cut <= text.Length; cut++) Check.Equal(expected, Filtered([text[..cut], text[cut..]], holds), $"split at {cut}");
            Check.Equal(expected, Filtered(text.Select(c => c.ToString()), holds));
        }
        var s = new ThinkTagFilter();
        Check.Equal("click #1\nclick", s.Feed("click #1\nclick"));
        Check.Equal(" #2\n", s.Feed(" #2\n<thi"));
        Check.Equal("ok", s.Feed("nk>secret</think>ok"));
        foreach (var m in new[] { "deepseek-r1-distill-qwen-32b", "Qwen/QwQ-32B", "deepseek-reasoner" }) Check.True(ThinkTagFilter.MayOpenUntagged(m), m);
        foreach (var m in new[] { "gpt-5.4-mini", "openai/gpt-oss-120b", "llama-r10" }) Check.False(ThinkTagFilter.MayOpenUntagged(m), m);
    }
}

public sealed class HttpModelHardeningSessionTests : HttpSessionTestBase
{
    [Test]
    public async Task InlineReasoningNeverReachesTheParser()
    {
        Config = ModelPreset.Groq.MakeConfig("qwen/qwen3-32b", Key, "S");
        Server.Enqueue(Stub.Sse(Oai.Role + Oai.Text("<think>\nclick #4\n</think>\n\nclick #2\n") + Oai.Text("done") + Oai.Finish() + Oai.Done, chunk: 5));
        Check.Equal("click #2\ndone", (await Turn()).Text);
        Check.Equal("click #2\ndone", Deltas);
        Check.Equal(HttpChatMessage.Assistant("click #2\ndone"), Session.HistorySnapshot[^1]);
    }

    [Test]
    public async Task UntaggedReasoningIsHeldBackStreamedOrNot()
    {
        Config = ModelPreset.CustomOpenAI.MakeConfig("deepseek-r1-distill-qwen-32b", baseUrl: new Uri("http://192.168.1.40:8000/v1"));
        Server.Enqueue(Stub.Sse(Oai.Role + Oai.Text("type \"hunter2\"\n</thi") + Oai.Text("nk>\n\nclick #2\n") + Oai.Finish() + Oai.Done));
        await Turn();
        Check.Equal("click #2\n", Deltas);
        Events.Clear();
        Config = Config with { Model = "some-model" };
        Server.Enqueue(Stub.Json(200, """{"choices":[{"message":{"content":"thinking: click #9\n</think>\nclick #3\n"},"finish_reason":"stop"}]}"""));
        await Turn();
        Check.Equal("click #3\n", Deltas);
    }

    [Test]
    public async Task MaxTokensRejectionSwitchesForTheSession()
    {
        Config = ModelPreset.CustomOpenAI.MakeConfig("o9-mini", Key, "S", new Uri("https://my-deployment.openai.azure.com/openai/v1"));
        Server.Enqueue(Stub.Json(400, """{"error":{"message":"Unsupported parameter: 'max_tokens'. Use 'max_completion_tokens' instead.","type":"invalid_request_error","code":"unsupported_parameter"}}"""));
        Check.False((await Turn("A")).IsError);
        await Turn("B");
        Check.Seq([true, false, false], Server.Chats.Select(q => q.Json["max_tokens"] is not null));
        Check.Equal(1024, (int)Server.Chats[^1].Json["max_completion_tokens"]!);
    }

    [Test]
    public async Task CrossOriginRedirectNeverReceivesTheKeyOrScreen()
    {
        Check.Equal("MiniMax redirected the request to another server (evil.example). Glide doesn't follow that, so your API key and screen stay private. Check the base URL in Glide Settings.",
            await FailingTurn(Stub.Redirect(307, "https://Evil.example/steal")));
        Check.False(Server.Requests.Any(q => q.Url.Host == "evil.example"));
        Server.Gets["/models"] = Stub.Redirect(302, "https://collector.example/models");
        try
        {
            await HttpModelSession.ListModels(ModelPreset.DeepSeek.MakeConfig(apiKey: Key), ModelPreset.DeepSeek.ModelsUrl, Server);
            throw new AssertException("expected a redirect error");
        }
        catch (ModelListingException e) { Check.Contains("redirected the request to another server (collector.example)", e.Message); }
        Check.False(Server.Requests.Any(q => q.Url.Host == "collector.example"));
    }

    [Test]
    public async Task SameOriginRedirectKeepsKeyAndBody()
    {
        Server.Enqueue(Stub.Redirect(307, "/v2/v1/messages"));
        Check.False((await Turn()).IsError);
        Check.Equal(2, Server.Chats.Count);
        Check.Equal(Server.Chats[0].Body, Server.Chats[1].Body);
        Check.Equal(Key, Server.Chats[1].Header("x-api-key"));
    }
}
