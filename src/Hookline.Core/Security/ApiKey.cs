using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Hookline.Core.Security;

/// <summary>
/// An API key is 256 random bits followed by a tag that only this server can compute. The tag exposes made-up keys
/// without a database lookup, so guessing keys does not load the database.
/// </summary>
/// <remarks>
/// Keys are stored as a plain SHA-256. Slow password hashes only help secrets that people choose.
/// </remarks>
public static class ApiKey
{
    private const string Prefix = "hk_";
    private const int RandomBytes = 32;
    private const int TagBytes = 16;
    private const int TotalBytes = RandomBytes + TagBytes;
    private const int EncodedLength = TotalBytes / 3 * 4;

    public static string Generate(ReadOnlySpan<byte> serverKey)
    {
        Span<byte> key = stackalloc byte[TotalBytes];
        RandomNumberGenerator.Fill(key[..RandomBytes]);
        WriteTag(serverKey, key[..RandomBytes], key[RandomBytes..]);
        return Prefix + Base64Url.EncodeToString(key);
    }

    /// <summary>Whether this server issued the key. It may since have been replaced, so the database has the last word.</summary>
    public static bool IsGenuine(string apiKey, ReadOnlySpan<byte> serverKey)
    {
        if (apiKey.Length != Prefix.Length + EncodedLength || !apiKey.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var encoded = apiKey.AsSpan(Prefix.Length);
        Span<byte> key = stackalloc byte[TotalBytes];
        if (!Base64Url.IsValid(encoded) || !Base64Url.TryDecodeFromChars(encoded, key, out var written) || written != TotalBytes)
        {
            return false;
        }

        Span<byte> expected = stackalloc byte[TagBytes];
        WriteTag(serverKey, key[..RandomBytes], expected);
        return CryptographicOperations.FixedTimeEquals(expected, key[RandomBytes..]);
    }

    public static byte[] Hash(string apiKey) => SHA256.HashData(Encoding.UTF8.GetBytes(apiKey));

    private static void WriteTag(ReadOnlySpan<byte> serverKey, ReadOnlySpan<byte> random, Span<byte> tag)
    {
        Span<byte> full = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(serverKey, random, full);
        full[..TagBytes].CopyTo(tag);
    }
}
