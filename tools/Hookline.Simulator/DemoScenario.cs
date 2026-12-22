namespace Hookline.Simulator;

/// <summary>Sends a steady trickle of shop events, so the dashboard has something real to show.</summary>
internal static class DemoScenario
{
    private const int MinPauseMs = 150;
    private const int MaxPauseMs = 900;
    private static readonly string[] EventTypes =
        ["order.created", "order.created", "order.paid", "order.paid", "order.shipped", "order.refunded"];

    public static async Task<int> RunAsync(
        HooklineClient client, Receiver receiver, CancellationToken cancellationToken)
    {
        var tenant = await client.CreateTenantAsync("Demo shop", cancellationToken);
        await AddEndpointAsync("orders", "Order service", []);
        await AddEndpointAsync("inventory", "Inventory, often restarting", ["order.created", "order.shipped"]);
        await AddEndpointAsync("legacy", "Old accounting system", ["order.refunded"]);

        Console.WriteLine($"API key: {tenant.ApiKey}");

        try
        {
            for (var number = 1000; ; number++)
            {
                var eventType = Random.Shared.GetItems(EventTypes, 1)[0];
                await client.SendAsync(tenant.ApiKey, eventType, Order(number), cancellationToken);
                await Task.Delay(Random.Shared.Next(MinPauseMs, MaxPauseMs), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }

        async Task AddEndpointAsync(string name, string description, string[] eventTypes)
        {
            var created = await client.CreateEndpointAsync(tenant.ApiKey, name, description, eventTypes, cancellationToken);
            receiver.Trust(name, created.Secret);
        }
    }

    private static object Order(int number) => new
    {
        orderId = $"ord_{number}",
        currency = "USD",
        total = Math.Round(Random.Shared.NextDouble() * 200, 2),
        items = Random.Shared.Next(1, 6),
    };
}
