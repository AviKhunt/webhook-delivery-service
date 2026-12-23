using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Hookline.Api.Authentication;
using Hookline.Infrastructure.Demo;
using Microsoft.Extensions.Options;

namespace Hookline.Api.Http;

internal sealed class RateLimitOptions
{
    public const string SectionName = "RateLimit";

    /// <summary>The sustained rate for one tenant on one API instance. Short bursts may reach twice this.</summary>
    [Range(1, 1_000_000)]
    public int PermitsPerSecond { get; init; } = 200;
}

internal static class RateLimiting
{
    public const string PolicyName = "per-caller";
    public const string DemoPolicyName = "demo-shops-per-address";
    private const int BurstFactor = 2;
    private const int IPv6NetworkBytes = 8;
    private static readonly TimeSpan DemoWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DemoShopWindow = TimeSpan.FromHours(1);

    public static IServiceCollection AddApiRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RateLimitOptions>().Bind(configuration.GetSection(RateLimitOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();

        return services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.OnRejected = (context, _) =>
            {
                var wait = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : TimeSpan.FromSeconds(1);
                context.HttpContext.Response.Headers.RetryAfter =
                    Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                return ValueTask.CompletedTask;
            };
            limiter.AddPolicy(PolicyName, context =>
            {
                var permits = context.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value.PermitsPerSecond;
                return RateLimitPartition.GetTokenBucketLimiter(CallerOf(context), _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = permits * BurstFactor,
                    TokensPerPeriod = permits,
                    ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                });
            });
            limiter.AddPolicy(DemoPolicyName, context =>
                PerWindow(AddressOf(context), DemoOf(context).ShopsPerAddress, DemoShopWindow));
            limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(DemoLimitOf);
        });
    }

    /// <summary>Keeps a stranger from using up a small public deployment. Without a demo there is no such limit.</summary>
    private static RateLimitPartition<string> DemoLimitOf(HttpContext context)
    {
        var demo = DemoOf(context);

        // The demo sends webhooks to itself, so those requests are its own.
        if (!demo.Enabled || context.Request.Path.StartsWithSegments(DemoOptions.ReceiverPath.TrimEnd('/')))
        {
            return RateLimitPartition.GetNoLimiter("");
        }

        if (!context.Request.Path.StartsWithSegments("/v1"))
        {
            return PerWindow(AddressOf(context), demo.PagesPerAddress, DemoWindow);
        }

        return context.User.IsInRole(Policies.Tenant) && !HttpMethods.IsGet(context.Request.Method)
            ? PerWindow(CallerOf(context), demo.ChangesPerShop, DemoWindow)
            : RateLimitPartition.GetNoLimiter("");
    }

    private static DemoOptions DemoOf(HttpContext context) =>
        context.RequestServices.GetRequiredService<IOptions<DemoOptions>>().Value;

    private static RateLimitPartition<string> PerWindow(string caller, int permits, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(
            caller, _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window });

    // Each tenant has its own bucket, and so does the admin. Everyone without a valid key shares one per address,
    // which means they can only use up their own.
    private static string CallerOf(HttpContext context) =>
        context.User.IsInRole(Policies.Admin)
            ? Policies.Admin
            : context.User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? AddressOf(context);

    // One household gets a whole IPv6 network, so its addresses count as one. That is the first half of the address.
    private static string AddressOf(HttpContext context) => context.Connection.RemoteIpAddress switch
    {
        null => "unknown",
        { IsIPv4MappedToIPv6: true } address => address.MapToIPv4().ToString(),
        { AddressFamily: AddressFamily.InterNetworkV6 } address =>
            Convert.ToHexString(address.GetAddressBytes().AsSpan(0, IPv6NetworkBytes)),
        var address => address.ToString(),
    };
}
