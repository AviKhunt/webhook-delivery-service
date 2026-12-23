using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hookline.Contracts;

namespace Hookline.Dashboard.Services;

/// <summary>The public API, called with the visitor's own key. The dashboard has no privileges beyond it.</summary>
public sealed class HooklineApi(HttpClient http, ApiSession session)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public Task<ApiResponse<DemoInfo>> GetDemoAsync() => SendAsync<DemoInfo>(HttpMethod.Get, "v1/demo");

    /// <summary>Opens a demo shop. The answer holds the key to it.</summary>
    public Task<ApiResponse<TenantCredentials>> OpenDemoAsync() => SendAsync<TenantCredentials>(HttpMethod.Post, "v1/demo");

    public Task<ApiResponse<StatsResponse>> GetStatsAsync() => SendAsync<StatsResponse>(HttpMethod.Get, "v1/stats");

    public Task<ApiResponse<EndpointResponse[]>> ListEndpointsAsync() =>
        SendAsync<EndpointResponse[]>(HttpMethod.Get, "v1/endpoints");

    public Task<ApiResponse<DeliveryResponse[]>> ListDeliveriesAsync(string? status, string? endpointId, string? cursor, int limit) =>
        SendAsync<DeliveryResponse[]>(
            HttpMethod.Get,
            $"v1/deliveries?limit={limit}"
            + (string.IsNullOrEmpty(status) ? "" : $"&status={status}")
            + (string.IsNullOrEmpty(endpointId) ? "" : $"&endpointId={endpointId}")
            + (string.IsNullOrEmpty(cursor) ? "" : $"&cursor={cursor}"));

    public Task<ApiResponse<DeliveryDetail>> GetDeliveryAsync(Guid id) =>
        SendAsync<DeliveryDetail>(HttpMethod.Get, $"v1/deliveries/{id}");

    public Task<ApiResponse<DeliveryResponse>> ReplayAsync(Guid id) =>
        SendAsync<DeliveryResponse>(HttpMethod.Post, $"v1/deliveries/{id}/replay");

    public Task<ApiResponse<MessageAccepted>> SendMessageAsync(string eventType, JsonElement payload) =>
        SendAsync<MessageAccepted>(HttpMethod.Post, "v1/messages", new SendMessageRequest(eventType, payload));

    public Task<ApiResponse<EndpointCredentials>> CreateEndpointAsync(CreateEndpointRequest request) =>
        SendAsync<EndpointCredentials>(HttpMethod.Post, "v1/endpoints", request);

    public Task<ApiResponse<EndpointResponse>> SetStatusAsync(Guid id, EndpointStatus status) =>
        SendAsync<EndpointResponse>(HttpMethod.Patch, $"v1/endpoints/{id}", new UpdateEndpointRequest(Status: status));

    public Task<ApiResponse<EndpointCredentials>> RotateSecretAsync(Guid id) =>
        SendAsync<EndpointCredentials>(HttpMethod.Post, $"v1/endpoints/{id}/rotate-secret");

    private async Task<ApiResponse<T>> SendAsync<T>(HttpMethod method, string path, object? body = null)
    {
        var key = session.ApiKey;
        using var request = new HttpRequestMessage(method, path)
        {
            Content = body is null ? null : JsonContent.Create(body, options: Json),
        };
        request.Headers.Authorization = key is null ? null : new AuthenticationHeaderValue("Bearer", key);

        try
        {
            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await session.RejectAsync(key);
            }

            return await response.Content.ReadFromJsonAsync<ApiResponse<T>>(Json)
                ?? new ApiResponse<T>(false, Error: "The server sent an empty response.");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or OperationCanceledException)
        {
            return new ApiResponse<T>(false, Error: "Hookline can't be reached right now.");
        }
    }
}
