namespace Hookline.Contracts;

public sealed record CreateTenantRequest(string? Name);

/// <summary>Returned when a tenant is created or its key is rotated. The key cannot be read again.</summary>
public sealed record TenantCredentials(Guid Id, string Name, string ApiKey);
