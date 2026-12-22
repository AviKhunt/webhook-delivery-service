using Hookline.Core.Security;

namespace Hookline.UnitTests.Security;

public sealed class EndpointUrlTests
{
    [Theory]
    [InlineData("https://example.com/hooks")]
    [InlineData("https://example.com:8443/hooks?source=billing")]
    public void Validate_AcceptsPublicHttpsUrls(string url) =>
        Assert.Null(EndpointUrl.Validate(url, allowInsecure: false));

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("/relative")]
    [InlineData("ftp://example.com")]
    [InlineData("file:///etc/passwd")]
    [InlineData("http://example.com/hooks")]
    [InlineData("https://user:pass@example.com")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[::1]/hooks")]
    [InlineData("https://2130706433/")]
    [InlineData("https://localhost/hooks")]
    [InlineData("https://db.localhost/hooks")]
    public void Validate_RejectsUnsafeUrls(string url) =>
        Assert.NotNull(EndpointUrl.Validate(url, allowInsecure: false));

    [Fact]
    public void Validate_RejectsOverlongUrls() =>
        Assert.NotNull(EndpointUrl.Validate("https://example.com/" + new string('a', 2048), allowInsecure: false));

    [Theory]
    [InlineData("http://localhost:5080/ok", true)]
    [InlineData("http://receiver:8080/ok", true)]
    [InlineData("ftp://receiver", false)]
    public void Validate_RelaxesNetworkRulesOnlyWhenAllowed(string url, bool valid) =>
        Assert.Equal(valid, EndpointUrl.Validate(url, allowInsecure: true) is null);
}
