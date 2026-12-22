using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Hookline.Api.Authentication;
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
    private const int BurstFactor = 2;

    public static IServiceCollection AddApiRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RateLimitOptions>().Bind(configuration.GetSection(RateLimitOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();

        return services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.OnRejected = (context, _) =>
            {
                context.HttpContext.Response.Headers.RetryAfter = "1";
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
        });
    }

    // Each tenant has its own bucket, and so does the admin. Everyone without a valid key shares one per address,
    // which means they can only use up their own.
    private static string CallerOf(HttpContext context) =>
        context.User.IsInRole(Policies.Admin)
            ? Policies.Admin
            : context.User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? context.Connection.RemoteIpAddress?.ToString()
                ?? "unknown";
}
