using Hookline.Contracts;
using Hookline.Core.Security;
using Hookline.Core.Validation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Hookline.Infrastructure.Persistence;

public sealed class HooklineDbContext(DbContextOptions<HooklineDbContext> options) : DbContext(options)
{
    private const int StatusLength = 16;
    private const string Now = "now()";

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<WebhookEndpoint> Endpoints => Set<WebhookEndpoint>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<WebhookDelivery> Deliveries => Set<WebhookDelivery>();
    public DbSet<DeliveryAttempt> DeliveryAttempts => Set<DeliveryAttempt>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Tenant>(ConfigureTenant);
        modelBuilder.Entity<WebhookEndpoint>(ConfigureEndpoint);
        modelBuilder.Entity<Message>(ConfigureMessage);
        modelBuilder.Entity<WebhookDelivery>(ConfigureDelivery);
        modelBuilder.Entity<DeliveryAttempt>(ConfigureAttempt);
    }

    private static void ConfigureTenant(EntityTypeBuilder<Tenant> tenant)
    {
        tenant.Property(t => t.Name).HasMaxLength(InputRules.MaxNameLength);
        tenant.Property(t => t.CreatedAt).HasDefaultValueSql(Now);
        tenant.HasIndex(t => t.ApiKeyHash).IsUnique();
        tenant.HasIndex(t => t.ExpiresAt).HasFilter("expires_at IS NOT NULL");
    }

    private static void ConfigureEndpoint(EntityTypeBuilder<WebhookEndpoint> endpoint)
    {
        endpoint.ToTable("endpoints");
        endpoint.Property(e => e.Url).HasMaxLength(EndpointUrl.MaxLength);
        endpoint.Property(e => e.Description).HasMaxLength(InputRules.MaxDescriptionLength);
        endpoint.Property(e => e.Status).HasMaxLength(StatusLength).HasConversion(
            status => status == EndpointStatus.Enabled ? "enabled" : "disabled",
            text => text == "enabled" ? EndpointStatus.Enabled : EndpointStatus.Disabled);
        endpoint.Property(e => e.CreatedAt).HasDefaultValueSql(Now);
        endpoint.HasIndex(e => e.TenantId);
        endpoint.HasOne<Tenant>().WithMany().HasForeignKey(e => e.TenantId);
    }

    private static void ConfigureMessage(EntityTypeBuilder<Message> message)
    {
        message.Property(m => m.EventType).HasMaxLength(InputRules.MaxEventTypeLength);
        message.Property(m => m.IdempotencyKey).HasMaxLength(InputRules.MaxIdempotencyKeyLength);
        message.Property(m => m.CreatedAt).HasDefaultValueSql(Now);
        message.HasIndex(m => new { m.TenantId, m.IdempotencyKey }).IsUnique()
            .HasFilter("idempotency_key IS NOT NULL");
        message.HasIndex(m => m.CreatedAt);
        message.HasOne<Tenant>().WithMany().HasForeignKey(m => m.TenantId);
    }

    private static void ConfigureDelivery(EntityTypeBuilder<WebhookDelivery> delivery)
    {
        delivery.ToTable("deliveries");
        delivery.Property(d => d.Status).HasMaxLength(StatusLength).HasConversion(
            status => status == DeliveryStatus.Pending ? "pending" : status == DeliveryStatus.Succeeded ? "succeeded" : "dead",
            text => text == "pending" ? DeliveryStatus.Pending : text == "succeeded" ? DeliveryStatus.Succeeded : DeliveryStatus.Dead);
        delivery.Property(d => d.NextAttemptAt).HasDefaultValueSql(Now);
        delivery.Property(d => d.CreatedAt).HasDefaultValueSql(Now);

        // The work queue: small even when history is large, because it only holds pending rows.
        delivery.HasIndex(d => new { d.EndpointId, d.NextAttemptAt, d.Id })
            .HasFilter("status = 'pending'").HasDatabaseName("ix_deliveries_queue");

        // History pages, newest first, and the dead-letter view.
        delivery.HasIndex(d => new { d.TenantId, d.CreatedAt, d.Id }).HasDatabaseName("ix_deliveries_history");
        delivery.HasIndex(d => new { d.TenantId, d.CreatedAt, d.Id }, "ix_deliveries_dead")
            .HasFilter("status = 'dead'").HasDatabaseName("ix_deliveries_dead");

        // One endpoint's history. Deleting an endpoint also needs it, to find the rows that go with it.
        delivery.HasIndex(d => new { d.EndpointId, d.CreatedAt, d.Id }).HasDatabaseName("ix_deliveries_endpoint");

        // What finished recently, for the statistics.
        delivery.HasIndex(d => new { d.TenantId, d.CompletedAt })
            .HasFilter("completed_at IS NOT NULL").HasDatabaseName("ix_deliveries_completed");

        delivery.HasIndex(d => d.MessageId);
        delivery.HasOne(d => d.Message).WithMany().HasForeignKey(d => d.MessageId);
        delivery.HasOne(d => d.Endpoint).WithMany().HasForeignKey(d => d.EndpointId);
        delivery.HasMany(d => d.Attempts).WithOne().HasForeignKey(a => a.DeliveryId);
    }

    private static void ConfigureAttempt(EntityTypeBuilder<DeliveryAttempt> attempt)
    {
        attempt.HasIndex(a => new { a.DeliveryId, a.Number }).IsUnique();
        attempt.HasIndex(a => new { a.TenantId, a.StartedAt });
    }
}
