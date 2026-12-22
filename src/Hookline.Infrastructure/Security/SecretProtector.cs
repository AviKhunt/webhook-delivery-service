using System.Security.Cryptography;
using Hookline.Core.Signing;
using Microsoft.Extensions.Options;

namespace Hookline.Infrastructure.Security;

/// <summary>
/// Encrypts endpoint signing secrets with AES-256-GCM. The endpoint id is authenticated with the ciphertext,
/// so an encrypted secret copied onto another endpoint's row will not decrypt.
/// </summary>
public sealed class SecretProtector(IOptions<HooklineOptions> options)
{
    private const byte FormatVersion = 1;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int HeaderBytes = 1 + NonceBytes + TagBytes;

    private readonly byte[] _key = Convert.FromBase64String(options.Value.EncryptionKey);

    public byte[] Protect(SigningSecret secret, Guid endpointId)
    {
        var output = new byte[HeaderBytes + secret.Key.Length];
        output[0] = FormatVersion;
        var nonce = output.AsSpan(1, NonceBytes);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(_key, TagBytes);
        aes.Encrypt(
            nonce,
            secret.Key,
            output.AsSpan(HeaderBytes),
            output.AsSpan(1 + NonceBytes, TagBytes),
            endpointId.ToByteArray(bigEndian: true));
        return output;
    }

    public SigningSecret Unprotect(byte[] protectedSecret, Guid endpointId)
    {
        if (protectedSecret.Length <= HeaderBytes || protectedSecret[0] != FormatVersion)
        {
            throw new CryptographicException("The stored signing secret has an unknown format.");
        }

        var input = protectedSecret.AsSpan();
        var key = new byte[input.Length - HeaderBytes];
        using var aes = new AesGcm(_key, TagBytes);
        aes.Decrypt(
            input.Slice(1, NonceBytes),
            input[HeaderBytes..],
            input.Slice(1 + NonceBytes, TagBytes),
            key,
            endpointId.ToByteArray(bigEndian: true));
        return SigningSecret.FromKey(key);
    }
}
