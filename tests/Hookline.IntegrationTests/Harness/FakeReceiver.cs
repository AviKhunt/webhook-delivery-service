using System.Collections.Concurrent;
using Hookline.Core.Signing;

namespace Hookline.IntegrationTests.Harness;

public sealed record ReceivedWebhook(string Path, string Body, IReadOnlyDictionary<string, string> Headers)
{
    public string MessageId => Headers[WebhookSigner.IdHeader];

    public bool IsSignedWith(string secret) => WebhookSigner.Verify(
        MessageId,
        Headers[WebhookSigner.TimestampHeader],
        Body,
        Headers[WebhookSigner.SignatureHeader],
        SigningSecret.Parse(secret),
        DateTimeOffset.UtcNow,
        TimeSpan.FromMinutes(5));
}

/// <summary>A real HTTP server standing in for a customer. Each path can be given its own behaviour.</summary>
public sealed class FakeReceiver : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<ReceivedWebhook> _received = new();
    private readonly ConcurrentDictionary<string, Func<HttpContext, int, Task>> _behaviours = new();
    private readonly ConcurrentDictionary<string, int> _calls = new();

    private FakeReceiver(WebApplication app) => _app = app;

    public string BaseUrl => _app.Urls.First();

    public static async Task<FakeReceiver> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var receiver = new FakeReceiver(app);
        app.Run(receiver.HandleAsync);
        await app.StartAsync();
        return receiver;
    }

    /// <summary>Sets how a path responds. The integer passed in is the call number, starting at 1.</summary>
    public string On(string path, Func<HttpContext, int, Task> behaviour)
    {
        _behaviours[path] = behaviour;
        return BaseUrl + path;
    }

    public string OnStatus(string path, Func<int, int> statusForCall) => On(path, (context, call) =>
    {
        context.Response.StatusCode = statusForCall(call);
        return Task.CompletedTask;
    });

    public IReadOnlyList<ReceivedWebhook> Received(string path) => [.. _received.Where(r => r.Path == path)];

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task HandleAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync();
        var path = context.Request.Path.Value!;
        _received.Enqueue(new ReceivedWebhook(
            path, body, context.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString())));

        var call = _calls.AddOrUpdate(path, 1, (_, count) => count + 1);
        if (_behaviours.TryGetValue(path, out var behaviour))
        {
            await behaviour(context, call);
        }
    }
}
