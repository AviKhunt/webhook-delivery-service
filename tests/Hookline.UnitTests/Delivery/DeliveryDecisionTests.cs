using Hookline.Core.Delivery;

namespace Hookline.UnitTests.Delivery;

public sealed class DeliveryDecisionTests
{
    private static readonly RetryPolicy Policy = new(
        MaxAttempts: 3, BaseDelay: TimeSpan.FromSeconds(10), Multiplier: 2, MaxDelay: TimeSpan.FromHours(1));

    [Theory]
    [InlineData(200, DeliveryVerdict.Succeeded)]
    [InlineData(204, DeliveryVerdict.Succeeded)]
    [InlineData(299, DeliveryVerdict.Succeeded)]
    [InlineData(301, DeliveryVerdict.Retry)]
    [InlineData(400, DeliveryVerdict.Retry)]
    [InlineData(404, DeliveryVerdict.Retry)]
    [InlineData(429, DeliveryVerdict.Retry)]
    [InlineData(500, DeliveryVerdict.Retry)]
    [InlineData(503, DeliveryVerdict.Retry)]
    public void For_MapsStatusCodeToVerdict(int statusCode, DeliveryVerdict expected) =>
        Assert.Equal(expected, Decide(Responded(statusCode), attempt: 1).Verdict);

    [Theory]
    [InlineData(AttemptOutcome.TimedOut)]
    [InlineData(AttemptOutcome.ConnectionFailed)]
    public void For_RetriesTransientTransportFailures(AttemptOutcome outcome)
    {
        var decision = Decide(new AttemptResult(outcome, Duration: TimeSpan.Zero), attempt: 2);

        Assert.Equal(DeliveryVerdict.Retry, decision.Verdict);
        Assert.Equal(TimeSpan.FromSeconds(20), decision.RetryIn);
    }

    [Fact]
    public void For_DeadLettersOnceAttemptsAreExhausted()
    {
        var decision = Decide(Responded(500), attempt: 3);

        Assert.Equal(DeliveryVerdict.Dead, decision.Verdict);
        Assert.False(decision.DisableEndpoint);
    }

    [Fact]
    public void For_SucceedsOnTheFinalAttempt() =>
        Assert.Equal(DeliveryVerdict.Succeeded, Decide(Responded(200), attempt: 3).Verdict);

    [Fact]
    public void For_StopsAndDisablesTheEndpoint_WhenReceiverSaysGone()
    {
        var decision = Decide(Responded(410), attempt: 1);

        Assert.Equal(DeliveryVerdict.Dead, decision.Verdict);
        Assert.True(decision.DisableEndpoint);
    }

    private static AttemptResult Responded(int statusCode) =>
        new(AttemptOutcome.Responded, TimeSpan.FromMilliseconds(12), statusCode);

    private static DeliveryDecision Decide(AttemptResult result, int attempt) =>
        DeliveryDecision.For(result, attempt, Policy, jitter: 1.0);
}
