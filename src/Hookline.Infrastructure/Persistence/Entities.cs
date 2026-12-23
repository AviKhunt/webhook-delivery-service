using Hookline.Contracts;

namespace Hookline.Infrastructure.Persistence;

public sealed class Tenant
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required byte[] ApiKeyHash { get; set; }
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the tenant is deleted with everything it has. Null means never.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed class WebhookEndpoint
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required string Url { get; set; }
    public string? Description { get; set; }

    /// <summary>The event types this endpoint receives. Empty means all of them.</summary>
    public string[] EventTypes { get; set; } = [];
    public required byte[] SecretEncrypted { get; set; }
    public byte[]? PreviousSecretEncrypted { get; set; }
    public DateTimeOffset? PreviousSecretExpiresAt { get; set; }
    public EndpointStatus Status { get; set; } = EndpointStatus.Enabled;
    public string? DisabledReason { get; set; }
    public int ConsecutiveFailures { get; set; }
    public DateTimeOffset? CircuitOpenUntil { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed class Message
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required string EventType { get; init; }

    /// <summary>The exact JSON text received. It is stored as text because signatures cover the raw bytes.</summary>
    public required string Payload { get; init; }
    public required byte[] ContentHash { get; init; }
    public string? IdempotencyKey { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed class WebhookDelivery
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid MessageId { get; init; }
    public required Guid EndpointId { get; init; }
    public DeliveryStatus Status { get; init; }
    public int AttemptCount { get; init; }

    /// <summary>
    /// When the delivery may next be claimed. Claiming moves this past the lease, so work held by a
    /// crashed worker becomes due again without any cleanup job.
    /// </summary>
    public DateTimeOffset NextAttemptAt { get; init; }
    public Guid? LeaseToken { get; init; }
    public int? LastStatusCode { get; init; }
    public string? LastError { get; init; }
    public Guid? ReplayOfId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }

    public Message? Message { get; init; }
    public WebhookEndpoint? Endpoint { get; init; }
    public IReadOnlyCollection<DeliveryAttempt> Attempts { get; init; } = [];
}

public sealed class DeliveryAttempt
{
    public required Guid Id { get; init; }

    /// <summary>Copied from the delivery, so a tenant's recent attempts can be read from one index.</summary>
    public required Guid TenantId { get; init; }
    public required Guid DeliveryId { get; init; }
    public int Number { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public int DurationMs { get; init; }
    public int? StatusCode { get; init; }
    public string? Error { get; init; }
    public string? ResponseBody { get; init; }
}
