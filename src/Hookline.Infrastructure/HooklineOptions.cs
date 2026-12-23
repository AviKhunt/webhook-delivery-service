using System.ComponentModel.DataAnnotations;

namespace Hookline.Infrastructure;

public sealed class HooklineOptions : IValidatableObject
{
    public const string SectionName = "Hookline";
    public const int EncryptionKeyBytes = 32;

    /// <summary>The key that may create tenants.</summary>
    [Required, MinLength(32)]
    public string AdminKey { get; init; } = "";

    /// <summary>A base64 256-bit key that encrypts endpoint signing secrets at rest.</summary>
    [Required]
    public string EncryptionKey { get; init; } = "";

    /// <summary>Allows http and internal destinations. Only for local development and tests.</summary>
    public bool AllowPrivateDestinations { get; init; }

    [Range(1, 10_000)]
    public int MaxEndpointsPerTenant { get; init; } = 50;

    /// <summary>Runs the dispatcher inside the API process, for single-container hosting.</summary>
    public bool RunDispatcherInApi { get; init; }

    /// <summary>Applies pending migrations when the API starts, for single-container hosting.</summary>
    public bool MigrateOnStartup { get; init; }

    /// <summary>
    /// The most connections one process opens. Every API and worker instance counts against the server's limit, and
    /// queries here take milliseconds, so it is better to wait for a free one than to be refused by Postgres.
    /// </summary>
    [Range(1, 1000)]
    public int MaxDatabaseConnections { get; init; } = 20;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var buffer = new byte[EncryptionKeyBytes + 1];
        if (!Convert.TryFromBase64String(EncryptionKey, buffer, out var length) || length != EncryptionKeyBytes)
        {
            yield return new ValidationResult(
                $"{nameof(EncryptionKey)} must be {EncryptionKeyBytes} bytes of base64.", [nameof(EncryptionKey)]);
        }
    }
}
