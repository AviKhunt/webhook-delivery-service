namespace Hookline.Core.Delivery;

public enum AttemptOutcome
{
    /// <summary>The receiver returned an HTTP status.</summary>
    Responded,

    /// <summary>The receiver did not answer in time.</summary>
    TimedOut,

    /// <summary>DNS, TCP or TLS failed, or the connection dropped.</summary>
    ConnectionFailed,
}

/// <summary>What happened when a webhook was sent once.</summary>
public sealed record AttemptResult(
    AttemptOutcome Outcome,
    TimeSpan Duration,
    int? StatusCode = null,
    string? Error = null,
    string? ResponseBody = null,
    TimeSpan? RetryAfter = null);
