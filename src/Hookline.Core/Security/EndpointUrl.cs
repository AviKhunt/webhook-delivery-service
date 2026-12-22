using System.Net;

namespace Hookline.Core.Security;

/// <summary>
/// Checks a webhook URL when it is saved. The address is checked again when the connection opens,
/// because DNS can change in between.
/// </summary>
public static class EndpointUrl
{
    public const int MaxLength = 2048;
    private const string Localhost = "localhost";

    /// <returns>A message describing the problem, or null when the URL is acceptable.</returns>
    public static string? Validate(string? url, bool allowInsecure)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxLength)
        {
            return $"A URL of at most {MaxLength} characters is required.";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return "The URL must be an absolute http or https address.";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return "The URL must not contain credentials.";
        }

        return allowInsecure ? null : ValidatePublic(uri);
    }

    private static string? ValidatePublic(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return "The URL must use https.";
        }

        var host = uri.IdnHost.TrimEnd('.');
        var isLocalName = host.Equals(Localhost, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + Localhost, StringComparison.OrdinalIgnoreCase);
        var isPrivateAddress = IPAddress.TryParse(host, out var address) && !NetworkPolicy.IsPublic(address);

        return isLocalName || isPrivateAddress ? "The URL must point to a public host." : null;
    }
}
