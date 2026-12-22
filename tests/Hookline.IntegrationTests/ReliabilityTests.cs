using System.Net.Http.Json;
using Hookline.Contracts;
using Hookline.Core.Delivery;
using Hookline.Infrastructure.Delivery;
using Hookline.IntegrationTests.Harness;

namespace Hookline.IntegrationTests;

public sealed class ReliabilityTests(PostgresFixture postgres)
{
    [Fact]
    public async Task ManyWorkers_DeliverEveryMessageExactlyOnce_WhenNothingFails()
    {
        const int messageCount = 300;
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/a");
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/b");
        var sent = await Task.WhenAll(Enumerable.Range(0, messageCount).Select(_ => tenant.SendAsync()));

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => system.StartWorkerAsync()));
        await HooklineSystem.EventuallyAsync(
            () => tenant.GetAsync<StatsResponse>("/v1/stats"), stats => stats.Pending == 0);

        var expected = sent.Select(m => m.Id.ToString()).Order();
        Assert.Equal(expected, system.Receiver.Received("/a").Select(r => r.MessageId).Order());
        Assert.Equal(expected, system.Receiver.Received("/b").Select(r => r.MessageId).Order());
    }

    [Fact]
    public async Task CrashedWorker_LosesItsLease_AndAnotherWorkerDelivers()
    {
        await using var system = await HooklineSystem.StartAsync(postgres, new()
        {
            ["Dispatcher:LeaseDuration"] = "00:00:01",
            ["Dispatcher:RequestTimeout"] = "00:00:00.500",
        });
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        var message = await tenant.SendAsync();

        // This worker claims the delivery and then "crashes" before finishing it.
        var crashed = system.Services.GetRequiredService<DeliveryQueue>();
        var stale = Assert.Single(await crashed.ClaimAsync(10, [], TestContext.Current.CancellationToken));

        await system.StartWorkerAsync();
        var delivery = Assert.Single(await tenant.WaitForDeliveriesAsync(message.Id));
        var accepted = await crashed.CompleteAsync(
            stale,
            new AttemptResult(AttemptOutcome.Responded, TimeSpan.Zero, StatusCode: 500),
            new DeliveryDecision(DeliveryVerdict.Dead, TimeSpan.Zero, DisableEndpoint: false),
            TestContext.Current.CancellationToken);

        Assert.False(accepted);
        Assert.Equal(DeliveryStatus.Succeeded, delivery.Status);
        Assert.Equal(2, delivery.AttemptCount);
        Assert.Single(system.Receiver.Received("/ok"));
    }

    [Fact]
    public async Task RepeatedCrashes_EndInADeadLetter_InsteadOfLoopingForever()
    {
        await using var system = await HooklineSystem.StartAsync(postgres, new()
        {
            ["Dispatcher:LeaseDuration"] = "00:00:00.200",
            ["Dispatcher:RequestTimeout"] = "00:00:00.100",
        });
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/poison");
        var message = await tenant.SendAsync();

        var queue = system.Services.GetRequiredService<DeliveryQueue>();
        for (var crash = 0; crash < 3; crash++)
        {
            await HooklineSystem.EventuallyAsync(
                () => queue.ClaimAsync(1, [], TestContext.Current.CancellationToken), claimed => claimed.Count == 1);
        }

        await system.StartWorkerAsync();
        var delivery = Assert.Single(await tenant.WaitForDeliveriesAsync(message.Id));

        Assert.Equal(DeliveryStatus.Dead, delivery.Status);
        Assert.Empty(system.Receiver.Received("/poison"));
    }

    [Fact]
    public async Task StaleWorker_CannotFinishADelivery_ThatAnotherWorkerNowHolds()
    {
        await using var system = await HooklineSystem.StartAsync(postgres, new()
        {
            ["Dispatcher:LeaseDuration"] = "00:00:00.200",
            ["Dispatcher:RequestTimeout"] = "00:00:00.100",
        });
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        await tenant.SendAsync();
        var queue = system.Services.GetRequiredService<DeliveryQueue>();
        Task<IReadOnlyList<ClaimedDelivery>> ClaimAsync() => queue.ClaimAsync(1, [], TestContext.Current.CancellationToken);
        Task<bool> CompleteAsync(ClaimedDelivery delivery) => queue.CompleteAsync(
            delivery,
            new AttemptResult(AttemptOutcome.Responded, TimeSpan.Zero, StatusCode: 200),
            new DeliveryDecision(DeliveryVerdict.Succeeded, TimeSpan.Zero, DisableEndpoint: false),
            TestContext.Current.CancellationToken);

        var stale = Assert.Single(await ClaimAsync());
        var current = Assert.Single(await HooklineSystem.EventuallyAsync(ClaimAsync, claimed => claimed.Count == 1));

        Assert.Equal(stale.Id, current.Id);
        Assert.False(await CompleteAsync(stale));
        Assert.True(await CompleteAsync(current));
    }

    [Fact]
    public async Task DroppedDatabaseConnections_DoNotCauseASecondSend()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        using var release = new SemaphoreSlim(0);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.On("/slow", (_, _) => release.WaitAsync()));
        await system.StartWorkerAsync();
        var sent = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => tenant.SendAsync()));
        await HooklineSystem.EventuallyAsync(
            () => Task.FromResult(system.Receiver.Received("/slow").Count), count => count == 5);

        // What a database failover looks like to a worker that is waiting for receivers.
        await system.SqlAsync("""
            SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity
            WHERE datname = current_database() AND pid <> pg_backend_pid()
            """);
        release.Release(100);
        var pending = await HooklineSystem.EventuallyAsync(
            async () => (long)(await system.SqlAsync("SELECT count(*) FROM deliveries WHERE status = 'pending'"))!,
            count => count == 0);

        Assert.Equal(0, pending);
        Assert.Equal(sent.Length, system.Receiver.Received("/slow").Count);
    }

    [Fact]
    public async Task ABusyWorker_StaysWithinItsDatabaseConnections()
    {
        const int limit = 4;
        await using var system = await HooklineSystem.StartAsync(
            postgres, new() { ["Hookline:MaxDatabaseConnections"] = $"{limit}" });
        var tenant = await system.CreateTenantAsync();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => tenant.CreateEndpointAsync($"{system.Receiver.BaseUrl}/{i}")));
        await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => tenant.SendAsync()));

        await system.StartWorkerAsync(new() { ["Dispatcher:PerTenantConcurrency"] = "64" });
        await HooklineSystem.EventuallyAsync(
            () => tenant.GetAsync<StatsResponse>("/v1/stats"), stats => stats.Succeeded == 320);
        var connections = (long)(await system.SqlAsync(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()"))!;

        // One pool for the API and one for the worker. Idle connections stay open, so this is close to the peak.
        Assert.InRange(connections, 1, limit * 2);
    }
}
