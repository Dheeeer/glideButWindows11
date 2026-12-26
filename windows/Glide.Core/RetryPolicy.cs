using System.Globalization;

namespace Glide.Core;

/// When a failed model request is worth sending again. Pure: the transport asks after every failure that
/// happened before any visible text arrived (afterwards a line may already have run, so the turn ends).
/// Retried: a pooled connection closed while idle (at once), connection and TLS setup failures,
/// 500/502/503/504/529 (also inside the stream) and a cut-off stream (short backoff), and 429 only with a
/// wait of at most `MaxRetryAfter`. Never: auth, billing, other 4xx, redirects, timeouts, being offline.
internal sealed record HttpRetryPolicy
{
    /// Retries after the first attempt.
    public int MaxRetries { get; init; } = 2;
    /// No retry starts once this much time has passed since the first attempt (including the wait).
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(6);
    /// The wait before each retry (the last entry repeats), scaled by `Jitter`.
    public IReadOnlyList<TimeSpan> Backoff { get; init; } = [TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(1200)];
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromSeconds(3);
    /// So many clients don't retry in step.
    public Func<double> Jitter { get; init; } = () => 0.8 + Random.Shared.NextDouble() * 0.4;

    public static readonly HttpRetryPolicy Standard = new();
    /// Settings' Test button reports the first error as it is.
    public static readonly HttpRetryPolicy None = new() { MaxRetries = 0 };

    /// The wait before retrying, or null to fail. `attempt`: retries made so far. `serverIsLocal`: "can't
    /// connect" then means it isn't running.
    public TimeSpan? Decision(HttpModelFailure failure, TimeSpan? retryAfter, int attempt, TimeSpan elapsed,
        bool serverIsLocal = false)
    {
        if (attempt >= MaxRetries) return null;
        TimeSpan delay;
        switch (failure)
        {
            case HttpModelFailure.Transport { Code: TransportError.ConnectionLost }:
                delay = TimeSpan.Zero;
                break;
            case HttpModelFailure.Transport { Code: TransportError.CannotConnect } when serverIsLocal:
                return null;
            case HttpModelFailure.Transport { Code: TransportError.CannotConnect or TransportError.SecureConnectionFailed or TransportError.DnsLookupFailed }:
            case HttpModelFailure.Truncated:
                delay = BackoffDelay(attempt);
                break;
            case HttpModelFailure.Api api:
                switch (HttpModelErrors.EffectiveStatus(api.Status, api.Type, api.Code))
                {
                    case 500 or 502 or 503 or 504 or 529:
                        delay = BackoffDelay(attempt);
                        break;
                    case 429 when retryAfter is { } wait && wait <= MaxRetryAfter:
                        delay = wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
                        break;
                    default:
                        return null;
                }
                break;
            default:
                return null;
        }
        return elapsed + delay > Budget ? null : delay;
    }

    private TimeSpan BackoffDelay(int attempt) =>
        Backoff.Count == 0 ? TimeSpan.Zero : Backoff[Math.Min(attempt, Backoff.Count - 1)] * Math.Max(0, Jitter());

    /// A `Retry-After` header in seconds. HTTP dates are ignored (long waits are never retried anyway).
    /// Capped at a day, so a huge value can't overflow.
    public static TimeSpan? RetryAfter(string? header) =>
        double.TryParse(header?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
        && double.IsFinite(seconds) && seconds >= 0
            ? TimeSpan.FromMilliseconds(Math.Round(Math.Min(seconds, 86_400) * 1000))
            : null;
}
