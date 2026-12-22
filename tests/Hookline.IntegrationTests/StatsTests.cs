using System.Net.Http.Json;
using Hookline.Contracts;
using Hookline.IntegrationTests.Harness;

namespace Hookline.IntegrationTests;

public sealed class StatsTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Stats_CountWhatFinishedInTheLastHour_HoweverLongAgoItWasSent()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok", "good");
        await tenant.CreateEndpointAsync(system.Receiver.OnStatus("/broken", _ => 500), "bad");
        await tenant.SendAsync("good");
        await tenant.SendAsync("bad");

        // With the default backoff, a delivery gives up hours after it was created.
        await system.SqlAsync("UPDATE deliveries SET created_at = now() - interval '5 hours'");
        await system.StartWorkerAsync();
        var stats = await HooklineSystem.EventuallyAsync(
            () => tenant.GetAsync<StatsResponse>("/v1/stats"), s => s.Pending == 0);

        Assert.Equal((1, 1), (stats.Succeeded, stats.Dead));
        Assert.Equal((1, 3), (stats.Minutes.Sum(m => m.Succeeded), stats.Minutes.Sum(m => m.Failed)));
        Assert.Equal(60, stats.Minutes.Count);
        Assert.NotNull(stats.MedianMs);
        Assert.NotNull(stats.P95Ms);
    }

    [Fact]
    public async Task Stats_LeaveOutOlderResultsAndOtherTenants()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        var other = await system.CreateTenantAsync("Other");
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        await tenant.WaitForDeliveriesAsync((await SendWithWorkerAsync(system, tenant)).Id);

        var othersView = await other.GetAsync<StatsResponse>("/v1/stats");
        await system.SqlAsync("""
            UPDATE deliveries SET completed_at = now() - interval '2 hours';
            UPDATE delivery_attempts SET started_at = now() - interval '2 hours';
            """);
        var later = await tenant.GetAsync<StatsResponse>("/v1/stats");

        Assert.All([othersView, later], stats =>
        {
            Assert.Equal(0, stats.Succeeded);
            Assert.Equal(0, stats.Minutes.Sum(m => m.Succeeded));
            Assert.Null(stats.MedianMs);
        });
    }

    [Fact]
    public async Task Stats_DoNotReportADelay_WhileAnEndpointIsPausedOnPurpose()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        var created = await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        await tenant.SendAsync();
        await system.SqlAsync("UPDATE deliveries SET next_attempt_at = now() - interval '1 day'");
        var running = await tenant.GetAsync<StatsResponse>("/v1/stats");

        await tenant.Http.PatchAsJsonAsync(
            $"/v1/endpoints/{created.Endpoint.Id}", new { status = "disabled" }, TestContext.Current.CancellationToken);
        var paused = await tenant.GetAsync<StatsResponse>("/v1/stats");

        Assert.True(running.OldestDueSeconds > 86_000);
        Assert.Null(paused.OldestDueSeconds);
        Assert.Equal(1, paused.Pending);
    }

    private static async Task<MessageAccepted> SendWithWorkerAsync(HooklineSystem system, TenantApi tenant)
    {
        await system.StartWorkerAsync();
        return await tenant.SendAsync();
    }
}
