using System.Net;
using System.Net.Http.Json;
using System.Text;
using Hookline.Contracts;
using Hookline.IntegrationTests.Harness;
using Npgsql;

namespace Hookline.IntegrationTests;

public sealed class AccessControlTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData(null)]
    [InlineData("hk_wrong")]
    [InlineData(HooklineSystem.AdminKey)]
    public async Task TenantRoutes_RejectAnythingButATenantKey(string? key)
    {
        await using var system = await HooklineSystem.StartAsync(postgres);

        var response = await system.Client(key).GetAsync("/v1/endpoints", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadFromJsonAsync<ApiResponse<object>>(
            HooklineSystem.Json, TestContext.Current.CancellationToken);

        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
        Assert.False(body!.Success);
        Assert.NotNull(body.Error);
    }

    [Fact]
    public async Task MadeUpKeys_AreRejectedWithoutAskingTheDatabase()
    {
        await using var system = await HooklineSystem.StartAsync(
            postgres, new() { ["ConnectionStrings:Hookline"] = "Host=127.0.0.1;Port=1;Timeout=1" });

        var response = await system.Client("hk_" + new string('A', 64))
            .GetAsync("/v1/endpoints", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AdminRoutes_RejectTenantKeys()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();

        var response = await tenant.Http.PostAsJsonAsync(
            "/v1/tenants", new CreateTenantRequest("Evil"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task RotatingATenantKey_InvalidatesTheOldOneAtOnce()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();

        var rotated = await HooklineSystem.ReadAsync<TenantCredentials>(await system.Client(HooklineSystem.AdminKey)
            .PostAsync($"/v1/tenants/{tenant.Credentials.Id}/rotate-key", null, TestContext.Current.CancellationToken));

        var withOldKey = await tenant.Http.GetAsync("/v1/endpoints", TestContext.Current.CancellationToken);
        var withNewKey = await system.Client(rotated.ApiKey).GetAsync("/v1/endpoints", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, withOldKey.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withNewKey.StatusCode);
    }

    [Fact]
    public async Task Tenants_CannotReachEachOthersData()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var owner = await system.CreateTenantAsync("Owner");
        var intruder = await system.CreateTenantAsync("Intruder");
        var endpoint = (await owner.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok")).Endpoint;
        var message = await owner.SendAsync();
        var delivery = Assert.Single((await owner.GetAsync<MessageResponse>($"/v1/messages/{message.Id}")).Deliveries);

        HttpRequestMessage[] attempts =
        [
            new(HttpMethod.Get, $"/v1/endpoints/{endpoint.Id}"),
            new(HttpMethod.Delete, $"/v1/endpoints/{endpoint.Id}"),
            new(HttpMethod.Patch, $"/v1/endpoints/{endpoint.Id}") { Content = JsonContent.Create(new { description = "x" }) },
            new(HttpMethod.Post, $"/v1/endpoints/{endpoint.Id}/rotate-secret"),
            new(HttpMethod.Get, $"/v1/messages/{message.Id}"),
            new(HttpMethod.Get, $"/v1/deliveries/{delivery.Id}"),
            new(HttpMethod.Post, $"/v1/deliveries/{delivery.Id}/replay"),
        ];
        foreach (var attempt in attempts)
        {
            using var response = await intruder.Http.SendAsync(attempt, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        Assert.Empty(await intruder.GetAsync<DeliveryResponse[]>("/v1/deliveries"));
        Assert.Empty(await intruder.GetAsync<EndpointResponse[]>("/v1/endpoints"));
        Assert.Single(await owner.GetAsync<EndpointResponse[]>("/v1/endpoints"));
    }

    [Fact]
    public async Task SecretsAndKeys_AreNeverStoredInPlainText()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        var endpoint = await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");

        await using var connection = new NpgsqlConnection(system.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT t.api_key_hash, e.secret_encrypted FROM tenants t JOIN endpoints e ON e.tenant_id = t.id", connection);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        await reader.ReadAsync(TestContext.Current.CancellationToken);

        var secretKey = Convert.FromBase64String(endpoint.Secret["whsec_".Length..]);
        Assert.Equal(-1, reader.GetFieldValue<byte[]>(0).AsSpan().IndexOf(Encoding.UTF8.GetBytes(tenant.Credentials.ApiKey)));
        Assert.Equal(-1, reader.GetFieldValue<byte[]>(1).AsSpan().IndexOf(secretKey));
    }
}
