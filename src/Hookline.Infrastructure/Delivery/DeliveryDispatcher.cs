using System.Collections.Concurrent;
using System.Threading.Channels;
using Hookline.Core.Delivery;
using Hookline.Infrastructure.Telemetry;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Hookline.Infrastructure.Delivery;

/// <summary>
/// Claims due deliveries and sends them concurrently. Run as many of these as needed, in any number of processes.
/// </summary>
public sealed partial class DeliveryDispatcher(
    DeliveryQueue queue,
    WebhookSender sender,
    HooklineMetrics metrics,
    TimeProvider time,
    IOptions<DispatcherOptions> options,
    ILogger<DeliveryDispatcher> logger) : BackgroundService
{
    private const int MaxSaveTries = 4;
    private static readonly TimeSpan DatabaseRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SaveRetryDelay = TimeSpan.FromMilliseconds(250);

    private readonly DispatcherOptions _options = options.Value;
    private readonly RetryPolicy _retryPolicy = options.Value.RetryPolicy;

    // Keyed by lease as well, because a very late delivery can be claimed again while its first request is still open.
    private readonly ConcurrentDictionary<(Guid Id, Guid LeaseToken), (ClaimedDelivery Delivery, Task Sending)> _inFlight = new();

    // Holds at most one signal: "a slot was freed, look for more work now".
    private readonly Channel<bool> _slotFreed = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStarted(_options.Concurrency);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var started = await StartDueDeliveriesAsync();
                if (started == 0)
                {
                    await WaitForWorkAsync(_options.PollInterval, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // Usually the database is unavailable for a moment. Log it and try again.
                LogClaimFailed(exception);
                await Task.Delay(DatabaseRetryDelay, time, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        LogDraining(_inFlight.Count);
        await Task.WhenAll(_inFlight.Values.Select(entry => entry.Sending));
    }

    private async Task<int> StartDueDeliveriesAsync()
    {
        var freeSlots = _options.Concurrency - _inFlight.Count;
        if (freeSlots <= 0)
        {
            return 0;
        }

        // Not cancelled by shutdown. If the database had already granted the leases, nobody could use them until they expire.
        ClaimedDelivery[] sending = [.. _inFlight.Values.Select(entry => entry.Delivery)];
        var claimed = await queue.ClaimAsync(freeSlots, sending, CancellationToken.None);

        foreach (var delivery in claimed)
        {
            // Registered before it starts, so its own cleanup can never run ahead of the registration.
            var task = new Task<Task>(() => ProcessAsync(delivery));
            _inFlight[(delivery.Id, delivery.LeaseToken)] = (delivery, task.Unwrap());
            task.Start(TaskScheduler.Default);
        }

        return claimed.Count;
    }

    private async Task WaitForWorkAsync(TimeSpan atMost, CancellationToken stoppingToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        wait.CancelAfter(atMost);
        try
        {
            await _slotFreed.Reader.ReadAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // The poll interval passed. Time to look again.
        }
    }

    private async Task ProcessAsync(ClaimedDelivery delivery)
    {
        try
        {
            await AttemptAsync(delivery);
        }
        catch (Exception exception)
        {
            // Nothing was recorded, so the lease will expire and the delivery will be tried again.
            LogAttemptCrashed(exception, delivery.Id);
        }
        finally
        {
            _inFlight.TryRemove((delivery.Id, delivery.LeaseToken), out _);
            _slotFreed.Writer.TryWrite(true);
        }
    }

    private async Task AttemptAsync(ClaimedDelivery delivery)
    {
        if (delivery.Attempt == 1)
        {
            metrics.Dispatched(time.GetUtcNow() - delivery.QueuedAt);
        }

        // Shutdown deliberately does not cancel a request that has started. The receiver may already have acted
        // on it, and the request timeout keeps the wait short.
        var result = delivery.Attempt > _retryPolicy.MaxAttempts
            ? new AttemptResult(
                AttemptOutcome.ConnectionFailed, TimeSpan.Zero, Error: "Workers kept stopping before this delivery finished")
            : await sender.SendAsync(delivery, CancellationToken.None);
        var decision = DeliveryDecision.For(result, delivery.Attempt, _retryPolicy, Random.Shared.NextDouble());

        switch (await SaveAsync(delivery, result, decision))
        {
            case SaveOutcome.LeaseLost:
                metrics.LeaseLost();
                LogLeaseLost(delivery.Id);
                return;
            case SaveOutcome.Unclear:
                LogSaveUnclear(delivery.Id);
                return;
        }

        metrics.AttemptFinished(decision.Verdict, result.Duration);
        LogAttempted(delivery.Id, delivery.Attempt, decision.Verdict, result.StatusCode, result.Error);
    }

    /// <summary>
    /// Saves the result, and tries again if the database connection drops. An unsaved result means a second webhook.
    /// Repeating is safe, because the first save to succeed also ends the lease.
    /// </summary>
    private async Task<SaveOutcome> SaveAsync(ClaimedDelivery delivery, AttemptResult result, DeliveryDecision decision)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                var saved = await queue.CompleteAsync(delivery, result, decision, CancellationToken.None);
                return (saved, tries) switch
                {
                    (true, _) => SaveOutcome.Saved,
                    (false, 1) => SaveOutcome.LeaseLost,
                    _ => SaveOutcome.Unclear,
                };
            }
            catch (NpgsqlException exception) when (exception.IsTransient && tries < MaxSaveTries)
            {
                LogSaveInterrupted(delivery.Id, exception.Message);
                await Task.Delay(SaveRetryDelay * tries, time);
            }
        }
    }

    private enum SaveOutcome
    {
        Saved,
        LeaseLost,

        /// <summary>An earlier try lost its connection. It may have saved the result before that, or the lease ran out.</summary>
        Unclear,
    }

    [LoggerMessage(LogLevel.Information, "Dispatcher started with {Concurrency} slots")]
    private partial void LogStarted(int concurrency);

    [LoggerMessage(LogLevel.Information, "Dispatcher stopping, waiting for {Count} requests in flight")]
    private partial void LogDraining(int count);

    [LoggerMessage(LogLevel.Error, "Could not claim deliveries")]
    private partial void LogClaimFailed(Exception exception);

    [LoggerMessage(LogLevel.Error, "Delivery {DeliveryId} crashed and will be retried when its lease expires")]
    private partial void LogAttemptCrashed(Exception exception, Guid deliveryId);

    [LoggerMessage(LogLevel.Warning, "Could not save the result of delivery {DeliveryId} yet: {Reason}")]
    private partial void LogSaveInterrupted(Guid deliveryId, string reason);

    [LoggerMessage(LogLevel.Warning, "Lost the lease on delivery {DeliveryId}, so its result was discarded")]
    private partial void LogLeaseLost(Guid deliveryId);

    [LoggerMessage(LogLevel.Information, "The connection dropped while saving delivery {DeliveryId}, and it is no longer leased here")]
    private partial void LogSaveUnclear(Guid deliveryId);

    [LoggerMessage(LogLevel.Debug, "Delivery {DeliveryId} attempt {Attempt}: {Verdict} ({StatusCode} {Error})")]
    private partial void LogAttempted(Guid deliveryId, int attempt, DeliveryVerdict verdict, int? statusCode, string? error);
}
