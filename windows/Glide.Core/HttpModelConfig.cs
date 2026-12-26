using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Glide.Core;

/// Which model backend Glide talks to.
public enum ModelBackend
{
    /// The local Claude Code CLI.
    ClaudeCode,
    /// Any Anthropic Messages-compatible HTTP API with an API key.
    AnthropicApi,
    /// A local Ollama server through its native /api/chat endpoint.
    Ollama,
    /// Any OpenAI Chat Completions-compatible HTTP API.
    OpenAI,
    /// The local OpenCode CLI, run as a background server.
    OpenCode,
}

/// How the API key is sent to an Anthropic Messages-compatible API. (OpenAI-compatible APIs always get
/// `Authorization: Bearer`.) Anthropic's own API only ever gets `x-api-key`, whatever this says.
public enum ApiKeyHeader { XApiKey, Bearer, Both }

/// Everything `HttpModelSession` needs to talk to one model. Read from the session's config provider at
/// `Start()` and at the beginning of every turn, so edits apply to the next turn.
/// The API key is never part of `ToString()`, so logging a config cannot leak it.
[DebuggerDisplay("{ToString(),nq}")]
public sealed record HttpModelConfig
{
    public ModelBackend Backend { get; set; }
    /// `/v1/messages` (Anthropic), `/chat/completions` (OpenAI) or `/api/chat` (Ollama) is appended.
    public Uri BaseUrl { get; set; }
    public string Model { get; set; }
    /// Whitespace trimmed when sent. Empty for Ollama; optional for local OpenAI-compatible servers.
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    [System.Text.Json.Serialization.JsonIgnore]
    public string ApiKey { get; set; }
    /// Ignored by non-Anthropic backends.
    public ApiKeyHeader ApiKeyHeader { get; set; }
    public string SystemPrompt { get; set; }
    /// Ask the model not to think before answering. Anthropic `thinking` / Ollama `think`;
    /// OpenAI-compatible APIs use `ReasoningEffort` instead.
    public bool DisableThinking { get; set; }
    /// OpenAI-compatible APIs only: sent as `reasoning_effort`; null = not sent.
    public string? ReasoningEffort { get; set; }
    /// False (text-only models): each screenshot is replaced by a note.
    public bool SendsImages { get; set; }
    /// Extra HTTP headers. They can't replace the authentication or content headers.
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public IReadOnlyDictionary<string, string> ExtraHeaders { get; set; }
    public int MaxTokens { get; set; }
    /// null = the server's default. Claude 5.5 models reject non-default values.
    public double? Temperature { get; set; }
    /// Send `cache_control` on the system block and the last user block.
    public bool PromptCaching { get; set; }
    public string OllamaKeepAlive { get; set; }
    /// Ollama `num_ctx`; also the context assumed for local OpenAI-compatible servers.
    public int OllamaContextLength { get; set; }
    /// Idle timeout for a request (no bytes received for this long fails the turn).
    public TimeSpan RequestTimeout { get; set; }
    /// Strip the element lists from older `<screen>` blocks in the history.
    public bool CompactOlderScreens { get; set; }
    /// Cap on the estimated size of the conversation sent; null = automatic.
    public int? HistoryTokenBudget { get; set; }
    /// An example exchange sent before the conversation on every request (not part of the history). Keeps
    /// some models from drifting into native tool-call markup. Empty = none.
    public string ExampleUser { get; set; } = "";
    public string ExampleReply { get; set; } = "";

    /// apiKeyHeader null = by host; promptCaching null = on only for Anthropic's own API;
    /// compactOlderScreens null = on for Ollama and local OpenAI-compatible servers.
    public HttpModelConfig(ModelBackend backend, Uri baseUrl, string model, string apiKey = "", string systemPrompt = "",
        bool disableThinking = true, int maxTokens = 1024, double? temperature = null, bool? promptCaching = null,
        string ollamaKeepAlive = "30m", int ollamaContextLength = 16384, TimeSpan? requestTimeout = null,
        bool? compactOlderScreens = null, int? historyTokenBudget = null, ApiKeyHeader? apiKeyHeader = null,
        string? reasoningEffort = null, bool sendsImages = true, IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        Backend = backend;
        BaseUrl = baseUrl;
        Model = model;
        ApiKey = apiKey;
        ApiKeyHeader = apiKeyHeader ?? DefaultApiKeyHeader(baseUrl);
        SystemPrompt = systemPrompt;
        DisableThinking = disableThinking;
        ReasoningEffort = reasoningEffort;
        SendsImages = sendsImages;
        ExtraHeaders = extraHeaders ?? new Dictionary<string, string>();
        MaxTokens = maxTokens;
        Temperature = temperature;
        PromptCaching = promptCaching ?? DefaultPromptCaching(backend, baseUrl);
        OllamaKeepAlive = ollamaKeepAlive;
        OllamaContextLength = ollamaContextLength;
        RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(60);
        HistoryTokenBudget = historyTokenBudget;
        CompactOlderScreens = compactOlderScreens
            ?? (backend == ModelBackend.Ollama || (backend == ModelBackend.OpenAI && IsLocalNetwork(baseUrl)));
    }

    /// x-api-key for Anthropic's own API, both headers for everything else.
    public static ApiKeyHeader DefaultApiKeyHeader(Uri baseUrl) =>
        IsAnthropicHost(baseUrl) ? ApiKeyHeader.XApiKey : ApiKeyHeader.Both;

    /// Local models run with small context windows.
    internal bool HasSmallContextWindow =>
        Backend == ModelBackend.Ollama || (Backend == ModelBackend.OpenAI && IsLocalNetworkHost);

    /// A deliberately pessimistic token estimate (screens are dense: ids, numbers, punctuation).
    internal static int EstimatedTokens(string text) => Encoding.UTF8.GetByteCount(text) / 3 + 1;

    /// The history budget in estimated tokens: `HistoryTokenBudget`, or for local servers what fits next to
    /// the system prompt and the reply, or 120 000 for remote APIs.
    public int EffectiveHistoryTokenBudget
    {
        get
        {
            if (HistoryTokenBudget is { } set) return Math.Max(1, set);
            if (!HasSmallContextWindow) return 120_000;
            return Math.Max(1, OllamaContextLength - Math.Max(1, MaxTokens) - EstimatedTokens(SystemPrompt) - 256);
        }
    }

    /// Other hosts cache automatically or may not accept `cache_control`.
    public static bool DefaultPromptCaching(ModelBackend backend, Uri baseUrl) =>
        backend == ModelBackend.AnthropicApi && IsAnthropicHost(baseUrl);

    public static bool IsAnthropicHost(Uri url)
    {
        var host = NormalizedHost(url);
        return host == "anthropic.com" || host.EndsWith(".anthropic.com", StringComparison.Ordinal);
    }

    /// The URL's host lowercased, without trailing dot(s), so every host comparison sees one spelling.
    public static string NormalizedHost(Uri url) =>
        url.IsAbsoluteUri ? url.Host.ToLowerInvariant().TrimEnd('.') : "";

    /// The explicit, non-default port, if any.
    internal static int? Port(Uri url) => url.IsAbsoluteUri && !url.IsDefaultPort && url.Port >= 0 ? url.Port : null;

    /// scheme://host[:port]path, without user info, query or fragment; no "/" added to a bare host.
    private static string CleanUrl(Uri url, string host)
    {
        var path = url.AbsolutePath;
        if (path == "/" && !url.OriginalString.Split('?', '#')[0].EndsWith('/')) path = "";
        var port = Port(url) is { } p ? ":" + p.ToString(CultureInfo.InvariantCulture) : "";
        return $"{url.Scheme}://{host}{port}{path}";
    }

    /// `url` without anything that may carry a credential. For logs and descriptions.
    public static string RedactedUrlString(Uri url)
    {
        if (!url.IsAbsoluteUri) return "<invalid URL>";
        bool hadSecrets = url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0;
        var text = CleanUrl(url, url.Host);
        return hadSecrets ? text + " (credentials removed)" : text;
    }

    public string RedactedBaseUrl => RedactedUrlString(BaseUrl);

    /// Key of the server and model for `ReasoningEffortStore`; never holds credentials.
    internal static string ServerKey(Uri url) =>
        url.IsAbsoluteUri ? CleanUrl(url, NormalizedHost(url)) : NormalizedHost(url);

    /// Who the user is talking to, for messages.
    public string ProviderName
    {
        get
        {
            if (Backend == ModelBackend.Ollama) return "Ollama";
            if (Backend == ModelBackend.OpenCode) return "OpenCode";
            var host = NormalizedHost(BaseUrl);
            bool Matches(params string[] domains) =>
                domains.Any(d => host == d || host.EndsWith("." + d, StringComparison.Ordinal));
            if (Matches("minimax.io", "minimaxi.com", "minimax.chat")) return "MiniMax";
            if (Matches("anthropic.com")) return "Anthropic";
            if (Matches("deepseek.com")) return "DeepSeek";
            if (Matches("moonshot.ai", "moonshot.cn")) return "Kimi";
            if (Matches("openrouter.ai")) return "OpenRouter";
            if (Matches("openai.com")) return "OpenAI";
            if (host == "generativelanguage.googleapis.com") return "Google Gemini";
            if (Matches("groq.com")) return "Groq";
            if (IsLoopbackHost)
            {
                if (Port(BaseUrl) == 1234) return "LM Studio";
                if (Port(BaseUrl) == 11434) return "Ollama";
            }
            return host.Length == 0 ? "The model server" : host;
        }
    }

    /// `host` or `host:port` of the base URL.
    internal string HostDescription
    {
        get
        {
            var host = BaseUrl.IsAbsoluteUri ? BaseUrl.Host : BaseUrl.OriginalString;
            return Port(BaseUrl) is { } port ? $"{host}:{port}" : host;
        }
    }

    internal bool IsLoopbackHost => IsLoopback(BaseUrl);

    /// True for `localhost` (and `*.localhost`), `127.x.x.x` and `::1`.
    public static bool IsLoopback(Uri url)
    {
        var host = NormalizedHost(url);
        if (host is "localhost" or "::1" or "[::1]" || host.EndsWith(".localhost", StringComparison.Ordinal)) return true;
        return Octets(host) is { } o && o[0] == 127;
    }

    internal bool IsLocalNetworkHost => IsLocalNetwork(BaseUrl);

    /// Loopback, `*.local`, `*.lan`, `*.home.arpa`, private and link-local IPv4 and IPv6 addresses.
    public static bool IsLocalNetwork(Uri url)
    {
        if (IsLoopback(url)) return true;
        var host = NormalizedHost(url);
        if (host.EndsWith(".local", StringComparison.Ordinal) || host.EndsWith(".lan", StringComparison.Ordinal)
            || host.EndsWith(".home.arpa", StringComparison.Ordinal)) return true;
        if (host.Contains(':'))
        {
            var address = host.Trim('[', ']');
            return new[] { "fc", "fd", "fe8", "fe9", "fea", "feb" }.Any(p => address.StartsWith(p, StringComparison.Ordinal));
        }
        return Octets(host) is { } o && (o[0], o[1]) switch
        {
            (10, _) or (192, 168) or (169, 254) => true,
            (172, >= 16 and <= 31) => true,
            _ => false,
        };
    }

    /// The four octets of a dotted IPv4 address, or null for anything else.
    private static int[]? Octets(string host)
    {
        var parts = host.Split('.');
        if (parts.Length != 4) return null;
        var octets = new int[4];
        for (int i = 0; i < 4; i++)
        {
            if (parts[i].Length is 0 or > 3 || !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out octets[i])
                || octets[i] > 255) return null;
        }
        return octets;
    }

    internal string TrimmedApiKey => ApiKey.Trim();

    /// What is wrong with this configuration, if anything.
    public HttpModelSessionError? ValidationError()
    {
        if (EndpointValidationError() is { } problem) return problem;
        return Model.Trim().Length == 0 ? new HttpModelSessionError.MissingModel(ProviderName) : null;
    }

    /// The checks that don't need a model (listing models): backend, base URL and API key.
    internal HttpModelSessionError? EndpointValidationError()
    {
        if (Backend == ModelBackend.ClaudeCode) return new HttpModelSessionError.UnsupportedBackend();
        if (!BaseUrl.IsAbsoluteUri || BaseUrl.Scheme is not ("http" or "https") || BaseUrl.Host.Length == 0)
            return new HttpModelSessionError.InvalidBaseUrl(ProviderName);
        if (RequiresApiKey && TrimmedApiKey.Length == 0) return new HttpModelSessionError.MissingApiKey(ProviderName);
        // The key (and the screen) would cross the internet in cleartext.
        if (BaseUrl.Scheme == "http" && TrimmedApiKey.Length > 0 && !IsLocalNetworkHost)
            return new HttpModelSessionError.InsecureBaseUrl(ProviderName);
        return null;
    }

    /// Always for Anthropic-compatible APIs; for OpenAI-compatible ones unless local; never for Ollama.
    public bool RequiresApiKey => Backend switch
    {
        ModelBackend.AnthropicApi => true,
        ModelBackend.OpenAI => !IsLocalNetworkHost,
        _ => false,
    };

    public bool Equals(HttpModelConfig? o) => o is not null
        && (Backend, BaseUrl.OriginalString, Model, ApiKey, ApiKeyHeader, SystemPrompt, DisableThinking, ReasoningEffort)
            == (o.Backend, o.BaseUrl.OriginalString, o.Model, o.ApiKey, o.ApiKeyHeader, o.SystemPrompt, o.DisableThinking, o.ReasoningEffort)
        && (SendsImages, MaxTokens, Temperature, PromptCaching, OllamaKeepAlive, OllamaContextLength, RequestTimeout, CompactOlderScreens)
            == (o.SendsImages, o.MaxTokens, o.Temperature, o.PromptCaching, o.OllamaKeepAlive, o.OllamaContextLength, o.RequestTimeout, o.CompactOlderScreens)
        && (HistoryTokenBudget, ExampleUser, ExampleReply) == (o.HistoryTokenBudget, o.ExampleUser, o.ExampleReply)
        && ExtraHeaders.Count == o.ExtraHeaders.Count
        && ExtraHeaders.All(h => o.ExtraHeaders.TryGetValue(h.Key, out var v) && v == h.Value);

    public override int GetHashCode() => HashCode.Combine(Backend, BaseUrl.OriginalString, Model, SystemPrompt);

    public override string ToString() =>
        $"HttpModelConfig({Backend}, {RedactedBaseUrl}, model: {Model}, apiKey: {(ApiKey.Length == 0 ? "none" : "<redacted>")})";
}

/// A provider choice for Settings: where to connect, how to authenticate and which models to offer.
public sealed class ModelPreset
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required ModelBackend Backend { get; init; }
    public required Uri BaseUrl { get; init; }
    public string DefaultModel { get; init; } = "";
    /// Picker entries (the UI must also accept typed names). Empty: list them with `ListModels`.
    public IReadOnlyList<string> Models { get; init; } = [];
    public bool NeedsApiKey { get; init; }
    /// Where the user creates an API key.
    public Uri? KeyHelpUrl { get; init; }
    private readonly ApiKeyHeader? apiKeyHeader;
    public ApiKeyHeader ApiKeyHeader
    {
        get => apiKeyHeader ?? HttpModelConfig.DefaultApiKeyHeader(BaseUrl);
        init => apiKeyHeader = value;
    }
    /// The lowest `reasoning_effort` the provider accepts; null = not sent.
    public string? ReasoningEffort { get; init; }
    /// Models that can't read images.
    public IReadOnlyList<string> TextOnlyModels { get; init; } = [];
    /// Where to list models (OpenAI format); null = derived from the base URL.
    public Uri? ModelsUrl { get; init; }
    public bool AllowsCustomBaseUrl { get; init; }
    /// The server runs on this PC (no account, no cost).
    public bool IsLocal { get; init; }
    public IReadOnlyDictionary<string, string> ExtraHeaders { get; init; } = new Dictionary<string, string>();
    /// One sentence for Settings: what to do to get this provider working.
    public string SetupNote { get; init; } = "";

    public static readonly ModelPreset MiniMax = new()
    {
        Id = "minimax", Title = "MiniMax", Backend = ModelBackend.AnthropicApi, BaseUrl = new("https://api.minimax.io/anthropic"),
        DefaultModel = "DeepSeek-Flash", Models = ["DeepSeek-Flash", "MiniMax-M3.1-Flash", "MiniMax-M3"],
        NeedsApiKey = true, KeyHelpUrl = new("https://platform.minimax.io"), ApiKeyHeader = ApiKeyHeader.XApiKey,
        SetupNote = "Create an API key on the MiniMax platform and paste it here.",
    };

    public static readonly ModelPreset DeepSeek = new()
    {
        Id = "deepseek", Title = "DeepSeek", Backend = ModelBackend.AnthropicApi, BaseUrl = new("https://api.deepseek.com/anthropic"),
        DefaultModel = "deepseek-flash", Models = ["deepseek-flash", "deepseek-v4-pro"],
        NeedsApiKey = true, KeyHelpUrl = new("https://platform.deepseek.com/api_keys"), ApiKeyHeader = ApiKeyHeader.XApiKey,
        TextOnlyModels = ["deepseek-flash", "deepseek-v4-pro"], ModelsUrl = new("https://api.deepseek.com/models"),
        SetupNote = "Create an API key on the DeepSeek platform; DeepSeek models read the element list instead of screenshots.",
    };

    public static readonly ModelPreset Kimi = new()
    {
        Id = "kimi", Title = "Kimi (Moonshot)", Backend = ModelBackend.AnthropicApi, BaseUrl = new("https://api.moonshot.ai/anthropic"),
        DefaultModel = "kimi-k2.7-code-highspeed", Models = ["kimi-k2.7-code-highspeed", "kimi-k3", "kimi-k2.6"],
        NeedsApiKey = true, KeyHelpUrl = new("https://platform.moonshot.ai/console/api-keys"), ApiKeyHeader = ApiKeyHeader.Bearer,
        ModelsUrl = new("https://api.moonshot.ai/v1/models"),
        SetupNote = "Create a key at platform.moonshot.ai (for a platform.moonshot.cn key, use Other Anthropic-compatible API with https://api.moonshot.cn/anthropic).",
    };

    public static readonly ModelPreset OpenRouter = new()
    {
        Id = "openrouter", Title = "OpenRouter", Backend = ModelBackend.AnthropicApi, BaseUrl = new("https://openrouter.ai/api"),
        DefaultModel = "deepseek/deepseek-v4.1-flash",
        Models = ["deepseek/deepseek-v4.1-flash", "moonshotai/kimi-k3", "openai/gpt-5.4-mini", "anthropic/claude-haiku-5.5"],
        NeedsApiKey = true, KeyHelpUrl = new("https://openrouter.ai/settings/keys"), ApiKeyHeader = ApiKeyHeader.Bearer,
        TextOnlyModels = ["deepseek/deepseek-v4.1-flash"], ModelsUrl = new("https://openrouter.ai/api/v1/models"),
        ExtraHeaders = new Dictionary<string, string> { ["HTTP-Referer"] = "https://github.com/kendrekaran/glide", ["X-Title"] = "Wlide" },
        SetupNote = "One OpenRouter key reaches hundreds of models; type any model id from openrouter.ai/models.",
    };

    public static readonly ModelPreset OpenAI = new()
    {
        Id = "openai", Title = "OpenAI", Backend = ModelBackend.OpenAI, BaseUrl = new("https://api.openai.com/v1"),
        DefaultModel = "gpt-5.4-mini", Models = ["gpt-5.4-mini", "gpt-5.4-nano", "gpt-6.3-astra"],
        NeedsApiKey = true, KeyHelpUrl = new("https://platform.openai.com/api-keys"), ReasoningEffort = "low",
        SetupNote = "Create an API key on the OpenAI platform; your account needs billing set up.",
    };

    public static readonly ModelPreset Gemini = new()
    {
        Id = "gemini", Title = "Google Gemini", Backend = ModelBackend.OpenAI,
        BaseUrl = new("https://generativelanguage.googleapis.com/v1beta/openai"),
        DefaultModel = "gemini-3.8-flash", Models = ["gemini-3.8-flash", "gemini-3.5-flash-lite", "gemini-4-hydrogen"],
        NeedsApiKey = true, KeyHelpUrl = new("https://aistudio.google.com/apikey"), ReasoningEffort = "none",
        SetupNote = "Create a free API key in Google AI Studio and paste it here.",
    };

    public static readonly ModelPreset Groq = new()
    {
        Id = "groq", Title = "Groq", Backend = ModelBackend.OpenAI, BaseUrl = new("https://api.groq.com/openai/v1"),
        DefaultModel = "openai/gpt-oss-120b", Models = ["openai/gpt-oss-120b", "openai/gpt-oss-20b", "meta-models/muse-spark-open"],
        NeedsApiKey = true, KeyHelpUrl = new("https://console.groq.com/keys"), ReasoningEffort = "low",
        TextOnlyModels = ["openai/gpt-oss-120b", "openai/gpt-oss-20b"],
        SetupNote = "Create a free API key in the Groq console; gpt-oss models read the element list instead of screenshots.",
    };

    public static readonly ModelPreset Anthropic = new()
    {
        Id = "anthropic", Title = "Anthropic API", Backend = ModelBackend.AnthropicApi, BaseUrl = new("https://api.anthropic.com"),
        DefaultModel = "claude-haiku-5-5", Models = ["claude-haiku-5-5", "claude-sonnet-5-5", "claude-opus-5-5"],
        NeedsApiKey = true, KeyHelpUrl = new("https://platform.claude.com/settings/keys"), ApiKeyHeader = ApiKeyHeader.XApiKey,
        SetupNote = "Create an API key in the Claude Console (billed per token, separate from a Claude subscription).",
    };

    public static readonly ModelPreset Ollama = new()
    {
        Id = "ollama", Title = "Ollama (local)", Backend = ModelBackend.Ollama, BaseUrl = new("http://localhost:11434"),
        DefaultModel = "qwen3.6:27b-q4_K_M", AllowsCustomBaseUrl = true, IsLocal = true,
        SetupNote = "Install Ollama from ollama.com, then pull a model, e.g. ollama pull qwen3.6:27b-q4_K_M.",
    };

    public static readonly ModelPreset LMStudio = new()
    {
        Id = "lmstudio", Title = "LM Studio (local)", Backend = ModelBackend.OpenAI, BaseUrl = new("http://localhost:1234/v1"),
        AllowsCustomBaseUrl = true, IsLocal = true,
        SetupNote = "In LM Studio, load a model and start the local server (Developer tab); no key needed.",
    };

    /// Any other Anthropic Messages-compatible endpoint.
    public static readonly ModelPreset Custom = new()
    {
        Id = "custom", Title = "Other Anthropic-compatible API", Backend = ModelBackend.AnthropicApi,
        BaseUrl = new("https://api.example.com/anthropic"), NeedsApiKey = true, ApiKeyHeader = ApiKeyHeader.Both,
        AllowsCustomBaseUrl = true, SetupNote = "Enter the base URL (Wlide adds /v1/messages), the model name and the key.",
    };

    /// Any other OpenAI Chat Completions-compatible endpoint.
    public static readonly ModelPreset CustomOpenAI = new()
    {
        Id = "custom-openai", Title = "Other OpenAI-compatible API", Backend = ModelBackend.OpenAI,
        BaseUrl = new("https://api.example.com/v1"), AllowsCustomBaseUrl = true,
        SetupNote = "Enter the base URL (Wlide adds /chat/completions), the model name and, if the server needs one, the key.",
    };

    /// OpenCode's free models through the OpenCode app, which Glide runs in the background.
    public static readonly ModelPreset OpenCode = new()
    {
        Id = "opencode", Title = "OpenCode (free models)", Backend = ModelBackend.OpenCode, BaseUrl = new("http://127.0.0.1"),
        DefaultModel = "deepseek-v4.1-flash-free",
        Models = ["deepseek-v4.1-flash-free", "mimo-v2.6-flash-free", "nemotron-3.5-super-vl-free", "hy4-flash-free"],
        KeyHelpUrl = new("https://opencode.ai/download"), TextOnlyModels = ["deepseek-v4.1-flash-free", "hy4-flash-free"],
        SetupNote = "Install OpenCode from opencode.ai; its free models need no account or key. Wlide runs it in the background. Any model OpenCode can use works too, like github-copilot/<model>.",
    };

    public static readonly IReadOnlyList<ModelPreset> All =
        [OpenCode, MiniMax, DeepSeek, Kimi, OpenRouter, OpenAI, Gemini, Groq, Anthropic, Ollama, LMStudio, Custom, CustomOpenAI];

    public static ModelPreset? Preset(string id) => All.FirstOrDefault(p => p.Id == id);

    /// The preset a saved base URL belongs to (a custom one when none matches). Local servers match by port too.
    public static ModelPreset Preset(Uri baseUrl, ModelBackend backend)
    {
        if (backend == ModelBackend.Ollama) return Ollama;
        var target = EndpointKey(baseUrl);
        return All.FirstOrDefault(p => p != Custom && p != CustomOpenAI && p.Backend == backend && EndpointKey(p.BaseUrl) == target)
            ?? (backend == ModelBackend.OpenAI ? CustomOpenAI : Custom);
    }

    /// Host (loopback spellings and trailing dots unified) plus port.
    private static string EndpointKey(Uri url) =>
        $"{(HttpModelConfig.IsLoopback(url) ? "localhost" : HttpModelConfig.NormalizedHost(url))}:{HttpModelConfig.Port(url)}";

    public bool IsTextOnly(string model) =>
        TextOnlyModels.Contains(model.Trim(), StringComparer.OrdinalIgnoreCase);

    /// A configuration for this preset. `baseUrl` overrides the preset's. The key is dropped for Ollama.
    public HttpModelConfig MakeConfig(string? model = null, string apiKey = "", string systemPrompt = "", Uri? baseUrl = null)
    {
        var name = model ?? DefaultModel;
        var url = baseUrl ?? BaseUrl;
        return new HttpModelConfig(Backend, url, name, Backend == ModelBackend.Ollama ? "" : apiKey, systemPrompt,
            apiKeyHeader: ApiKeyHeader,
            reasoningEffort: ReasoningEffortLadder.Start(name, ReasoningEffort, url),
            sendsImages: !IsTextOnly(name), extraHeaders: ExtraHeaders);
    }
}

/// The `reasoning_effort` values to try, lowest first, when a server rejects the one sent. A rejected "low"
/// (or any value not on the ladder) drops the field instead.
public static class ReasoningEffortLadder
{
    private static readonly string[] Steps = ["none", "minimal", "low"];

    /// The next value to try after `effort` was rejected, or null when the ladder is exhausted.
    public static string? Next(string? effort)
    {
        int i = Position(effort);
        return i >= 0 && i + 1 < Steps.Length ? Steps[i + 1] : null;
    }

    /// For Gemini with "none" configured, the lowest level the model accepts, so the first request isn't rejected.
    public static string? Start(string model, string? configured, Uri baseUrl)
    {
        if (configured?.ToLowerInvariant() != "none"
            || HttpModelConfig.NormalizedHost(baseUrl) != "generativelanguage.googleapis.com"
            || GeminiVersion(model) is not var (major, minor)) return configured;
        bool flash = model.Contains("flash", StringComparison.OrdinalIgnoreCase);
        return major switch
        {
            >= 4 => "low",
            3 when flash => minor >= 8 ? "low" : "minimal",
            _ => configured,
        };
    }

    /// `remembered` when it is further down the ladder than `configured`; otherwise `configured`.
    internal static string? Resolved(string? configured, string? remembered)
    {
        int from = Position(configured), to = Position(remembered);
        return from >= 0 && to > from ? Steps[to] : configured;
    }

    private static int Position(string? effort) =>
        effort is null ? -1 : Array.IndexOf(Steps, effort.ToLowerInvariant());

    /// `gemini-3.8-flash` → (3, 8); `models/gemini-4-x` → (4, 0).
    private static (int, int)? GeminiVersion(string model)
    {
        var id = model.ToLowerInvariant();
        int at = id.IndexOf("gemini-", StringComparison.Ordinal);
        if (at < 0) return null;
        var numbers = new string(id[(at + 7)..].TakeWhile(c => char.IsAsciiDigit(c) || c == '.').ToArray()).Split('.');
        if (!int.TryParse(numbers[0], CultureInfo.InvariantCulture, out int major)) return null;
        int minor = 0;
        if (numbers.Length > 1) int.TryParse(numbers[1], CultureInfo.InvariantCulture, out minor);
        return (major, minor);
    }
}

/// Where `ReasoningEffortStore` persists (the app supplies a JSON file). `Set(key, null)` removes.
public interface IEffortPersistence
{
    string? Get(string key);
    void Set(string key, string? value);
}

public sealed class InMemoryEffortPersistence : IEffortPersistence
{
    private readonly Dictionary<string, string> values = [];
    public string? Get(string key) { lock (values) return values.GetValueOrDefault(key); }
    public void Set(string key, string? value)
    {
        lock (values)
        {
            if (value is null) values.Remove(key);
            else values[key] = value;
        }
    }
}

/// Remembers across launches, per server and model, the `reasoning_effort` the ladder settled on, so the next
/// launch doesn't pay for the rejected requests again. Stores nothing else, never the API key.
public sealed class ReasoningEffortStore(IEffortPersistence? persistence)
{
    /// Backed by memory.
    public ReasoningEffortStore() : this(new InMemoryEffortPersistence()) { }

    /// Remembers nothing.
    public static readonly ReasoningEffortStore InMemoryOnly = new(null);

    internal const string KeyPrefix = "httpModel.reasoningEffort.";

    internal static string Key(HttpModelConfig config) =>
        $"{KeyPrefix}{HttpModelConfig.ServerKey(config.BaseUrl)}|{config.Model}";

    internal string? Effort(HttpModelConfig config) => persistence?.Get(Key(config));
    internal void Remember(string effort, HttpModelConfig config) => persistence?.Set(Key(config), effort);
    internal void Forget(HttpModelConfig config) => persistence?.Set(Key(config), null);
}

/// Outcome of `HttpModelSession.TestConnection` (Settings' Test button).
/// FirstTokenMs: request sent → first streamed text. TotalMs: request sent → reply finished (or failed).
public sealed record ModelConnectionTest(bool Ok, int? FirstTokenMs, int? TotalMs, string Message);

/// Configuration problems reported by `HttpModelSession.Start()` / `Restart()` (as ModelSessionException).
public abstract record HttpModelSessionError
{
    public sealed record NotConfigured : HttpModelSessionError;
    public sealed record MissingApiKey(string Provider) : HttpModelSessionError;
    public sealed record MissingModel(string Provider) : HttpModelSessionError;
    public sealed record InvalidBaseUrl(string Provider) : HttpModelSessionError;
    /// A plain http:// base URL on the internet while an API key would be sent.
    public sealed record InsecureBaseUrl(string Provider) : HttpModelSessionError;
    /// ClaudeCode was passed to the HTTP backend.
    public sealed record UnsupportedBackend : HttpModelSessionError;

    public string Message => this switch
    {
        MissingApiKey e => $"Add your {e.Provider} API key in Wlide Settings.",
        MissingModel e => $"Choose a {e.Provider} model in Wlide Settings.",
        InvalidBaseUrl e => $"The {e.Provider} base URL isn't valid. Check it in Wlide Settings.",
        InsecureBaseUrl e => $"The {e.Provider} base URL uses http://, which would send your API key unencrypted. Use https:// (or remove the key for a server that doesn't need one) in Wlide Settings.",
        UnsupportedBackend => "This provider can't be used over HTTP. Choose an API provider (MiniMax, DeepSeek, Kimi, OpenRouter, OpenAI, Gemini, Groq, Anthropic, Ollama, LM Studio or another compatible API) in Wlide Settings.",
        _ => "Choose a model provider and add its API key in Wlide Settings.",
    };

    public ModelSessionException ToException() => new(ModelSessionErrorKind.Configuration, Message);
}
