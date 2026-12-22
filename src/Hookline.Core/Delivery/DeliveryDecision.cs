namespace Hookline.Core.Delivery;

public enum DeliveryVerdict
{
    Succeeded,
    Retry,
    Dead,
}

/// <summary>What to do with a delivery after an attempt.</summary>
public sealed record DeliveryDecision(DeliveryVerdict Verdict, TimeSpan RetryIn, bool DisableEndpoint)
{
    private const int StatusGone = 410;

    public static DeliveryDecision For(AttemptResult result, int attempt, RetryPolicy policy, double jitter)
    {
        if (result is { Outcome: AttemptOutcome.Responded, StatusCode: >= 200 and < 300 })
        {
            return Final(DeliveryVerdict.Succeeded);
        }

        // 410 is how a receiver says "stop calling me" in the Standard Webhooks specification.
        if (result.StatusCode == StatusGone)
        {
            return Final(DeliveryVerdict.Dead) with { DisableEndpoint = true };
        }

        if (attempt >= policy.MaxAttempts)
        {
            return Final(DeliveryVerdict.Dead);
        }

        return new DeliveryDecision(
            DeliveryVerdict.Retry,
            policy.DelayAfter(attempt, jitter, result.RetryAfter),
            DisableEndpoint: false);
    }

    private static DeliveryDecision Final(DeliveryVerdict verdict) =>
        new(verdict, TimeSpan.Zero, DisableEndpoint: false);
}
