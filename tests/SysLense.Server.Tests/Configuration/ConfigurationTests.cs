using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SysLense.Server.Agents;
using SysLense.Server.Configuration;
using SysLense.Server.Hosting;
using SysLense.Server.Security;
using SysLense.Server.Tests.Support;

namespace SysLense.Server.Tests.Configuration;

public class ServerOptionsValidatorTests
{
    [Fact]
    public void Defaults_AreValid_AndKeep45Days()
    {
        var o = new ServerOptions();

        ServerOptionsValidator.Validate(o).Should().BeEmpty();
        o.Retention.Days.Should().Be(45, "SPEC §4");
        o.Retention.MaxSizeMb.Should().Be(2048, "SPEC §4: the store is size-capped as well");
        o.Agent.Enabled.Should().BeTrue();
        o.Agent.Url.Should().BeNull("the App finds the Agent on this server by itself");
        o.Ui.BindAddress.Should().Be("127.0.0.1", "the web UI is localhost-only by default");
        o.Ui.AllowRemote.Should().BeFalse();
        o.Ui.DevToolbox.Should().BeFalse("the developer page is off by default");
    }

    [Fact]
    public void NonLoopbackBind_IsRefused_UnlessExplicitlyAllowed()
    {
        var o = new ServerOptions();
        o.Ui.BindAddress = "0.0.0.0";
        ServerOptionsValidator.Validate(o).Should().ContainSingle().Which.Should().Contain("loopback");

        o.Ui.AllowRemote = true;
        ServerOptionsValidator.Validate(o).Should().BeEmpty();
    }

    [Fact]
    public void BadAgentOverrides_AreEachReported()
    {
        var o = new ServerOptions();
        o.Agent.Url = "http://a";
        o.Agent.CertificateThumbprint = "zz";
        o.Agent.PullIntervalSeconds = 1;
        o.Retention.Days = 0;
        o.Retention.MaxSizeMb = 10;

        ServerOptionsValidator.Validate(o).Should().HaveCount(5);
    }

    [Theory]
    [InlineData("https://127.0.0.1:7444", true)]
    [InlineData("https://127.0.0.1:7444/", true)]
    [InlineData("http://127.0.0.1:7444", false)]
    [InlineData("https://127.0.0.1:7444/v1", false)]
    [InlineData("https://user:pw@127.0.0.1:7444", false)]
    [InlineData("https://127.0.0.1:7444?x=1", false)]
    [InlineData("127.0.0.1:7444", false)]
    public void AgentUrls_MustBeBareHttps(string url, bool valid) =>
        AgentConfigRules.TryParseUrl(url, out _, out _).Should().Be(valid);

    [Theory]
    [InlineData("2C:C5:A9:2B:5E:EC:98:E5:21:31:18:96:FD:9C:C3:32:45:3D:72:B6", true)]
    [InlineData("2cc5a92b5eec98e521311896fd9cc332453d72b6", true)]
    [InlineData("2cc5a92b5eec98e521311896fd9cc332453d72b62cc5a92b5eec98e52131", false)]
    [InlineData("not-hex-not-hex-not-hex-not-hex-not-hex!", false)]
    public void Thumbprints_AcceptCommonSpellings(string thumbprint, bool valid) =>
        AgentConfigRules.IsValidThumbprint(thumbprint).Should().Be(valid);
}

public class ThumbprintPinTests
{
    [Fact]
    public void Matches_Sha1OrSha256_CaseAndSeparatorInsensitive()
    {
        using var cert = UiCertificate.CreateSelfSigned();
        var sha1 = cert.Thumbprint;
        var sha256 = Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));

        ThumbprintPin.Matches(cert, sha1).Should().BeTrue();
        ThumbprintPin.Matches(cert, AgentConfigRules.NormalizeThumbprint(sha1.ToLowerInvariant())).Should().BeTrue();
        ThumbprintPin.Matches(cert, sha256).Should().BeTrue();
        ThumbprintPin.Matches(cert, new string('0', 40)).Should().BeFalse();
        ThumbprintPin.Matches(null, sha1).Should().BeFalse();
    }
}

public class SecretProtectorTests
{
    [Fact]
    public void Dpapi_RoundTrips_AndDoesNotStoreThePlaintext()
    {
        var protector = new DpapiSecretProtector();
        var stored = protector.ProtectString("my-agent-key");

        stored.Should().NotContain("my-agent-key");
        protector.UnprotectString(stored).Should().Be("my-agent-key");
    }

    [Fact]
    public void Dpapi_RejectsTamperedData()
    {
        var protector = new DpapiSecretProtector();
        var bytes = Convert.FromBase64String(protector.ProtectString("my-agent-key"));
        bytes[^1] ^= 0xFF;

        var act = () => protector.UnprotectString(Convert.ToBase64String(bytes));
        act.Should().Throw<CryptographicException>();
    }
}

public sealed class UiCertificateTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void SelfSigned_IsCreatedOnce_ProtectedOnDisk_AndReused()
    {
        var protector = new FakeProtector();
        using var first = UiCertificate.Load(new UiOptions(), _dir.Path, protector);
        using var second = UiCertificate.Load(new UiOptions(), _dir.Path, protector);

        second.Thumbprint.Should().Be(first.Thumbprint);
        first.HasPrivateKey.Should().BeTrue();
        File.ReadAllBytes(ServerPaths.UiCertificateFile(_dir.Path)).AsSpan().StartsWith("fake:"u8).Should().BeTrue();
        first.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single().EnumerateDnsNames().Should().Contain("localhost");
    }

    [Fact]
    public void UnreadableFile_IsReplaced()
    {
        File.WriteAllBytes(ServerPaths.UiCertificateFile(_dir.Path), [1, 2, 3]);
        using var cert = UiCertificate.Load(new UiOptions(), _dir.Path, new FakeProtector());
        cert.HasPrivateKey.Should().BeTrue();
    }

    [Fact]
    public void MissingConfiguredThumbprint_FailsClearly()
    {
        var act = () => UiCertificate.Load(new UiOptions { CertificateThumbprint = new string('0', 40) }, _dir.Path, new FakeProtector());
        act.Should().Throw<InvalidOperationException>().WithMessage("*not found*");
    }
}
