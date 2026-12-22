using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Hookline.Core.Signing;

/// <summary>Signs payloads with the Standard Webhooks <c>v1</c> scheme (HMAC-SHA256).</summary>
public static class WebhookSigner
{
    public const string IdHeader = "webhook-id";
    public const string TimestampHeader = "webhook-timestamp";
    public const string SignatureHeader = "webhook-signature";
    private const string Version = "v1";

    /// <summary>
    /// Produces the signature header value. Several secrets yield several space-separated signatures,
    /// so receivers holding either the old or the new key keep verifying during a rotation.
    /// </summary>
    public static string Sign(
        string messageId,
        DateTimeOffset timestamp,
        string payload,
        IReadOnlyCollection<SigningSecret> secrets)
    {
        ArgumentOutOfRangeException.ThrowIfZero(secrets.Count);

        var unixSeconds = timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signedContent = Encoding.UTF8.GetBytes($"{messageId}.{unixSeconds}.{payload}");

        return string.Join(' ', secrets.Select(secret =>
            $"{Version},{Convert.ToBase64String(HMACSHA256.HashData(secret.Key, signedContent))}"));
    }

    /// <summary>Checks a received request the way a subscriber should, in constant time and with a replay window.</summary>
    public static bool Verify(
        string messageId,
        string timestampHeader,
        string payload,
        string signatureHeader,
        SigningSecret secret,
        DateTimeOffset now,
        TimeSpan tolerance)
    {
        if (!long.TryParse(timestampHeader, NumberStyles.None, CultureInfo.InvariantCulture, out var unixSeconds)
            || Math.Abs(now.ToUnixTimeSeconds() - unixSeconds) > tolerance.TotalSeconds)
        {
            return false;
        }

        var expected = Encoding.ASCII.GetBytes(
            Sign(messageId, DateTimeOffset.FromUnixTimeSeconds(unixSeconds), payload, [secret]));

        return signatureHeader
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(candidate => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), expected));
    }
}
