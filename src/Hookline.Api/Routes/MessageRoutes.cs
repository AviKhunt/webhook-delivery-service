using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Hookline.Api.Authentication;
using Hookline.Api.Http;
using Hookline.Contracts;
using Hookline.Core.Validation;
using Hookline.Infrastructure.Services;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Hookline.Api.Routes;

internal static class MessageRoutes
{
    private const int EnvelopeAllowanceBytes = 16 * 1024;

    /// <summary>The largest request body accepted: a full payload plus the JSON around it.</summary>
    public const int MaxRequestBytes = InputRules.MaxPayloadBytes + EnvelopeAllowanceBytes;

    public static void MapMessageRoutes(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/messages").WithTags("Messages").RequireAuthorization(Policies.Tenant);
        group.MapPost("/", SendAsync).WithSummary("Send an event to every subscribed endpoint");
        group.MapGet("/{id:guid}", FindAsync).WithSummary("Get a message and its deliveries");
    }

    private static async Task<Results<Accepted<ApiResponse<MessageAccepted>>, JsonHttpResult<ApiResponse<object>>>> SendAsync(
        SendMessageRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        ClaimsPrincipal user,
        MessageService messages,
        CancellationToken cancellationToken)
    {
        var validation = new RequestValidator()
            .Require(InputRules.IsEventType(request.EventType), "eventType", "Use a name like 'order.created'.")
            .Require(request.Payload.ValueKind != JsonValueKind.Undefined, "payload", "A JSON payload is required.")
            .Require(
                idempotencyKey is null or { Length: > 0 and <= InputRules.MaxIdempotencyKeyLength },
                "Idempotency-Key",
                $"Use 1 to {InputRules.MaxIdempotencyKeyLength} characters.");
        if (validation.Failed)
        {
            return Envelope.Invalid(validation.Problems);
        }

        var payload = request.Payload.GetRawText();
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        if (payloadBytes.Length > InputRules.MaxPayloadBytes)
        {
            return Envelope.Fail(
                StatusCodes.Status413PayloadTooLarge, $"A payload can be at most {InputRules.MaxPayloadBytes / 1024} KB.");
        }

        if (InputRules.IsNestedTooDeeply(payloadBytes))
        {
            return Envelope.Invalid(new RequestValidator()
                .Require(false, "payload", $"Nest at most {InputRules.MaxPayloadDepth} levels deep.").Problems);
        }

        var accepted = await messages.AcceptAsync(
            user.TenantId(), request.EventType!, payload, idempotencyKey, cancellationToken);
        return accepted is null
            ? Envelope.Fail(StatusCodes.Status409Conflict, "This Idempotency-Key was already used for different content.")
            : Envelope.Accepted($"/v1/messages/{accepted.Id}", accepted);
    }

    private static async Task<Results<Ok<ApiResponse<MessageResponse>>, JsonHttpResult<ApiResponse<object>>>> FindAsync(
        Guid id, ClaimsPrincipal user, MessageService messages, CancellationToken cancellationToken) =>
        await messages.FindAsync(user.TenantId(), id, cancellationToken) is { } message
            ? Envelope.Ok(message)
            : Envelope.NotFound("Message");
}
