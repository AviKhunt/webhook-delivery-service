using System.Net.Http.Json;
using Hookline.Contracts;
using Hookline.IntegrationTests.Harness;

namespace Hookline.IntegrationTests;

public sealed class OutboundSecurityTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Send_DoesNotFollowRedirects()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        await system.StartWorkerAsync();
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.On("/moved", (context, _) =>
        {
            context.Response.Redirect("/internal");
            return Task.CompletedTask;
        }));

        var message = await tenant.SendAsync();
        var delivery = Assert.Single(await tenant.WaitForDeliveriesAsync(message.Id));

        Assert.Equal(302, delivery.LastStatusCode);
        Assert.Empty(system.Receiver.Received("/internal"));
    }

    [Fact]
    public async Task Send_RefusesPrivateAddresses_WithoutRevealingWhetherTheHostExists()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();

        // The API accepts these names here. The worker must still refuse once one resolves to loopback.
        await tenant.CreateEndpointAsync(
            system.Receiver.BaseUrl.Replace("127.0.0.1", "localhost", StringComparison.Ordinal) + "/secret");
        await tenant.CreateEndpointAsync("http://no-such-host.invalid/secret");
        await system.StartWorkerAsync(new() { ["Hookline:AllowPrivateDestinations"] = "false" });

        var message = await tenant.SendAsync();
        var deliveries = await tenant.WaitForDeliveriesAsync(message.Id);

        Assert.Empty(system.Receiver.Received("/secret"));
        Assert.All(deliveries, delivery => Assert.Equal(DeliveryStatus.Dead, delivery.Status));
        Assert.Single(deliveries.Select(delivery => (delivery.LastError, delivery.AttemptCount)).Distinct());
    }

    [Fact]
    public async Task Send_SignsWithBothSecrets_WhileARotationIsInProgress()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        await system.StartWorkerAsync();
        var tenant = await system.CreateTenantAsync();
        var original = await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");

        var rotated = await HooklineSystem.ReadAsync<EndpointCredentials>(
            await tenant.Http.PostAsync($"/v1/endpoints/{original.Endpoint.Id}/rotate-secret", null, TestContext.Current.CancellationToken));
        var message = await tenant.SendAsync();
        await tenant.WaitForDeliveriesAsync(message.Id);

        var received = Assert.Single(system.Receiver.Received("/ok"));
        Assert.NotEqual(original.Secret, rotated.Secret);
        Assert.True(received.IsSignedWith(original.Secret));
        Assert.True(received.IsSignedWith(rotated.Secret));
    }

    [Fact]
    public async Task Send_StoresAReceiverErrorBody_EvenWithNulBytes()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        await system.StartWorkerAsync(new() { ["Dispatcher:MaxAttempts"] = "1" });
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.On("/binary", async (context, _) =>
        {
            context.Response.StatusCode = 500;
            await context.Response.Body.WriteAsync(new byte[] { (byte)'o', 0, (byte)'k', 0xFF });
        }));

        var message = await tenant.SendAsync();
        var delivery = Assert.Single(await tenant.WaitForDeliveriesAsync(message.Id));
        var detail = await tenant.GetAsync<DeliveryDetail>($"/v1/deliveries/{delivery.Id}");

        Assert.Equal("o\uFFFDk\uFFFD", Assert.Single(detail.Attempts).ResponseBody);
    }
}
