using SysLense.Agent.Api;

namespace SysLense.Agent.Tests.Api;

public class ApiKeyTests
{
    [Fact]
    public void Generate_ProducesDistinctUrlSafeKeys()
    {
        var a = ApiKey.Generate();
        var b = ApiKey.Generate();

        a.Should().NotBe(b);
        a.Length.Should().BeGreaterThanOrEqualTo(43);
        a.Should().MatchRegex("^[A-Za-z0-9_-]+$");
    }

    [Fact]
    public void Verify_AcceptsOnlyTheMatchingKey()
    {
        var key = ApiKey.Generate();
        var hash = ApiKey.Hash(key);

        ApiKey.Verify(key, hash).Should().BeTrue();
        ApiKey.Verify(key, hash.ToUpperInvariant()).Should().BeTrue();
        ApiKey.Verify(key + "x", hash).Should().BeFalse();
        ApiKey.Verify(null, hash).Should().BeFalse();
        ApiKey.Verify(key, null).Should().BeFalse();
        ApiKey.Verify(key, "not-hex").Should().BeFalse();
        ApiKey.Verify(key, new string('z', 64)).Should().BeFalse();
    }

    [Fact]
    public void Hash_IsKnownSha256() =>
        ApiKey.Hash("dev-key").Should().Be("7e9f8fd111802be56c379d597842e29b2cebd35ff2133d431a49fa556a18704e");
}
