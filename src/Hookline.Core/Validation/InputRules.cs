using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Hookline.Core.Validation;

/// <summary>Limits shared by request validation and the database schema.</summary>
public static partial class InputRules
{
    public const int MaxNameLength = 100;
    public const int MaxDescriptionLength = 500;
    public const int MaxEventTypeLength = 128;
    public const int MaxEventTypesPerEndpoint = 50;
    public const int MaxIdempotencyKeyLength = 255;
    public const int MaxEndpointsPerTenant = 50;
    public const int MaxPayloadBytes = 256 * 1024;

    /// <summary>JSON readers stop at 64 levels by default. This leaves room for the response around the payload.</summary>
    public const int MaxPayloadDepth = 60;

    public static bool IsEventType([NotNullWhen(true)] string? value) =>
        value is { Length: > 0 and <= MaxEventTypeLength } && EventTypePattern().IsMatch(value);

    /// <param name="json">Valid UTF-8 JSON.</param>
    public static bool IsNestedTooDeeply(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        while (reader.Read())
        {
            if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject
                && reader.CurrentDepth >= MaxPayloadDepth)
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)*\z", RegexOptions.NonBacktracking)]
    private static partial Regex EventTypePattern();
}
