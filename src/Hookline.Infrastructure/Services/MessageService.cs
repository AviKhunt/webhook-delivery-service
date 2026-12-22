using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hookline.Contracts;
using Hookline.Infrastructure.Persistence;
using Hookline.Infrastructure.Telemetry;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Hookline.Infrastructure.Services;

public sealed class MessageService(HooklineDbContext db, NpgsqlDataSource dataSource, HooklineMetrics metrics)
{
    /*
     * One statement stores the message and queues a delivery for each matching endpoint, so there is never a message
     * without its deliveries. The unique index settles races between requests that share an idempotency key.
     */
    private const string AcceptSql = """
        WITH message AS (
            INSERT INTO messages (id, tenant_id, event_type, payload, content_hash, idempotency_key)
            VALUES (@id, @tenant_id, @event_type, @payload, @content_hash, @idempotency_key)
            ON CONFLICT (tenant_id, idempotency_key) WHERE idempotency_key IS NOT NULL DO NOTHING
            RETURNING id, tenant_id, event_type
        ),
        fan_out AS (
            INSERT INTO deliveries (id, tenant_id, message_id, endpoint_id, status, attempt_count)
            SELECT gen_random_uuid(), m.tenant_id, m.id, e.id, 'pending', 0
            FROM message m
            JOIN endpoints e ON e.tenant_id = m.tenant_id
            WHERE e.status = 'enabled'
              AND (cardinality(e.event_types) = 0 OR m.event_type = ANY (e.event_types))
            RETURNING 1
        )
        SELECT (SELECT count(*) FROM message), (SELECT count(*) FROM fan_out)
        """;

    /// <returns>Null when the idempotency key was already used for different content.</returns>
    public async Task<MessageAccepted?> AcceptAsync(
        Guid tenantId, string eventType, string payload, string? idempotencyKey, CancellationToken cancellationToken)
    {
        var id = Guid.CreateVersion7();
        var contentHash = SHA256.HashData(Encoding.UTF8.GetBytes($"{eventType}\n{payload}"));

        await using (var command = dataSource.CreateCommand(AcceptSql))
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("tenant_id", tenantId);
            command.Parameters.AddWithValue("event_type", eventType);
            command.Parameters.AddWithValue("payload", payload);
            command.Parameters.AddWithValue("content_hash", contentHash);
            command.Parameters.Add(new NpgsqlParameter("idempotency_key", NpgsqlDbType.Text)
            {
                Value = (object?)idempotencyKey ?? DBNull.Value,
            });

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetInt64(0) == 1)
            {
                metrics.MessageAccepted();
                return new MessageAccepted(id, (int)reader.GetInt64(1), Duplicate: false);
            }
        }

        return await FindDuplicateAsync(tenantId, idempotencyKey!, contentHash, cancellationToken);
    }

    public async Task<MessageResponse?> FindAsync(Guid tenantId, Guid messageId, CancellationToken cancellationToken)
    {
        var message = await db.Messages.AsNoTracking()
            .SingleOrDefaultAsync(m => m.TenantId == tenantId && m.Id == messageId, cancellationToken);
        if (message is null)
        {
            return null;
        }

        var deliveries = await db.Deliveries.AsNoTracking()
            .Where(d => d.MessageId == messageId)
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .Select(DeliveryService.ToResponse)
            .ToListAsync(cancellationToken);

        return new MessageResponse(
            message.Id,
            message.EventType,
            JsonElement.Parse(message.Payload),
            message.IdempotencyKey,
            message.CreatedAt,
            deliveries);
    }

    private async Task<MessageAccepted?> FindDuplicateAsync(
        Guid tenantId, string idempotencyKey, byte[] contentHash, CancellationToken cancellationToken)
    {
        var original = await db.Messages.AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.IdempotencyKey == idempotencyKey)
            .Select(m => new
            {
                m.Id,
                m.ContentHash,
                Deliveries = db.Deliveries.Count(d => d.MessageId == m.Id && d.ReplayOfId == null),
            })
            .SingleAsync(cancellationToken);

        return original.ContentHash.AsSpan().SequenceEqual(contentHash)
            ? new MessageAccepted(original.Id, original.Deliveries, Duplicate: true)
            : null;
    }
}
