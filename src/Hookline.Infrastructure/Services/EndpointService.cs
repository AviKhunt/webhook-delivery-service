using Hookline.Contracts;
using Hookline.Core.Signing;
using Hookline.Infrastructure.Persistence;
using Hookline.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Hookline.Infrastructure.Services;

public enum RotationOutcome
{
    Rotated,
    NotFound,
    AlreadyRotating,
}

/// <summary>Manages a tenant's endpoints. Every query is scoped to the tenant.</summary>
public sealed class EndpointService(
    HooklineDbContext db, SecretProtector protector, TimeProvider time, IOptions<HooklineOptions> options)
{
    /// <summary>How long the old secret keeps signing after a rotation.</summary>
    private static readonly TimeSpan RotationOverlap = TimeSpan.FromHours(24);

    private const int MaxDeleteTries = 3;

    /// <returns>Null when the tenant already has the maximum number of endpoints.</returns>
    public async Task<EndpointCredentials?> CreateAsync(
        Guid tenantId, string url, string? description, IReadOnlyList<string> eventTypes, CancellationToken cancellationToken)
    {
        // Locking the tenant makes parallel requests take turns, so they cannot all see the last free place.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM tenants WHERE id = {tenantId} FOR NO KEY UPDATE", cancellationToken);
        if (await db.Endpoints.CountAsync(e => e.TenantId == tenantId, cancellationToken) >= options.Value.MaxEndpointsPerTenant)
        {
            return null;
        }

        var id = Guid.CreateVersion7();
        var secret = SigningSecret.Generate();
        var endpoint = new WebhookEndpoint
        {
            Id = id,
            TenantId = tenantId,
            Url = url,
            Description = description,
            EventTypes = [.. eventTypes.Distinct(StringComparer.Ordinal)],
            SecretEncrypted = protector.Protect(secret, id),
        };
        db.Endpoints.Add(endpoint);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new EndpointCredentials(ToResponse(endpoint), secret.Reveal());
    }

    public async Task<IReadOnlyList<EndpointResponse>> ListAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var endpoints = await db.Endpoints.AsNoTracking()
            .Where(e => e.TenantId == tenantId)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id)
            .ToListAsync(cancellationToken);
        return [.. endpoints.Select(ToResponse)];
    }

    public async Task<EndpointResponse?> FindAsync(Guid tenantId, Guid endpointId, CancellationToken cancellationToken)
    {
        var endpoint = await db.Endpoints.AsNoTracking()
            .SingleOrDefaultAsync(e => e.TenantId == tenantId && e.Id == endpointId, cancellationToken);
        return endpoint is null ? null : ToResponse(endpoint);
    }

    public async Task<EndpointResponse?> UpdateAsync(
        Guid tenantId, Guid endpointId, UpdateEndpointRequest changes, CancellationToken cancellationToken)
    {
        var endpoint = await FindTrackedAsync(tenantId, endpointId, cancellationToken);
        if (endpoint is null)
        {
            return null;
        }

        endpoint.Url = changes.Url ?? endpoint.Url;
        endpoint.Description = changes.Description ?? endpoint.Description;
        endpoint.EventTypes = changes.EventTypes is null
            ? endpoint.EventTypes
            : [.. changes.EventTypes.Distinct(StringComparer.Ordinal)];

        if (changes.Status is { } status)
        {
            // Enabling also clears the failure history, so held deliveries start flowing right away.
            endpoint.Status = status;
            endpoint.DisabledReason = null;
            endpoint.ConsecutiveFailures = 0;
            endpoint.CircuitOpenUntil = null;
        }

        await db.SaveChangesAsync(cancellationToken);
        return ToResponse(endpoint);
    }

    /// <summary>
    /// Issues a new secret and keeps the old one signing for a day. A second rotation has to wait until then, because
    /// it would drop the secret that receivers may still be using.
    /// </summary>
    public async Task<(RotationOutcome Outcome, EndpointCredentials? Credentials)> RotateSecretAsync(
        Guid tenantId, Guid endpointId, CancellationToken cancellationToken)
    {
        var secret = SigningSecret.Generate();
        var encrypted = protector.Protect(secret, endpointId);
        var now = time.GetUtcNow();
        DateTimeOffset? expires = now + RotationOverlap;

        // One conditional statement, so of several simultaneous rotations exactly one wins.
        var rotated = await db.Endpoints
            .Where(e => e.TenantId == tenantId && e.Id == endpointId
                && (e.PreviousSecretExpiresAt == null || e.PreviousSecretExpiresAt <= now))
            .ExecuteUpdateAsync(
                endpoint => endpoint
                    .SetProperty(e => e.PreviousSecretEncrypted, e => e.SecretEncrypted)
                    .SetProperty(e => e.PreviousSecretExpiresAt, expires)
                    .SetProperty(e => e.SecretEncrypted, encrypted),
                cancellationToken) == 1;
        var endpoint = await FindAsync(tenantId, endpointId, cancellationToken);

        return (rotated, endpoint) switch
        {
            (_, null) => (RotationOutcome.NotFound, null),
            (false, _) => (RotationOutcome.AlreadyRotating, null),
            _ => (RotationOutcome.Rotated, new EndpointCredentials(endpoint, secret.Reveal(), expires)),
        };
    }

    /// <summary>Deletes the endpoint together with its delivery history.</summary>
    public async Task<bool> DeleteAsync(Guid tenantId, Guid endpointId, CancellationToken cancellationToken)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                return await db.Endpoints
                    .Where(e => e.TenantId == tenantId && e.Id == endpointId)
                    .ExecuteDeleteAsync(cancellationToken) == 1;
            }
            catch (Exception exception) when (tries < MaxDeleteTries
                && exception.GetBaseException() is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                // A worker locks the delivery and then the endpoint. This locks them the other way round, and Postgres
                // picked it to give way. The worker is done by now, so trying again works.
            }
        }
    }

    private Task<WebhookEndpoint?> FindTrackedAsync(Guid tenantId, Guid endpointId, CancellationToken cancellationToken) =>
        db.Endpoints.SingleOrDefaultAsync(e => e.TenantId == tenantId && e.Id == endpointId, cancellationToken);

    private static EndpointResponse ToResponse(WebhookEndpoint endpoint) => new(
        endpoint.Id,
        endpoint.Url,
        endpoint.Description,
        endpoint.EventTypes,
        endpoint.Status,
        endpoint.DisabledReason,
        endpoint.ConsecutiveFailures,
        endpoint.CircuitOpenUntil,
        endpoint.CreatedAt);
}
