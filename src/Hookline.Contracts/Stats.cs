namespace Hookline.Contracts;

/// <summary>A tenant's delivery health over the last hour.</summary>
public sealed record StatsResponse(
    int Pending,
    double? OldestDueSeconds,
    int Succeeded,
    int Dead,
    double? MedianMs,
    double? P95Ms,
    IReadOnlyList<MinuteBucket> Minutes);

public sealed record MinuteBucket(DateTimeOffset Minute, int Succeeded, int Failed);
