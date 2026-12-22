using System.Net.Http.Json;
using Hookline.Contracts;
using Hookline.Core.Delivery;
using Hookline.Infrastructure.Delivery;
using Hookline.IntegrationTests.Harness;

namespace Hookline.IntegrationTests;

public sealed class IsolationTests(PostgresFixture postgres)
{
    [Fact]
    public async Task FailingEndpoint_IsRestedByTheCircuitBreaker_AndProbedOnceBeforeRecovering()
    {
        const int threshold = 3;
        await using var system = await HooklineSystem.StartAsync(postgres, new()
        {
            ["Dispatcher:MaxAttempts"] = "50",
            ["Dispatcher:PerEndpointConcurrency"] = "1",
            ["Dispatcher:CircuitFailureThreshold"] = $"{threshold}",
            ["Dispatcher:CircuitCooldown"] = "00:00:01.500",
        });
        var healthy = false;
        var tenant = await system.CreateTenantAsync();
        var created = await tenant.CreateEndpointAsync(
            system.Receiver.OnStatus("/sick", _ => Volatile.Read(ref healthy) ? 200 : 500));
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => tenant.SendAsync()));

        await system.StartWorkerAsync();
        Task<EndpointResponse> ReadEndpoint() => tenant.GetAsync<EndpointResponse>($"/v1/endpoints/{created.Endpoint.Id}");
        await HooklineSystem.EventuallyAsync(ReadEndpoint, e => e.CircuitOpenUntil is not null);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        var callsWhileOpen = system.Receiver.Received("/sick").Count;

        await HooklineSystem.EventuallyAsync(ReadEndpoint, e => e.ConsecutiveFailures == threshold + 1);
        var callsAfterProbe = system.Receiver.Received("/sick").Count;

        Volatile.Write(ref healthy, true);
        await HooklineSystem.EventuallyAsync(
            () => tenant.GetAsync<StatsResponse>("/v1/stats"), stats => stats.Pending == 0);
        var recovered = await ReadEndpoint();

        Assert.Equal(threshold, callsWhileOpen);
        Assert.Equal(threshold + 1, callsAfterProbe);
        Assert.Equal(0, recovered.ConsecutiveFailures);
        Assert.Null(recovered.CircuitOpenUntil);
    }

    [Fact]
    public async Task SlowEndpoint_DoesNotHoldUpOtherEndpoints()
    {
        await using var system = await HooklineSystem.StartAsync(postgres, new()
        {
            ["Dispatcher:Concurrency"] = "8",
            ["Dispatcher:PerEndpointConcurrency"] = "2",
        });
        using var release = new SemaphoreSlim(0);
        var slowTenant = await system.CreateTenantAsync("Slow");
        var fastTenant = await system.CreateTenantAsync("Fast");
        await slowTenant.CreateEndpointAsync(system.Receiver.On("/slow", (context, _) => release.WaitAsync(context.RequestAborted)));
        await fastTenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/fast");
        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => slowTenant.SendAsync()));

        await system.StartWorkerAsync();
        await HooklineSystem.EventuallyAsync(
            () => Task.FromResult(system.Receiver.Received("/slow").Count), count => count >= 2);
        var message = await fastTenant.SendAsync();
        var delivery = Assert.Single(await fastTenant.WaitForDeliveriesAsync(message.Id));

        Assert.Equal(DeliveryStatus.Succeeded, delivery.Status);
        Assert.Equal(2, system.Receiver.Received("/slow").Count);
        release.Release(100);
    }

    [Fact]
    public async Task StoppingAWorker_FinishesWorkAlreadyInFlight()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        using var release = new SemaphoreSlim(0);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.On("/slow", (_, _) => release.WaitAsync()));
        var worker = await system.StartWorkerAsync();
        var message = await tenant.SendAsync();
        await HooklineSystem.EventuallyAsync(
            () => Task.FromResult(system.Receiver.Received("/slow").Count), count => count == 1);

        var stopping = worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.False(stopping.IsCompleted);
        release.Release();
        await stopping;

        var delivery = Assert.Single((await tenant.GetAsync<MessageResponse>($"/v1/messages/{message.Id}")).Deliveries);
        Assert.Equal(DeliveryStatus.Succeeded, delivery.Status);
        Assert.Equal(1, delivery.AttemptCount);
    }

    [Fact]
    public async Task OneTenantWithManySlowEndpoints_CannotUseEveryWorkerSlot()
    {
        const int perTenant = 4;
        await using var system = await HooklineSystem.StartAsync(postgres, new()
        {
            ["Dispatcher:Concurrency"] = "8",
            ["Dispatcher:PerEndpointConcurrency"] = "2",
            ["Dispatcher:PerTenantConcurrency"] = $"{perTenant}",
        });
        using var release = new SemaphoreSlim(0);
        var greedy = await system.CreateTenantAsync("Greedy");
        var modest = await system.CreateTenantAsync("Modest");
        var hang = system.Receiver.On("/hang", (context, _) => release.WaitAsync(context.RequestAborted));
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => greedy.CreateEndpointAsync(hang)));
        await modest.CreateEndpointAsync(system.Receiver.BaseUrl + "/modest");
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => greedy.SendAsync()));

        await system.StartWorkerAsync();
        await HooklineSystem.EventuallyAsync(
            () => Task.FromResult(system.Receiver.Received("/hang").Count), count => count == perTenant);
        var message = await modest.SendAsync();
        var delivery = Assert.Single(await modest.WaitForDeliveriesAsync(message.Id));

        Assert.Equal(DeliveryStatus.Succeeded, delivery.Status);
        Assert.Equal(perTenant, system.Receiver.Received("/hang").Count);
        release.Release(100);
    }

    [Fact]
    public async Task HalfOpenEndpoint_GetsASingleProbe_EvenWithSpareSlotsAndSeveralWorkers()
    {
        await using var system = await HooklineSystem.StartAsync(postgres, new() { ["Dispatcher:CircuitFailureThreshold"] = "3" });
        using var release = new SemaphoreSlim(0);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.On("/recovering", (_, _) => release.WaitAsync()));
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => tenant.SendAsync()));
        await system.SqlAsync("UPDATE endpoints SET consecutive_failures = 3, circuit_open_until = now() - interval '1 second'");

        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => system.StartWorkerAsync()));
        await HooklineSystem.EventuallyAsync(
            () => Task.FromResult(system.Receiver.Received("/recovering").Count), count => count >= 1);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        var callsDuringProbe = system.Receiver.Received("/recovering").Count;
        release.Release(100);
        await HooklineSystem.EventuallyAsync(
            () => tenant.GetAsync<StatsResponse>("/v1/stats"), stats => stats.Succeeded == 20);

        Assert.Equal(1, callsDuringProbe);
    }
}
