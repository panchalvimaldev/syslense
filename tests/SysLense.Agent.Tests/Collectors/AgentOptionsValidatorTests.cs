using SysLense.Agent.Configuration;
using SysLense.Core.Logs;

namespace SysLense.Agent.Tests.Collectors;

public class AgentOptionsValidatorTests
{
    [Fact]
    public void Defaults_AreValid_AndMatchTheSpec()
    {
        var o = new AgentOptions();

        AgentOptionsValidator.Validate(o).Should().BeEmpty();
        o.Api.BindAddress.Should().Be("127.0.0.1", "the App on the same server is the only client (SPEC §2)");
        o.Api.Port.Should().Be(Contracts.LocalAgentLink.DefaultPort);
        o.Storage.RetentionDays.Should().Be(14);
        o.Storage.MaxSizeMb.Should().Be(2048);
        o.Collectors.Counters.IntervalSeconds.Should().Be(5);
        o.Collectors.Processes.Top.Should().Be(10);
        o.Collectors.DiskSpace.IntervalSeconds.Should().Be(15 * 60);
        o.Collectors.HostSnapshot.IntervalSeconds.Should().Be(3600);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("192.0.2.10", false)]
    public void TheApi_BindsToLoopbackOnly(string bind, bool valid)
    {
        var o = new AgentOptions();
        o.Api.BindAddress = bind;

        AgentOptionsValidator.Validate(o).Should().HaveCount(valid ? 0 : 1);
    }

    [Fact]
    public void ReportsEveryProblem()
    {
        var o = new AgentOptions();
        o.Storage.RetentionDays = 0;
        o.Api.Port = 70000;
        o.Api.BindAddress = "everywhere";
        o.Api.ApiKeySha256 = "abc";
        o.Collectors.Counters.IntervalSeconds = 0;

        var errors = AgentOptionsValidator.Validate(o);

        errors.Should().HaveCount(5);
        errors.Should().Contain(e => e.Contains("RetentionDays", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains("BindAddress", StringComparison.Ordinal));
    }

    [Fact]
    public void LogAndTaskCollectors_DefaultsAndProblems()
    {
        var defaults = new AgentOptions().Collectors;
        defaults.EventLog.EffectiveChannels.Should().Equal("System", "Application");
        defaults.AppLogs.Sources.Should().BeEmpty();
        defaults.ScheduledTasks.IncludeMicrosoft.Should().BeFalse();

        var o = new AgentOptions();
        o.Collectors.EventLog.MaxEventsPerRun = 1;
        o.Collectors.EventLog.Redact.Add("(unclosed");
        o.Collectors.AppLogs.Sources.Add(new AppLogSourceOptions { Name = "A", Folder = @"D:\Logs", Preset = "Generic" });
        o.Collectors.AppLogs.Sources.Add(new AppLogSourceOptions { Name = "a", Folder = @"D:\Other", Preset = "Generic" });
        o.Collectors.AppLogs.Sources.Add(new AppLogSourceOptions { Name = "NoFolder", Preset = "Generic" });
        o.Collectors.AppLogs.Sources.Add(new AppLogSourceOptions { Name = "PathPattern", Folder = @"D:\Logs", FilePattern = @"sub\*.log", Preset = "Generic" });
        o.Collectors.AppLogs.Sources.Add(new AppLogSourceOptions { Name = "BadPreset", Folder = @"D:\Logs", Preset = "Nope" });
        o.Collectors.ScheduledTasks.ExcludeFolders.Add("Vendor");

        var errors = AgentOptionsValidator.Validate(o);

        errors.Should().Contain(e => e.Contains("EventLog:MaxEventsPerRun", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains("EventLog:Redact", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains("unique Name", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains("'NoFolder'", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains("'PathPattern'", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains("'BadPreset'", StringComparison.Ordinal) && e.Contains("Nope", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains("ExcludeFolders", StringComparison.Ordinal));
        errors.Should().HaveCount(7);
    }
}
