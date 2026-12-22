using Hookline.Simulator;

var settings = SimulatorSettings.From(args);
if (settings is null)
{
    Console.Error.WriteLine("Usage: simulator demo | load [--events 5000] [--senders 32]");
    Console.Error.WriteLine("Set HOOKLINE_ADMIN_KEY, and HOOKLINE_URL and RECEIVER_URL if the defaults do not fit.");
    return 2;
}

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, signal) =>
{
    signal.Cancel = true;
    stopping.Cancel();
};

await using var receiver = await Receiver.StartAsync(settings.ReceiverPort);
using var client = new HooklineClient(settings);
return settings.Mode == SimulatorMode.Demo
    ? await DemoScenario.RunAsync(client, receiver, stopping.Token)
    : await LoadScenario.RunAsync(client, settings, receiver, stopping.Token);
