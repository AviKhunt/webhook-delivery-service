using System.Diagnostics;

namespace Hookline.Simulator;

/// <summary>Sends many events at once, then proves that each one arrived, was signed correctly, and came once.</summary>
internal static class LoadScenario
{
    private static readonly string[] Endpoints = ["alpha", "bravo", "charlie", "delta"];
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    // Longer than a lease. After a worker is killed, its deliveries stay hidden until their leases run out.
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(90);

    public static async Task<int> RunAsync(
        HooklineClient client, SimulatorSettings settings, Receiver receiver, CancellationToken cancellationToken)
    {
        var tenant = await client.CreateTenantAsync("Load test", cancellationToken);
        var run = Guid.NewGuid().ToString("N")[..8];
        foreach (var name in Endpoints.Select(endpoint => $"{endpoint}-{run}"))
        {
            var created = await client.CreateEndpointAsync(tenant.ApiKey, name, name, [], cancellationToken);
            receiver.Trust(name, created.Secret);
        }

        var clock = Stopwatch.StartNew();
        await Parallel.ForEachAsync(
            Enumerable.Range(1, settings.Events),
            new ParallelOptions { MaxDegreeOfParallelism = settings.Senders, CancellationToken = cancellationToken },
            async (number, token) => await client.SendAsync(
                tenant.ApiKey, "load.test", new { number, sentAt = DateTimeOffset.UtcNow }, token));
        var accepted = clock.Elapsed;

        var expected = settings.Events * Endpoints.Length;
        await WaitForAllAsync(receiver, expected, cancellationToken);
        var finished = clock.Elapsed;

        Report(settings, receiver, expected, accepted, finished);
        return receiver.UniqueDeliveries == expected && receiver.BadSignatures == 0 ? 0 : 1;
    }

    private static async Task WaitForAllAsync(Receiver receiver, int expected, CancellationToken cancellationToken)
    {
        var (last, progress) = (0, Stopwatch.StartNew());
        while (receiver.UniqueDeliveries < expected && progress.Elapsed < StallLimit)
        {
            if (receiver.UniqueDeliveries > last)
            {
                last = receiver.UniqueDeliveries;
                progress.Restart();
            }

            await Task.Delay(PollInterval, cancellationToken);
        }
    }

    private static void Report(
        SimulatorSettings settings, Receiver receiver, int expected, TimeSpan accepted, TimeSpan finished)
    {
        var latencies = receiver.LatenciesMs.Order().ToArray();
        Console.WriteLine($"Events accepted      {settings.Events:N0} in {accepted.TotalSeconds:0.0} s ({settings.Events / accepted.TotalSeconds:N0}/s)");
        Console.WriteLine($"Webhooks delivered   {receiver.UniqueDeliveries:N0} of {expected:N0} in {finished.TotalSeconds:0.0} s ({receiver.UniqueDeliveries / finished.TotalSeconds:N0}/s)");
        Console.WriteLine($"Lost                 {expected - receiver.UniqueDeliveries:N0}");
        Console.WriteLine($"Duplicates           {receiver.TotalDeliveries - receiver.UniqueDeliveries:N0}");
        Console.WriteLine($"Bad signatures       {receiver.BadSignatures:N0}");
        Console.WriteLine($"Latency p50/p95/p99  {Percentile(0.50):N0} / {Percentile(0.95):N0} / {Percentile(0.99):N0} ms");

        double Percentile(double rank) =>
            latencies.Length == 0 ? 0 : latencies[(int)Math.Min(latencies.Length - 1, Math.Floor(rank * latencies.Length))];
    }
}
