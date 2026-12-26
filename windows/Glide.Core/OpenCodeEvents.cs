using System.Text.Json;

namespace Glide.Core;

/// What one OpenCode server event means for the turn being run.
public abstract record OpenCodeTurnSignal
{
    /// Visible reply text (never the model's reasoning).
    public sealed record Text(string Value) : OpenCodeTurnSignal;
    /// The assistant message finished; `Finish` is OpenCode's reason ("stop", "length", …).
    public sealed record Usage(int? Input, int? Output, int? CacheRead, string? Finish) : OpenCodeTurnSignal;
    /// The session went idle: the turn is over.
    public sealed record Idle : OpenCodeTurnSignal;
    public sealed record Failed(string Message) : OpenCodeTurnSignal;
    /// OpenCode is retrying a failed request. Glide gives up instead: retries take minutes.
    public sealed record Retrying(string Message) : OpenCodeTurnSignal;
    /// The model called a tool and OpenCode asks whether it may run. Glide always rejects.
    public sealed record PermissionAsked(string RequestId, string Permission) : OpenCodeTurnSignal;
}

/// Reads the server-sent events of `opencode serve` (`GET /event`) for one session. Pure and synchronous.
/// Reply text is taken from text parts of assistant messages only: the user's own message and the model's
/// reasoning arrive through the same events.
public sealed class OpenCodeTurnReader(string sessionId)
{
    public string SessionId { get; } = sessionId;
    private readonly HashSet<string> assistantMessages = [], userMessages = [], reportedUsage = [];
    private readonly Dictionary<string, string> partTypes = [], partMessages = [];
    /// Characters of each text part already reported.
    private readonly Dictionary<string, int> emitted = [];
    /// Deltas for a part not announced yet, reported once it turns out to be reply text.
    private readonly Dictionary<string, List<(string MessageId, string Text)>> pending = [];

    /// Decodes one SSE line (`data: {...}`); other lines give nothing.
    public IReadOnlyList<OpenCodeTurnSignal> Read(string line)
    {
        var trimmed = line.Trim();
        return trimmed.StartsWith("data:", StringComparison.Ordinal) && CliJson.ParseObject(trimmed[5..].Trim()) is { } e ? Read(e) : [];
    }

    public IReadOnlyList<OpenCodeTurnSignal> Read(JsonElement root)
    {
        JsonElement? e = root;
        var properties = e.Obj("properties");
        if (e.Str("type") is not { } type || properties is null) return [];
        var session = properties.Str("sessionID") ?? properties.Obj("info").Str("sessionID") ?? properties.Obj("part").Str("sessionID");
        if (session != SessionId) return [];

        switch (type)
        {
            case "message.updated":
                return MessageUpdated(properties.Obj("info"));
            case "message.part.updated":
                return PartUpdated(properties.Obj("part"));
            case "message.part.delta":
                if ((properties.Str("field") ?? "text") != "text" || properties.Str("partID") is not { } partId
                    || properties.Str("messageID") is not { } messageId || properties.Str("delta") is not { Length: > 0 } delta) return [];
                if (!partTypes.TryGetValue(partId, out var partType))
                {
                    if (!pending.TryGetValue(partId, out var held)) pending[partId] = held = [];
                    held.Add((messageId, delta));
                    return [];
                }
                if (partType != "text" || !IsAssistant(messageId)) return [];
                emitted[partId] = emitted.GetValueOrDefault(partId) + delta.Length;
                return [new OpenCodeTurnSignal.Text(delta)];
            case "session.status":
                var status = properties.Obj("status");
                return status.Str("type") switch
                {
                    "idle" => [new OpenCodeTurnSignal.Idle()],
                    "retry" => [new OpenCodeTurnSignal.Retrying(status.Str("message") is { Length: > 0 } m ? m : "OpenCode is retrying a failed request.")],
                    _ => [],
                };
            case "session.idle":
                return [new OpenCodeTurnSignal.Idle()];
            case "permission.asked" or "permission.v2.asked":
                return properties.Str("id") is { Length: > 0 } id
                    ? [new OpenCodeTurnSignal.PermissionAsked(id, properties.Str("permission") ?? properties.Str("action") ?? "a tool")]
                    : [];
            case "session.error":
                var error = properties.Obj("error");
                return error.Str("name") == "MessageAbortedError" ? [] : [new OpenCodeTurnSignal.Failed(Message(error))];
            default:
                return [];
        }
    }

    // A part of a message whose role is not known yet counts as the reply unless it is the user's.
    private bool IsAssistant(string messageId) => assistantMessages.Contains(messageId) || !userMessages.Contains(messageId);

    private List<OpenCodeTurnSignal> MessageUpdated(JsonElement? info)
    {
        var signals = new List<OpenCodeTurnSignal>();
        if (info.Str("id") is not { } id) return signals;
        var role = info.Str("role");
        if (role == "user") userMessages.Add(id);
        if (role != "assistant") return signals;
        assistantMessages.Add(id);
        if (info.Obj("error") is { } error && ((JsonElement?)error).Str("name") != "MessageAbortedError")
            signals.Add(new OpenCodeTurnSignal.Failed(Message(error)));
        if (info.Obj("time").Get("completed") is not null && reportedUsage.Add(id))
        {
            var tokens = info.Obj("tokens");
            signals.Add(new OpenCodeTurnSignal.Usage(tokens.Int("input"), tokens.Int("output"), tokens.Obj("cache").Int("read"), info.Str("finish")));
        }
        return signals;
    }

    private List<OpenCodeTurnSignal> PartUpdated(JsonElement? part)
    {
        var signals = new List<OpenCodeTurnSignal>();
        if (part.Str("id") is not { } id || part.Str("type") is not { } type) return signals;
        var messageId = part.Str("messageID") ?? partMessages.GetValueOrDefault(id) ?? "";
        partTypes[id] = type;
        partMessages[id] = messageId;
        pending.Remove(id, out var waiting);
        if (type != "text" || !IsAssistant(messageId)) return signals;
        foreach (var delta in waiting ?? [])
        {
            emitted[id] = emitted.GetValueOrDefault(id) + delta.Text.Length;
            signals.Add(new OpenCodeTurnSignal.Text(delta.Text));
        }
        // A provider that doesn't stream sends the text whole: report what the deltas haven't.
        int done = emitted.GetValueOrDefault(id);
        if (part.Str("text") is { } full && full.Length > done)
        {
            if (char.IsLowSurrogate(full[done]) && done > 0) done--;
            emitted[id] = full.Length;
            signals.Add(new OpenCodeTurnSignal.Text(full[done..]));
        }
        return signals;
    }

    /// The message of an OpenCode error object (`{name, data: {message, …}}`).
    internal static string Message(JsonElement? error)
    {
        var message = (error.Obj("data").Str("message") ?? "").Trim();
        if (message.Length > 0) return message;
        return error.Str("name") is { Length: > 0 } name ? name : "OpenCode reported an error.";
    }
}
