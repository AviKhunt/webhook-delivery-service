using Hookline.Contracts;
using Hookline.Core.Security;
using Hookline.Infrastructure.Persistence;
using Hookline.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace Hookline.Infrastructure.Services;

public sealed class TenantService(HooklineDbContext db, ApiKeyIssuer keys)
{
    /// <param name="expiresAt">When to delete the tenant again, or null to keep it.</param>
    public async Task<TenantCredentials> CreateAsync(
        string name, DateTimeOffset? expiresAt, CancellationToken cancellationToken)
    {
        var apiKey = keys.Issue();
        var tenant = new Tenant
        {
            Id = Guid.CreateVersion7(),
            Name = name,
            ApiKeyHash = ApiKey.Hash(apiKey),
            ExpiresAt = expiresAt,
        };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(cancellationToken);
        return new TenantCredentials(tenant.Id, tenant.Name, apiKey);
    }

    public async Task<TenantCredentials?> RotateKeyAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var tenant = await db.Tenants.SingleOrDefaultAsync(t => t.Id == tenantId, cancellationToken);
        if (tenant is null)
        {
            return null;
        }

        var apiKey = keys.Issue();
        tenant.ApiKeyHash = ApiKey.Hash(apiKey);
        await db.SaveChangesAsync(cancellationToken);
        return new TenantCredentials(tenant.Id, tenant.Name, apiKey);
    }

    /// <returns>The tenant that owns the key, or null when no tenant does.</returns>
    public async Task<Guid?> AuthenticateAsync(string apiKey, CancellationToken cancellationToken)
    {
        if (!keys.IsGenuine(apiKey))
        {
            return null;
        }

        var hash = ApiKey.Hash(apiKey);
        return await db.Tenants
            .Where(t => t.ApiKeyHash == hash)
            .Select(t => (Guid?)t.Id)
            .SingleOrDefaultAsync(cancellationToken);
    }
}
