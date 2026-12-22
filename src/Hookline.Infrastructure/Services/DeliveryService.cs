using System.Linq.Expressions;
using System.Text.Json;
using Hookline.Contracts;
using Hookline.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Hookline.Infrastructure.Services;

public enum ReplayOutcome
{
    Queued,
    NotFound,
    StillPending,
}

/// <summary>Reads delivery history and queues replays. Every query is scoped to the tenant.</summary>
public sealed class DeliveryService(HooklineDbContext db, NpgsqlDataSource dataSource)
{
    // A replay is a new row, so the record of the original failure is never overwritten. The locks wait for a deletion
    // that is under way, after which there is nothing left to replay.
    private const string ReplaySql = """
        INSERT INTO deliveries (id, tenant_id, message_id, endpoint_id, status, attempt_count, replay_of_id)
        SELECT @new_id, d.tenant_id, d.message_id, d.endpoint_id, 'pending', 0, d.id
        FROM deliveries d
        JOIN messages m ON m.id = d.message_id
        JOIN endpoints e ON e.id = d.endpoint_id
        WHERE d.id = @id AND d.tenant_id = @tenant_id AND d.status <> 'pending'
        FOR KEY SHARE OF m, e
        """;

    // Results are counted by when they happened. A delivery can give up hours after its message was sent.
    private const string SummarySql = """
        SELECT
            (SELECT count(*) FROM deliveries d JOIN endpoints e ON e.id = d.endpoint_id
              WHERE e.tenant_id = @tenant_id AND d.status = 'pending')::int,
            (SELECT extract(epoch FROM now() - min(d.next_attempt_at))::double precision
               FROM deliveries d JOIN endpoints e ON e.id = d.endpoint_id
              WHERE e.tenant_id = @tenant_id AND d.status = 'pending' AND d.next_attempt_at <= now()
                AND e.status = 'enabled'
                AND (e.circuit_open_until IS NULL OR e.circuit_open_until <= now())),
            count(*) FILTER (WHERE status = 'succeeded')::int,
            count(*) FILTER (WHERE status = 'dead')::int
        FROM deliveries
        WHERE tenant_id = @tenant_id AND completed_at >= now() - interval '1 hour'
        """;

    private const string LatencySql = """
        SELECT percentile_cont(0.5) WITHIN GROUP (ORDER BY duration_ms),
               percentile_cont(0.95) WITHIN GROUP (ORDER BY duration_ms)
        FROM delivery_attempts
        WHERE tenant_id = @tenant_id AND started_at >= now() - interval '1 hour'
        """;

    private const string MinutesSql = """
        SELECT m.minute,
               count(a.id) FILTER (WHERE a.error IS NULL)::int,
               count(a.id) FILTER (WHERE a.error IS NOT NULL)::int
        FROM generate_series(date_trunc('minute', now()) - interval '59 minutes', date_trunc('minute', now()), '1 minute') AS m(minute)
        LEFT JOIN delivery_attempts a
            ON a.tenant_id = @tenant_id AND a.started_at >= m.minute AND a.started_at < m.minute + interval '1 minute'
        GROUP BY m.minute
        ORDER BY m.minute
        """;

    internal static readonly Expression<Func<WebhookDelivery, DeliveryResponse>> ToResponse = d => new DeliveryResponse(
        d.Id,
        d.MessageId,
        d.EndpointId,
        d.Message!.EventType,
        d.Endpoint!.Url,
        d.Status,
        d.AttemptCount,
        d.Status == DeliveryStatus.Pending ? d.NextAttemptAt : null,
        d.LastStatusCode,
        d.LastError,
        d.ReplayOfId,
        d.CreatedAt,
        d.CompletedAt);

    /// <summary>Returns one page, newest first, and the position of the next one.</summary>
    public async Task<(IReadOnlyList<DeliveryResponse> Items, PageCursor? Next)> ListAsync(
        Guid tenantId, DeliveryStatus? status, Guid? endpointId, PageCursor? after, int limit, CancellationToken cancellationToken)
    {
        var query = db.Deliveries.AsNoTracking().Where(d => d.TenantId == tenantId);
        if (status is not null)
        {
            query = query.Where(d => d.Status == status);
        }

        if (endpointId is not null)
        {
            query = query.Where(d => d.EndpointId == endpointId);
        }

        if (after is not null)
        {
            // A row comparison lets Postgres seek straight to the position, however deep the page is.
            query = query.Where(d => EF.Functions.LessThan(
                ValueTuple.Create(d.CreatedAt, d.Id), ValueTuple.Create(after.CreatedAt, after.Id)));
        }

        var rows = await query
            .OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id)
            .Take(limit + 1)
            .Select(ToResponse)
            .ToListAsync(cancellationToken);
        var items = rows.Take(limit).ToList();

        return (items, rows.Count > limit ? new PageCursor(items[^1].CreatedAt, items[^1].Id) : null);
    }

    public async Task<DeliveryDetail?> FindAsync(Guid tenantId, Guid deliveryId, CancellationToken cancellationToken)
    {
        var owned = db.Deliveries.AsNoTracking().Where(d => d.TenantId == tenantId && d.Id == deliveryId);
        var delivery = await owned.Select(ToResponse).SingleOrDefaultAsync(cancellationToken);
        if (delivery is null)
        {
            return null;
        }

        var payload = await db.Messages.Where(m => m.Id == delivery.MessageId)
            .Select(m => m.Payload)
            .SingleAsync(cancellationToken);
        var attempts = await db.DeliveryAttempts.AsNoTracking()
            .Where(a => a.DeliveryId == deliveryId)
            .OrderBy(a => a.Number)
            .Select(a => new AttemptResponse(a.Number, a.StartedAt, a.DurationMs, a.StatusCode, a.Error, a.ResponseBody))
            .ToListAsync(cancellationToken);

        return new DeliveryDetail(delivery, JsonElement.Parse(payload), attempts);
    }

    public async Task<(ReplayOutcome Outcome, DeliveryResponse? Delivery)> ReplayAsync(
        Guid tenantId, Guid deliveryId, CancellationToken cancellationToken)
    {
        var newId = Guid.CreateVersion7();
        await using var command = dataSource.CreateCommand(ReplaySql);
        command.Parameters.AddWithValue("new_id", newId);
        command.Parameters.AddWithValue("id", deliveryId);
        command.Parameters.AddWithValue("tenant_id", tenantId);
        var queued = await command.ExecuteNonQueryAsync(cancellationToken) == 1;

        var wanted = queued ? newId : deliveryId;
        var delivery = await db.Deliveries.AsNoTracking()
            .Where(d => d.TenantId == tenantId && d.Id == wanted)
            .Select(ToResponse)
            .SingleOrDefaultAsync(cancellationToken);

        return (queued, delivery) switch
        {
            (true, not null) => (ReplayOutcome.Queued, delivery),
            (false, not null) => (ReplayOutcome.StillPending, null),
            _ => (ReplayOutcome.NotFound, null),
        };
    }

    public async Task<StatsResponse> GetStatsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        await using var batch = dataSource.CreateBatch();
        foreach (var sql in new[] { SummarySql, LatencySql, MinutesSql })
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand(sql)
            {
                Parameters = { new NpgsqlParameter<Guid>("tenant_id", tenantId) },
            });
        }

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var (pending, oldestDue, succeeded, dead) =
            (reader.GetInt32(0), NullableDouble(reader, 1), reader.GetInt32(2), reader.GetInt32(3));

        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var (median, p95) = (NullableDouble(reader, 0), NullableDouble(reader, 1));

        await reader.NextResultAsync(cancellationToken);
        var minutes = new List<MinuteBucket>();
        while (await reader.ReadAsync(cancellationToken))
        {
            minutes.Add(new MinuteBucket(
                reader.GetFieldValue<DateTimeOffset>(0), reader.GetInt32(1), reader.GetInt32(2)));
        }

        return new StatsResponse(pending, oldestDue, succeeded, dead, median, p95, minutes);
    }

    private static double? NullableDouble(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
}
