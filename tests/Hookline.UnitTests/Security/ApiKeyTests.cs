using Hookline.Core.Security;

namespace Hookline.UnitTests.Security;

public sealed class ApiKeyTests
{
    private static readonly byte[] ServerKey = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];

    [Fact]
    public void Generate_ReturnsDistinctGenuineKeys()
    {
        var keys = Enumerable.Range(0, 100).Select(_ => ApiKey.Generate(ServerKey)).ToHashSet();

        Assert.Equal(100, keys.Count);
        Assert.All(keys, key => Assert.Matches("^hk_[A-Za-z0-9_-]{64}$", key));
        Assert.All(keys, key => Assert.True(ApiKey.IsGenuine(key, ServerKey)));
    }

    [Fact]
    public void IsGenuine_RejectsKeysThisServerNeverIssued()
    {
        var key = ApiKey.Generate(ServerKey);
        var altered = key[..10] + (key[10] == 'A' ? 'B' : 'A') + key[11..];

        Assert.False(ApiKey.IsGenuine(altered, ServerKey));
        Assert.False(ApiKey.IsGenuine(key, new byte[32]));
        Assert.False(ApiKey.IsGenuine("hk_", ServerKey));
        Assert.False(ApiKey.IsGenuine("hk_" + new string('A', 64), ServerKey));
        Assert.False(ApiKey.IsGenuine("hk_" + new string('!', 64), ServerKey));
        Assert.False(ApiKey.IsGenuine("hk_" + new string('A', 100_000), ServerKey));
    }

    [Fact]
    public void Hash_IsSha256OfTheKey() =>
        // echo -n hk_test | shasum -a 256
        Assert.Equal(
            "63ef7dbe87637cad24f00e2c33091e3600a403b2641eca95c1ba2593270afc44",
            Convert.ToHexStringLower(ApiKey.Hash("hk_test")));
}
