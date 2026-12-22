using System.Net;
using Hookline.IntegrationTests.Harness;
using Npgsql;

namespace Hookline.IntegrationTests;

/// <summary>Two operations on the same rows at once. Each test holds the locks itself, so the order never varies.</summary>
public sealed class RaceTests(PostgresFixture postgres)
{
    [Theory]
    [InlineData("messages")]
    [InlineData("endpoints")]
    public async Task ReplayingADelivery_WhileItsParentIsBeingDeleted_SaysNotFound(string parent)
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        await tenant.SendAsync();
        await system.SqlAsync("UPDATE deliveries SET status = 'dead', completed_at = now()");
        var id = await system.SqlAsync("SELECT id FROM deliveries");
        await using var other = await BeginAsync(system);
        await other.RunAsync($"SELECT 1 FROM {parent} FOR UPDATE");

        var replaying = tenant.Http.PostAsync($"/v1/deliveries/{id}/replay", null, TestContext.Current.CancellationToken);
        await system.WaitForBlockedQueryAsync();
        await other.RunAsync($"DELETE FROM {parent}");
        await other.CommitAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await replaying).StatusCode);
    }

    [Fact]
    public async Task DeletingAnEndpoint_WhileAWorkerSavesAResultForIt_StillSucceeds()
    {
        await using var system = await HooklineSystem.StartAsync(postgres);
        var tenant = await system.CreateTenantAsync();
        var created = await tenant.CreateEndpointAsync(system.Receiver.BaseUrl + "/ok");
        await tenant.SendAsync();
        await using var worker = await BeginAsync(system);
        await worker.RunAsync("SET LOCAL deadlock_timeout = '1min'"); // Makes Postgres cancel the deletion, not this one.
        await worker.RunAsync("UPDATE deliveries SET status = 'pending'");

        var deleting = tenant.Http.DeleteAsync($"/v1/endpoints/{created.Endpoint.Id}", TestContext.Current.CancellationToken);
        await system.WaitForBlockedQueryAsync();
        await worker.RunAsync("UPDATE endpoints SET consecutive_failures = 1");
        await worker.CommitAsync();

        Assert.Equal(HttpStatusCode.OK, (await deleting).StatusCode);
        Assert.Equal(0L, await system.SqlAsync("SELECT count(*) FROM endpoints"));
    }

    private static async Task<OpenTransaction> BeginAsync(HooklineSystem system)
    {
        var connection = new NpgsqlConnection(system.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return new OpenTransaction(connection, await connection.BeginTransactionAsync(TestContext.Current.CancellationToken));
    }

    private sealed class OpenTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public async Task RunAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        public Task CommitAsync() => transaction.CommitAsync(TestContext.Current.CancellationToken);

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
