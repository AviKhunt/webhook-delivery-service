using System.Net;
using System.Net.Http.Json;
using System.Text;
using Hookline.Contracts;
using Hookline.IntegrationTests.Harness;
using Microsoft.Extensions.Options;

namespace Hookline.IntegrationTests;

public sealed class ApiTests(PostgresFixture postgres)
{
    [Fact]
    public async Task ExceedingTheRateLimit_Returns429()
    {
        await using var system = await HooklineSystem.StartAsync(postgres, new() { ["RateLimit:PermitsPerSecond"] = "5" });
        var tenant = await system.CreateTenantAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => tenant.Http.GetAsync("/v1/endpoints")));

        Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.TooManyRequests);
        Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.OK);
    }

    [Fact]
    public async Task AFloodOfAnonymousRequests_DoesNotLockTheAdminOut()
    {
        await using var system = await HooklineSystem.StartAsync(postgres, new() { ["RateLimit:PermitsPerSecond"] = "2" });
        var flood = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => system.Client().GetAsync("/v1/endpoints")));

        var tenant = await system.CreateTenantAsync();

        Assert.Contains(flood, r => r.StatusCode == HttpStatusCode.TooManyRequests);
        Assert.NotEqual(Guid.Empty, tenant.Credentials.Id);
    }

    [Theory]
    [InlineData("/health/live", "Healthy")]
    [InlineData("/health/ready", "Healthy")]
    [InlineData("/openapi/v1.json", "/v1/messages")]
    [InlineData("/", "Hookline")]
    public async Task OperationalPages_AreAvailableWithoutAKey(string path, string expected)
    {
        await using var system = await HooklineSystem.StartAsync(postgres);

        var body = await system.Client().GetStringAsync(path, TestContext.Current.CancellationToken);

        Assert.Contains(expected, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownApiRoutes_ReturnAJson404()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);

        var response = await system.Client().GetAsync("/v1/nope", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("Hookline:AdminKey", "short")]
    [InlineData("Hookline:EncryptionKey", "bm90IDMyIGJ5dGVz")]
    [InlineData("Hookline:MaxDatabaseConnections", "0")]
    [InlineData("Dispatcher:LeaseDuration", "00:00:01")]
    public async Task UnsafeConfiguration_StopsTheAppFromStarting(string key, string value)
    {
        await using var system = await HooklineSystem.StartAsync(postgres, new() { [key] = value });

        var exception = Assert.Throws<OptionsValidationException>(() => system.Client());

        Assert.Contains(key.Split(':')[1], exception.Message, StringComparison.Ordinal);
    }
}
