using System.Data;
using Hookline.Core.Delivery;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Hookline.Infrastructure.Delivery;

/// <summary>
/// A work queue on top of the deliveries table. All timing uses the database clock, so clock drift
/// between workers can never make two of them own the same delivery.
/// </summary>
public sealed class DeliveryQueue(NpgsqlDataSource dataSource, IOptions<DispatcherOptions> options)
{
    /*
     * ready:      endpoints with due work and a free slot. One whose circuit is open is skipped. One whose cooldown
     *             just ended is "half open" and may only offer its oldest delivery.
     * chosen:     the endpoints to look at now. Tenants take turns, so one with many endpoints cannot crowd others out.
     * candidates: as many deliveries from each as the endpoint has slots. SKIP LOCKED lets workers claim side by side.
     * picked:     the same turn-taking for deliveries, cut off at each tenant's free slots.
     * probing:    keeps the endpoint closed to other deliveries until the lease of this one runs out.
     * leased:     counts the attempt up front, so a delivery that keeps crashing its worker still runs out of attempts.
     */
    private const string ClaimSql = """
        WITH ready AS MATERIALIZED (
            SELECT e.id, e.tenant_id, head.id AS head_id, head.next_attempt_at,
                   e.consecutive_failures >= @failure_threshold AS half_open,
                   @per_endpoint - coalesce(busy_endpoint.open, 0) AS endpoint_slots,
                   @per_tenant - coalesce(busy_tenant.open, 0) AS tenant_slots
            FROM endpoints e
            LEFT JOIN unnest(@endpoints, @endpoints_open) AS busy_endpoint(id, open) ON busy_endpoint.id = e.id
            LEFT JOIN unnest(@tenants, @tenants_open) AS busy_tenant(id, open) ON busy_tenant.id = e.tenant_id
            CROSS JOIN LATERAL (
                SELECT d.id, d.next_attempt_at
                FROM deliveries d
                WHERE d.endpoint_id = e.id AND d.status = 'pending' AND d.next_attempt_at <= now()
                ORDER BY d.next_attempt_at, d.id
                LIMIT 1
            ) head
            WHERE e.status = 'enabled'
              AND (e.circuit_open_until IS NULL OR e.circuit_open_until <= now())
              AND coalesce(busy_endpoint.open, 0) < @per_endpoint
              AND coalesce(busy_tenant.open, 0) < @per_tenant
        ),
        chosen AS MATERIALIZED (
            SELECT *
            FROM (SELECT *, row_number() OVER (PARTITION BY tenant_id ORDER BY next_attempt_at, id) AS turn FROM ready) r
            WHERE turn <= tenant_slots
            ORDER BY turn, next_attempt_at
            LIMIT @batch
        ),
        candidates AS MATERIALIZED (
            SELECT due.id, due.next_attempt_at, c.id AS endpoint_id, c.tenant_id, c.tenant_slots, c.half_open
            FROM chosen c
            CROSS JOIN LATERAL (
                SELECT d.id, d.next_attempt_at
                FROM deliveries d
                WHERE d.endpoint_id = c.id AND d.status = 'pending' AND d.next_attempt_at <= now()
                  AND (NOT c.half_open OR d.id = c.head_id)
                ORDER BY d.next_attempt_at, d.id
                LIMIT c.endpoint_slots
                FOR UPDATE SKIP LOCKED
            ) due
        ),
        picked AS MATERIALIZED (
            SELECT id, endpoint_id, half_open
            FROM (
                SELECT *, row_number() OVER (PARTITION BY tenant_id ORDER BY place, next_attempt_at, id) AS turn
                FROM (
                    SELECT *, row_number() OVER (PARTITION BY endpoint_id ORDER BY next_attempt_at, id) AS place
                    FROM candidates
                ) by_endpoint
            ) by_tenant
            WHERE turn <= tenant_slots
            ORDER BY turn, next_attempt_at
            LIMIT @batch
        ),
        probing AS (
            UPDATE endpoints e
            SET circuit_open_until = now() + @lease
            FROM picked p
            WHERE e.id = p.endpoint_id AND p.half_open
        ),
        leased AS (
            UPDATE deliveries d
            SET attempt_count = d.attempt_count + 1, lease_token = @token, next_attempt_at = now() + @lease
            FROM picked p
            WHERE d.id = p.id
            RETURNING d.id, d.attempt_count, d.message_id, d.endpoint_id, d.tenant_id, d.created_at
        )
        SELECT l.id, l.attempt_count, l.message_id, l.endpoint_id, l.tenant_id, e.url, m.payload, l.created_at,
               e.secret_encrypted,
               CASE WHEN e.previous_secret_expires_at > now() THEN e.previous_secret_encrypted END
        FROM leased l
        JOIN messages m ON m.id = l.message_id
        JOIN endpoints e ON e.id = l.endpoint_id
        """;

    /*
     * Every step depends on "done", which matches only while this worker still holds the lease. A worker that was
     * paused past its lease therefore changes nothing. Healthy endpoints are not written to, so successful
     * deliveries do not wait for a lock on the same endpoint row.
     */
    private const string CompleteSql = """
        WITH done AS (
            UPDATE deliveries
            SET status = @status,
                lease_token = NULL,
                next_attempt_at = now() + @retry_in,
                completed_at = CASE WHEN @status = 'pending' THEN NULL ELSE now() END,
                last_status_code = @status_code,
                last_error = @error
            WHERE id = @id AND lease_token = @token
            RETURNING id, tenant_id, attempt_count
        ),
        recorded AS (
            INSERT INTO delivery_attempts
                (id, tenant_id, delivery_id, number, started_at, duration_ms, status_code, error, response_body)
            SELECT gen_random_uuid(), tenant_id, id, attempt_count, now() - @duration, @duration_ms, @status_code, @error, @response_body
            FROM done
        ),
        recovered AS (
            UPDATE endpoints
            SET consecutive_failures = 0, circuit_open_until = NULL
            WHERE id = @endpoint_id AND @healthy AND EXISTS (SELECT 1 FROM done)
              AND (consecutive_failures > 0 OR circuit_open_until IS NOT NULL)
        ),
        failed AS (
            UPDATE endpoints
            SET consecutive_failures = consecutive_failures + 1,
                circuit_open_until = CASE
                    WHEN consecutive_failures + 1 >= @failure_threshold THEN now() + @cooldown
                    ELSE circuit_open_until
                END,
                status = CASE WHEN @disable THEN 'disabled' ELSE status END,
                disabled_reason = CASE WHEN @disable THEN 'The receiver answered 410 Gone.' ELSE disabled_reason END
            WHERE id = @endpoint_id AND NOT @healthy AND EXISTS (SELECT 1 FROM done)
        )
        SELECT count(*) FROM done
        """;

    private const string DepthSql = """
        SELECT count(*), coalesce(extract(epoch FROM now() - min(d.next_attempt_at) FILTER (
            WHERE d.next_attempt_at <= now()
              AND e.status = 'enabled'
              AND (e.circuit_open_until IS NULL OR e.circuit_open_until <= now()))), 0)::double precision
        FROM deliveries d
        JOIN endpoints e ON e.id = d.endpoint_id
        WHERE d.status = 'pending'
        """;

    private readonly DispatcherOptions _options = options.Value;

    /// <summary>Takes up to <paramref name="limit"/> due deliveries.</summary>
    /// <param name="inFlight">What this worker is already sending. It counts towards the endpoint and tenant limits.</param>
    public async Task<IReadOnlyList<ClaimedDelivery>> ClaimAsync(
        int limit, IReadOnlyCollection<ClaimedDelivery> inFlight, CancellationToken cancellationToken)
    {
        var token = Guid.NewGuid();
        var openByEndpoint = inFlight.CountBy(delivery => delivery.EndpointId).ToArray();
        var openByTenant = inFlight.CountBy(delivery => delivery.TenantId).ToArray();
        await using var command = dataSource.CreateCommand(ClaimSql);
        command.Parameters.AddWithValue("batch", limit);
        command.Parameters.AddWithValue("per_endpoint", _options.PerEndpointConcurrency);
        command.Parameters.AddWithValue("failure_threshold", _options.CircuitFailureThreshold);
        command.Parameters.AddWithValue("lease", _options.LeaseDuration);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("per_tenant", _options.PerTenantConcurrency);
        command.Parameters.AddWithValue("endpoints", openByEndpoint.Select(entry => entry.Key).ToArray());
        command.Parameters.AddWithValue("endpoints_open", openByEndpoint.Select(entry => entry.Value).ToArray());
        command.Parameters.AddWithValue("tenants", openByTenant.Select(entry => entry.Key).ToArray());
        command.Parameters.AddWithValue("tenants_open", openByTenant.Select(entry => entry.Value).ToArray());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var claimed = new List<ClaimedDelivery>();
        while (await reader.ReadAsync(cancellationToken))
        {
            claimed.Add(new ClaimedDelivery(
                Id: reader.GetGuid(0),
                LeaseToken: token,
                Attempt: reader.GetInt32(1),
                MessageId: reader.GetGuid(2),
                EndpointId: reader.GetGuid(3),
                TenantId: reader.GetGuid(4),
                Url: reader.GetString(5),
                Payload: reader.GetString(6),
                QueuedAt: reader.GetFieldValue<DateTimeOffset>(7),
                SecretEncrypted: reader.GetFieldValue<byte[]>(8),
                PreviousSecretEncrypted: await reader.IsDBNullAsync(9, cancellationToken)
                    ? null
                    : reader.GetFieldValue<byte[]>(9)));
        }

        return claimed;
    }

    /// <summary>Records an attempt and moves the delivery on.</summary>
    /// <returns>False when the lease was lost, in which case nothing was written.</returns>
    public async Task<bool> CompleteAsync(
        ClaimedDelivery delivery, AttemptResult result, DeliveryDecision decision, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(CompleteSql);
        command.Parameters.AddWithValue("id", delivery.Id);
        command.Parameters.AddWithValue("token", delivery.LeaseToken);
        command.Parameters.AddWithValue("endpoint_id", delivery.EndpointId);
        command.Parameters.AddWithValue("status", StatusAfter(decision.Verdict));
        command.Parameters.AddWithValue("retry_in", decision.RetryIn);
        command.Parameters.AddWithValue("healthy", decision.Verdict == DeliveryVerdict.Succeeded);
        command.Parameters.AddWithValue("disable", decision.DisableEndpoint);
        command.Parameters.AddWithValue("failure_threshold", _options.CircuitFailureThreshold);
        command.Parameters.AddWithValue("cooldown", _options.CircuitCooldown);
        command.Parameters.AddWithValue("duration", result.Duration);
        command.Parameters.AddWithValue("duration_ms", (int)result.Duration.TotalMilliseconds);
        command.Parameters.Add(Nullable("status_code", NpgsqlDbType.Integer, result.StatusCode));
        command.Parameters.Add(Nullable("error", NpgsqlDbType.Text, result.Error));
        command.Parameters.Add(Nullable("response_body", NpgsqlDbType.Text, result.ResponseBody));

        return (long)(await command.ExecuteScalarAsync(cancellationToken))! == 1;
    }

    /// <summary>Measures the backlog across all tenants.</summary>
    public async Task<QueueDepth> MeasureAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(DepthSql);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new QueueDepth(reader.GetInt64(0), reader.GetDouble(1));
    }

    private static string StatusAfter(DeliveryVerdict verdict) => verdict switch
    {
        DeliveryVerdict.Succeeded => "succeeded",
        DeliveryVerdict.Retry => "pending",
        DeliveryVerdict.Dead => "dead",
        _ => throw new ArgumentOutOfRangeException(nameof(verdict), verdict, "Unknown verdict."),
    };

    private static NpgsqlParameter Nullable(string name, NpgsqlDbType type, object? value) =>
        new(name, type) { Value = value ?? DBNull.Value };
}

/// <param name="Pending">Deliveries that are waiting or in flight.</param>
/// <param name="OldestDueSeconds">How late the most overdue delivery is. Alert on this one first.</param>
public sealed record QueueDepth(long Pending, double OldestDueSeconds);
