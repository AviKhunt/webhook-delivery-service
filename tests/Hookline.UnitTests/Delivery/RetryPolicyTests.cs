using Hookline.Core.Delivery;

namespace Hookline.UnitTests.Delivery;

public sealed class RetryPolicyTests
{
    private const double NoJitterReduction = 1.0;
    private static readonly RetryPolicy Policy = new(
        MaxAttempts: 8, BaseDelay: TimeSpan.FromSeconds(5), Multiplier: 4, MaxDelay: TimeSpan.FromHours(6));

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 20)]
    [InlineData(3, 80)]
    [InlineData(4, 320)]
    [InlineData(7, 20480)]
    [InlineData(8, 21600)]
    [InlineData(5000, 21600)]
    public void DelayAfter_GrowsExponentiallyUpToTheCap(int attempt, int expectedSeconds) =>
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), Policy.DelayAfter(attempt, NoJitterReduction));

    [Theory]
    [InlineData(0.0, 10)]
    [InlineData(0.5, 15)]
    [InlineData(1.0, 20)]
    public void DelayAfter_SpreadsRetriesAcrossTheUpperHalfOfTheWindow(double jitter, int expectedSeconds) =>
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), Policy.DelayAfter(2, jitter));

    [Theory]
    [InlineData(60, 60)]
    [InlineData(1, 5)]
    [InlineData(999_999, 21600)]
    public void DelayAfter_HonoursRetryAfterWithinBounds(int retryAfterSeconds, int expectedSeconds) =>
        Assert.Equal(
            TimeSpan.FromSeconds(expectedSeconds),
            Policy.DelayAfter(1, NoJitterReduction, TimeSpan.FromSeconds(retryAfterSeconds)));
}
