using SysLense.Agent.Configuration;

namespace SysLense.Agent.Tests.Collectors;

public class AgentOptionsValidatorTests
{
    [Fact]
    public void Defaults_AreValid_AndMatchTheSpec()
    {
        var o = new AgentOptions();

        AgentOptionsValidator.Validate(o).Should().BeEmpty();
        o.Storage.RetentionDays.Should().Be(14);
        o.Storage.MaxSizeMb.Should().Be(2048);
        o.Collectors.Counters.IntervalSeconds.Should().Be(5);
        o.Collectors.Processes.Top.Should().Be(10);
        o.Collectors.DiskSpace.IntervalSeconds.Should().Be(15 * 60);
        o.Collectors.HostSnapshot.IntervalSeconds.Should().Be(3600);
    }

    [Fact]
    public void ReportsEveryProblem()
    {
        var o = new AgentOptions();
        o.Storage.RetentionDays = 0;
        o.Api.Port = 70000;
        o.Api.BindAddress = "everywhere";
        o.Api.ApiKeySha256 = "abc";
        o.Api.ClientCertificateThumbprints.Add("xyz");
        o.Collectors.Counters.IntervalSeconds = 0;

        var errors = AgentOptionsValidator.Validate(o);

        errors.Should().HaveCount(6);
        errors.Should().Contain(e => e.Contains("RetentionDays", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains("BindAddress", StringComparison.Ordinal));
    }
}
