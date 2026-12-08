using SysLense.Agent.Cli;

namespace SysLense.Agent.Tests.Cli;

public class SystemCommandsTests
{
    private const string Exe = @"C:\Program Files\SysLense\Agent\syslense-agent.exe";

    [Fact]
    public void CreateService_QuotesTheBinaryPath_AndRunsTheRunCommand()
    {
        var c = SystemCommands.CreateService(Exe);

        c.FileName.Should().Be("sc.exe");
        c.Arguments.Should().Equal("create", "SysLenseAgent", "binPath=", $"\"{Exe}\" run", "start=", "delayed-auto",
            "DisplayName=", "SysLense Agent");
    }

    [Fact]
    public void FirewallRule_IsInboundTcp_ForThePortSubnetAndProgramOnly()
    {
        Cidr.TryParse("10.1.2.0/24", out var subnet, out _).Should().BeTrue();

        var c = SystemCommands.AddFirewallRule(Exe, 7444, subnet!);

        c.FileName.Should().Be("netsh.exe");
        c.Arguments.Should().Contain(["dir=in", "action=allow", "protocol=TCP", "localport=7444", "remoteip=10.1.2.0/24",
            "program=" + Exe, "name=" + SystemCommands.FirewallRuleName]);
    }

    [Fact]
    public void RuleName_HasNoSpaces_SoNoShellQuotingIsNeeded() =>
        SystemCommands.FirewallRuleName.Should().NotContain(" ");
}
