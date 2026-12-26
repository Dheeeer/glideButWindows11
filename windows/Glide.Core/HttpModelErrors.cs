using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;

namespace Glide.Core;

/// Connection-level problems (the counterpart of URLError codes).
internal enum TransportError
{
    CannotConnect, CannotFindHost, DnsLookupFailed, TimedOut, ConnectionLost, Offline, SecureConnectionFailed, BadUrl, Cancelled, Other,
}

/// Why a request failed (turned into a user-facing message by `HttpModelErrors.Message`).
internal abstract record HttpModelFailure
{
    /// HTTP status (null inside the stream), the API's error type, its message and a provider error code.
    public sealed record Api(int? Status, string? Type, string? Message, int? Code) : HttpModelFailure;
    public sealed record Transport(TransportError Code, string? Detail = null) : HttpModelFailure;
    /// The stream ended before the reply was complete.
    public sealed record Truncated : HttpModelFailure;
    public sealed record EmptyReply(string? StopReason) : HttpModelFailure;
    public sealed record InvalidResponse : HttpModelFailure;
    public sealed record InvalidRequest : HttpModelFailure;
    /// A redirect to another origin, never followed: the request carries the API key and the screen.
    public sealed record Redirected(string? Host) : HttpModelFailure;

    public HttpModelException ToException() => new(this);

    /// The optional request feature a 4xx response complains about, if `plan` sent it.
    public HttpModelFeature? RejectedFeature(HttpModelRequestPlan plan)
    {
        if (this is not Api { Status: { } status } api) return null;
        var lowered = (api.Message ?? "").ToLowerInvariant();
        bool Has(string s) => lowered.Contains(s, StringComparison.Ordinal);
        bool isRequestError = status is 400 or 422;
        // OpenAI reasoning models behind another host (Azure, proxies).
        if (isRequestError && plan.SendsMaxTokensField && Has("max_completion_tokens")) return HttpModelFeature.MaxTokensField;
        // Gemini: "Budget 0 is invalid. This model only works in thinking mode." A lower ladder step may be
        // rejected naming only the value; "low" isn't distinctive enough to match that way.
        if (plan.SendsReasoningField && isRequestError
            && (Has("reasoning") || Has("think") || Has("budget") || QuotesEffort(plan.Config.ReasoningEffort, lowered)))
            return HttpModelFeature.ReasoningEffort;
        if (plan.SendsThinkingField && status == 400 && (Has("think") || Has("output_config") || Has("effort")))
            return HttpModelFeature.ThinkingSetting;
        if (plan.SendsImages && plan.Messages.Any(m => m.Images.Any()))
        {
            bool mentionsImages = Has("image") || Has("vision") || Has("multimodal") || Has("multi-modal") || Has("content type");
            if (mentionsImages && status is 400 or 415 or 422) return HttpModelFeature.Images;
            // OpenRouter: "No endpoints found that support image input" (404).
            if (status == 404 && Has("image input")) return HttpModelFeature.Images;
            // Text-only models on some servers reject content arrays without saying "image" (Groq).
            bool newestHasImage = plan.Messages.LastOrDefault(m => m.Role == HttpRole.User)?.Images.Any() == true;
            if (newestHasImage && isRequestError && (Has("must be a string") || (Has("content") && Has("string"))))
                return HttpModelFeature.Images;
        }
        return null;
    }

    /// The parameter itself is unknown, so another value would be rejected too.
    public bool RejectsParameterItself =>
        this is Api { Message: { } message }
        && new[] { "unrecognized", "unsupported parameter", "unknown parameter", "unknown field", "unknown name", "extra inputs are not permitted" }
            .Any(s => message.Contains(s, StringComparison.OrdinalIgnoreCase));

    private static bool QuotesEffort(string? effort, string message)
    {
        var e = effort?.ToLowerInvariant();
        return e is "none" or "minimal" && (message.Contains($"'{e}'", StringComparison.Ordinal) || message.Contains($"\"{e}\"", StringComparison.Ordinal));
    }
}

internal sealed class HttpModelException(HttpModelFailure failure) : Exception("model request failed")
{
    public HttpModelFailure Failure { get; } = failure;
}

/// Optional parts of a request that some servers reject: each is dropped after a rejection, and the session
/// remembers that for the model.
internal enum HttpModelFeature
{
    ThinkingSetting,
    ReasoningEffort,
    Images,
    /// The `max_tokens` field name: `max_completion_tokens` is sent instead.
    MaxTokensField,
}

/// Lenient JSON access: a wrong shape is just "not there".
internal static class Json
{
    public static JsonElement? Parse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }
    public static JsonElement? Object(string text) => Parse(text) is { ValueKind: JsonValueKind.Object } o ? o : null;
    /// Gemini wraps its error bodies in an array.
    public static JsonElement? FirstObjectInArray(string text) =>
        Parse(text) is { ValueKind: JsonValueKind.Array } a && a.GetArrayLength() > 0 && a[0].ValueKind == JsonValueKind.Object ? a[0] : null;
    public static JsonElement? Get(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;
    public static JsonElement? Obj(this JsonElement e, string name) => e.Get(name) is { ValueKind: JsonValueKind.Object } v ? v : null;
    public static JsonElement? Arr(this JsonElement e, string name) => e.Get(name) is { ValueKind: JsonValueKind.Array } v ? v : null;
    public static string? Str(this JsonElement e, string name) => e.Get(name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    public static int? Int(this JsonElement e, string name)
    {
        if (e.Get(name) is not { ValueKind: JsonValueKind.Number } v) return null;
        if (v.TryGetInt32(out int i)) return i;
        return v.TryGetDouble(out double d) && double.IsFinite(d) ? (int)Math.Clamp(d, int.MinValue, int.MaxValue) : null;
    }
}

internal static class HttpModelErrors
{
    /// A failure for a non-2xx response.
    public static HttpModelFailure Failure(int status, string body)
    {
        if ((Json.Object(body) ?? Json.FirstObjectInArray(body)) is { } o && Failure(o, status) is { } failure) return failure;
        var trimmed = body.Trim();
        return new HttpModelFailure.Api(status, null, trimmed.Length == 0 ? null : trimmed, null);
    }

    /// The error inside a JSON body, if it holds one (Anthropic, OpenAI, Gemini, OpenRouter, Ollama, MiniMax
    /// and generic shapes).
    public static HttpModelFailure? Failure(JsonElement o, int? status)
    {
        if (o.Obj("error") is { } error)
            return new HttpModelFailure.Api(status, ErrorType(error), error.Str("message") ?? o.Str("message"), error.Int("code"));
        if (o.Str("error") is { } text)
            return new HttpModelFailure.Api(status, o.Str("type") == "error" ? null : o.Str("type"), text, null);
        if (o.Obj("base_resp") is { } resp && resp.Int("status_code") is { } code && code != 0)
            return new HttpModelFailure.Api(status, null, resp.Str("status_msg"), code);
        if (o.Str("type") == "error") return new HttpModelFailure.Api(status, null, o.Str("message"), null);
        if (status >= 400) return new HttpModelFailure.Api(status, null, o.Str("message") ?? o.Str("detail"), null);
        return null;
    }

    private static readonly string[] SpecificErrorCodes =
        ["invalid_api_key", "model_not_found", "insufficient_quota", "rate_limit_exceeded", "context_length_exceeded"];

    /// OpenAI's string `code` when more precise than a generic type, else `type`, else Gemini's `status`.
    private static string? ErrorType(JsonElement error)
    {
        var type = error.Str("type") is { Length: > 0 } t ? t : null;
        var code = error.Str("code") is { Length: > 0 } c ? c : null;
        if (code is not null && (type is null or "invalid_request_error" or "error") && (type is null || SpecificErrorCodes.Contains(code)))
            return code;
        return type ?? error.Str("status");
    }

    /// Gemini answers a bad key with HTTP 400.
    public static bool MessageSaysKeyIsInvalid(string? message)
    {
        var lowered = (message ?? "").ToLowerInvariant();
        bool Any(params string[] parts) => parts.Any(p => lowered.Contains(p, StringComparison.Ordinal));
        return Any("api key", "api_key", "apikey")
            && Any("invalid", "not valid", "incorrect", "expired", "missing", "no auth", "revoked",
                "pass a valid", "provide a valid", "requires a valid");
    }

    /// A specific, actionable message for the user. Never contains the API key.
    public static string Message(Exception error, HttpModelConfig config)
    {
        if (error is HttpModelException e) return Message(e.Failure, config);
        if (error is ModelSessionException s) return s.Message;
        var detail = SanitizedDetail(error.Message, config.ApiKey);
        return $"{config.ProviderName} failed." + (detail is null ? "" : $" Details: {detail}");
    }

    public static string Message(HttpModelFailure failure, HttpModelConfig config)
    {
        var provider = config.ProviderName;
        return failure switch
        {
            HttpModelFailure.Api a => ApiMessage(a, config),
            HttpModelFailure.Transport t => TransportMessage(t.Code, config, t.Detail),
            HttpModelFailure.Truncated => $"{provider} closed the connection before the reply finished. Try again.",
            HttpModelFailure.EmptyReply r => r.StopReason switch
            {
                "max_tokens" or "length" => $"{config.Model} used up its {config.MaxTokens} output tokens without replying. Try again.",
                "refusal" => $"{provider} declined to answer this request.",
                _ => $"{config.Model} returned an empty reply. Try again.",
            },
            HttpModelFailure.InvalidResponse => $"{provider} sent a reply Wlide couldn't read. Check the base URL in Wlide Settings.",
            HttpModelFailure.Redirected r => $"{provider} redirected the request to another server{(r.Host is null ? "" : $" ({r.Host})")}. Wlide doesn't follow that, so your API key and screen stay private. Check the base URL in Wlide Settings.",
            _ => $"Wlide couldn't build the request for {provider}. Check the model settings in Wlide Settings.",
        };
    }

    /// A message for a failed model-list request.
    public static string ListingMessage(int status, string body, Uri url, HttpModelConfig config)
    {
        var provider = config.ProviderName;
        if (status == 404)
        {
            var path = url.AbsolutePath;
            return $"{provider} doesn't offer a model list at {(path.Length == 0 ? config.HostDescription : path)} (404). Type the model name instead.";
        }
        if (status is 401 or 403 && config.TrimmedApiKey.Length == 0) return new HttpModelSessionError.MissingApiKey(provider).Message;
        if (config.Backend == ModelBackend.Ollama)
            return $"Ollama couldn't list its models (HTTP {status}). Check the Ollama URL in Wlide Settings.";
        return Message(Failure(status, body), config);
    }

    private static string ApiMessage(HttpModelFailure.Api api, HttpModelConfig config)
    {
        var (status, type, message, code) = api;
        var provider = config.ProviderName;
        var model = config.Model;
        var detail = SanitizedDetail(message, config.ApiKey);
        var details = detail is null ? "" : $" Details: {detail}";

        if (config.Backend == ModelBackend.Ollama)
        {
            var lowered = (message ?? "").ToLowerInvariant();
            bool Has(string s) => lowered.Contains(s, StringComparison.Ordinal);
            if (Has("page not found"))
                return $"The server at {config.HostDescription} doesn't look like Ollama (no /api/chat). Check the Ollama URL in Wlide Settings.";
            if (status == 404 || (Has("not found") && Has("model"))) return $"Ollama doesn't have {model}. Run: ollama pull {model}";
            if (status is 401 or 403) return $"Ollama needs you to sign in to use {model}. Run: ollama signin";
            if (Has("does not support") && Has("image"))
                return $"{model} can't read screenshots. Pick a vision model, or set screenshots to Never in Wlide Settings.";
            return $"Ollama couldn't run {model}." + details;
        }

        var effective = EffectiveStatus(status, type, code);
        if (effective is 400 or null && MessageSaysKeyIsInvalid(message)) effective = 401;
        return effective switch
        {
            401 => $"{provider} rejected the API key (invalid api key). Check it in Wlide Settings.",
            403 => $"{provider} rejected the API key (invalid api key), or it isn't allowed to use {model}. Check it in Wlide Settings.",
            402 => $"{provider} says the account can't pay for {model} (402). Top up or check your plan, then try again." + details,
            404 => $"{provider} couldn't find the model \"{model}\" (404). Check the model name and base URL in Wlide Settings." + details,
            413 => $"The request was too large for {provider} (413). Start a new conversation, or use fewer screenshots." + details,
            429 => $"{provider} is rate limiting requests (429). Wait a moment, then try again." + details,
            529 => $"{provider} is overloaded right now. Try again in a moment.",
            503 => $"{provider} is temporarily unavailable (503). Try again in a moment.",
            504 => $"{provider} took too long to answer (504). Try again.",
            >= 500 and <= 599 => $"{provider} had a server error (HTTP {effective}). Try again in a moment." + details,
            400 => $"{provider} rejected the request (400)." + details,
            { } other => $"{provider} returned an error (HTTP {other})." + details,
            null => $"{provider} reported an error." + details,
        };
    }

    /// The HTTP status that best describes an error, using the error type for in-stream errors.
    public static int? EffectiveStatus(int? status, string? type, int? code)
    {
        if (type == "overloaded_error") return 529;
        if (status is 401 or 403) return status;
        switch (type)
        {
            case "authentication_error": return 401;
            case "permission_error": return 403;
            case "billing_error": return 402;
            case "not_found_error": return 404;
            case "request_too_large": return 413;
            case "rate_limit_error": return 429;
            case "timeout_error": return 504;
            case "api_error": return status ?? 500;
            case "invalid_request_error": return status ?? 400;
            // OpenAI string codes and Gemini statuses.
            case "invalid_api_key" or "UNAUTHENTICATED": return 401;
            case "PERMISSION_DENIED": return 403;
            case "insufficient_quota": return 402;
            case "model_not_found" or "NOT_FOUND": return status ?? 404;
            case "rate_limit_exceeded" or "RESOURCE_EXHAUSTED": return 429;
            case "UNAVAILABLE": return status ?? 503;
            case "DEADLINE_EXCEEDED": return status ?? 504;
            case "INTERNAL": return status ?? 500;
            case "INVALID_ARGUMENT" or "FAILED_PRECONDITION" or "context_length_exceeded": return status ?? 400;
        }
        return code switch
        {
            // MiniMax `base_resp.status_code` values.
            1004 or 2049 => 401,
            1008 => 402,
            1002 or 1039 => 429,
            1000 or 1001 or 1013 => status ?? 500,
            2013 => status ?? 400,
            // OpenRouter and Gemini put the HTTP status in `code`.
            >= 400 and <= 599 when status is null => code,
            _ => status,
        };
    }

    /// Which kind of connection problem an exception from HttpClient is.
    public static HttpModelFailure.Transport TransportFailure(Exception error)
    {
        SocketException? socket = null;
        bool io = false, tls = false;
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            socket ??= e as SocketException;
            io |= e is IOException;
            tls |= e is AuthenticationException;
        }
        var kind = (error as HttpRequestException)?.HttpRequestError;
        TransportError code;
        if (socket?.SocketErrorCode is SocketError.NetworkDown or SocketError.NetworkUnreachable) code = TransportError.Offline;
        else if (kind == HttpRequestError.NameResolutionError || socket?.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
            code = TransportError.CannotFindHost;
        else if (kind == HttpRequestError.SecureConnectionError || tls) code = TransportError.SecureConnectionFailed;
        else if (kind == HttpRequestError.ConnectionError || socket?.SocketErrorCode is SocketError.ConnectionRefused or SocketError.HostUnreachable)
            code = TransportError.CannotConnect;
        else if (kind is HttpRequestError.ResponseEnded or HttpRequestError.HttpProtocolError || io || socket is not null)
            code = TransportError.ConnectionLost;
        else code = TransportError.Other;
        return new(code, code == TransportError.Other ? error.Message : null);
    }

    public static string TransportMessage(TransportError code, HttpModelConfig config, string? detail = null)
    {
        var provider = config.ProviderName;
        var host = config.HostDescription;
        var seconds = (int)Math.Round(config.RequestTimeout.TotalSeconds);
        bool ollama = config.Backend == ModelBackend.Ollama;
        switch (code)
        {
            case TransportError.CannotConnect or TransportError.CannotFindHost when ollama && config.IsLoopbackHost:
                return "Ollama isn't running. Open the Ollama app or run: ollama serve";
            case TransportError.CannotConnect when config.Backend == ModelBackend.OpenAI && config.IsLoopbackHost:
                return $"Couldn't connect to {provider} at {host}. Start its local server (in LM Studio: Developer tab, Start Server) and check the base URL in Wlide Settings.";
            case TransportError.CannotConnect:
                return ollama ? $"Couldn't connect to Ollama at {host}. Check that it's running and the URL in Wlide Settings."
                    : $"Couldn't connect to {host}. Check your internet connection and the base URL in Wlide Settings.";
            case TransportError.TimedOut:
                return ollama ? $"Ollama didn't respond within {seconds} s. The model may still be loading; try again in a moment."
                    : $"{provider} didn't respond within {seconds} s. Check your internet connection and try again.";
            case TransportError.Offline:
                return "You're offline. Check your internet connection and try again.";
            case TransportError.CannotFindHost or TransportError.DnsLookupFailed:
                return $"Couldn't find {host}. Check your internet connection and the base URL in Wlide Settings.";
            case TransportError.ConnectionLost:
                return $"The connection to {provider} was lost. Try again.";
            case TransportError.SecureConnectionFailed:
                return $"Couldn't make a secure connection to {host}. Check the base URL in Wlide Settings.";
            case TransportError.BadUrl:
                return $"The {provider} base URL isn't valid. Check it in Wlide Settings.";
            case TransportError.Cancelled:
                return $"The request to {provider} was cancelled.";
            default:
                var safe = SanitizedDetail(detail, config.ApiKey);
                return $"Couldn't reach {provider}{(safe is null ? "." : $": {safe}")}";
        }
    }

    /// A short, single-line excerpt safe to show: HTML pages are dropped, the API key is redacted, and if the
    /// text still echoes part of the key the detail is dropped entirely.
    public static string? SanitizedDetail(string? message, string secret, int limit = 240)
    {
        var raw = message?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        if (raw.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) || raw.Contains("<html", StringComparison.OrdinalIgnoreCase)) return null;
        var safe = Redacted(string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), secret);
        if (safe is null || safe.Length <= limit) return safe;
        int cut = limit - 1;
        if (char.IsHighSurrogate(safe[cut - 1])) cut--;
        return safe[..cut] + "…";
    }

    /// `text` with the secret replaced, or null if 10+ consecutive characters of it remain.
    public static string? Redacted(string text, string secret)
    {
        var key = secret.Trim();
        if (key.Length == 0) return text;
        var output = text.Replace(key, "[redacted]", StringComparison.Ordinal);
        const int window = 10;
        for (int start = 0; start + window <= key.Length; start++)
            if (output.Contains(key.Substring(start, window), StringComparison.Ordinal)) return null;
        return output;
    }
}
