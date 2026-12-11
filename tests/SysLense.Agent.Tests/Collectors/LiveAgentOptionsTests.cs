using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SysLense.Agent.Collectors;
using SysLense.Agent.Configuration;
using SysLense.Agent.Tests.Support;

namespace SysLense.Agent.Tests.Collectors;

/// <summary>agent.json changes while the service runs (Settings in the App, api-key): valid changes apply, invalid ones are rejected.</summary>
public sealed class LiveAgentOptionsTests : IDisposable
{
    private const string Sources = "SysLense:Collectors:AppLogs:Sources:0:";
    private readonly IConfigurationRoot _config = new ConfigurationBuilder().AddInMemoryCollection().Build();
    private readonly LiveAgentOptions _live;

    public LiveAgentOptionsTests()
    {
        var section = _config.GetSection(AgentOptions.SectionName);
        _live = new LiveAgentOptions(section, section.Get<AgentOptions>() ?? new AgentOptions(), NullLogger<LiveAgentOptions>.Instance);
    }

    public void Dispose() => _live.Dispose();

    /// <summary>What the JSON file provider does when agent.json is saved: new values, then a reload.</summary>
    private void Change(params (string Key, string? Value)[] values)
    {
        foreach (var (key, value) in values)
        {
            _config[key] = value;
        }

        _config.Reload();
    }

    [Fact]
    public void AValidChange_TakesEffect()
    {
        _live.Current.Collectors.AppLogs.Sources.Should().BeEmpty();

        Change((Sources + "Name", "App"), (Sources + "Folder", @"D:\Logs"), (Sources + "Preset", "Serilog"));

        _live.Current.Collectors.AppLogs.Sources.Should().ContainSingle(s => s.Name == "App" && s.Preset == "Serilog");
        _live.RejectedChange.Should().BeNull();
    }

    [Fact]
    public void AnInvalidChange_IsRejected_AndThePreviousSettingsStay_UntilItIsFixed()
    {
        Change((Sources + "Name", "App"), (Sources + "Folder", @"D:\Logs"), (Sources + "Preset", "Serilog"));

        Change((Sources + "Pattern", "(unclosed"));
        _live.Current.Collectors.AppLogs.Sources.Should().ContainSingle(s => s.Pattern == null, "the last valid settings stay in effect");
        _live.RejectedChange.Should().Contain("App");

        Change(("SysLense:Api:Port", "not a number"));
        _live.Current.Api.Port.Should().Be(new AgentOptions().Api.Port);
        _live.RejectedChange.Should().NotBeNullOrEmpty();

        Change((Sources + "Pattern", null), ("SysLense:Api:Port", "7450"));
        _live.RejectedChange.Should().BeNull();
        _live.Current.Collectors.AppLogs.Sources.Should().ContainSingle(s => s.Name == "App");
    }

    [Fact]
    public async Task TheLogCollector_ReportsARejectedChange_InItsHealth()
    {
        Change((Sources + "Name", "App"), (Sources + "Folder", @"D:\NoSuchFolder"), (Sources + "Preset", "NoSuchPreset"));
        var collector = new AppLogCollector(new FakeBatchStore(), _live);
        var context = new CollectorContext(DateTime.UtcNow);

        await collector.CollectAsync(context, TestContext.Current.CancellationToken);

        context.DegradedMessage.Should().Contain("rejected").And.Contain("NoSuchPreset");
        _live.Current.Collectors.AppLogs.Sources.Should().BeEmpty();
    }
}
