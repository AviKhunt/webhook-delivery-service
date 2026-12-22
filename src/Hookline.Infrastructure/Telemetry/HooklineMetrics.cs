using System.Diagnostics.Metrics;
using Hookline.Core.Delivery;
using Hookline.Infrastructure.Delivery;

namespace Hookline.Infrastructure.Telemetry;

public sealed class HooklineMetrics
{
    public const string MeterName = "Hookline";

    private readonly Counter<long> _messages;
    private readonly Counter<long> _leasesLost;
    private readonly Counter<long> _gaveUpWaiting;
    private readonly Histogram<double> _attemptDuration;
    private readonly Histogram<double> _dispatchLag;
    private QueueDepth _depth = new(0, 0);

    public HooklineMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        _messages = meter.CreateCounter<long>("hookline.messages.accepted", "{message}", "Messages accepted by the API.");
        _leasesLost = meter.CreateCounter<long>(
            "hookline.leases.lost", "{lease}", "Results discarded because another worker had taken over.");
        _gaveUpWaiting = meter.CreateCounter<long>(
            "hookline.deliveries.expired", "{delivery}", "Deliveries given up on because they waited too long.");
        _attemptDuration = meter.CreateHistogram<double>(
            "hookline.attempt.duration", "s", "Time spent on one webhook request, tagged with its verdict.");
        _dispatchLag = meter.CreateHistogram<double>(
            "hookline.dispatch.lag", "s", "Time from queueing a delivery to its first attempt.");
        meter.CreateObservableGauge("hookline.queue.pending", () => _depth.Pending, "{delivery}", "Unfinished deliveries.");
        meter.CreateObservableGauge(
            "hookline.queue.oldest_due", () => _depth.OldestDueSeconds, "s", "How overdue the oldest delivery is.");
    }

    public void MessageAccepted() => _messages.Add(1);

    public void LeaseLost() => _leasesLost.Add(1);

    public void GaveUpWaiting(int count) => _gaveUpWaiting.Add(count);

    public void AttemptFinished(DeliveryVerdict verdict, TimeSpan duration) =>
        _attemptDuration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("verdict", Tag(verdict)));

    public void Dispatched(TimeSpan lag) => _dispatchLag.Record(lag.TotalSeconds);

    public void QueueMeasured(QueueDepth depth) => _depth = depth;

    private static string Tag(DeliveryVerdict verdict) => verdict switch
    {
        DeliveryVerdict.Succeeded => "succeeded",
        DeliveryVerdict.Retry => "retry",
        _ => "dead",
    };
}
