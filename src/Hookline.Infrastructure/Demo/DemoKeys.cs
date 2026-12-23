using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;

namespace Hookline.Infrastructure.Demo;

/// <summary>Fills in the keys that a public demo was not given.</summary>
public static class DemoKeys
{
    private const int AdminKeyLength = 64;

    /// <summary>
    /// Adds random keys that exist only in memory. Nobody knows the admin key, so nobody can use the admin routes.
    /// Without the demo, a missing key still stops the app at startup.
    /// </summary>
    public static void AddDemoKeys(this IConfigurationManager configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration[$"{DemoOptions.SectionName}:{nameof(DemoOptions.PublicUrl)}"]))
        {
            return;
        }

        var keys = new Dictionary<string, string?>
        {
            [Setting(nameof(HooklineOptions.AdminKey))] = RandomNumberGenerator.GetHexString(AdminKeyLength),
            [Setting(nameof(HooklineOptions.EncryptionKey))] =
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(HooklineOptions.EncryptionKeyBytes)),
        };
        configuration.AddInMemoryCollection(
            keys.Where(key => string.IsNullOrWhiteSpace(configuration[key.Key])).ToArray());
    }

    private static string Setting(string name) => $"{HooklineOptions.SectionName}:{name}";
}
