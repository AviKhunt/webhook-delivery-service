namespace Hookline.Contracts;

public sealed record CreateTenantRequest(string? Name);

/// <summary>Returned when a tenant is created or its key is rotated. The key cannot be read again.</summary>
public sealed record TenantCredentials(Guid Id, string Name, string ApiKey);

/// <param name="Enabled">Whether visitors can open a demo shop here.</param>
/// <param name="ShopMinutes">How long a demo shop exists before it is deleted.</param>
public sealed record DemoInfo(bool Enabled, int ShopMinutes);
