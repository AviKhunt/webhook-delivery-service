using System.Collections.Concurrent;
using System.Text.Json;
using Hookline.Core.Signing;

namespace Hookline.Simulator;

/// <summary>Plays the customers: one healthy server, one unreliable server and one that is broken.</summary>
internal sealed class Receiver(WebApplication app) : IAsyncDisposable
{
    private const double FlakyFailureRate = 0.35;
    private static readonly TimeSpan SignatureTolerance = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, SigningSecret> _secrets = new();
    private readonly ConcurrentDictionary<string, int> _deliveries = new();
    private readonly ConcurrentBag<double> _latenciesMs = [];
    private int _badSignatures;

    public int UniqueDeliveries => _deliveries.Count;

    public int TotalDeliveries => _deliveries.Values.Sum();

    public int BadSignatures => _badSignatures;

    public IReadOnlyCollection<double> LatenciesMs => _latenciesMs;

    public static async Task<Receiver> StartAsync(int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://*:{port}");
        var app = builder.Build();
        var receiver = new Receiver(app);
        app.MapPost("/{name}", receiver.ReceiveAsync);
        await app.StartAsync();
        return receiver;
    }

    public void Trust(string name, string secret) => _secrets[name] = SigningSecret.Parse(secret);

    public ValueTask DisposeAsync() => app.DisposeAsync();

    private async Task<IResult> ReceiveAsync(string name, HttpRequest request)
    {
        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync();
        var messageId = request.Headers[WebhookSigner.IdHeader].ToString();

        // Left over from an earlier run, whose secrets are gone.
        if (!_secrets.TryGetValue(name, out var secret))
        {
            return Results.NotFound();
        }

        // A real receiver needs this same check.
        var genuine = WebhookSigner.Verify(
            messageId,
            request.Headers[WebhookSigner.TimestampHeader].ToString(),
            body,
            request.Headers[WebhookSigner.SignatureHeader].ToString(),
            secret,
            DateTimeOffset.UtcNow,
            SignatureTolerance);
        if (!genuine)
        {
            Interlocked.Increment(ref _badSignatures);
            return Results.Text("Signature check failed.", statusCode: StatusCodes.Status401Unauthorized);
        }

        if (name == "legacy")
        {
            return Results.Text("NullReferenceException in OrderHandler", statusCode: StatusCodes.Status500InternalServerError);
        }

        if (name == "inventory" && Random.Shared.NextDouble() < FlakyFailureRate)
        {
            return Results.Text("Database is restarting, try again.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        Record(name, messageId, body);
        return Results.Text("ok");
    }

    private void Record(string name, string messageId, string body)
    {
        _deliveries.AddOrUpdate($"{name}/{messageId}", 1, (_, count) => count + 1);
        using var json = JsonDocument.Parse(body);
        if (json.RootElement.TryGetProperty("sentAt", out var sentAt))
        {
            _latenciesMs.Add((DateTimeOffset.UtcNow - sentAt.GetDateTimeOffset()).TotalMilliseconds);
        }
    }
}
