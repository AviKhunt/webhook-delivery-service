using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hookline.Contracts;
using Hookline.Infrastructure;
using Hookline.Infrastructure.Delivery;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace Hookline.IntegrationTests.Harness;

/// <summary>A complete Hookline deployment: API, any number of workers, a database and a receiver.</summary>
public sealed class HooklineSystem : IAsyncDisposable
{
    public const string AdminKey = "test-admin-key-0123456789abcdef0123456789";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private readonly Dictionary<string, string?> _settings;
    private readonly WebApplicationFactory<Program> _api;
    private readonly List<IHost> _workers = [];

    private HooklineSystem(string connectionString, FakeReceiver receiver, Dictionary<string, string?>? overrides)
    {
        ConnectionString = connectionString;
        Receiver = receiver;
        _settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Hookline"] = connectionString,
            ["Hookline:AdminKey"] = AdminKey,
            ["Hookline:EncryptionKey"] = Convert.ToBase64String(new byte[32]),
            ["Hookline:AllowPrivateDestinations"] = "true",
            ["Dispatcher:PollInterval"] = "00:00:00.050",
            ["Dispatcher:BaseDelay"] = "00:00:00.020",
            ["Dispatcher:Multiplier"] = "1",
            ["Dispatcher:MaxAttempts"] = "3",
            ["Dispatcher:CircuitFailureThreshold"] = "100",
        };
        foreach (var (key, value) in overrides ?? [])
        {
            _settings[key] = value;
        }

        _api = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in _settings)
            {
                builder.UseSetting(key, value);
            }
        });
    }

    public string ConnectionString { get; }

    public FakeReceiver Receiver { get; }

    public IServiceProvider Services => _api.Services;

    public static async Task<HooklineSystem> StartAsync(
        PostgresFixture postgres, Dictionary<string, string?>? overrides = null) =>
        new(await postgres.CreateDatabaseAsync(), await FakeReceiver.StartAsync(), overrides);

    public async Task<IHost> StartWorkerAsync(Dictionary<string, string?>? overrides = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(_settings);
        builder.Configuration.AddInMemoryCollection(overrides ?? []);
        builder.Services.AddHookline(builder.Configuration);
        builder.Services.AddHooklineDispatcher();
        var worker = builder.Build();
        _workers.Add(worker);
        await worker.StartAsync();
        return worker;
    }

    public HttpClient Client(string? bearer = null)
    {
        var client = _api.CreateClient();
        client.DefaultRequestHeaders.Authorization = bearer is null ? null : new AuthenticationHeaderValue("Bearer", bearer);
        return client;
    }

    public async Task<TenantApi> CreateTenantAsync(string name = "Acme")
    {
        var response = await Client(AdminKey).PostAsJsonAsync("/v1/tenants", new CreateTenantRequest(name));
        response.EnsureSuccessStatusCode();
        var tenant = await ReadAsync<TenantCredentials>(response);
        return new TenantApi(Client(tenant.ApiKey), tenant);
    }

    /// <summary>Runs SQL directly, for what a test cannot wait for, such as a month going by.</summary>
    public async Task<object?> SqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    /// <summary>Waits until a query is stuck behind a lock that the test holds.</summary>
    public async Task WaitForBlockedQueryAsync()
    {
        const string CountBlocked = "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'";
        var deadline = DateTime.UtcNow + Patience;
        while (await SqlAsync(CountBlocked) is 0L)
        {
            Assert.True(DateTime.UtcNow < deadline, "No query was blocked in time.");
            await Task.Delay(20);
        }
    }

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<ApiResponse<T>>(Json);
        Assert.True(body!.Success, body.Error);
        return body.Data!;
    }

    public static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> until)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (true)
        {
            var value = await read();
            if (until(value))
            {
                return value;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Condition not met in time. Last value: {JsonSerializer.Serialize(value, Json)}");
            await Task.Delay(TimeSpan.FromMilliseconds(25));
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in _workers)
        {
            await worker.StopAsync();
            worker.Dispose();
        }

        await _api.DisposeAsync();
        await Receiver.DisposeAsync();
    }
}

/// <summary>The public API as one tenant sees it.</summary>
public sealed class TenantApi(HttpClient http, TenantCredentials credentials)
{
    public HttpClient Http => http;

    public TenantCredentials Credentials => credentials;

    public async Task<EndpointCredentials> CreateEndpointAsync(string url, params string[] eventTypes) =>
        await ReadAsync<EndpointCredentials>(
            await http.PostAsJsonAsync("/v1/endpoints", new CreateEndpointRequest(url, EventTypes: eventTypes)));

    public async Task<MessageAccepted> SendAsync(
        string eventType = "order.created", string payload = """{"id":1}""", string? idempotencyKey = null) =>
        await ReadAsync<MessageAccepted>(await PostMessageAsync(eventType, payload, idempotencyKey));

    public async Task<HttpResponseMessage> PostMessageAsync(string eventType, string payload, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
        {
            Content = new StringContent($$"""{"eventType":"{{eventType}}","payload":{{payload}}}""", Encoding.UTF8, "application/json"),
        };
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return await http.SendAsync(request);
    }

    public async Task<T> GetAsync<T>(string path) => await ReadAsync<T>(await http.GetAsync(path));

    /// <summary>Waits until every delivery of a message has finished, then returns them.</summary>
    public async Task<IReadOnlyList<DeliveryResponse>> WaitForDeliveriesAsync(Guid messageId)
    {
        var message = await HooklineSystem.EventuallyAsync(
            () => GetAsync<MessageResponse>($"/v1/messages/{messageId}"),
            m => m.Deliveries.All(d => d.Status != DeliveryStatus.Pending));
        return message.Deliveries;
    }

    private static Task<T> ReadAsync<T>(HttpResponseMessage response) => HooklineSystem.ReadAsync<T>(response);
}
