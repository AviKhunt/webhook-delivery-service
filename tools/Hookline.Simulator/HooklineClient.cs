using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hookline.Contracts;

namespace Hookline.Simulator;

/// <summary>A well-behaved API client: it retries with the same idempotency key, so a retry never sends an event twice.</summary>
internal sealed class HooklineClient(SimulatorSettings settings) : IDisposable
{
    private const int MaxTries = 100;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly HttpClient _http = new() { BaseAddress = settings.HooklineUrl };

    public Task<TenantCredentials> CreateTenantAsync(string name, CancellationToken cancellationToken) =>
        PostAsync<TenantCredentials>("/v1/tenants", settings.AdminKey, new CreateTenantRequest(name), null, cancellationToken);

    public Task<EndpointCredentials> CreateEndpointAsync(
        string apiKey, string path, string description, string[] eventTypes, CancellationToken cancellationToken) =>
        PostAsync<EndpointCredentials>(
            "/v1/endpoints",
            apiKey,
            new CreateEndpointRequest(new Uri(settings.ReceiverUrl, path).ToString(), description, eventTypes),
            null,
            cancellationToken);

    public Task<MessageAccepted> SendAsync(
        string apiKey, string eventType, object payload, CancellationToken cancellationToken) =>
        PostAsync<MessageAccepted>(
            "/v1/messages", apiKey, new { eventType, payload }, Guid.NewGuid().ToString(), cancellationToken);

    public void Dispose() => _http.Dispose();

    private async Task<T> PostAsync<T>(
        string path, string bearer, object body, string? idempotencyKey, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: Json) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (idempotencyKey is not null)
            {
                request.Headers.Add("Idempotency-Key", idempotencyKey);
            }

            using var response = await TrySendAsync(request, cancellationToken);
            if (response is null or { StatusCode: HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError })
            {
                if (attempt == MaxTries)
                {
                    throw new InvalidOperationException($"{path} still fails after {MaxTries} tries.");
                }

                await Task.Delay(RetryDelay, cancellationToken);
                continue;
            }

            var result = await response.Content.ReadFromJsonAsync<ApiResponse<T>>(Json, cancellationToken);
            return result is { Success: true, Data: not null }
                ? result.Data
                : throw new InvalidOperationException($"{path} returned {(int)response.StatusCode}: {result?.Error}");
        }
    }

    /// <returns>Null when the API cannot be reached or does not answer, for example while it restarts.</returns>
    private async Task<HttpResponseMessage?> TrySendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException
            && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
