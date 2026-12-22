using System.Text.Json;

namespace Hookline.Contracts;

public enum DeliveryStatus
{
    Pending,
    Succeeded,
    Dead,
}

public sealed record DeliveryResponse(
    Guid Id,
    Guid MessageId,
    Guid EndpointId,
    string EventType,
    string EndpointUrl,
    DeliveryStatus Status,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    int? LastStatusCode,
    string? LastError,
    Guid? ReplayOfId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt);

public sealed record DeliveryDetail(
    DeliveryResponse Delivery,
    JsonElement Payload,
    IReadOnlyList<AttemptResponse> Attempts);

public sealed record AttemptResponse(
    int Number,
    DateTimeOffset StartedAt,
    int DurationMs,
    int? StatusCode,
    string? Error,
    string? ResponseBody);
