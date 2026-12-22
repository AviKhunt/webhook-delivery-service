using System.Net;
using System.Net.Sockets;
using System.Text;
using Hookline.Core.Delivery;
using Hookline.Core.Security;
using Hookline.Core.Signing;
using Hookline.Infrastructure.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Hookline.Infrastructure.Delivery;

/// <summary>Sends one signed webhook and describes what happened. It never throws for a receiver's faults.</summary>
public sealed partial class WebhookSender : IDisposable
{
    private const int MaxResponseBytes = 4 * 1024;
    private const int MaxResponseHeaderKilobytes = 32;
    private const char Replacement = '\uFFFD';
    private const string UserAgent = "Hookline/1.0";
    private static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(2);

    private readonly HttpClient _http;
    private readonly SecretProtector _protector;
    private readonly TimeProvider _time;
    private readonly TimeSpan _timeout;
    private readonly bool _allowPrivateDestinations;
    private readonly ILogger<WebhookSender> _logger;

    public WebhookSender(
        SecretProtector protector,
        IOptions<HooklineOptions> hookline,
        IOptions<DispatcherOptions> dispatcher,
        TimeProvider time,
        ILogger<WebhookSender> logger)
    {
        _logger = logger;
        _protector = protector;
        _time = time;
        _timeout = dispatcher.Value.RequestTimeout;
        _allowPrivateDestinations = hookline.Value.AllowPrivateDestinations;
        _http = new HttpClient(new SocketsHttpHandler
        {
            // A redirect could lead anywhere, including somewhere the network policy forbids.
            AllowAutoRedirect = false,
            UseCookies = false,

            // A proxy would resolve the name itself and bypass the address check below.
            UseProxy = false,

            // Do not send our own trace ids to customers.
            ActivityHeadersPropagator = null,
            ConnectCallback = ConnectAsync,
            MaxResponseHeadersLength = MaxResponseHeaderKilobytes,
            PooledConnectionLifetime = ConnectionLifetime,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public async Task<AttemptResult> SendAsync(ClaimedDelivery delivery, CancellationToken cancellationToken)
    {
        using var request = BuildRequest(delivery);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        var started = _time.GetTimestamp();

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var body = await ReadBodyAsync(response, timeout.Token);
            return new AttemptResult(
                AttemptOutcome.Responded,
                _time.GetElapsedTime(started),
                (int)response.StatusCode,
                response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode}",
                body,
                RetryAfter(response));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(AttemptOutcome.TimedOut, $"No response within {_timeout.TotalSeconds:0.#} seconds");
        }
        catch (HttpRequestException exception)
        {
            return Failure(AttemptOutcome.ConnectionFailed, Describe(exception.HttpRequestError));
        }

        AttemptResult Failure(AttemptOutcome outcome, string error) =>
            new(outcome, _time.GetElapsedTime(started), Error: error);
    }

    public void Dispose() => _http.Dispose();

    private HttpRequestMessage BuildRequest(ClaimedDelivery delivery)
    {
        var now = _time.GetUtcNow();
        var messageId = delivery.MessageId.ToString();
        SigningSecret[] secrets = delivery.PreviousSecretEncrypted is null
            ? [_protector.Unprotect(delivery.SecretEncrypted, delivery.EndpointId)]
            :
            [
                _protector.Unprotect(delivery.SecretEncrypted, delivery.EndpointId),
                _protector.Unprotect(delivery.PreviousSecretEncrypted, delivery.EndpointId),
            ];

        return new HttpRequestMessage(HttpMethod.Post, delivery.Url)
        {
            Content = new StringContent(delivery.Payload, Encoding.UTF8, "application/json"),
            Headers =
            {
                { "User-Agent", UserAgent },
                { WebhookSigner.IdHeader, messageId },
                { WebhookSigner.TimestampHeader, $"{now.ToUnixTimeSeconds()}" },
                { WebhookSigner.SignatureHeader, WebhookSigner.Sign(messageId, now, delivery.Payload, secrets) },
            },
        };
    }

    /// <summary>
    /// Resolves the name and connects to an approved address in one step. Checking the URL earlier is not enough:
    /// DNS can answer with a public address then and an internal one now.
    /// </summary>
    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var resolved = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        var approved = _allowPrivateDestinations ? resolved : [.. resolved.Where(NetworkPolicy.IsPublic)];
        if (approved.Length == 0)
        {
            // The same failure as an unknown name. Telling them apart would let customers map the internal network.
            LogRefused(context.DnsEndPoint.Host);
            throw new SocketException((int)SocketError.HostNotFound);
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(approved, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static string Describe(HttpRequestError error) => error switch
    {
        HttpRequestError.NameResolutionError => "The host does not resolve to a public address",
        HttpRequestError.ConnectionError => "Could not connect",
        HttpRequestError.SecureConnectionError => "The TLS handshake failed",
        HttpRequestError.ResponseEnded => "The connection closed before a response",
        _ => $"The request failed ({error})",
    };

    /// <summary>Keeps the start of the response for debugging. The status already decided the outcome.</summary>
    private static async Task<string?> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[MaxResponseBytes];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);

            // Postgres text cannot hold NUL characters.
            return length == 0 ? null : Encoding.UTF8.GetString(buffer, 0, length).Replace('\0', Replacement);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException)
        {
            return $"[body unavailable: {exception.GetType().Name}]";
        }
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        var delay = header?.Delta ?? (header?.Date - _time.GetUtcNow());
        return delay > TimeSpan.Zero ? delay : null;
    }

    [LoggerMessage(LogLevel.Warning, "Refused to call {Host}, which does not resolve to a public address")]
    private partial void LogRefused(string host);
}
