using Hookline.Core.Signing;

namespace Hookline.UnitTests.Signing;

public sealed class WebhookSignerTests
{
    // Published test vector from the Standard Webhooks specification.
    private const string MessageId = "msg_p5jXN8AQM9LWM0D4loKWxJek";
    private const string Payload = """{"test": 2432232314}""";
    private const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
    private const string ExpectedSignature = "v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=";
    private static readonly DateTimeOffset Timestamp = DateTimeOffset.FromUnixTimeSeconds(1614265330);

    [Fact]
    public void Sign_MatchesPublishedSpecVector()
    {
        var signature = WebhookSigner.Sign(MessageId, Timestamp, Payload, [SigningSecret.Parse(Secret)]);

        Assert.Equal(ExpectedSignature, signature);
    }

    [Fact]
    public void Sign_EmitsOneSignaturePerSecret_WhenKeyIsRotating()
    {
        var current = SigningSecret.Generate();
        var previous = SigningSecret.Parse(Secret);

        var header = WebhookSigner.Sign(MessageId, Timestamp, Payload, [current, previous]);

        Assert.Equal(2, header.Split(' ').Length);
        Assert.EndsWith(ExpectedSignature, header, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MessageId, Payload, 0, true)]
    [InlineData(MessageId, Payload, 299, true)]
    [InlineData(MessageId, Payload, 301, false)]
    [InlineData(MessageId, Payload, -301, false)]
    [InlineData("msg_other", Payload, 0, false)]
    [InlineData(MessageId, """{"test": 1}""", 0, false)]
    public void Verify_AcceptsOnlyUntamperedFreshRequests(string id, string payload, int ageSeconds, bool expected)
    {
        var verified = WebhookSigner.Verify(
            id,
            "1614265330",
            payload,
            $"v1,bm90LXRoZS1zaWduYXR1cmU= {ExpectedSignature}",
            SigningSecret.Parse(Secret),
            Timestamp.AddSeconds(ageSeconds),
            TimeSpan.FromMinutes(5));

        Assert.Equal(expected, verified);
    }

    [Theory]
    [InlineData("MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw")]
    [InlineData("whsec_")]
    [InlineData("whsec_not base64!")]
    public void Parse_RejectsMalformedSecrets(string value) =>
        Assert.Throws<FormatException>(() => SigningSecret.Parse(value));

    [Fact]
    public void ToString_NeverRevealsTheKey() =>
        Assert.DoesNotContain("MfKQ9r8G", SigningSecret.Parse(Secret).ToString(), StringComparison.Ordinal);
}
