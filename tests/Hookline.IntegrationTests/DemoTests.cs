using System.Net;
using System.Net.Http.Json;
using Hookline.Contracts;
using Hookline.Infrastructure.Delivery;
using Hookline.IntegrationTests.Harness;
using Microsoft.Extensions.Options;

namespace Hookline.IntegrationTests;

public sealed class DemoTests(PostgresFixture postgres)
{
    private const string PublicUrl = "https://demo.hookline.test";

    private static readonly Dictionary<string, string?> WithoutKeys = new()
    {
        ["Hookline:AdminKey"] = "",
        ["Hookline:EncryptionKey"] = "",
    };

    [Fact]
    public async Task TheDemo_IsOff_UnlessItHasAPublicUrl()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);

        var info = await HooklineSystem.ReadAsync<DemoInfo>(
            await system.Client().GetAsync("/v1/demo", TestContext.Current.CancellationToken));

        Assert.False(info.Enabled);
        Assert.Equal(HttpStatusCode.NotFound, (await OpenAsync(system)).StatusCode);
    }

    [Fact]
    public async Task OpeningTheDemo_GivesTheVisitorAShopWithTraffic()
    {
        await using var system = await StartDemoAsync();

        var shop = await OpenShopAsync(system);
        var endpoints = await shop.GetAsync<EndpointResponse[]>("/v1/endpoints");
        var deliveries = await shop.GetAsync<DeliveryResponse[]>("/v1/deliveries?limit=50");

        Assert.Equal(3, endpoints.Length);
        Assert.All(endpoints, e => Assert.StartsWith(PublicUrl + "/demo/", e.Url, StringComparison.Ordinal));
        Assert.All(endpoints, e => Assert.Contains(deliveries, d => d.EndpointId == e.Id));
    }

    [Theory]
    [InlineData("https://example.com/webhooks")]
    [InlineData("https://demo.hookline.test/v1/messages")]
    [InlineData("https://demo.hookline.test/demo/../v1/tenants")]
    [InlineData("https://demo.hookline.test.example.com/demo/orders")]
    [InlineData("https://demo.hookline.test:8443/demo/orders")]
    public async Task AShop_CannotSendWebhooksToOtherSites(string url)
    {
        await using var system = await StartDemoAsync();
        var shop = await OpenShopAsync(system);
        var existing = (await shop.GetAsync<EndpointResponse[]>("/v1/endpoints"))[0];

        var create = await shop.Http.PostAsJsonAsync(
            "/v1/endpoints", new CreateEndpointRequest(url), TestContext.Current.CancellationToken);
        var update = await shop.Http.PatchAsJsonAsync(
            $"/v1/endpoints/{existing.Id}", new { url }, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
    }

    [Fact]
    public async Task AShop_CanAddAnEndpointOnTheDemoItself()
    {
        await using var system = await StartDemoAsync();
        var shop = await OpenShopAsync(system);

        var created = await shop.CreateEndpointAsync(PublicUrl + "/demo/my-endpoint");

        Assert.Equal(EndpointStatus.Enabled, created.Endpoint.Status);
    }

    [Theory]
    [InlineData("http://demo.hookline.test")]
    [InlineData("demo.hookline.test")]
    public async Task ADemoWithoutAnHttpsUrl_DoesNotStart(string publicUrl)
    {
        await using var system = await HooklineSystem.StartAsync(postgres, new() { ["Demo:PublicUrl"] = publicUrl });

        Assert.Throws<OptionsValidationException>(() => system.Client());
    }

    [Fact]
    public async Task ADemoWithoutKeys_CreatesItsOwn_AndHasNoAdmin()
    {
        await using var system = await StartDemoAsync(WithoutKeys);

        var shop = await OpenShopAsync(system);
        var created = await shop.CreateEndpointAsync(PublicUrl + "/demo/my-endpoint");
        var admin = await system.Client(HooklineSystem.AdminKey).PostAsJsonAsync(
            "/v1/tenants", new CreateTenantRequest("Acme"), TestContext.Current.CancellationToken);

        Assert.Equal(EndpointStatus.Enabled, created.Endpoint.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, admin.StatusCode);
    }

    [Theory]
    [InlineData("Hookline:AdminKey", "too-short")]
    [InlineData("Hookline:EncryptionKey", "bm90IDMyIGJ5dGVz")]
    public async Task ADemoWithABadKey_DoesNotStart(string setting, string key)
    {
        await using var system = await StartDemoAsync(new() { [setting] = key });

        Assert.Throws<OptionsValidationException>(() => system.Client());
    }

    [Theory]
    [InlineData("Hookline:AdminKey")]
    [InlineData("Hookline:EncryptionKey")]
    public async Task WithoutTheDemo_BothKeysAreRequired(string setting)
    {
        await using var system = await HooklineSystem.StartAsync(postgres, new() { [setting] = "" });

        Assert.Throws<OptionsValidationException>(() => system.Client());
    }

    [Fact]
    public async Task ARestart_EndsTheOpenShops_ButRealTenantsStay()
    {
        await using var before = await StartDemoAsync();
        await OpenShopAsync(before);
        var customer = await before.CreateTenantAsync();

        await using var after = await StartDemoAsync(new() { ["ConnectionStrings:Hookline"] = before.ConnectionString });
        var tenant = await after.Client(customer.Credentials.ApiKey)
            .GetAsync("/v1/stats", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, tenant.StatusCode);
        Assert.Equal(0L, await before.SqlAsync("SELECT count(*) FROM tenants WHERE expires_at IS NOT NULL"));
    }

    [Fact]
    public async Task EachAddress_CanOpenOnlyAFewShops()
    {
        await using var system = await StartDemoAsync(new()
        {
            ["Demo:ShopsPerAddress"] = "1",
            ["ForwardedHeaders_Enabled"] = "true",
            ["ForwardedHeaders:ForwardedForHeaderName"] = "X-Real-IP",
        });

        var first = await OpenAsync(system, "203.0.113.1");
        var again = await OpenAsync(system, "203.0.113.1");
        var someoneElse = await OpenAsync(system, "203.0.113.2");
        var sameHousehold = new[] { await OpenAsync(system, "2001:db8:1:2::3"), await OpenAsync(system, "2001:db8:1:2:9::4") };

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, again.StatusCode);
        Assert.True(again.Headers.RetryAfter!.Delta > TimeSpan.FromMinutes(1));
        Assert.Equal(HttpStatusCode.Created, someoneElse.StatusCode);
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.TooManyRequests], sameHousehold.Select(r => r.StatusCode));
    }

    [Fact]
    public async Task TheDemo_TurnsVisitorsAway_WhenItIsFull()
    {
        await using var system = await StartDemoAsync(new() { ["Demo:MaxShops"] = "1" });
        await OpenShopAsync(system);

        var response = await OpenAsync(system);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task TheDemo_NeverOpensMoreShopsThanTheLimit_WhenVisitorsArriveTogether()
    {
        await using var system = await StartDemoAsync(new() { ["Demo:MaxShops"] = "1" });

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => OpenAsync(system)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
    }

    [Fact]
    public async Task AShopThatCouldNotBeFilled_IsNotLeftBehind()
    {
        await using var system = await StartDemoAsync(new() { ["Hookline:MaxEndpointsPerTenant"] = "1" });

        var response = await OpenAsync(system);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(0L, await system.SqlAsync("SELECT count(*) FROM tenants"));
    }

    [Fact]
    public async Task AShop_KeepsReceivingEvents_OnlyWhileItIsNew()
    {
        await using var system = await StartDemoAsync(new() { ["Demo:EventInterval"] = "00:00:00.1" });
        await OpenShopAsync(system);
        var atFirst = await CountMessagesAsync(system);

        await HooklineSystem.EventuallyAsync(() => CountMessagesAsync(system), count => count > atFirst);
        await system.SqlAsync("UPDATE tenants SET created_at = now() - interval '16 minutes'");
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
        var whenOld = await CountMessagesAsync(system);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);

        Assert.Equal(whenOld, await CountMessagesAsync(system));
    }

    [Fact]
    public async Task EachAddress_CanLoadOnlySoManyPages_ButWebhooksAndTheApiKeepWorking()
    {
        await using var system = await StartDemoAsync(new() { ["Demo:PagesPerAddress"] = "2" });
        var visitor = system.Client();
        await visitor.GetAsync("/health/live", TestContext.Current.CancellationToken);
        await visitor.GetAsync("/health/live", TestContext.Current.CancellationToken);

        var page = await visitor.GetAsync("/health/live", TestContext.Current.CancellationToken);
        var webhook = await visitor.PostAsJsonAsync("/demo/orders", new { }, TestContext.Current.CancellationToken);
        var api = await visitor.GetAsync("/v1/demo", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, page.StatusCode);
        Assert.Equal(HttpStatusCode.OK, webhook.StatusCode);
        Assert.Equal(HttpStatusCode.OK, api.StatusCode);
    }

    [Fact]
    public async Task AShop_CanMakeOnlySoManyChanges_ButKeepsReading()
    {
        await using var system = await StartDemoAsync(new() { ["Demo:ChangesPerShop"] = "2" });
        var shop = await OpenShopAsync(system);
        await shop.SendAsync();
        await shop.SendAsync();

        var third = await shop.PostMessageAsync("order.created", "{}");
        var read = await shop.Http.GetAsync("/v1/stats", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }

    [Fact]
    public async Task OldShops_AreDeleted_ButRealTenantsStay()
    {
        await using var system = await StartDemoAsync();
        var shop = await OpenShopAsync(system);
        var customer = await system.CreateTenantAsync();
        await system.SqlAsync("UPDATE tenants SET expires_at = now() - interval '1 second' WHERE expires_at IS NOT NULL");

        await ActivatorUtilities.CreateInstance<MaintenanceService>(system.Services)
            .DeleteExpiredTenantsAsync(TestContext.Current.CancellationToken);
        var visitor = await shop.Http.GetAsync("/v1/stats", TestContext.Current.CancellationToken);
        var tenant = await customer.Http.GetAsync("/v1/stats", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, visitor.StatusCode);
        Assert.Equal(HttpStatusCode.OK, tenant.StatusCode);
        Assert.Equal(0L, await system.SqlAsync("SELECT count(*) FROM deliveries"));
    }

    [Theory]
    [InlineData("orders", HttpStatusCode.OK)]
    [InlineData("legacy", HttpStatusCode.InternalServerError)]
    [InlineData("my-endpoint", HttpStatusCode.OK)]
    public async Task TheDemo_PlaysTheReceivers(string name, HttpStatusCode expected)
    {
        await using var system = await StartDemoAsync();

        var response = await system.Client().PostAsJsonAsync(
            $"/demo/{name}", new { }, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
    }

    private Task<HooklineSystem> StartDemoAsync(Dictionary<string, string?>? settings = null) =>
        HooklineSystem.StartAsync(postgres, new(settings ?? [])
        {
            ["Demo:PublicUrl"] = PublicUrl,
            ["Hookline:AllowPrivateDestinations"] = "false",
        });

    private static async Task<long> CountMessagesAsync(HooklineSystem system) =>
        (long)(await system.SqlAsync("SELECT count(*) FROM messages"))!;

    private static async Task<HttpResponseMessage> OpenAsync(HooklineSystem system, string? address = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/demo");
        if (address is not null)
        {
            request.Headers.Add("X-Real-IP", address);
        }

        return await system.Client().SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task<TenantApi> OpenShopAsync(HooklineSystem system)
    {
        var shop = await HooklineSystem.ReadAsync<TenantCredentials>(await OpenAsync(system));
        return new TenantApi(system.Client(shop.ApiKey), shop);
    }
}
