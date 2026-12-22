using Hookline.Contracts;
using Hookline.Dashboard.Presentation;

namespace Hookline.UnitTests.Dashboard;

public sealed class PresentationTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, 0, 0, 0, 0, null, "Add an endpoint to start receiving events.")]
    [InlineData(1, 0, 0, 0, 0, null, "Nothing was sent in the last hour.")]
    [InlineData(1, 0, 0, 90, 0, null, "Everything is arriving.")]
    [InlineData(1, 0, 4, 90, 0, 3.0, "Everything is arriving.")]
    [InlineData(3, 1, 4, 90, 0, null, "1 endpoint isn't accepting events.")]
    [InlineData(3, 2, 4, 90, 7, null, "2 endpoints aren't accepting events.")]
    [InlineData(1, 0, 0, 90, 1, null, "1 delivery gave up in the last hour.")]
    [InlineData(1, 0, 0, 90, 1200, null, "1,200 deliveries gave up in the last hour.")]
    [InlineData(1, 0, 500, 90, 2, 300.0, "Deliveries are running 5 min behind.")]
    public void Headline_LeadsWithTheMostUrgentFact(
        int endpoints, int resting, int pending, int succeeded, int dead, double? oldestDueSeconds, string expected)
    {
        var stats = new StatsResponse(pending, oldestDueSeconds, succeeded, dead, null, null, []);

        Assert.Equal(expected, Wording.Headline(stats, endpoints, resting));
    }

    [Theory]
    [InlineData(DeliveryStatus.Pending, 0, "Waiting")]
    [InlineData(DeliveryStatus.Pending, 2, "Retrying")]
    [InlineData(DeliveryStatus.Succeeded, 1, "Delivered")]
    [InlineData(DeliveryStatus.Dead, 8, "Gave up")]
    public void Status_UsesPlainWords(DeliveryStatus status, int attempts, string expected) =>
        Assert.Equal(expected, Wording.Status(status, attempts));

    [Theory]
    [InlineData(-3, "just now")]
    [InlineData(4, "just now")]
    [InlineData(42, "42 s ago")]
    [InlineData(150, "2 min ago")]
    [InlineData(7300, "2 h ago")]
    [InlineData(200_000, "2 d ago")]
    public void Ago_RoundsDownToOneUnit(int seconds, string expected) =>
        Assert.Equal(expected, Wording.Ago(Now.AddSeconds(-seconds), Now));

    [Theory]
    [InlineData(null, "–")]
    [InlineData(0.0, "<1 ms")]
    [InlineData(1.4, "1 ms")]
    [InlineData(12_345.0, "12,345 ms")]
    public void Milliseconds_NeverClaimsThatSomethingTookNoTime(double? value, string expected) =>
        Assert.Equal(expected, Wording.Milliseconds(value));

    [Fact]
    public void Timeline_ScalesBothDirectionsAlike_AndFitsTheFrame()
    {
        MinuteBucket[] minutes = [new(Now, 30, 0), new(Now.AddMinutes(1), 15, 10), new(Now.AddMinutes(2), 0, 0)];

        var timeline = Timeline.From(minutes, height: 100);

        Assert.Equal(75, timeline.Baseline, precision: 6);
        Assert.Equal([75, 37.5, 0], timeline.Columns.Select(c => c.ArrivedHeight));
        Assert.Equal([0, 25, 0], timeline.Columns.Select(c => c.FailedHeight));
    }

    [Fact]
    public void Timeline_IsAFlatLine_WhenNothingHappened()
    {
        var timeline = Timeline.From([new(Now, 0, 0)], height: 100);

        Assert.All(timeline.Columns, column => Assert.Equal((0, 0), (column.ArrivedHeight, column.FailedHeight)));
        Assert.InRange(timeline.Baseline, 0, 100);
    }
}
