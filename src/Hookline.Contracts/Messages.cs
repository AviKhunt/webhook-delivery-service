using System.Text.Json;

namespace Hookline.Contracts;

public sealed record SendMessageRequest(string? EventType, JsonElement Payload);

public sealed record MessageAccepted(Guid Id, int Deliveries, bool Duplicate);

public sealed record MessageResponse(
    Guid Id,
    string EventType,
    JsonElement Payload,
    string? IdempotencyKey,
    DateTimeOffset CreatedAt,
    IReadOnlyList<DeliveryResponse> Deliveries);
