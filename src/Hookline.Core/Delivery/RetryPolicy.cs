namespace Hookline.Core.Delivery;

/// <summary>Exponential backoff with jitter, capped, and aware of a receiver's <c>Retry-After</c>.</summary>
public sealed record RetryPolicy(int MaxAttempts, TimeSpan BaseDelay, double Multiplier, TimeSpan MaxDelay)
{
    /// <param name="attempt">The attempt that just failed, starting at 1.</param>
    /// <param name="jitter">A random value from 0 to 1. It spreads retries over the upper half of the window.</param>
    /// <param name="retryAfter">The delay the receiver asked for, if any.</param>
    public TimeSpan DelayAfter(int attempt, double jitter, TimeSpan? retryAfter = null)
    {
        // Math.Pow overflows to infinity for very large attempts, and Math.Min then picks the cap.
        var window = Math.Min(
            MaxDelay.TotalSeconds,
            BaseDelay.TotalSeconds * Math.Pow(Multiplier, attempt - 1));
        var backoff = (window / 2) + (window / 2 * jitter);
        var requested = Math.Min(MaxDelay.TotalSeconds, retryAfter?.TotalSeconds ?? 0);

        return TimeSpan.FromSeconds(Math.Max(backoff, requested));
    }
}
