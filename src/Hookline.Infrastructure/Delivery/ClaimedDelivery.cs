namespace Hookline.Infrastructure.Delivery;

/// <summary>A delivery that this worker holds a lease on, with everything needed to send it.</summary>
public sealed record ClaimedDelivery(
    Guid Id,
    Guid LeaseToken,
    int Attempt,
    Guid MessageId,
    Guid EndpointId,
    Guid TenantId,
    string Url,
    string Payload,
    DateTimeOffset QueuedAt,
    byte[] SecretEncrypted,
    byte[]? PreviousSecretEncrypted);
