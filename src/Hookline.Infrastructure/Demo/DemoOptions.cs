using System.ComponentModel.DataAnnotations;

namespace Hookline.Infrastructure.Demo;

/// <summary>
/// The public demo, where every visitor gets a small shop of their own for a while. Its limits apply to every tenant
/// of the deployment, so a demo should not share one with real customers.
/// </summary>
public sealed class DemoOptions : IValidatableObject
{
    public const string SectionName = "Demo";
    public const string ReceiverPath = "/demo/";

    /// <summary>The https address of this deployment. The demo is off while this is empty.</summary>
    public Uri? PublicUrl { get; init; }

    /// <summary>How many shops can exist at the same time.</summary>
    [Range(1, 1000)]
    public int MaxShops { get; init; } = 20;

    /// <summary>How many shops one address can open in an hour.</summary>
    [Range(1, 1000)]
    public int ShopsPerAddress { get; init; } = 5;

    /// <summary>How many events, replays and endpoint changes one shop can make in ten minutes.</summary>
    [Range(1, 100_000)]
    public int ChangesPerShop { get; init; } = 60;

    /// <summary>How many pages and files one address can load in ten minutes. A first visit loads about 45.</summary>
    [Range(1, 100_000)]
    public int PagesPerAddress { get; init; } = 400;

    /// <summary>How often a new shop receives another event.</summary>
    public TimeSpan EventInterval { get; init; } = TimeSpan.FromSeconds(4);

    public TimeSpan ShopLifetime { get; init; } = TimeSpan.FromHours(1);

    public bool Enabled => PublicUrl is not null;

    /// <summary>Where the demo receives its own webhooks. Null while the demo is off.</summary>
    public Uri? ReceiverUrl => PublicUrl is { IsAbsoluteUri: true } ? new Uri(PublicUrl, ReceiverPath) : null;

    /// <summary>Strangers use the demo, so it may only send webhooks to itself.</summary>
    public bool Allows(string? url) =>
        ReceiverUrl is not { } receiver || (Uri.TryCreate(url, UriKind.Absolute, out var uri) && receiver.IsBaseOf(uri));

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Enabled && ReceiverUrl?.Scheme != Uri.UriSchemeHttps)
        {
            yield return new ValidationResult($"{nameof(PublicUrl)} must be an https address.", [nameof(PublicUrl)]);
        }

        if (ShopLifetime <= TimeSpan.Zero || EventInterval <= TimeSpan.Zero)
        {
            yield return new ValidationResult(
                $"{nameof(ShopLifetime)} and {nameof(EventInterval)} must be positive.",
                [nameof(ShopLifetime), nameof(EventInterval)]);
        }
    }
}
