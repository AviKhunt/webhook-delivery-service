using Hookline.Contracts;

namespace Hookline.Dashboard.Presentation;

/// <summary>
/// Bar heights for the hour chart. Arrived goes above the line and failed goes below it, on the same scale.
/// </summary>
public sealed record Timeline(double Baseline, IReadOnlyList<TimelineColumn> Columns)
{
    /// <summary>Where the line sits when there is nothing to show.</summary>
    private const double RestingShare = 0.75;

    public static Timeline From(IReadOnlyList<MinuteBucket> minutes, double height)
    {
        var highest = minutes.Select(m => m.Succeeded).DefaultIfEmpty().Max();
        var lowest = minutes.Select(m => m.Failed).DefaultIfEmpty().Max();
        var range = highest + lowest;
        var perAttempt = range == 0 ? 0 : height / range;

        return new Timeline(
            range == 0 ? height * RestingShare : highest * perAttempt,
            [.. minutes.Select(m => new TimelineColumn(m, m.Succeeded * perAttempt, m.Failed * perAttempt))]);
    }
}

public sealed record TimelineColumn(MinuteBucket Bucket, double ArrivedHeight, double FailedHeight);
