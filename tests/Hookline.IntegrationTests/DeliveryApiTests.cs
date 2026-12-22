using System.Net;
using System.Net.Http.Json;
using System.Text;
using Hookline.Contracts;
using Hookline.IntegrationTests.Harness;
using Npgsql;

namespace Hookline.IntegrationTests;

public sealed class DeliveryApiTests(PostgresFixture postgres)
{
    [Fact]
    public async Task ListingDeliveries_PagesThroughEverythingOnce_NewestFirst()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/a");
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/b");
        for (var i = 0; i < 7; i++)
        {
            await tenant.SendAsync();
        }

        var seen = new List<DeliveryResponse>();
        string? cursor = null;
        do
        {
            var page = await tenant.Http.GetFromJsonAsync<ApiResponse<DeliveryResponse[]>>(
                $"/v1/deliveries?limit=3&cursor={cursor}", HooklineSystem.Json, TestContext.Current.CancellationToken);
            Assert.True(page!.Data!.Length <= 3);
            seen.AddRange(page.Data);
            cursor = page.Meta!.NextCursor;
        }
        while (cursor is not null);

        Assert.Equal(14, seen.Select(d => d.Id).Distinct().Count());
        Assert.Equal(14, seen.Count);
        Assert.Equal(seen.OrderByDescending(d => d.CreatedAt).Select(d => d.CreatedAt), seen.Select(d => d.CreatedAt));
    }

    [Theory]
    [InlineData("?cursor=garbage")]
    [InlineData("?limit=0")]
    [InlineData("?limit=1000")]
    [InlineData("?status=nonsense")]
    public async Task ListingDeliveries_RejectsBadQueries(string query)
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();

        var response = await tenant.Http.GetAsync("/v1/deliveries" + query, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ReplayingAPendingDelivery_IsRefused()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        await tenant.SendAsync();
        var pending = Assert.Single(await tenant.GetAsync<DeliveryResponse[]>("/v1/deliveries?status=pending"));

        var response = await tenant.Http.PostAsync(
            $"/v1/deliveries/{pending.Id}/replay", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }
}
