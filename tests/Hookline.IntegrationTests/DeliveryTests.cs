using System.Net.Http.Json;
using Hookline.Contracts;
using Hookline.IntegrationTests.Harness;

namespace Hookline.IntegrationTests;

public sealed class DeliveryTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Send_DeliversTheExactPayloadWithAValidSignature()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        await system.StartWorkerAsync();
        var tenant = await system.CreateTenantAsync();
        var endpoint = await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        const string payload = """{ "amount": 10.50,  "note": "café \u0000 ✓", "nested": {"b":1,"a":2} }""";

        var message = await tenant.SendAsync("order.created", payload);
        var delivery = Assert.Single(await tenant.WaitForDeliveriesAsync(message.Id));

        Assert.Equal(DeliveryStatus.Succeeded, delivery.Status);
        var received = Assert.Single(system.Receiver.Received("/ok"));
        Assert.Equal(payload, received.Body);
        Assert.Equal(message.Id.ToString(), received.MessageId);
        Assert.True(received.IsSignedWith(endpoint.Secret));
        Assert.False(received.IsSignedWith("whsec_" + Convert.ToBase64String(new byte[32])));
    }

    [Fact]
    public async Task Send_RetriesUntilTheReceiverRecovers_AndRecordsEveryAttempt()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        await system.StartWorkerAsync();
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.OnStatus("/flaky", call => call < 3 ? 503 : 200));

        var message = await tenant.SendAsync();
        var delivery = Assert.Single(await tenant.WaitForDeliveriesAsync(message.Id));
        var detail = await tenant.GetAsync<DeliveryDetail>($"/v1/deliveries/{delivery.Id}");

        Assert.Equal(DeliveryStatus.Succeeded, delivery.Status);
        Assert.Equal([503, 503, 200], detail.Attempts.Select(a => a.StatusCode!.Value));
        Assert.Equal([1, 2, 3], detail.Attempts.Select(a => a.Number));
    }

    [Fact]
    public async Task Send_DeadLettersAfterTheLastAttempt_AndReplayDeliversIt()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        await system.StartWorkerAsync();
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.OnStatus("/down", call => call <= 3 ? 500 : 200));

        var message = await tenant.SendAsync();
        var dead = Assert.Single(await tenant.WaitForDeliveriesAsync(message.Id));
        Assert.Equal(DeliveryStatus.Dead, dead.Status);
        Assert.Equal(3, dead.AttemptCount);

        var replay = await HooklineSystem.ReadAsync<DeliveryResponse>(
            await tenant.Http.PostAsync($"/v1/deliveries/{dead.Id}/replay", null, TestContext.Current.CancellationToken));
        var deliveries = await tenant.WaitForDeliveriesAsync(message.Id);

        Assert.Equal(dead.Id, replay.ReplayOfId);
        Assert.Equal(DeliveryStatus.Succeeded, deliveries.Single(d => d.Id == replay.Id).Status);
        Assert.Equal(DeliveryStatus.Dead, deliveries.Single(d => d.Id == dead.Id).Status);
    }

    [Fact]
    public async Task Send_DisablesTheEndpoint_WhenTheReceiverIsGone()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        await system.StartWorkerAsync();
        var tenant = await system.CreateTenantAsync();
        var created = await tenant.CreateEndpointAsync(system.Receiver.OnStatus("/gone", _ => 410));

        var message = await tenant.SendAsync();
        var delivery = Assert.Single(await tenant.WaitForDeliveriesAsync(message.Id));
        var endpoint = await tenant.GetAsync<EndpointResponse>($"/v1/endpoints/{created.Endpoint.Id}");
        var next = await tenant.SendAsync();

        Assert.Equal(DeliveryStatus.Dead, delivery.Status);
        Assert.Equal(1, delivery.AttemptCount);
        Assert.Equal(EndpointStatus.Disabled, endpoint.Status);
        Assert.NotNull(endpoint.DisabledReason);
        Assert.Equal(0, next.Deliveries);
    }
}
