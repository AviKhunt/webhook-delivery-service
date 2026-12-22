using System.Security.Claims;
using Hookline.Api.Authentication;
using Hookline.Api.Http;
using Hookline.Contracts;
using Hookline.Infrastructure.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Hookline.Api.Routes;

internal static class DeliveryRoutes
{
    private const string Resource = "Delivery";
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;

    public static void MapDeliveryRoutes(this IEndpointRouteBuilder routes)
    {
        var deliveries = routes.MapGroup("/deliveries").WithTags("Deliveries").RequireAuthorization(Policies.Tenant);
        deliveries.MapGet("/", ListAsync).WithSummary("Page through deliveries, newest first");
        deliveries.MapGet("/{id:guid}", FindAsync).WithSummary("Get a delivery with every attempt");
        deliveries.MapPost("/{id:guid}/replay", ReplayAsync).WithSummary("Send a finished delivery again");

        routes.MapGet("/stats", StatsAsync).WithTags("Deliveries").RequireAuthorization(Policies.Tenant)
            .WithSummary("Delivery health over the last hour");
    }

    private static async Task<Results<Ok<ApiResponse<IReadOnlyList<DeliveryResponse>>>, JsonHttpResult<ApiResponse<object>>>> ListAsync(
        string? status,
        Guid? endpointId,
        string? cursor,
        int? limit,
        ClaimsPrincipal user,
        DeliveryService deliveries,
        CancellationToken cancellationToken)
    {
        var pageSize = limit ?? DefaultPageSize;
        var wantedStatus = ParseStatus(status);
        var after = string.IsNullOrEmpty(cursor) ? null : PageCursor.TryDecode(cursor);
        var validation = new RequestValidator()
            .Require(string.IsNullOrEmpty(status) || wantedStatus is not null, "status", "Use pending, succeeded or dead.")
            .Require(pageSize is >= 1 and <= MaxPageSize, "limit", $"Use a value from 1 to {MaxPageSize}.")
            .Require(string.IsNullOrEmpty(cursor) || after is not null, "cursor", "Use the nextCursor value from the previous page.");
        if (validation.Failed)
        {
            return Envelope.Invalid(validation.Problems);
        }

        var (items, next) = await deliveries.ListAsync(
            user.TenantId(), wantedStatus, endpointId, after, pageSize, cancellationToken);
        return Envelope.Ok(items, new PageMeta(pageSize, next?.Encode()));
    }

    private static DeliveryStatus? ParseStatus(string? status) => status?.ToLowerInvariant() switch
    {
        "pending" => DeliveryStatus.Pending,
        "succeeded" => DeliveryStatus.Succeeded,
        "dead" => DeliveryStatus.Dead,
        _ => null,
    };

    private static async Task<Results<Ok<ApiResponse<DeliveryDetail>>, JsonHttpResult<ApiResponse<object>>>> FindAsync(
        Guid id, ClaimsPrincipal user, DeliveryService deliveries, CancellationToken cancellationToken) =>
        await deliveries.FindAsync(user.TenantId(), id, cancellationToken) is { } delivery
            ? Envelope.Ok(delivery)
            : Envelope.NotFound(Resource);

    private static async Task<Results<Accepted<ApiResponse<DeliveryResponse>>, JsonHttpResult<ApiResponse<object>>>> ReplayAsync(
        Guid id, ClaimsPrincipal user, DeliveryService deliveries, CancellationToken cancellationToken)
    {
        var (outcome, replay) = await deliveries.ReplayAsync(user.TenantId(), id, cancellationToken);
        return outcome switch
        {
            ReplayOutcome.Queued => Envelope.Accepted($"/v1/deliveries/{replay!.Id}", replay),
            ReplayOutcome.StillPending => Envelope.Fail(
                StatusCodes.Status409Conflict, "This delivery is still being attempted."),
            _ => Envelope.NotFound(Resource),
        };
    }

    private static async Task<Ok<ApiResponse<StatsResponse>>> StatsAsync(
        ClaimsPrincipal user, DeliveryService deliveries, CancellationToken cancellationToken) =>
        Envelope.Ok(await deliveries.GetStatsAsync(user.TenantId(), cancellationToken));
}
