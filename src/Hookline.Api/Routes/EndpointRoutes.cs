using System.Security.Claims;
using Hookline.Api.Authentication;
using Hookline.Api.Http;
using Hookline.Contracts;
using Hookline.Infrastructure;
using Hookline.Infrastructure.Demo;
using Hookline.Infrastructure.Services;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

namespace Hookline.Api.Routes;

internal static class EndpointRoutes
{
    private const string Resource = "Endpoint";

    public static void MapEndpointRoutes(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/endpoints").WithTags("Endpoints").RequireAuthorization(Policies.Tenant);
        group.MapPost("/", CreateAsync).WithSummary("Register a URL and get its signing secret");
        group.MapGet("/", ListAsync).WithSummary("List endpoints with their health");
        group.MapGet("/{id:guid}", FindAsync).WithSummary("Get one endpoint");
        group.MapPatch("/{id:guid}", UpdateAsync).WithSummary("Change, pause or resume an endpoint");
        group.MapDelete("/{id:guid}", DeleteAsync).WithSummary("Delete an endpoint and its history");
        group.MapPost("/{id:guid}/rotate-secret", RotateSecretAsync)
            .WithSummary("Issue a new signing secret. The old one keeps working for 24 hours");
    }

    private static async Task<Results<Created<ApiResponse<EndpointCredentials>>, JsonHttpResult<ApiResponse<object>>>> CreateAsync(
        CreateEndpointRequest request,
        ClaimsPrincipal user,
        EndpointService endpoints,
        IOptions<HooklineOptions> options,
        IOptions<DemoOptions> demo,
        CancellationToken cancellationToken)
    {
        var validation = new RequestValidator()
            .Url(request.Url, options.Value.AllowPrivateDestinations, demo.Value)
            .Description(request.Description)
            .EventTypes(request.EventTypes);
        if (validation.Failed)
        {
            return Envelope.Invalid(validation.Problems);
        }

        var created = await endpoints.CreateAsync(
            user.TenantId(), request.Url!, request.Description, request.EventTypes ?? [], cancellationToken);
        return created is null
            ? Envelope.Fail(StatusCodes.Status409Conflict, $"A tenant can have at most {options.Value.MaxEndpointsPerTenant} endpoints.")
            : Envelope.Created($"/v1/endpoints/{created.Endpoint.Id}", created);
    }

    private static async Task<Ok<ApiResponse<IReadOnlyList<EndpointResponse>>>> ListAsync(
        ClaimsPrincipal user, EndpointService endpoints, CancellationToken cancellationToken) =>
        Envelope.Ok(await endpoints.ListAsync(user.TenantId(), cancellationToken));

    private static async Task<Results<Ok<ApiResponse<EndpointResponse>>, JsonHttpResult<ApiResponse<object>>>> FindAsync(
        Guid id, ClaimsPrincipal user, EndpointService endpoints, CancellationToken cancellationToken) =>
        await endpoints.FindAsync(user.TenantId(), id, cancellationToken) is { } endpoint
            ? Envelope.Ok(endpoint)
            : Envelope.NotFound(Resource);

    private static async Task<Results<Ok<ApiResponse<EndpointResponse>>, JsonHttpResult<ApiResponse<object>>>> UpdateAsync(
        Guid id,
        UpdateEndpointRequest request,
        ClaimsPrincipal user,
        EndpointService endpoints,
        IOptions<HooklineOptions> options,
        IOptions<DemoOptions> demo,
        CancellationToken cancellationToken)
    {
        var validation = new RequestValidator().Description(request.Description).EventTypes(request.EventTypes);
        if (request.Url is not null)
        {
            validation.Url(request.Url, options.Value.AllowPrivateDestinations, demo.Value);
        }

        if (validation.Failed)
        {
            return Envelope.Invalid(validation.Problems);
        }

        return await endpoints.UpdateAsync(user.TenantId(), id, request, cancellationToken) is { } endpoint
            ? Envelope.Ok(endpoint)
            : Envelope.NotFound(Resource);
    }

    private static async Task<Results<Ok<ApiResponse<EndpointDeleted>>, JsonHttpResult<ApiResponse<object>>>> DeleteAsync(
        Guid id, ClaimsPrincipal user, EndpointService endpoints, CancellationToken cancellationToken) =>
        await endpoints.DeleteAsync(user.TenantId(), id, cancellationToken)
            ? Envelope.Ok(new EndpointDeleted(id))
            : Envelope.NotFound(Resource);

    private static async Task<Results<Ok<ApiResponse<EndpointCredentials>>, JsonHttpResult<ApiResponse<object>>>> RotateSecretAsync(
        Guid id, ClaimsPrincipal user, EndpointService endpoints, CancellationToken cancellationToken)
    {
        var (outcome, credentials) = await endpoints.RotateSecretAsync(user.TenantId(), id, cancellationToken);
        return outcome switch
        {
            RotationOutcome.Rotated => Envelope.Ok(credentials!),
            RotationOutcome.AlreadyRotating => Envelope.Fail(
                StatusCodes.Status409Conflict,
                "The previous secret is still in use after the last rotation. Try again once its 24 hours are over."),
            _ => Envelope.NotFound(Resource),
        };
    }
}
