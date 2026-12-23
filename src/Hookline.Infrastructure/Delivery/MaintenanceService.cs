using Hookline.Infrastructure.Telemetry;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Hookline.Infrastructure.Delivery;

/// <summary>Measures the backlog for alerts, gives up on deliveries that waited too long, and deletes old history and expired tenants.</summary>
public sealed partial class MaintenanceService(
    NpgsqlDataSource dataSource,
    DeliveryQueue queue,
    HooklineMetrics metrics,
    TimeProvider time,
    IOptions<DispatcherOptions> options,
    ILogger<MaintenanceService> logger) : BackgroundService
{
    // While an endpoint rests or is paused, its deliveries wait without using up attempts. This gives up on them after the limit.
    // A delivery on a live lease is being sent right now, so it is left alone.
    private const string GiveUpSql = """
        UPDATE deliveries
        SET status = 'dead', completed_at = now(), lease_token = NULL, last_error = 'Not accepted in time'
        WHERE id IN (
            SELECT id
            FROM deliveries
            WHERE status = 'pending' AND created_at < now() - @max_age
              AND (lease_token IS NULL OR next_attempt_at <= now())
            LIMIT @batch
            FOR UPDATE SKIP LOCKED
        )
        """;

    // A message goes only when each of its deliveries finished longer ago than the retention period. Judging by the
    // message's own age would delete a delivery that waited weeks on a paused endpoint and then failed a second ago.
    private const string IsFinished = """
        NOT EXISTS (
            SELECT 1 FROM deliveries d
            WHERE d.message_id = m.id AND (d.status = 'pending' OR d.completed_at >= now() - @retention))
        """;

    // Small batches keep locks short. SKIP LOCKED lets several workers clean up without queueing behind each other.
    private const string LockExpiredSql = $"""
        SELECT m.id
        FROM messages m
        WHERE m.created_at < now() - @retention AND {IsFinished}
        ORDER BY m.created_at
        LIMIT @batch
        FOR UPDATE SKIP LOCKED
        """;

    // Checked again under the lock, which a replay also needs. One that got in just before the lock is seen here.
    private const string DeleteLockedSql = $"DELETE FROM messages m WHERE m.id = ANY (@ids) AND {IsFinished}";

    private const int BatchSize = 1000;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            try
            {
                metrics.QueueMeasured(await queue.MeasureAsync(stoppingToken));
                await GiveUpOnOverdueAsync(stoppingToken);
                await DeleteExpiredAsync(stoppingToken);
                await DeleteExpiredTenantsAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailed(exception);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Moves deliveries that waited longer than the limit to the dead letters.</summary>
    public async Task<int> GiveUpOnOverdueAsync(CancellationToken cancellationToken)
    {
        var total = await InBatchesAsync(GiveUpBatchAsync, cancellationToken);
        if (total > 0)
        {
            metrics.GaveUpWaiting(total);
            LogGaveUp(total, options.Value.MaxDeliveryAge);
        }

        return total;
    }

    /// <summary>Deletes messages whose deliveries all finished before the retention period.</summary>
    public async Task<int> DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        var total = await InBatchesAsync(DeleteBatchAsync, cancellationToken);
        if (total > 0)
        {
            LogDeleted(total);
        }

        return total;
    }

    /// <summary>Deletes tenants that were only meant to exist for a while, with everything they have.</summary>
    public async Task DeleteExpiredTenantsAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("DELETE FROM tenants WHERE expires_at < now()");
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        if (deleted > 0)
        {
            LogTenantsDeleted(deleted);
        }
    }

    private static async Task<int> InBatchesAsync(Func<CancellationToken, Task<int>> runBatch, CancellationToken cancellationToken)
    {
        var total = 0;
        int changed;
        do
        {
            changed = await runBatch(cancellationToken);
            total += changed;
        }
        while (changed == BatchSize);

        return total;
    }

    private async Task<int> GiveUpBatchAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(GiveUpSql);
        command.Parameters.AddWithValue("max_age", options.Value.MaxDeliveryAge);
        command.Parameters.AddWithValue("batch", BatchSize);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<int> DeleteBatchAsync(CancellationToken cancellationToken)
    {
        var retention = TimeSpan.FromDays(options.Value.RetentionDays);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using var find = new NpgsqlCommand(LockExpiredSql, connection, transaction);
        find.Parameters.AddWithValue("retention", retention);
        find.Parameters.AddWithValue("batch", BatchSize);
        var ids = new List<Guid>();
        await using (var reader = await find.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        await using var delete = new NpgsqlCommand(DeleteLockedSql, connection, transaction);
        delete.Parameters.AddWithValue("retention", retention);
        delete.Parameters.AddWithValue("ids", ids);
        var deleted = ids.Count == 0 ? 0 : await delete.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return deleted;
    }

    [LoggerMessage(LogLevel.Warning, "Gave up on {Count} deliveries that were still waiting after {MaxAge}")]
    private partial void LogGaveUp(int count, TimeSpan maxAge);

    [LoggerMessage(LogLevel.Information, "Deleted {Count} messages past their retention period")]
    private partial void LogDeleted(int count);

    [LoggerMessage(LogLevel.Information, "Deleted {Count} expired tenants")]
    private partial void LogTenantsDeleted(int count);

    [LoggerMessage(LogLevel.Error, "Maintenance pass failed and will run again")]
    private partial void LogFailed(Exception exception);
}
