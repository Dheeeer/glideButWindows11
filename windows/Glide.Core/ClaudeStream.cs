using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Glide.Core;

/// Lenient field access: a missing or differently typed value is null, never an exception.
internal static class CliJson
{
    public static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static JsonElement? Get(this JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) ? v : null;
    public static JsonElement? Obj(this JsonElement? e, string name) =>
        e.Get(name) is { ValueKind: JsonValueKind.Object } v ? v : null;
    public static string? Str(this JsonElement? e, string name) =>
        e.Get(name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    public static int? Int(this JsonElement? e, string name) =>
        e.Num(name) is { } d ? (int)Math.Clamp(d, int.MinValue, int.MaxValue) : null;
    public static double? Num(this JsonElement? e, string name) =>
        e.Get(name) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var d) ? d : null;
    public static bool? Bool(this JsonElement? e, string name) =>
        e.Get(name)?.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };

    /// The JSON object in `text`, or null.
    public static JsonElement? ParseObject(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }
}

/// Decodes lines of `claude -p --output-format stream-json --verbose --include-partial-messages`.
public static class ClaudeStreamDecoder
{
    /// Returns null for blank or non-JSON lines.
    public static ModelEvent? Decode(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || CliJson.ParseObject(trimmed) is not { } root) return null;
        JsonElement? obj = root;
        if (obj.Str("type") is not { } type) return null;

        switch (type)
        {
            case "system":
                return obj.Str("subtype") == "init"
                    ? new ModelEvent.Initialized(obj.Str("session_id") ?? "", obj.Str("model") ?? "")
                    : new ModelEvent.Other("system/" + (obj.Str("subtype") ?? ""));

            case "stream_event":
                var ev = obj.Obj("event");
                return ev.Str("type") switch
                {
                    null => new ModelEvent.Other("stream_event"),
                    "message_start" => new ModelEvent.MessageStart(),
                    "content_block_start" => new ModelEvent.BlockStart(ev.Obj("content_block").Str("type") ?? "unknown"),
                    "content_block_delta" => ev.Obj("delta") is var delta && delta.Str("type") == "text_delta" && delta.Str("text") is { } t
                        ? new ModelEvent.TextDelta(t)
                        : new ModelEvent.Other("stream_event/content_block_delta"),
                    "message_stop" => new ModelEvent.MessageStop(),
                    var other => new ModelEvent.Other("stream_event/" + other),
                };

            case "assistant":
                if (obj.Obj("message") is not { } message) return new ModelEvent.Other("assistant");
                JsonElement? m = message;
                var text = m.Get("content") is { ValueKind: JsonValueKind.Array } content
                    ? string.Concat(content.EnumerateArray().Select(b => (JsonElement?)b)
                        .Where(b => b.Str("type") == "text").Select(b => b.Str("text")))
                    : "";
                return new ModelEvent.Assistant(text, m.Str("model") == "<synthetic>");

            case "result":
                var usage = obj.Obj("usage");
                var subtype = obj.Str("subtype") ?? "";
                var result = obj.Str("result");
                if (result is null && obj.Get("errors") is { ValueKind: JsonValueKind.Array } errors && errors.GetArrayLength() > 0
                    && errors.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String))
                    result = string.Join("; ", errors.EnumerateArray().Select(e => e.GetString()));
                return new ModelEvent.Result(new TurnResult
                {
                    IsError = obj.Bool("is_error") ?? subtype.StartsWith("error", StringComparison.Ordinal),
                    Subtype = subtype,
                    Text = result,
                    DurationMs = obj.Int("duration_ms"),
                    ApiDurationMs = obj.Int("duration_api_ms"),
                    CostUsd = obj.Num("total_cost_usd"),
                    InputTokens = usage.Int("input_tokens"),
                    OutputTokens = usage.Int("output_tokens"),
                    CacheReadTokens = usage.Int("cache_read_input_tokens"),
                    CacheCreationTokens = usage.Int("cache_creation_input_tokens"),
                    TerminalReason = obj.Str("terminal_reason"),
                });

            case "control_response":
                var response = obj.Obj("response");
                return new ModelEvent.ControlResponse(response.Str("request_id"), response.Str("subtype") == "success", response.Str("error"));

            case "control_request":
                return new ModelEvent.ControlRequest(obj.Str("request_id") ?? "", obj.Obj("request").Str("subtype") ?? "");

            default:
                return new ModelEvent.Other(type);
        }
    }
}

/// How a user message is delivered relative to a turn that is already running.
public enum MessagePriority
{
    /// Interrupt the running turn and handle this message now.
    Now,
    /// Handle after the running turn (default).
    Next,
    Later,
}

public static class ClaudeStreamEncoder
{
    /// A user message line for `--input-format stream-json`. The image (if any) goes before the text.
    public static string UserMessage(string text, byte[]? imageJpeg = null, MessagePriority? priority = null)
    {
        var content = new JsonArray();
        if (imageJpeg is not null)
            content.Add((JsonNode)new JsonObject
            {
                ["type"] = "image",
                ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "image/jpeg", ["data"] = Convert.ToBase64String(imageJpeg) },
            });
        content.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = text });
        var obj = new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = content },
            ["parent_tool_use_id"] = null,
        };
        if (priority is { } p) obj["priority"] = p.ToString().ToLowerInvariant();
        return JsonLine(obj);
    }

    /// Interrupts the running turn.
    public static string Interrupt(string requestId) => JsonLine(new JsonObject
    {
        ["type"] = "control_request", ["request_id"] = requestId, ["request"] = new JsonObject { ["subtype"] = "interrupt" },
    });

    /// Declines a control request we don't support (keeps the CLI from waiting forever).
    public static string ControlError(string requestId, string message) => JsonLine(new JsonObject
    {
        ["type"] = "control_response",
        ["response"] = new JsonObject { ["subtype"] = "error", ["request_id"] = requestId, ["error"] = message },
    });

    internal static string JsonLine(JsonObject obj) => obj.ToJsonString(CliJson.Relaxed) + "\n";
}

/// Everything needed to launch the Claude Code CLI as Glide's model backend.
/// Model: "haiku", "sonnet", "opus" or a full id. Effort: "low" … "max".
public sealed record ClaudeLaunchConfig(string ExecutablePath, string Model, string Effort, string SystemPrompt, string WorkingDirectory)
{
    public IReadOnlyList<string> ExtraArguments { get; init; } = [];
    /// Arguments that must precede the flags (a script for an interpreter).
    public IReadOnlyList<string> LeadingArguments { get; init; } = [];

    // Value equality including the lists: a standby is promoted only if nothing changed.
    public bool Equals(ClaudeLaunchConfig? o) => o is not null && ExecutablePath == o.ExecutablePath && Model == o.Model
        && Effort == o.Effort && SystemPrompt == o.SystemPrompt && WorkingDirectory == o.WorkingDirectory
        && ExtraArguments.SequenceEqual(o.ExtraArguments) && LeadingArguments.SequenceEqual(o.LeadingArguments);
    public override int GetHashCode() => HashCode.Combine(ExecutablePath, Model, Effort, SystemPrompt, WorkingDirectory);

    /// The CLI flags, tuned for latency: a persistent process with streaming input, token-level streaming,
    /// no tools, MCP servers, plugins, hooks, skills or CLAUDE.md, our own short system prompt, no session files.
    public List<string> Arguments() =>
    [
        .. LeadingArguments,
        "-p",
        "--input-format", "stream-json",
        "--output-format", "stream-json",
        "--verbose",
        "--include-partial-messages",
        "--model", Model,
        "--effort", Effort,
        "--tools", "",
        "--strict-mcp-config",
        "--mcp-config", """{"mcpServers":{}}""",
        "--safe-mode",
        "--disable-slash-commands",
        "--no-session-persistence",
        "--system-prompt", SystemPrompt,
        .. ExtraArguments,
    ];

    /// The user's environment minus variables that would make the CLI think it is nested inside another
    /// Claude Code session, plus a PATH that finds `claude`. `CLAUDE_CODE_*` is dropped except for the
    /// user's configuration (provider, credentials, certificates, Git Bash location).
    public static Dictionary<string, string> SanitizedEnvironment(IReadOnlyDictionary<string, string> baseEnv, bool? windows = null)
    {
        bool win = windows ?? OperatingSystem.IsWindows();
        var comparer = win ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var cmp = win ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var env = new Dictionary<string, string>(comparer);
        foreach (var (key, value) in baseEnv)
        {
            bool keep = key.StartsWith("CLAUDE_CODE_", cmp)
                ? IsUserConfiguration(key.ToUpperInvariant())
                : !(key.Equals("CLAUDECODE", cmp) || key.Equals("CLAUDE_PID", cmp) || key.StartsWith("CLAUDE_AGENT_SDK", cmp)
                    || key.Equals("CLAUDE_EFFORT", cmp));
            if (keep) env[key] = value;
        }
        var home = env.GetValueOrDefault(win ? "USERPROFILE" : "HOME")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] extra = win
            ? [$@"{home}\.local\bin", $@"{home}\.claude\local", .. env.GetValueOrDefault("APPDATA") is { } a ? new[] { $@"{a}\npm" } : []]
            : [$"{home}/.local/bin", $"{home}/.claude/local", "/usr/local/bin"];
        char sep = win ? ';' : ':';
        var current = (env.GetValueOrDefault("PATH") ?? (win ? "" : "/usr/bin:/bin:/usr/sbin:/sbin"))
            .Split(sep, StringSplitOptions.RemoveEmptyEntries);
        env["PATH"] = string.Join(sep, extra.Where(p => !current.Contains(p, comparer)).Concat(current));
        return env;
    }

    /// `CLAUDE_CODE_*` variables that are the user's own configuration rather than a parent session's.
    internal static bool IsUserConfiguration(string key) =>
        new[] { "CLAUDE_CODE_USE_", "CLAUDE_CODE_SKIP_", "CLAUDE_CODE_CLIENT_" }.Any(p => key.StartsWith(p, StringComparison.Ordinal))
        || key is "CLAUDE_CODE_OAUTH_TOKEN" or "CLAUDE_CODE_API_KEY_HELPER_TTL_MS" or "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"
            or "CLAUDE_CODE_GIT_BASH_PATH" or "CLAUDE_CODE_SHELL" or "CLAUDE_CODE_MAX_OUTPUT_TOKENS" or "CLAUDE_CODE_CERT_STORE";
}
