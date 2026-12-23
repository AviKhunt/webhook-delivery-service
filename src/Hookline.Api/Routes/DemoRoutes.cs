using Hookline.Api.Http;
using Hookline.Contracts;
using Hookline.Infrastructure.Demo;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

namespace Hookline.Api.Routes;

internal static class DemoRoutes
{
    /// <summary>The largest request body in the demo, so a stranger cannot fill the database.</summary>
    public const int MaxRequestBytes = 4 * 1024;

    private const double FlakyFailureRate = 0.35;

    /// <summary>Tells the dashboard whether there is a demo, and opens a shop for a visitor.</summary>
    public static void MapDemoRoutes(this IEndpointRouteBuilder routes, DemoOptions demo)
    {
        var group = routes.MapGroup("/demo").ExcludeFromDescription();
        group.MapGet("/", () => Envelope.Ok(new DemoInfo(demo.Enabled, (int)demo.ShopLifetime.TotalMinutes)));
        if (demo.Enabled)
        {
            group.MapPost("/", OpenAsync).RequireRateLimiting(RateLimiting.DemoPolicyName);
        }
    }

    /// <summary>Plays the receivers: one that works, one that keeps restarting and one that is broken.</summary>
    public static void MapDemoReceivers(this IEndpointRouteBuilder routes) =>
        routes.MapPost(DemoOptions.ReceiverPath + "{name}", Receive).ExcludeFromDescription();

    private static async Task<Results<Created<ApiResponse<TenantCredentials>>, JsonHttpResult<ApiResponse<object>>>> OpenAsync(
        DemoShops shops, CancellationToken cancellationToken) =>
        await shops.OpenAsync(cancellationToken) is { } shop
            ? Envelope.Created($"/v1/tenants/{shop.Id}", shop)
            : Envelope.Fail(StatusCodes.Status503ServiceUnavailable, "The demo is full right now. Try again in a few minutes.");

    private static IResult Receive(string name) => name switch
    {
        "legacy" => Results.Text(
            "NullReferenceException in OrderHandler", statusCode: StatusCodes.Status500InternalServerError),
        "inventory" when Random.Shared.NextDouble() < FlakyFailureRate => Results.Text(
            "Database is restarting, try again.", statusCode: StatusCodes.Status503ServiceUnavailable),
        _ => Results.Text("ok"),
    };
}
