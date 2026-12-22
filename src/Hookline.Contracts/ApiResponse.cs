namespace Hookline.Contracts;

/// <summary>The envelope around every API response, success or failure.</summary>
public sealed record ApiResponse<T>(
    bool Success,
    T? Data = default,
    string? Error = null,
    IReadOnlyDictionary<string, string[]>? Details = null,
    PageMeta? Meta = null);

public sealed record PageMeta(int Limit, string? NextCursor);
