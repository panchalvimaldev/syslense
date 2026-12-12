using SysLense.Agent.Cli;

namespace SysLense.Agent.Tests.Cli;

public class SystemCommandsTests
{
    private const string Exe = @"C:\Program Files\SysLense\Agent\syslense-agent.exe";

    [Fact]
    public void CreateService_QuotesTheBinaryPath_AndRunsTheRunCommand()
    {
        var c = SystemCommands.CreateService(ServiceDefinition.Agent, Exe);

        c.FileName.Should().Be("sc.exe");
        c.Arguments.Should().Equal("create", "SysLenseAgent", "binPath=", $"\"{Exe}\" run", "start=", "delayed-auto",
            "DisplayName=", "SysLense Agent");
    }
}
