using System.Globalization;

namespace Hookline.Simulator;

internal enum SimulatorMode
{
    Demo,
    Load,
}

internal sealed record SimulatorSettings(
    SimulatorMode Mode, Uri HooklineUrl, string AdminKey, Uri ReceiverUrl, int ReceiverPort, int Events, int Senders)
{
    private const int DefaultReceiverPort = 9090;
    private const int DefaultEvents = 5000;
    private const int DefaultSenders = 32;

    /// <returns>Null when the arguments or environment are incomplete.</returns>
    public static SimulatorSettings? From(string[] args)
    {
        var adminKey = Environment.GetEnvironmentVariable("HOOKLINE_ADMIN_KEY");
        if (string.IsNullOrEmpty(adminKey)
            || args.Length == 0
            || !Enum.TryParse<SimulatorMode>(args[0], ignoreCase: true, out var mode))
        {
            return null;
        }

        return new SimulatorSettings(
            mode,
            new Uri(Environment.GetEnvironmentVariable("HOOKLINE_URL") ?? "http://localhost:8080"),
            adminKey,
            new Uri(Environment.GetEnvironmentVariable("RECEIVER_URL") ?? $"http://localhost:{DefaultReceiverPort}"),
            DefaultReceiverPort,
            Option(args, "--events", DefaultEvents),
            Option(args, "--senders", DefaultSenders));
    }

    private static int Option(string[] args, string name, int fallback)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0
            && index + 1 < args.Length
            && int.TryParse(args[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value > 0
                ? value
                : fallback;
    }
}
