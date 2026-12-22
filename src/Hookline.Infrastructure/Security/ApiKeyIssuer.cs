using System.Security.Cryptography;
using Hookline.Core.Security;
using Microsoft.Extensions.Options;

namespace Hookline.Infrastructure.Security;

/// <summary>Issues API keys and recognises its own, using a key derived from the encryption key.</summary>
public sealed class ApiKeyIssuer(IOptions<HooklineOptions> options)
{
    private const int KeyBytes = 32;

    // Separate purposes get separate keys, so nothing learned about one helps with the other.
    private readonly byte[] _serverKey = HKDF.DeriveKey(
        HashAlgorithmName.SHA256, Convert.FromBase64String(options.Value.EncryptionKey), KeyBytes, info: "hookline/api-keys/v1"u8.ToArray());

    public string Issue() => ApiKey.Generate(_serverKey);

    public bool IsGenuine(string apiKey) => ApiKey.IsGenuine(apiKey, _serverKey);
}
