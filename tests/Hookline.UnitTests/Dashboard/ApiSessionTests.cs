using System.Net;
using System.Net.Http.Json;
using Hookline.Contracts;
using Hookline.Dashboard.Services;
using Microsoft.JSInterop;

namespace Hookline.UnitTests.Dashboard;

public sealed class ApiSessionTests
{
    private readonly ApiSession _session = new(new NoBrowser());

    [Fact]
    public async Task ARefusedKey_EndsTheSession_AndSaysWhy()
    {
        await _session.ConnectAsync("hk_wrong");

        await Api(whileWaiting: () => Task.CompletedTask).GetStatsAsync();

        Assert.Null(_session.ApiKey);
        Assert.NotNull(_session.Problem);
    }

    [Fact]
    public async Task Disconnecting_IsNotReportedAsABadKey_WhenAnAnswerArrivesLate()
    {
        await _session.ConnectAsync("hk_good");

        await Api(whileWaiting: _session.DisconnectAsync).GetStatsAsync();

        Assert.Null(_session.Problem);
    }

    [Fact]
    public async Task ALateRefusalOfTheOldKey_DoesNotEndTheNewSession()
    {
        await _session.ConnectAsync("hk_old");

        await Api(whileWaiting: () => _session.ConnectAsync("hk_new")).GetStatsAsync();

        Assert.Equal("hk_new", _session.ApiKey);
    }

    [Fact]
    public async Task ConnectingAgain_ClearsTheOldProblem()
    {
        await _session.ConnectAsync("hk_wrong");
        await Api(whileWaiting: () => Task.CompletedTask).GetStatsAsync();

        await _session.ConnectAsync("hk_good");

        Assert.Null(_session.Problem);
    }

    private HooklineApi Api(Func<Task> whileWaiting) =>
        new(new HttpClient(new RefusingServer(whileWaiting)) { BaseAddress = new Uri("http://localhost") }, _session);

    private sealed class RefusingServer(Func<Task> whileWaiting) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await whileWaiting();
            return new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = JsonContent.Create(new ApiResponse<object>(false, Error: "Unknown key.")),
            };
        }
    }

    private sealed class NoBrowser : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => default;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => default;
    }
}
