using System.Globalization;
using Hookline.Contracts;

namespace Hookline.Dashboard.Presentation;

/// <summary>The words the dashboard uses for what the API reports.</summary>
public static class Wording
{
    private const int BehindThresholdSeconds = 60;
    private const int JustNowSeconds = 5;

    /// <param name="resting">How many endpoints have an open circuit.</param>
    public static string Headline(StatsResponse stats, int endpointCount, int resting)
    {
        if (endpointCount == 0)
        {
            return "Add an endpoint to start receiving events.";
        }

        if (stats.OldestDueSeconds is >= BehindThresholdSeconds)
        {
            return $"Deliveries are running {Duration(TimeSpan.FromSeconds(stats.OldestDueSeconds.Value))} behind.";
        }

        if (resting > 0)
        {
            return resting == 1
                ? "1 endpoint isn't accepting events."
                : $"{Count(resting)} endpoints aren't accepting events.";
        }

        if (stats.Dead > 0)
        {
            return stats.Dead == 1
                ? "1 delivery gave up in the last hour."
                : $"{Count(stats.Dead)} deliveries gave up in the last hour.";
        }

        return stats.Succeeded + stats.Pending == 0
            ? "Nothing was sent in the last hour."
            : "Everything is arriving.";
    }

    public static string Status(DeliveryStatus status, int attempts) => status switch
    {
        DeliveryStatus.Succeeded => "Delivered",
        DeliveryStatus.Dead => "Gave up",
        _ => attempts == 0 ? "Waiting" : "Retrying",
    };

    public static string Count(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

    public static string Milliseconds(double? value) => value switch
    {
        null => "–",
        < 1 => "<1 ms",
        _ => string.Create(CultureInfo.InvariantCulture, $"{value:N0} ms"),
    };

    public static string Ago(DateTimeOffset moment, DateTimeOffset now)
    {
        var elapsed = now - moment;
        return elapsed.TotalSeconds < JustNowSeconds ? "just now" : $"{Duration(elapsed)} ago";
    }

    public static string Until(DateTimeOffset moment, DateTimeOffset now) =>
        moment <= now ? "now" : $"in {Duration(moment - now)}";

    /// <summary>Shortens a URL to the part that tells endpoints apart.</summary>
    public static string ShortUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Authority + uri.PathAndQuery.TrimEnd('/') : url;

    private static string Duration(TimeSpan duration) => duration switch
    {
        { TotalMinutes: < 1 } => $"{(int)duration.TotalSeconds} s",
        { TotalHours: < 1 } => $"{(int)duration.TotalMinutes} min",
        { TotalDays: < 1 } => $"{(int)duration.TotalHours} h",
        _ => $"{(int)duration.TotalDays} d",
    };
}
