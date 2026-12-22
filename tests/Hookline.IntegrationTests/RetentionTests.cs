using System.Net;
using Hookline.Contracts;
using Hookline.Infrastructure.Delivery;
using Hookline.IntegrationTests.Harness;

namespace Hookline.IntegrationTests;

public sealed class RetentionTests(PostgresFixture postgres)
{
    private const string AgeMessages = "UPDATE messages SET created_at = now() - interval '31 days'";

    [Theory]
    [InlineData("status = 'dead', completed_at = now() - interval '31 days'", 0)]
    [InlineData("status = 'dead', completed_at = now() - interval '1 minute'", 1)]
    [InlineData("status = 'pending', completed_at = NULL", 1)]
    public async Task OldMessages_AreDeleted_OnlyOnceEveryDeliveryFinishedLongAgo(string delivery, int expectedLeft)
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        await tenant.SendAsync();
        await system.SqlAsync($"{AgeMessages}; UPDATE deliveries SET {delivery}");

        await DeleteExpiredAsync(system);

        Assert.Equal(expectedLeft, (await tenant.GetAsync<DeliveryResponse[]>("/v1/deliveries")).Length);
    }

    [Fact]
    public async Task RecentMessages_AreKept()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        var message = await tenant.SendAsync();

        Assert.Equal(0, await DeleteExpiredAsync(system));
        Assert.Equal(message.Id, (await tenant.GetAsync<MessageResponse>($"/v1/messages/{message.Id}")).Id);
    }

    [Fact]
    public async Task ALargeBacklog_IsClearedInOnePass()
    {
        const int backlog = 2500;
        await using var system = await HooklineSystem.StartAsync(postgres);
        await system.CreateTenantAsync();
        await system.SqlAsync($"""
            INSERT INTO messages (id, tenant_id, event_type, payload, content_hash, created_at)
            SELECT gen_random_uuid(), t.id, 'old', '1', '', now() - interval '31 days'
            FROM tenants t, generate_series(1, {backlog})
            """);

        Assert.Equal(backlog, await DeleteExpiredAsync(system));
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("disabled")]
    public async Task ADeliveryThatWaitedTooLong_BecomesADeadLetter_WhateverItsEndpointIsDoing(string endpointStatus)
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        var old = await tenant.SendAsync();
        await system.SqlAsync("UPDATE deliveries SET created_at = now() - interval '4 days'");
        var recent = await tenant.SendAsync();
        await system.SqlAsync($"UPDATE endpoints SET status = '{endpointStatus}'");

        using var maintenance = Maintenance(system);
        var gaveUp = await maintenance.GiveUpOnOverdueAsync(TestContext.Current.CancellationToken);
        var overdue = Assert.Single((await tenant.GetAsync<MessageResponse>($"/v1/messages/{old.Id}")).Deliveries);
        var waiting = Assert.Single((await tenant.GetAsync<MessageResponse>($"/v1/messages/{recent.Id}")).Deliveries);
        var replay = await tenant.Http.PostAsync(
            $"/v1/deliveries/{overdue.Id}/replay", null, TestContext.Current.CancellationToken);

        Assert.Equal(1, gaveUp);
        Assert.Equal(DeliveryStatus.Dead, overdue.Status);
        Assert.NotNull(overdue.LastError);
        Assert.NotNull(overdue.CompletedAt);
        Assert.Equal(DeliveryStatus.Pending, waiting.Status);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
    }

    [Fact]
    public async Task ADeliveryBeingSentRightNow_IsNotGivenUpOn()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        await tenant.SendAsync();
        await system.SqlAsync("UPDATE deliveries SET created_at = now() - interval '4 days'");
        Assert.Single(await system.Services.GetRequiredService<DeliveryQueue>()
            .ClaimAsync(1, [], TestContext.Current.CancellationToken));

        using var maintenance = Maintenance(system);

        Assert.Equal(0, await maintenance.GiveUpOnOverdueAsync(TestContext.Current.CancellationToken));
    }

    private static MaintenanceService Maintenance(HooklineSystem system) =>
        ActivatorUtilities.CreateInstance<MaintenanceService>(system.Services);

    private static async Task<int> DeleteExpiredAsync(HooklineSystem system)
    {
        using var maintenance = Maintenance(system);
        return await maintenance.DeleteExpiredAsync(TestContext.Current.CancellationToken);
    }
}
