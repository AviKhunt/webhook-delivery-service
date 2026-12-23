using Hookline.Api.Authentication;
using Hookline.Api.Http;
using Hookline.Contracts;
using Hookline.Core.Validation;
using Hookline.Infrastructure.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Hookline.Api.Routes;

internal static class TenantRoutes
{
    public static void MapTenantRoutes(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/tenants").WithTags("Tenants").RequireAuthorization(Policies.Admin);
        group.MapPost("/", CreateAsync).WithSummary("Create a tenant and its API key");
        group.MapPost("/{id:guid}/rotate-key", RotateKeyAsync).WithSummary("Replace a tenant's API key");
    }

    private static async Task<Results<Created<ApiResponse<TenantCredentials>>, JsonHttpResult<ApiResponse<object>>>> CreateAsync(
        CreateTenantRequest request, TenantService tenants, CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim();
        if (name is not { Length: > 0 and <= InputRules.MaxNameLength })
        {
            return Envelope.Invalid(new RequestValidator()
                .Require(false, "name", $"Use 1 to {InputRules.MaxNameLength} characters.").Problems);
        }

        var tenant = await tenants.CreateAsync(name, expiresAt: null, cancellationToken);
        return Envelope.Created($"/v1/tenants/{tenant.Id}", tenant);
    }

    private static async Task<Results<Ok<ApiResponse<TenantCredentials>>, JsonHttpResult<ApiResponse<object>>>> RotateKeyAsync(
        Guid id, TenantService tenants, CancellationToken cancellationToken) =>
        await tenants.RotateKeyAsync(id, cancellationToken) is { } tenant
            ? Envelope.Ok(tenant)
            : Envelope.NotFound("Tenant");
}
