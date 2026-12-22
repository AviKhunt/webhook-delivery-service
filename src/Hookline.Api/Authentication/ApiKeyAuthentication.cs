using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using Hookline.Core.Security;
using Hookline.Infrastructure;
using Hookline.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Hookline.Api.Authentication;

internal static class Policies
{
    public const string Admin = "admin";
    public const string Tenant = "tenant";
}

internal static class ApiKeyAuthentication
{
    public const string Scheme = "ApiKey";

    public static IServiceCollection AddApiKeyAuthentication(this IServiceCollection services)
    {
        // The full AddAuthentication also sets up cookie encryption, which API keys have no use for.
        services.AddAuthenticationCore(options =>
        {
            options.DefaultScheme = Scheme;
            options.AddScheme<ApiKeyAuthenticationHandler>(Scheme, displayName: null);
        });
        services.AddWebEncoders();
        services.AddAuthorizationBuilder()
            .AddPolicy(Policies.Admin, policy => policy.RequireRole(Policies.Admin))
            .AddPolicy(Policies.Tenant, policy => policy.RequireRole(Policies.Tenant));
        return services;
    }

    /// <summary>The tenant that owns the key. Only valid behind the tenant policy.</summary>
    public static Guid TenantId(this ClaimsPrincipal user) =>
        Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? throw new InvalidOperationException("The caller is not a tenant."));
}

internal sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<HooklineOptions> hookline,
    TenantService tenants) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private const string BearerPrefix = "Bearer ";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var key = header[BearerPrefix.Length..].Trim();

        // Hashing first makes both sides the same length, so the comparison time reveals nothing.
        if (CryptographicOperations.FixedTimeEquals(ApiKey.Hash(key), ApiKey.Hash(hookline.Value.AdminKey)))
        {
            return Success(new Claim(ClaimTypes.Role, Policies.Admin));
        }

        return await tenants.AuthenticateAsync(key, Context.RequestAborted) is { } tenantId
            ? Success(new Claim(ClaimTypes.Role, Policies.Tenant), new Claim(ClaimTypes.NameIdentifier, tenantId.ToString()))
            : AuthenticateResult.Fail("Unknown API key.");
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }

    private AuthenticateResult Success(params Claim[] claims) => AuthenticateResult.Success(
        new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name));
}
