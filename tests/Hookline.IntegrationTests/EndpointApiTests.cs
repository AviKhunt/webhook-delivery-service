using System.Net;
using System.Net.Http.Json;
using System.Text;
using Hookline.Contracts;
using Hookline.IntegrationTests.Harness;
using Npgsql;

namespace Hookline.IntegrationTests;

public sealed class EndpointApiTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Send_FansOutOnlyToSubscribedEnabledEndpoints()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/all");
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/orders", "order.created", "order.paid");
        var paused = await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/paused");
        var update = await tenant.Http.PatchAsJsonAsync(
            $"/v1/endpoints/{paused.Endpoint.Id}", new { status = "disabled" }, TestContext.Current.CancellationToken);

        var response = await HooklineSystem.ReadAsync<EndpointResponse>(update);
        Assert.Equal(EndpointStatus.Disabled, response.Status);
        Assert.Null(response.DisabledReason);
        Assert.Equal(2, (await tenant.SendAsync("order.paid")).Deliveries);
        Assert.Equal(1, (await tenant.SendAsync("user.deleted")).Deliveries);
    }

    [Fact]
    public async Task UpdatingAnEndpoint_ChangesOnlyTheFieldsProvided()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        var created = await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok", "order.created");

        var updated = await HooklineSystem.ReadAsync<EndpointResponse>(await tenant.Http.PatchAsJsonAsync(
            $"/v1/endpoints/{created.Endpoint.Id}", new { description = "Billing" }, TestContext.Current.CancellationToken));

        Assert.Equal("Billing", updated.Description);
        Assert.Equal(created.Endpoint.Url, updated.Url);
        Assert.Equal(["order.created"], updated.EventTypes);
    }

    [Fact]
    public async Task DeletingAnEndpoint_RemovesItAndItsPendingWork()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        var created = await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        await tenant.SendAsync();

        var deleted = await tenant.Http.DeleteAsync(
            $"/v1/endpoints/{created.Endpoint.Id}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Empty(await tenant.GetAsync<EndpointResponse[]>("/v1/endpoints"));
        Assert.Equal(0, (await tenant.GetAsync<StatsResponse>("/v1/stats")).Pending);
    }

    [Theory]
    [InlineData("""{"url":"ftp://example.com"}""", "url")]
    [InlineData("""{"url":"http://user:pw@example.com"}""", "url")]
    [InlineData("""{}""", "url")]
    [InlineData("""{"url":"https://example.com","eventTypes":["bad type"]}""", "eventTypes")]
    public async Task CreatingAnEndpoint_ExplainsWhatIsInvalid(string json, string field)
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();

        var response = await tenant.Http.PostAsync(
            "/v1/endpoints", new StringContent(json, Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadFromJsonAsync<ApiResponse<object>>(
            HooklineSystem.Json, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(field, body!.Details!.Keys);
    }

    [Fact]
    public async Task CreatingEndpointsInParallel_CannotExceedTheLimit()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => tenant.Http.PostAsJsonAsync(
            "/v1/endpoints", new CreateEndpointRequest($"{system.Receiver.BaseUrl}/{i}"), TestContext.Current.CancellationToken)));

        Assert.Equal(50, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(10, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task RotatingASecretAgain_IsRefused_WhileReceiversMayStillUseTheOldOne()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        var created = await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        Task<HttpResponseMessage> RotateAsync() => tenant.Http.PostAsync(
            $"/v1/endpoints/{created.Endpoint.Id}/rotate-secret", null, TestContext.Current.CancellationToken);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => RotateAsync()));
        await system.SqlAsync("UPDATE endpoints SET previous_secret_expires_at = now() - interval '1 second'");
        var nextDay = await RotateAsync();

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.OK, nextDay.StatusCode);
    }

    [Fact]
    public async Task ATenant_CannotHaveMoreEndpointsThanTheLimit()
    {
        await using var system = await HooklineSystem.StartAsync(postgres, new() { ["Hookline:MaxEndpointsPerTenant"] = "1" });
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/first");

        var second = await tenant.Http.PostAsJsonAsync(
            "/v1/endpoints", new CreateEndpointRequest(system.Receiver.BaseUrl + "/second"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }
}
