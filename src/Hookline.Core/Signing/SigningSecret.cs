using System.Security.Cryptography;

namespace Hookline.Core.Signing;

/// <summary>
/// An endpoint's symmetric signing key. The text form is <c>whsec_</c> followed by base64,
/// as defined by the Standard Webhooks specification.
/// </summary>
public sealed class SigningSecret
{
    public const string Prefix = "whsec_";
    private const int GeneratedKeyBytes = 32;

    private readonly byte[] _key;

    private SigningSecret(byte[] key) => _key = key;

    public ReadOnlySpan<byte> Key => _key;

    public static SigningSecret Generate() => new(RandomNumberGenerator.GetBytes(GeneratedKeyBytes));

    public static SigningSecret FromKey(byte[] key)
    {
        ArgumentOutOfRangeException.ThrowIfZero(key.Length);
        return new SigningSecret([.. key]);
    }

    public static SigningSecret Parse(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        if (!value.StartsWith(Prefix, StringComparison.Ordinal) || value.Length == Prefix.Length)
        {
            throw new FormatException($"A signing secret must start with '{Prefix}' followed by a base64 key.");
        }

        return new SigningSecret(Convert.FromBase64String(value[Prefix.Length..]));
    }

    /// <summary>Returns the shareable text form. Named explicitly so a secret never reaches a log by accident.</summary>
    public string Reveal() => Prefix + Convert.ToBase64String(_key);

    public override string ToString() => $"{Prefix}[redacted]";
}
