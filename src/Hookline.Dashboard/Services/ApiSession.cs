using Microsoft.JSInterop;

namespace Hookline.Dashboard.Services;

/// <summary>Holds the API key for this browser tab. Closing the tab forgets it.</summary>
public sealed class ApiSession(IJSRuntime js)
{
    private const string StorageKey = "hookline.apiKey";

    public event Action? Changed;

    public string? ApiKey { get; private set; }

    /// <summary>Why the visitor is back at the connect form, when it was not their own choice.</summary>
    public string? Problem { get; private set; }

    public async Task RestoreAsync() =>
        ApiKey = await js.InvokeAsync<string?>("sessionStorage.getItem", StorageKey);

    public async Task ConnectAsync(string apiKey)
    {
        (ApiKey, Problem) = (apiKey, null);
        await js.InvokeVoidAsync("sessionStorage.setItem", StorageKey, apiKey);
        Changed?.Invoke();
    }

    public Task DisconnectAsync() => EndAsync(null);

    /// <summary>Ends the session because the API refused the key, unless the visitor has already left or switched keys.</summary>
    public Task RejectAsync(string? refusedKey) => refusedKey is null || refusedKey != ApiKey
        ? Task.CompletedTask
        : EndAsync("Hookline doesn't know this key. It may be incomplete or no longer valid.");

    private async Task EndAsync(string? problem)
    {
        (ApiKey, Problem) = (null, problem);
        await js.InvokeVoidAsync("sessionStorage.removeItem", StorageKey);
        Changed?.Invoke();
    }
}
