namespace Hookline.Contracts;

public enum EndpointStatus
{
    Enabled,
    Disabled,
}

public sealed record CreateEndpointRequest(
    string? Url,
    string? Description = null,
    IReadOnlyList<string>? EventTypes = null);

/// <summary>A partial update. A field left out keeps its current value.</summary>
public sealed record UpdateEndpointRequest(
    string? Url = null,
    string? Description = null,
    IReadOnlyList<string>? EventTypes = null,
    EndpointStatus? Status = null);

/// <param name="DisabledReason">Why Hookline disabled the endpoint. Null when its owner did.</param>
public sealed record EndpointResponse(
    Guid Id,
    string Url,
    string? Description,
    IReadOnlyList<string> EventTypes,
    EndpointStatus Status,
    string? DisabledReason,
    int ConsecutiveFailures,
    DateTimeOffset? CircuitOpenUntil,
    DateTimeOffset CreatedAt);

/// <summary>Returned when an endpoint is created or its secret is rotated. The secret cannot be read again.</summary>
public sealed record EndpointCredentials(
    EndpointResponse Endpoint,
    string Secret,
    DateTimeOffset? PreviousSecretExpiresAt = null);

public sealed record EndpointDeleted(Guid Id);
