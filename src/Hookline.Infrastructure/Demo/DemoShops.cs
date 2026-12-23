using System.Text.Json;
using Hookline.Contracts;
using Hookline.Infrastructure.Persistence;
using Hookline.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hookline.Infrastructure.Demo;

/// <summary>Opens a shop for each visitor and sends it events for a while. Maintenance deletes it when it expires.</summary>
public sealed partial class DemoShops(
    IServiceScopeFactory scopes,
    IOptions<DemoOptions> options,
    TimeProvider time,
    ILogger<DemoShops> logger) : BackgroundService
{
    private const string ShopName = "Public demo shop";
    private const int FirstOrder = 1000;
    private const int FirstEvents = 24;

    /// <summary>Visitors rarely stay longer than this, and an unwatched shop does not need new events.</summary>
    private static readonly TimeSpan BusyTime = TimeSpan.FromMinutes(15);

    private static readonly string[] EventTypes =
        ["order.created", "order.paid", "order.created", "order.shipped", "order.paid", "order.refunded"];

    private static readonly (string Name, string Description, string[] EventTypes)[] Endpoints =
    [
        ("orders", "Order service", []),
        ("inventory", "Inventory, often restarting", ["order.created", "order.shipped"]),
        ("legacy", "Old accounting system", ["order.refunded"]),
    ];

    // Visitors who arrive together take turns, so they cannot all take the last free shop.
    private readonly SemaphoreSlim _turn = new(1, 1);

    /// <returns>Null when the demo is full.</returns>
    public async Task<TenantCredentials?> OpenAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (await CreateAsync(scope.ServiceProvider, cancellationToken) is not { } shop)
        {
            return null;
        }

        try
        {
            await FillAsync(scope.ServiceProvider, shop, cancellationToken);
            return shop;
        }
        catch
        {
            // Nobody has the key to this shop yet, so it would only take up a place.
            await scope.ServiceProvider.GetRequiredService<HooklineDbContext>().Tenants
                .Where(t => t.Id == shop.Id)
                .ExecuteDeleteAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// Starts without shops. The keys of a demo can change with every start, and then nobody can open the old ones.
    /// </summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<HooklineDbContext>().Tenants
                .Where(t => t.ExpiresAt != null)
                .ExecuteDeleteAsync(cancellationToken);
        }

        await base.StartAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _turn.Dispose();
        base.Dispose();
    }

    private async Task<TenantCredentials?> CreateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken);
        try
        {
            var open = await services.GetRequiredService<HooklineDbContext>().Tenants
                .CountAsync(t => t.ExpiresAt != null, cancellationToken);
            return open < options.Value.MaxShops
                ? await services.GetRequiredService<TenantService>()
                    .CreateAsync(ShopName, time.GetUtcNow() + options.Value.ShopLifetime, cancellationToken)
                : null;
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task FillAsync(IServiceProvider services, TenantCredentials shop, CancellationToken cancellationToken)
    {
        var endpoints = services.GetRequiredService<EndpointService>();
        foreach (var (name, description, eventTypes) in Endpoints)
        {
            _ = await endpoints.CreateAsync(
                shop.Id, $"{options.Value.ReceiverUrl}{name}", description, eventTypes, cancellationToken)
                ?? throw new InvalidOperationException("The endpoint limit is too low for a demo shop.");
        }

        var messages = services.GetRequiredService<MessageService>();
        for (var number = 0; number < FirstEvents; number++)
        {
            await SendAsync(messages, shop.Id, EventTypes[number % EventTypes.Length], cancellationToken);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.EventInterval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SendToBusyShopsAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailed(exception);
            }
        }
    }

    private async Task SendToBusyShopsAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var opened = time.GetUtcNow() - BusyTime;
        var shops = await scope.ServiceProvider.GetRequiredService<HooklineDbContext>().Tenants
            .Where(t => t.ExpiresAt != null && t.CreatedAt > opened)
            .Select(t => t.Id)
            .ToListAsync(cancellationToken);

        var messages = scope.ServiceProvider.GetRequiredService<MessageService>();
        foreach (var shop in shops)
        {
            await SendAsync(messages, shop, Random.Shared.GetItems(EventTypes, 1)[0], cancellationToken);
        }
    }

    private static async Task SendAsync(
        MessageService messages, Guid shop, string eventType, CancellationToken cancellationToken)
    {
        var order = JsonSerializer.Serialize(new
        {
            orderId = $"ord_{Random.Shared.Next(FirstOrder, FirstOrder * 10)}",
            currency = "USD",
            total = Math.Round(Random.Shared.NextDouble() * 200, 2),
            items = Random.Shared.Next(1, 6),
        });
        await messages.AcceptAsync(shop, eventType, order, idempotencyKey: null, cancellationToken);
    }

    [LoggerMessage(LogLevel.Error, "Sending events to the demo shops failed and will be tried again")]
    private partial void LogFailed(Exception exception);
}
