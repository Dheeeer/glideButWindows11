using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Glide.Core;

// ---- Conversation ----

internal enum HttpRole { User, Assistant }

internal abstract record HttpBlock
{
    public sealed record Text(string Value) : HttpBlock;
    public sealed record Jpeg(byte[] Data) : HttpBlock
    {
        public bool Equals(Jpeg? other) => other is not null && Data.AsSpan().SequenceEqual(other.Data);
        public override int GetHashCode() => Data.Length;
    }
}

/// One message of the conversation (backend-neutral).
internal sealed record HttpChatMessage(HttpRole Role, IReadOnlyList<HttpBlock> Blocks)
{
    public static HttpChatMessage User(params HttpBlock[] blocks) => new(HttpRole.User, blocks);
    public static HttpChatMessage Assistant(string text) => new(HttpRole.Assistant, [new HttpBlock.Text(text)]);
    /// Ollama messages carry a single string.
    public string JoinedText => string.Join("\n\n", Blocks.OfType<HttpBlock.Text>().Select(t => t.Value));
    public IEnumerable<byte[]> Images => Blocks.OfType<HttpBlock.Jpeg>().Select(j => j.Data);
    public bool Equals(HttpChatMessage? o) => o is not null && Role == o.Role && Blocks.SequenceEqual(o.Blocks);
    public override int GetHashCode() => HashCode.Combine(Role, Blocks.Count);
}

/// History rules: only the newest user message keeps its screenshot, roles always alternate, and the history
/// is bounded.
internal static class HttpModelHistory
{
    public const string OmittedScreenshotNote = "[earlier screenshot omitted]";
    public const string OmittedElementsNote = "elements: (omitted from this earlier screen)";
    /// Replaces screenshots for models that can't read images.
    public const string ImageUnsupportedNote = "(A screenshot was taken but this model can't see images; use the element list.)";

    public static List<HttpBlock> WithoutImages(IEnumerable<HttpBlock> blocks) =>
        blocks.Select(b => b is HttpBlock.Jpeg ? new HttpBlock.Text(ImageUnsupportedNote) : b).ToList();

    public static List<HttpChatMessage> WithoutImages(IEnumerable<HttpChatMessage> history) =>
        history.Select(m => m with { Blocks = WithoutImages(m.Blocks) }).ToList();

    /// Appends a user message: older screenshots become a note (and older screens are compacted when asked,
    /// except the newest full element list while a change list builds on it). Merged into the last message
    /// if that is a user message too (the previous turn produced no output).
    public static List<HttpChatMessage> AppendingUser(IReadOnlyList<HttpBlock> blocks, IEnumerable<HttpChatMessage> history, bool compactOlderScreens)
    {
        var result = history.ToList();
        bool newHasFullList = blocks.Any(b => b is HttpBlock.Text t && HasFullElementList(t.Value));
        int? spared = newHasFullList ? null : NewestFullListIndex(result);
        for (int i = 0; i < result.Count; i++)
        {
            if (result[i].Role != HttpRole.User) continue;
            bool compact = compactOlderScreens && i != spared;
            result[i] = result[i] with
            {
                Blocks = result[i].Blocks.Select(b => b switch
                {
                    HttpBlock.Jpeg => new HttpBlock.Text(OmittedScreenshotNote),
                    HttpBlock.Text t when compact => new HttpBlock.Text(CompactScreens(t.Value)),
                    _ => b,
                }).ToList(),
            };
        }
        if (result.Count > 0 && result[^1].Role == HttpRole.User)
            result[^1] = result[^1] with { Blocks = [.. result[^1].Blocks, .. blocks] };
        else result.Add(new(HttpRole.User, blocks.ToList()));
        return result;
    }

    /// A `<screen>` with its whole element list (not a change list).
    public static bool HasFullElementList(string text) =>
        text.Contains("<screen", StringComparison.Ordinal) && text.Contains("\nelements:\n", StringComparison.Ordinal);

    public static int? NewestFullListIndex(IReadOnlyList<HttpChatMessage> history)
    {
        for (int i = history.Count - 1; i >= 0; i--)
            if (history[i].Role == HttpRole.User && history[i].Blocks.Any(b => b is HttpBlock.Text t && HasFullElementList(t.Value)))
                return i;
        return null;
    }

    /// Index of the message after dropping the one at `start` and the replies that follow it.
    private static int DropTurn(IReadOnlyList<HttpChatMessage> history, int start)
    {
        start++;
        while (start < history.Count && history[start].Role == HttpRole.Assistant) start++;
        return start;
    }

    /// Past `maxTurns` user messages, drops the oldest down to `targetTurns` (batches keep the cached prefix stable).
    public static List<HttpChatMessage> Trimmed(IReadOnlyList<HttpChatMessage> history, int maxTurns, int targetTurns)
    {
        int users = history.Count(m => m.Role == HttpRole.User);
        if (users <= maxTurns) return history.ToList();
        int start = 0;
        for (int drop = users - Math.Max(1, Math.Min(targetTurns, maxTurns)); drop > 0 && start < history.Count; drop--)
            start = DropTurn(history, start);
        return history.Skip(start).ToList();
    }

    /// Under budget nothing changes; over it, every screen but the newest is compacted, then the oldest turns go.
    public static List<HttpChatMessage> Budgeted(IReadOnlyList<HttpChatMessage> history, int budgetTokens)
    {
        var compacted = history.ToList();
        if (EstimatedTokens(history) <= budgetTokens) return compacted;
        int newestUser = compacted.FindLastIndex(m => m.Role == HttpRole.User);
        // A change list in the newest message reads against the newest full list: keep that one whole.
        int? spared = NewestFullListIndex(compacted);
        for (int i = 0; i < newestUser; i++)
        {
            if (i == spared || compacted[i].Role != HttpRole.User) continue;
            compacted[i] = compacted[i] with
            {
                Blocks = compacted[i].Blocks.Select(b => b is HttpBlock.Text t ? new HttpBlock.Text(CompactScreens(t.Value)) : b).ToList(),
            };
        }
        return Fitted(compacted, budgetTokens);
    }

    /// Drops the oldest turns while over budget, down to ~75% of it, always keeping the newest message.
    public static List<HttpChatMessage> Fitted(IReadOnlyList<HttpChatMessage> history, int budgetTokens)
    {
        if (budgetTokens <= 0 || EstimatedTokens(history) <= budgetTokens) return history.ToList();
        int target = (int)(budgetTokens * 3L / 4), start = 0, total = EstimatedTokens(history);
        while (total > target && history.Count - start > 1)
        {
            int next = DropTurn(history, start);
            for (; start < next; start++) total -= EstimatedTokens([history[start]]);
        }
        return history.Skip(start).ToList();
    }

    public static int EstimatedTokens(IEnumerable<HttpChatMessage> messages) =>
        messages.Sum(m => 4 + m.Blocks.Sum(b => b is HttpBlock.Text t ? EstimatedTokens(t.Value) : 1_500));

    public static int EstimatedTokens(string text) => HttpModelConfig.EstimatedTokens(text);

    /// Removes the element list (or change list), menu line and running apps from every `<screen>` block,
    /// keeping the header, the results of the last commands and everything outside the block.
    public static string CompactScreens(string text)
    {
        if (!text.Contains("<screen", StringComparison.Ordinal)) return text;
        var output = new List<string>();
        bool inScreen = false, inFeedback = false, omitted = false;
        foreach (var line in text.Split('\n'))
        {
            bool Starts(string p) => line.StartsWith(p, StringComparison.Ordinal);
            if (!inScreen)
            {
                if (Starts("<screen")) { inScreen = true; inFeedback = false; omitted = false; }
                output.Add(line);
                continue;
            }
            if (Starts("</screen>")) { inScreen = false; output.Add(line); continue; }
            if (inFeedback) { output.Add(line); continue; }
            if (Starts("results of your last commands:")) { inFeedback = true; output.Add(line); continue; }
            // "elements: unavailable…" / "none found…" are notes about that screen, kept.
            bool isElementLine = Starts("#") || line == "elements:" || Starts("elements: same ") || Starts("menu: ")
                || Starts("running apps: ") || Starts("… (list truncated") || line == "changed:" || line == "added:" || Starts("removed: #");
            if (!isElementLine) output.Add(line);
            else if (!omitted && !Starts("running apps: "))
            {
                output.Add(OmittedElementsNote);
                omitted = true;
            }
        }
        return string.Join('\n', output);
    }
}

// ---- Requests ----

/// One request to make: a snapshot of the configuration and the conversation.
internal sealed record HttpModelRequestPlan
{
    public HttpModelConfig Config { get; set; }
    public IReadOnlyList<HttpChatMessage> Messages { get; set; }
    /// Optional features left out (the server rejected them, or the model can't use them).
    public HashSet<HttpModelFeature> DisabledFeatures { get; }

    public HttpModelRequestPlan(HttpModelConfig config, IReadOnlyList<HttpChatMessage> messages, IEnumerable<HttpModelFeature>? disabledFeatures = null)
    {
        Config = config;
        Messages = messages;
        DisabledFeatures = disabledFeatures is null ? [] : [.. disabledFeatures];
        if (!config.SendsImages) DisabledFeatures.Add(HttpModelFeature.Images);
    }

    public bool SendsThinkingField =>
        Config.DisableThinking && Config.Backend != ModelBackend.OpenAI && !DisabledFeatures.Contains(HttpModelFeature.ThinkingSetting);
    public bool SendsReasoningField =>
        Config.Backend == ModelBackend.OpenAI && !string.IsNullOrEmpty(Config.ReasoningEffort) && !DisabledFeatures.Contains(HttpModelFeature.ReasoningEffort);
    public bool SendsImages => !DisabledFeatures.Contains(HttpModelFeature.Images);
    /// `max_tokens` rather than `max_completion_tokens` (OpenAI's own reasoning models reject it).
    public bool SendsMaxTokensField =>
        Config.Backend == ModelBackend.OpenAI && !HttpModelWire.IsOpenAIHost(Config.BaseUrl) && !DisabledFeatures.Contains(HttpModelFeature.MaxTokensField);

    public const int ReasoningOutputTokens = 8192;

    /// Raised while the model may reason: reasoning tokens count against the same limit.
    public int OutputTokenLimit => MayReason ? Math.Max(Math.Max(1, Config.MaxTokens), ReasoningOutputTokens) : Math.Max(1, Config.MaxTokens);

    /// Local servers keep their limit: their context windows are small.
    public bool MayReason
    {
        get
        {
            switch (Config.Backend)
            {
                case ModelBackend.OpenAI:
                    var effort = Config.ReasoningEffort?.ToLowerInvariant();
                    return !string.IsNullOrEmpty(effort) && (effort != "none" || DisabledFeatures.Contains(HttpModelFeature.ReasoningEffort));
                case ModelBackend.AnthropicApi:
                    return !SendsThinkingField || HttpModelWire.NoThinkingSettings(Config.Model).Thinking is null;
                default: return false;
            }
        }
    }
}

/// A request that can be sent more than once (retries, same-origin redirects).
internal sealed record HttpModelRequest(HttpMethod Method, Uri Url, TimeSpan Timeout)
{
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[]? Body { get; init; }

    public HttpRequestMessage ToMessage()
    {
        var message = new HttpRequestMessage(Method, Url)
        {
            Version = System.Net.HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        if (Body is not null) message.Content = new ByteArrayContent(Body);
        foreach (var (name, value) in Headers)
        {
            // A line break or non-ASCII would make HttpClient throw with the value (maybe the key) in the message.
            if (value.Any(c => c is < ' ' and not '\t' or > '~')) throw new HttpModelFailure.InvalidRequest().ToException();
            if (!message.Headers.TryAddWithoutValidation(name, value)) message.Content?.Headers.TryAddWithoutValidation(name, value);
        }
        return message;
    }
}

internal static class HttpModelWire
{
    public const string AnthropicVersion = "2023-06-01";

    private static Uri Make(string url, Uri fallback) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u : fallback;
    private static string Trimmed(Uri url) => (url.IsAbsoluteUri ? url.AbsoluteUri : url.OriginalString).TrimEnd('/');
    private static bool Ends(string s, string suffix) => s.EndsWith(suffix, StringComparison.Ordinal);

    public static Uri AnthropicMessagesUrl(Uri baseUrl)
    {
        var s = Trimmed(baseUrl);
        return Make(Ends(s, "/v1/messages") ? s : Ends(s, "/v1") ? s + "/messages" : s + "/v1/messages", baseUrl);
    }

    /// Tolerates a base that ends in `/api` or `/v1` (the OpenAI-compatible root people often paste).
    public static Uri OllamaUrl(Uri baseUrl, string path)
    {
        var s = Trimmed(baseUrl);
        foreach (var suffix in (string[])["/api", "/v1"])
            if (Ends(s, suffix)) s = s[..^suffix.Length];
        return Make(s + path, baseUrl);
    }

    public static Uri OpenAIChatUrl(Uri baseUrl) => Make(OpenAIRoot(baseUrl) + "/chat/completions", baseUrl);
    public static Uri OpenAIModelsUrl(Uri baseUrl) => Make(OpenAIRoot(baseUrl) + "/models", baseUrl);
    public static Uri AnthropicModelsUrl(Uri baseUrl) =>
        Make(AnthropicMessagesUrl(baseUrl).AbsoluteUri[..^"/messages".Length] + "/models", baseUrl);

    /// The base without a trailing slash, `/chat/completions` or `/models`; a bare host gets `/v1`.
    private static string OpenAIRoot(Uri baseUrl)
    {
        var s = Trimmed(baseUrl);
        foreach (var suffix in (string[])["/chat/completions", "/models"])
            if (Ends(s, suffix)) s = s[..^suffix.Length];
        s = s.TrimEnd('/');
        if (Uri.TryCreate(s, UriKind.Absolute, out var u) && u.AbsolutePath is "" or "/") s += "/v1";
        return s;
    }

    public static bool IsOpenAIHost(Uri url) => HttpModelConfig.NormalizedHost(url) == "api.openai.com";

    public static HttpModelRequest ChatRequest(HttpModelRequestPlan plan)
    {
        var messages = plan.Messages;
        var config = plan.Config;
        if (config.ExampleUser.Length > 0 && config.ExampleReply.Length > 0)
            messages = [HttpChatMessage.User(new HttpBlock.Text(config.ExampleUser)), HttpChatMessage.Assistant(config.ExampleReply), .. messages];
        if (!plan.SendsImages) messages = HttpModelHistory.WithoutImages(messages);
        var full = new HttpModelRequestPlan(config, messages, plan.DisabledFeatures);
        var (url, body) = config.Backend switch
        {
            ModelBackend.Ollama => (OllamaUrl(config.BaseUrl, "/api/chat"), OllamaBody(full)),
            ModelBackend.OpenAI => (OpenAIChatUrl(config.BaseUrl), OpenAIBody(full)),
            _ => (AnthropicMessagesUrl(config.BaseUrl), AnthropicBody(full)),
        };
        var request = new HttpModelRequest(HttpMethod.Post, url, config.RequestTimeout) { Body = Encode(body) };
        ApplyExtraHeaders(config, request);
        if (config.Backend == ModelBackend.OpenAI) ApplyApiKey(config, ApiKeyHeader.Bearer, url, request);
        else if (config.Backend != ModelBackend.Ollama)
        {
            ApplyApiKey(config, config.ApiKeyHeader, url, request);
            request.Headers["anthropic-version"] = AnthropicVersion;
        }
        request.Headers["content-type"] = "application/json";
        request.Headers["accept"] = config.Backend == ModelBackend.Ollama ? "application/x-ndjson" : "text/event-stream";
        return request;
    }

    /// Header names `ExtraHeaders` can't set.
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "authorization", "x-api-key", "anthropic-version", "content-type", "accept", "content-length", "host" };

    private static void ApplyExtraHeaders(HttpModelConfig config, HttpModelRequest request)
    {
        foreach (var (name, value) in config.ExtraHeaders.OrderBy(h => h.Key, StringComparer.Ordinal))
            if (name.Length > 0 && !ReservedHeaders.Contains(name)) request.Headers[name] = value;
    }

    /// Anthropic's own API only ever gets `x-api-key`: it must never receive an `Authorization` header.
    private static void ApplyApiKey(HttpModelConfig config, ApiKeyHeader style, Uri url, HttpModelRequest request)
    {
        var key = config.TrimmedApiKey;
        if (key.Length == 0) return;
        if (HttpModelConfig.IsAnthropicHost(url)) style = ApiKeyHeader.XApiKey;
        if (style is ApiKeyHeader.XApiKey or ApiKeyHeader.Both) request.Headers["x-api-key"] = key;
        if (style is ApiKeyHeader.Bearer or ApiKeyHeader.Both) request.Headers["Authorization"] = $"Bearer {key}";
    }

    private static JsonObject Obj(params (string Key, JsonNode? Value)[] pairs)
    {
        var o = new JsonObject();
        foreach (var (k, v) in pairs) o[k] = v;
        return o;
    }
    private static JsonObject Message(string role, JsonNode content) => Obj(("role", role), ("content", content));
    private static JsonObject TextPart(string text) => Obj(("type", "text"), ("text", text));
    private static string RoleName(HttpRole role) => role == HttpRole.User ? "user" : "assistant";

    /// `max_completion_tokens` for OpenAI itself and servers that rejected `max_tokens`;
    /// `stream_options.include_usage` only where it is known to work.
    public static JsonObject OpenAIBody(HttpModelRequestPlan plan)
    {
        var config = plan.Config;
        var host = HttpModelConfig.NormalizedHost(config.BaseUrl);
        var messages = new JsonArray();
        if (config.SystemPrompt.Length > 0) messages.Add((JsonNode)Message("system", config.SystemPrompt));
        foreach (var m in plan.Messages)
        {
            var content = m.Role == HttpRole.User ? OpenAIUserContent(m) : (JsonNode)(m.JoinedText is { Length: > 0 } t ? t : "…");
            messages.Add((JsonNode)Message(RoleName(m.Role), content));
        }
        var body = Obj(("model", config.Model), ("stream", true), ("messages", messages));
        body[plan.SendsMaxTokensField ? "max_tokens" : "max_completion_tokens"] = plan.OutputTokenLimit;
        if (IsOpenAIHost(config.BaseUrl) || host == "openrouter.ai" || Ends(host, ".openrouter.ai"))
            body["stream_options"] = Obj(("include_usage", true));
        if (plan.SendsReasoningField) body["reasoning_effort"] = config.ReasoningEffort;
        if (config.Temperature is { } temperature && double.IsFinite(temperature)) body["temperature"] = temperature;
        return body;
    }

    /// A plain string without images; otherwise content parts with the images first (as data URLs).
    private static JsonNode OpenAIUserContent(HttpChatMessage message)
    {
        if (!message.Images.Any()) return message.JoinedText is { Length: > 0 } text ? text : "…";
        var parts = new JsonArray();
        foreach (var data in message.Images)
            parts.Add((JsonNode)Obj(("type", "image_url"), ("image_url", Obj(("url", "data:image/jpeg;base64," + Convert.ToBase64String(data))))));
        int images = parts.Count;
        foreach (var t in message.Blocks.OfType<HttpBlock.Text>())
            if (t.Value.Length > 0) parts.Add((JsonNode)TextPart(t.Value));
        if (parts.Count == images) parts.Add((JsonNode)TextPart("…"));
        return parts;
    }

    public static JsonObject AnthropicBody(HttpModelRequestPlan plan)
    {
        var config = plan.Config;
        static JsonObject Ephemeral() => Obj(("type", "ephemeral"));
        var body = Obj(("model", config.Model), ("max_tokens", plan.OutputTokenLimit), ("stream", true));
        if (config.SystemPrompt.Length > 0)
        {
            if (config.PromptCaching)
            {
                var block = TextPart(config.SystemPrompt);
                block["cache_control"] = Ephemeral();
                body["system"] = new JsonArray(block);
            }
            else body["system"] = config.SystemPrompt;
        }
        var lastUser = plan.Messages.Select((m, i) => (m, i)).LastOrDefault(x => x.m.Role == HttpRole.User);
        var messages = new JsonArray();
        for (int i = 0; i < plan.Messages.Count; i++)
        {
            var message = plan.Messages[i];
            var content = new JsonArray();
            foreach (var block in message.Blocks)
            {
                if (block is HttpBlock.Text { Value.Length: > 0 } t) content.Add((JsonNode)TextPart(t.Value));
                else if (block is HttpBlock.Jpeg j)
                    content.Add((JsonNode)Obj(("type", "image"),
                        ("source", Obj(("type", "base64"), ("media_type", "image/jpeg"), ("data", Convert.ToBase64String(j.Data))))));
            }
            if (content.Count == 0) content.Add((JsonNode)TextPart("…"));
            if (config.PromptCaching && lastUser.m is not null && i == lastUser.i) content[^1]!["cache_control"] = Ephemeral();
            messages.Add((JsonNode)Message(RoleName(message.Role), content));
        }
        body["messages"] = messages;
        if (plan.SendsThinkingField)
        {
            var (thinking, effort) = NoThinkingSettings(config.Model);
            if (thinking is not null) body["thinking"] = Obj(("type", thinking));
            if (effort is not null) body["output_config"] = Obj(("effort", effort));
        }
        if (config.Temperature is { } temperature && double.IsFinite(temperature)) body["temperature"] = temperature;
        return body;
    }

    /// Most models take `thinking: disabled`; Claude Sonnet 5.5 uses `between_tools`; Opus 5.5 / Fable /
    /// Mythos can't turn thinking off, so the lowest effort is requested. Dotted ids match too.
    public static (string? Thinking, string? Effort) NoThinkingSettings(string model)
    {
        var id = model.ToLowerInvariant().Replace('.', '-');
        bool Has(string s) => id.Contains(s, StringComparison.Ordinal);
        if (Has("opus-5-5") || Has("fable") || Has("mythos")) return (null, "low");
        if (Has("sonnet-5-5")) return ("between_tools", null);
        return ("disabled", null);
    }

    public static JsonObject OllamaBody(HttpModelRequestPlan plan)
    {
        var config = plan.Config;
        var messages = new JsonArray();
        if (config.SystemPrompt.Length > 0) messages.Add((JsonNode)Message("system", config.SystemPrompt));
        foreach (var m in plan.Messages)
        {
            var entry = Message(RoleName(m.Role), m.JoinedText);
            if (m.Images.Any()) entry["images"] = new JsonArray(m.Images.Select(d => (JsonNode?)Convert.ToBase64String(d)).ToArray());
            messages.Add((JsonNode)entry);
        }
        var options = Obj(("num_ctx", config.OllamaContextLength), ("num_predict", plan.OutputTokenLimit));
        if (config.Temperature is { } temperature && double.IsFinite(temperature)) options["temperature"] = temperature;
        var body = Obj(("model", config.Model), ("messages", messages), ("stream", true),
            ("keep_alive", config.OllamaKeepAlive), ("options", options));
        if (plan.SendsThinkingField) body["think"] = false;
        return body;
    }

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static byte[] Encode(JsonObject body) => Encoding.UTF8.GetBytes(body.ToJsonString(Relaxed));

    /// Opens the connection without costing anything: a `HEAD` without the key, or for Ollama a prompt-less
    /// `/api/generate` that loads the model.
    public static HttpModelRequest? WarmUpRequest(HttpModelConfig config) => config.Backend switch
    {
        ModelBackend.AnthropicApi => new(HttpMethod.Head, AnthropicMessagesUrl(config.BaseUrl), TimeSpan.FromSeconds(10)),
        ModelBackend.OpenAI => new(HttpMethod.Head, OpenAIChatUrl(config.BaseUrl), TimeSpan.FromSeconds(10)),
        ModelBackend.Ollama => OllamaWarmUp(config),
        _ => null,
    };

    private static HttpModelRequest OllamaWarmUp(HttpModelConfig config)
    {
        var request = new HttpModelRequest(HttpMethod.Post, OllamaUrl(config.BaseUrl, "/api/generate"), TimeSpan.FromSeconds(300))
            { Body = Encode(Obj(("model", config.Model), ("keep_alive", config.OllamaKeepAlive))) };
        request.Headers["content-type"] = "application/json";
        return request;
    }

    public static HttpModelRequest ModelsRequest(HttpModelConfig config, Uri? modelsUrl)
    {
        var (url, style) = modelsUrl is not null ? (modelsUrl, ApiKeyHeader.Bearer) : config.Backend switch
        {
            ModelBackend.OpenAI => (OpenAIModelsUrl(config.BaseUrl), ApiKeyHeader.Bearer),
            ModelBackend.Ollama => (OllamaUrl(config.BaseUrl, "/api/tags"), ApiKeyHeader.Bearer),
            _ => (AnthropicModelsUrl(config.BaseUrl), config.ApiKeyHeader),
        };
        var request = new HttpModelRequest(HttpMethod.Get, url, TimeSpan.FromSeconds(15));
        ApplyExtraHeaders(config, request);
        if (config.Backend != ModelBackend.Ollama || modelsUrl is not null) ApplyApiKey(config, style, url, request);
        if (modelsUrl is null && config.Backend == ModelBackend.AnthropicApi) request.Headers["anthropic-version"] = AnthropicVersion;
        request.Headers["accept"] = "application/json";
        return request;
    }

    /// Model names in a list response (`data[].id`, `models[].name|model|id`, or a bare array); null when
    /// the body isn't a model list.
    public static List<string>? ModelNames(string body)
    {
        var list = Json.Parse(body) switch
        {
            { ValueKind: JsonValueKind.Array } a => a,
            { ValueKind: JsonValueKind.Object } o => o.Arr("data") ?? o.Arr("models"),
            _ => (JsonElement?)null,
        };
        if (list is not { } entries) return null;
        var names = new List<string>();
        foreach (var entry in entries.EnumerateArray())
        {
            var name = (entry.ValueKind == JsonValueKind.String ? entry.GetString()
                : entry.Str("id") ?? entry.Str("name") ?? entry.Str("model"))?.Trim();
            if (name is null) continue;
            if (name.StartsWith("models/", StringComparison.Ordinal)) name = name["models/".Length..];
            if (name.Length > 0) names.Add(name);
        }
        return names;
    }
}

// ---- Streaming ----

/// What a streaming response tells the session, in order.
internal abstract record HttpStreamEvent
{
    public sealed record Started : HttpStreamEvent;
    /// Visible text (thinking is never surfaced).
    public sealed record Text(string Value) : HttpStreamEvent;
    public sealed record Usage(HttpUsage Value) : HttpStreamEvent;
    public sealed record StopReason(string Value) : HttpStreamEvent;
    public sealed record Finished : HttpStreamEvent;
    /// The request was retried without this feature.
    public sealed record FeatureRejected(HttpModelFeature Feature) : HttpStreamEvent;
    /// The request was retried with this next `ReasoningEffortLadder` step.
    public sealed record EffortLowered(string Effort) : HttpStreamEvent;
}

internal sealed record HttpUsage(int? Input = null, int? Output = null, int? CacheRead = null)
{
    /// Later reports win (Anthropic repeats cumulative counts).
    public HttpUsage Merge(HttpUsage o) => new(o.Input ?? Input, o.Output ?? Output, o.CacheRead ?? CacheRead);
    public static HttpUsage Anthropic(JsonElement u) => new(u.Int("input_tokens"), u.Int("output_tokens"), u.Int("cache_read_input_tokens"));
    public static HttpUsage OpenAI(JsonElement u) => new(u.Int("prompt_tokens"), u.Int("completion_tokens"),
        u.Obj("prompt_tokens_details")?.Int("cached_tokens") ?? u.Int("prompt_cache_hit_tokens"));
}

/// Splits a byte stream into lines (LF or CRLF), keeping empty ones. Decoded only once complete, so
/// characters split across reads are safe.
internal sealed class HttpLineSplitter
{
    private readonly List<byte> buffer = [];

    public string? Push(byte b)
    {
        if (b != '\n') { buffer.Add(b); return null; }
        var line = Decode();
        buffer.Clear();
        return line;
    }

    public List<string> Push(ReadOnlySpan<byte> bytes)
    {
        var lines = new List<string>();
        foreach (var b in bytes)
            if (Push(b) is { } line) lines.Add(line);
        return lines;
    }

    public string? Finish()
    {
        if (buffer.Count == 0) return null;
        var line = Decode();
        buffer.Clear();
        return line;
    }

    private string Decode()
    {
        int end = buffer.Count;
        if (end > 0 && buffer[end - 1] == '\r') end--;
        return Encoding.UTF8.GetString(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(buffer)[..end]);
    }
}

internal sealed record SseMessage(string? Event, string Data);

/// Server-sent events (`event` and `data`; comments, `id` and `retry` are ignored).
internal sealed class SseParser
{
    private string? eventName;
    private readonly List<string> data = [];

    public SseMessage? Feed(string line)
    {
        if (line.Length == 0) return Dispatch();
        if (line[0] == ':') return null;
        int colon = line.IndexOf(':');
        string field = colon < 0 ? line : line[..colon], value = colon < 0 ? "" : line[(colon + 1)..];
        if (value.StartsWith(' ')) value = value[1..];
        if (field == "event")
        {
            // A new event while data is pending means the blank separator line was missing.
            var pending = data.Count > 0 ? Dispatch() : null;
            eventName = value;
            return pending;
        }
        if (field == "data") data.Add(value);
        return null;
    }

    public SseMessage? Finish() => Dispatch();

    private SseMessage? Dispatch()
    {
        var message = data.Count > 0 ? new SseMessage(eventName, string.Join('\n', data)) : null;
        eventName = null;
        data.Clear();
        return message;
    }
}

internal static class AnthropicStreamDecoder
{
    public static List<HttpStreamEvent> Decode(SseMessage message)
    {
        var events = new List<HttpStreamEvent>();
        if (Json.Object(message.Data) is not { } o) return events;
        switch (o.Str("type") ?? message.Event ?? "")
        {
            case "message_start":
                events.Add(new HttpStreamEvent.Started());
                if (o.Obj("message")?.Obj("usage") is { } start) events.Add(new HttpStreamEvent.Usage(HttpUsage.Anthropic(start)));
                break;
            case "content_block_start":
                if (o.Obj("content_block") is { } block && block.Str("type") == "text" && block.Str("text") is { Length: > 0 } first)
                    events.Add(new HttpStreamEvent.Text(first));
                break;
            case "content_block_delta":
                if (o.Obj("delta") is { } delta && delta.Str("type") == "text_delta" && delta.Str("text") is { Length: > 0 } text)
                    events.Add(new HttpStreamEvent.Text(text));
                break;
            case "message_delta":
                if (o.Obj("delta")?.Str("stop_reason") is { } reason) events.Add(new HttpStreamEvent.StopReason(reason));
                if (o.Obj("usage") is { } usage) events.Add(new HttpStreamEvent.Usage(HttpUsage.Anthropic(usage)));
                break;
            case "message_stop":
                events.Add(new HttpStreamEvent.Finished());
                break;
            case "error":
                throw (HttpModelErrors.Failure(o, null) ?? new HttpModelFailure.Api(null, null, null, null)).ToException();
        }
        return events;
    }
}

/// Ollama's NDJSON `/api/chat` stream.
internal static class OllamaStreamDecoder
{
    public static List<HttpStreamEvent> Decode(string line)
    {
        var events = new List<HttpStreamEvent>();
        if (Json.Object(line.Trim()) is not { } o) return events;
        if (o.Get("error") is not null) throw (HttpModelErrors.Failure(o, null) ?? new HttpModelFailure.Api(null, null, null, null)).ToException();
        if (o.Obj("message")?.Str("content") is { Length: > 0 } content) events.Add(new HttpStreamEvent.Text(content));
        if (o.Get("done") is { ValueKind: JsonValueKind.True })
        {
            events.Add(new HttpStreamEvent.Usage(new(o.Int("prompt_eval_count"), o.Int("eval_count"))));
            if (o.Str("done_reason") is { } reason) events.Add(new HttpStreamEvent.StopReason(reason));
            events.Add(new HttpStreamEvent.Finished());
        }
        return events;
    }
}

/// OpenAI Chat Completions streaming chunks.
internal static class OpenAIStreamDecoder
{
    public static List<HttpStreamEvent> Decode(SseMessage message)
    {
        var data = message.Data.Trim();
        if (data == "[DONE]") return [new HttpStreamEvent.Finished()];
        return Json.Object(data) is { } o ? DecodeChunk(o) : [];
    }

    /// Reasoning (`delta.reasoning_content`, `delta.reasoning`) is never surfaced.
    public static List<HttpStreamEvent> DecodeChunk(JsonElement o)
    {
        if (o.Obj("error") is not null || o.Str("error") is not null)
            throw (HttpModelErrors.Failure(o, null) ?? new HttpModelFailure.Api(null, null, null, null)).ToException();
        var events = new List<HttpStreamEvent>();
        if (o.Get("choices") is not null || o.Str("object") == "chat.completion.chunk") events.Add(new HttpStreamEvent.Started());
        var choices = o.Arr("choices")?.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object).ToList() ?? [];
        if (choices.Count > 0)
        {
            int at = choices.FindIndex(c => c.Int("index") == 0);
            var choice = choices[Math.Max(0, at)];
            if ((choice.Obj("delta") ?? choice.Obj("message"))?.Get("content") is { } content && ContentText(content) is { Length: > 0 } text)
                events.Add(new HttpStreamEvent.Text(text));
            if (choice.Str("finish_reason") is { } reason) events.Add(new HttpStreamEvent.StopReason(NormalizedStopReason(reason)));
        }
        if (o.Obj("usage") is { } usage) events.Add(new HttpStreamEvent.Usage(HttpUsage.OpenAI(usage)));
        return events;
    }

    /// `content` as a string, or the text parts of a content array.
    private static string? ContentText(JsonElement content) => content.ValueKind switch
    {
        JsonValueKind.String => content.GetString(),
        JsonValueKind.Array => string.Concat(content.EnumerateArray().Where(p => (p.Str("type") ?? "text") == "text").Select(p => p.Str("text"))),
        _ => null,
    };

    /// OpenAI finish reasons in the Anthropic vocabulary.
    public static string NormalizedStopReason(string reason) => reason switch
    {
        "length" => "max_tokens",
        "content_filter" => "refusal",
        "stop" => "end_turn",
        _ => reason,
    };
}

/// Hides reasoning that OpenAI-compatible servers put inline as `<think>…</think>`, even split across chunks:
/// reasoning must never reach the command parser, where a `click #4` in it would run.
/// With `holdsUntaggedStart`, a reply that doesn't open with `<think>` is held back until `</think>` (the
/// opening tag was in the prompt template) or the end; only for models known to do this and whole replies.
internal sealed class ThinkTagFilter(bool holdsUntaggedStart = false)
{
    private const string OpenTag = "<think>", CloseTag = "</think>";
    private enum State { Start, Thinking, Undecided, Visible }
    private State state = State.Start;
    private string pending = "";
    /// Just after `</think>`: the blank lines before the reply are dropped.
    private bool dropsLeadingWhitespace;

    /// The visible part of `text` that can be released now.
    public string Feed(string text)
    {
        pending += text;
        var output = new StringBuilder();
        while (true)
        {
            switch (state)
            {
                case State.Start:
                    var trimmed = pending.TrimStart();
                    if (trimmed.Length == 0 || (trimmed.Length < OpenTag.Length && OpenTag.StartsWith(trimmed, StringComparison.Ordinal)))
                        return output.ToString();
                    if (trimmed.StartsWith(OpenTag, StringComparison.Ordinal))
                    {
                        pending = trimmed[OpenTag.Length..];
                        state = State.Thinking;
                    }
                    else state = holdsUntaggedStart ? State.Undecided : State.Visible;
                    break;
                case State.Thinking or State.Undecided:
                    int close = pending.IndexOf(CloseTag, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        // Keep what could be the start of a split `</think>`.
                        if (state == State.Thinking) pending = pending[Math.Max(0, pending.Length - (CloseTag.Length - 1))..];
                        return output.ToString();
                    }
                    pending = pending[(close + CloseTag.Length)..];
                    dropsLeadingWhitespace = true;
                    state = State.Visible;
                    break;
                default:
                    if (dropsLeadingWhitespace)
                    {
                        pending = pending.TrimStart();
                        if (pending.Length == 0) return output.ToString();
                        dropsLeadingWhitespace = false;
                    }
                    int open = pending.IndexOf(OpenTag, StringComparison.Ordinal);
                    if (open >= 0)
                    {
                        output.Append(pending, 0, open);
                        pending = pending[(open + OpenTag.Length)..];
                        state = State.Thinking;
                        break;
                    }
                    // A stray closing tag is dropped.
                    pending = pending.Replace(CloseTag, "", StringComparison.Ordinal);
                    int held = PartialTagSuffixLength(pending);
                    output.Append(pending, 0, pending.Length - held);
                    pending = pending[^held..];
                    return output.ToString();
            }
        }
    }

    /// Whatever is still held at the end (an unclosed `<think>` stays hidden).
    public string Finish()
    {
        var rest = state == State.Thinking ? "" : pending;
        pending = "";
        return rest;
    }

    private static int PartialTagSuffixLength(string text)
    {
        for (int length = Math.Min(text.Length, CloseTag.Length - 1); length > 0; length--)
        {
            var suffix = text[^length..];
            if (OpenTag.StartsWith(suffix, StringComparison.Ordinal) || CloseTag.StartsWith(suffix, StringComparison.Ordinal)) return length;
        }
        return 0;
    }

    /// Models whose template opens the reasoning itself (DeepSeek R1, QwQ, "reasoner" / "thinking" models).
    public static bool MayOpenUntagged(string model)
    {
        var id = model.ToLowerInvariant();
        if (id.Contains("think", StringComparison.Ordinal) || id.Contains("reasoner", StringComparison.Ordinal) || id.Contains("qwq", StringComparison.Ordinal))
            return true;
        return System.Text.RegularExpressions.Regex.Split(id, @"[^\p{L}\p{N}]+").Contains("r1");
    }
}

// ---- Transport ----

/// An open response whose reads fail after `Timeout` without bytes (or ten minutes in all).
internal sealed class HttpModelResponse : IDisposable
{
    public required HttpResponseMessage Message { get; init; }
    public required CancellationTokenSource Idle { get; init; }
    public required TimeSpan Timeout { get; init; }
    public int Status => (int)Message.StatusCode;

    public string? Header(string name) =>
        Message.Headers.NonValidated.TryGetValues(name, out var v) || Message.Content.Headers.NonValidated.TryGetValues(name, out v)
            ? v.ToString() : null;

    public async Task ReadChunks(Func<ReadOnlyMemory<byte>, bool> handle)
    {
        var stream = await Message.Content.ReadAsStreamAsync(Idle.Token).ConfigureAwait(false);
        var buffer = new byte[16 * 1024];
        while (true)
        {
            Idle.CancelAfter(Timeout);
            int n = await stream.ReadAsync(buffer, Idle.Token).ConfigureAwait(false);
            if (n == 0 || !handle(buffer.AsMemory(0, n))) return;
        }
    }

    public async Task<string> ReadBody(int limit)
    {
        var data = new MemoryStream();
        await ReadChunks(chunk =>
        {
            data.Write(chunk.Span[..Math.Min(chunk.Length, limit - (int)data.Length)]);
            return data.Length < limit;
        }).ConfigureAwait(false);
        return Encoding.UTF8.GetString(data.GetBuffer(), 0, (int)data.Length);
    }

    public Task ReadLines(HttpLineSplitter splitter, Action<string> handle) => ReadChunks(chunk =>
    {
        foreach (var line in splitter.Push(chunk.Span)) handle(line);
        return true;
    });

    public void Dispose()
    {
        Message.Dispose();
        Idle.Dispose();
    }
}

/// Runs requests. Everything here runs off the UI thread.
internal static class HttpModelTransport
{
    /// Redirects are handled here, never by the handler, so the key and screen can't follow one elsewhere.
    public static HttpClient MakeClient(HttpMessageHandler? handler = null) =>
        new(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            EnableMultipleHttp2Connections = true,
        }, disposeHandler: false) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    public static readonly HttpClient Shared = MakeClient();

    public static HttpClient Client(HttpMessageHandler? handler) => handler is null ? Shared : MakeClient(handler);

    /// Same scheme, host (case and trailing dot ignored) and port.
    public static bool AllowsRedirect(Uri from, Uri to) =>
        from.IsAbsoluteUri && to.IsAbsoluteUri && from.Scheme == to.Scheme
        && HttpModelConfig.NormalizedHost(from) == HttpModelConfig.NormalizedHost(to) && from.Port == to.Port;

    /// Sends and returns once the headers are in. Same-origin redirects are followed; others are failures.
    public static async Task<HttpModelResponse> Open(HttpClient client, HttpModelRequest request, CancellationToken ct)
    {
        var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            for (int hops = 0; ; hops++)
            {
                idle.CancelAfter(request.Timeout);
                var response = await client.SendAsync(request.ToMessage(), HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
                int status = (int)response.StatusCode;
                if (status is < 300 or >= 400 or 304) return new() { Message = response, Idle = idle, Timeout = request.Timeout };
                var location = response.Headers.Location;
                response.Dispose();
                var target = location is null ? null : new Uri(request.Url, location);
                if (target is null || hops >= 10 || !AllowsRedirect(request.Url, target))
                    throw new HttpModelFailure.Redirected(target is null || HttpModelConfig.NormalizedHost(target) is not { Length: > 0 } h ? null : h).ToException();
                bool toGet = status == 303 || (status is 301 or 302 && request.Method == HttpMethod.Post);
                var next = new HttpModelRequest(toGet ? HttpMethod.Get : request.Method, target, request.Timeout) { Body = toGet ? null : request.Body };
                foreach (var (k, v) in request.Headers)
                    if (!toGet || !k.Equals("content-type", StringComparison.OrdinalIgnoreCase)) next.Headers[k] = v;
                request = next;
            }
        }
        catch
        {
            idle.Dispose();
            throw;
        }
    }

    /// Turns HttpClient's exceptions into failures; cancellation by the caller stays cancellation.
    public static async Task<T> Guard<T>(Func<Task<T>> body, CancellationToken ct)
    {
        try { return await body().ConfigureAwait(false); }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException or ObjectDisposedException)
        {
            ct.ThrowIfCancellationRequested();
            throw (e is OperationCanceledException ? new HttpModelFailure.Transport(TransportError.TimedOut) : HttpModelErrors.TransportFailure(e)).ToException();
        }
    }

    /// Sends `plan` and reports every event to `emit`, in order. Returns after a complete reply.
    /// A rejected optional feature is dropped (a rejected `reasoning_effort` first steps down the ladder) and
    /// the request sent again. A transient failure is sent again as `retry` allows, but only while no visible
    /// text has been emitted (a line may already have run) and the reply wasn't reported finished (that would
    /// send a second, billed request).
    public static async Task Run(HttpModelRequestPlan initial, HttpClient client, Action<HttpStreamEvent> emit,
        HttpRetryPolicy? retry = null, Func<TimeSpan, CancellationToken, Task>? sleep = null, CancellationToken ct = default)
    {
        retry ??= HttpRetryPolicy.Standard;
        sleep ??= Task.Delay;
        var plan = new HttpModelRequestPlan(initial.Config, initial.Messages, initial.DisabledFeatures);
        bool committed = false;
        int retries = 0;
        var started = System.Diagnostics.Stopwatch.StartNew();
        void Forward(HttpStreamEvent e)
        {
            ct.ThrowIfCancellationRequested();
            if (e is HttpStreamEvent.Text or HttpStreamEvent.Finished) committed = true;
            emit(e);
        }
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan? retryAfter = null;
            try
            {
                var request = HttpModelWire.ChatRequest(plan);
                await Guard(async () =>
                {
                    using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    total.CancelAfter(TimeSpan.FromMinutes(10));
                    using var response = await Open(client, request, total.Token).ConfigureAwait(false);
                    if (response.Status is < 200 or >= 300)
                    {
                        retryAfter = HttpRetryPolicy.RetryAfter(response.Header("Retry-After"));
                        throw HttpModelErrors.Failure(response.Status, await response.ReadBody(64 * 1024).ConfigureAwait(false)).ToException();
                    }
                    await Read(response, plan, Forward).ConfigureAwait(false);
                    return true;
                }, ct).ConfigureAwait(false);
                return;
            }
            catch (HttpModelException e)
            {
                var failure = e.Failure;
                if (!committed && failure.RejectedFeature(plan) is { } feature)
                {
                    // Each feature is dropped at most once and the ladder only moves down, so this loop ends.
                    if (feature == HttpModelFeature.ReasoningEffort && !failure.RejectsParameterItself
                        && ReasoningEffortLadder.Next(plan.Config.ReasoningEffort) is { } next)
                    {
                        plan.Config = plan.Config with { ReasoningEffort = next };
                        emit(new HttpStreamEvent.EffortLowered(next));
                    }
                    else
                    {
                        plan.DisabledFeatures.Add(feature);
                        emit(new HttpStreamEvent.FeatureRejected(feature));
                    }
                    continue;
                }
                if (committed || retry.Decision(failure, retryAfter, retries, started.Elapsed, plan.Config.IsLoopbackHost) is not { } delay)
                    throw;
                retries++;
                Log.Info("model-http", string.Create(CultureInfo.InvariantCulture,
                    $"Retrying {plan.Config.ProviderName} after a transient failure (attempt {retries + 1}, wait {delay.TotalMilliseconds} ms)"));
                if (delay > TimeSpan.Zero) await sleep(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private static Task Read(HttpModelResponse response, HttpModelRequestPlan plan, Action<HttpStreamEvent> emit)
    {
        bool isJson = (response.Header("Content-Type") ?? "").Contains("json", StringComparison.OrdinalIgnoreCase);
        return plan.Config.Backend switch
        {
            ModelBackend.Ollama => ReadOllama(response, emit),
            ModelBackend.OpenAI when isJson => ReadOpenAIJson(response, emit),
            ModelBackend.OpenAI => ReadOpenAISse(response, new ThinkTagFilter(ThinkTagFilter.MayOpenUntagged(plan.Config.Model)), emit),
            _ when isJson => ReadAnthropicJson(response, emit),
            _ => ReadAnthropicSse(response, emit),
        };
    }

    private const int StrayLimit = 64 * 1024;

    private static async Task ReadAnthropicSse(HttpModelResponse response, Action<HttpStreamEvent> emit)
    {
        var splitter = new HttpLineSplitter();
        var parser = new SseParser();
        bool finished = false;
        var stray = new StringBuilder();
        void Deliver(SseMessage message)
        {
            foreach (var e in AnthropicStreamDecoder.Decode(message))
            {
                if (e is HttpStreamEvent.Finished) finished = true;
                emit(e);
            }
        }
        void Handle(string line)
        {
            if (parser.Feed(line) is { } message) Deliver(message);
            // Not SSE: some gateways answer a streaming request with a plain JSON error body.
            else if (line.StartsWith('{') && stray.Length < StrayLimit) stray.Append(line);
        }
        await response.ReadLines(splitter, Handle).ConfigureAwait(false);
        if (splitter.Finish() is { } last) Handle(last);
        if (parser.Finish() is { } pending) Deliver(pending);
        if (finished) return;
        if (Json.Object(stray.ToString()) is { } o && HttpModelErrors.Failure(o, null) is { } failure) throw failure.ToException();
        throw new HttpModelFailure.Truncated().ToException();
    }

    /// An error body (sometimes with status 200) or a complete message from a server that ignored `stream`.
    private static async Task ReadAnthropicJson(HttpModelResponse response, Action<HttpStreamEvent> emit)
    {
        if (Json.Object(await response.ReadBody(8 * 1024 * 1024).ConfigureAwait(false)) is not { } o)
            throw new HttpModelFailure.InvalidResponse().ToException();
        if (HttpModelErrors.Failure(o, null) is { } failure) throw failure.ToException();
        if (o.Arr("content") is not { } content) throw new HttpModelFailure.InvalidResponse().ToException();
        emit(new HttpStreamEvent.Started());
        if (o.Obj("usage") is { } usage) emit(new HttpStreamEvent.Usage(HttpUsage.Anthropic(usage)));
        var text = string.Concat(content.EnumerateArray().Where(p => p.Str("type") == "text").Select(p => p.Str("text")));
        if (text.Length > 0) emit(new HttpStreamEvent.Text(text));
        if (o.Str("stop_reason") is { } reason) emit(new HttpStreamEvent.StopReason(reason));
        emit(new HttpStreamEvent.Finished());
    }

    /// Ends at `data: [DONE]`, or at end of stream once a finish reason arrived (some servers omit it).
    private static async Task ReadOpenAISse(HttpModelResponse response, ThinkTagFilter filter, Action<HttpStreamEvent> emit)
    {
        var splitter = new HttpLineSplitter();
        var parser = new SseParser();
        bool finished = false, sawStopReason = false;
        var stray = new StringBuilder();
        void Flush()
        {
            var rest = filter.Finish();
            if (rest.Length > 0) emit(new HttpStreamEvent.Text(rest));
        }
        void Deliver(SseMessage message)
        {
            if (finished) return;
            foreach (var e in OpenAIStreamDecoder.Decode(message))
            {
                if (e is HttpStreamEvent.Text t)
                {
                    var visible = filter.Feed(t.Value);
                    if (visible.Length > 0) emit(new HttpStreamEvent.Text(visible));
                    continue;
                }
                if (e is HttpStreamEvent.Finished)
                {
                    finished = true;
                    Flush();
                }
                if (e is HttpStreamEvent.StopReason) sawStopReason = true;
                emit(e);
            }
        }
        void Handle(string line)
        {
            if (parser.Feed(line) is { } message) Deliver(message);
            else if ((line.StartsWith('{') || line.StartsWith('[')) && stray.Length < StrayLimit) stray.Append(line);
        }
        await response.ReadLines(splitter, Handle).ConfigureAwait(false);
        if (splitter.Finish() is { } last) Handle(last);
        if (parser.Finish() is { } pending) Deliver(pending);
        if (finished) return;
        var body = stray.ToString();
        if ((Json.Object(body) ?? Json.FirstObjectInArray(body)) is { } o && HttpModelErrors.Failure(o, null) is { } failure)
            throw failure.ToException();
        if (!sawStopReason) throw new HttpModelFailure.Truncated().ToException();
        Flush();
        emit(new HttpStreamEvent.Finished());
    }

    /// An error body or a complete `chat.completion` from a server that ignored `stream`.
    private static async Task ReadOpenAIJson(HttpModelResponse response, Action<HttpStreamEvent> emit)
    {
        var body = await response.ReadBody(8 * 1024 * 1024).ConfigureAwait(false);
        if ((Json.Object(body) ?? Json.FirstObjectInArray(body)) is not { } o) throw new HttpModelFailure.InvalidResponse().ToException();
        if (HttpModelErrors.Failure(o, null) is { } failure) throw failure.ToException();
        if (o.Arr("choices") is null) throw new HttpModelFailure.InvalidResponse().ToException();
        var events = OpenAIStreamDecoder.DecodeChunk(o);
        if (!events.Any(e => e is HttpStreamEvent.Started)) emit(new HttpStreamEvent.Started());
        // The whole reply is here: reasoning without its opening tag can be removed too.
        var filter = new ThinkTagFilter(holdsUntaggedStart: true);
        foreach (var e in events)
        {
            if (e is not HttpStreamEvent.Text t) { emit(e); continue; }
            var visible = filter.Feed(t.Value) + filter.Finish();
            if (visible.Length > 0) emit(new HttpStreamEvent.Text(visible));
        }
        emit(new HttpStreamEvent.Finished());
    }

    private static async Task ReadOllama(HttpModelResponse response, Action<HttpStreamEvent> emit)
    {
        var splitter = new HttpLineSplitter();
        bool started = false, finished = false;
        void Handle(string line)
        {
            var events = OllamaStreamDecoder.Decode(line);
            if (events.Count == 0 && !line.Contains("\"message\"", StringComparison.Ordinal)) return;
            if (!started)
            {
                started = true;
                emit(new HttpStreamEvent.Started());
            }
            foreach (var e in events)
            {
                if (e is HttpStreamEvent.Finished) finished = true;
                emit(e);
            }
        }
        await response.ReadLines(splitter, Handle).ConfigureAwait(false);
        if (splitter.Finish() is { } last) Handle(last);
        if (!finished) throw new HttpModelFailure.Truncated().ToException();
    }
}
