using System.Net;
using System.Net.Http.Json;
using System.Text;
using Hookline.Contracts;
using Hookline.IntegrationTests.Harness;
using Npgsql;

namespace Hookline.IntegrationTests;

public sealed class MessageApiTests(PostgresFixture postgres)
{
    [Fact]
    public async Task IdempotencyKey_CreatesOneMessage_EvenWhenRequestsRace()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");

        var results = await Task.WhenAll(
            Enumerable.Range(0, 20).Select(_ => tenant.SendAsync(idempotencyKey: "order-42")));

        Assert.Single(results.Select(r => r.Id).Distinct());
        Assert.Single(results, r => !r.Duplicate);
        Assert.Single(await tenant.GetAsync<DeliveryResponse[]>("/v1/deliveries"));
    }

    [Fact]
    public async Task IdempotencyKey_IsRejected_WhenReusedForDifferentContent()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        var other = await system.CreateTenantAsync("Other");
        await tenant.SendAsync(payload: """{"id":1}""", idempotencyKey: "k");

        var conflict = await tenant.PostMessageAsync("order.created", """{"id":2}""", "k");
        var otherTenant = await other.PostMessageAsync("order.created", """{"id":2}""", "k");

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, otherTenant.StatusCode);
    }

    [Theory]
    [InlineData("""{"eventType":"a.b"}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"eventType":"","payload":{}}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"eventType":"a.b","payload":""", HttpStatusCode.BadRequest)]
    [InlineData("""not json""", HttpStatusCode.BadRequest)]
    public async Task SendingAMalformedMessage_ReturnsACleanError(string json, HttpStatusCode expected)
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();

        var response = await tenant.Http.PostAsync(
            "/v1/messages", new StringContent(json, Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
        Assert.Contains("\"success\":false", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendingAnOversizedPayload_IsRejected()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();

        var response = await tenant.PostMessageAsync("big.event", $"\"{new string('x', 256 * 1024)}\"");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Theory]
    [InlineData(60, HttpStatusCode.Accepted)]
    [InlineData(61, HttpStatusCode.BadRequest)]
    public async Task ADeeplyNestedPayload_IsAcceptedOnlyIfItCanBeReadBack(int depth, HttpStatusCode expected)
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");

        var response = await tenant.PostMessageAsync("deep.event", new string('[', depth) + new string(']', depth));

        Assert.Equal(expected, response.StatusCode);
        foreach (var delivery in await tenant.GetAsync<DeliveryResponse[]>("/v1/deliveries"))
        {
            var detail = await tenant.GetAsync<DeliveryDetail>($"/v1/deliveries/{delivery.Id}");
            Assert.Equal(1, detail.Payload.GetArrayLength());
        }
    }
}
