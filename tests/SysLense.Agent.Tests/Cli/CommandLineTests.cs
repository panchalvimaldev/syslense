using SysLense.Agent.Cli;

namespace SysLense.Agent.Tests.Cli;

public class CommandLineTests
{
    [Fact]
    public void NoArguments_MeansRun()
    {
        CommandLine.TryParse([], out var cmd, out _).Should().BeTrue();
        cmd!.Name.Should().Be("run");
    }

    [Fact]
    public void Run_PassesRemainingArgumentsToTheHost()
    {
        CommandLine.TryParse(["run", "--environment", "Development"], out var cmd, out _).Should().BeTrue();
        cmd!.PassThrough.Should().Equal("--environment", "Development");
    }

    [Fact]
    public void LeadingHostOption_MeansRun()
    {
        CommandLine.TryParse(["--SysLense:Api:Port=7450"], out var cmd, out _).Should().BeTrue();
        cmd!.Name.Should().Be("run");
        cmd.PassThrough.Should().Equal("--SysLense:Api:Port=7450");
    }

    [Fact]
    public void Install_ParsesValuesAndFlags()
    {
        CommandLine.TryParse(["install", "--server-subnet", "10.0.0.0/24", "--port", "7450", "--new-api-key"], out var cmd, out _)
            .Should().BeTrue();
        cmd!.Name.Should().Be("install");
        cmd.Get("server-subnet").Should().Be("10.0.0.0/24");
        cmd.Get("port").Should().Be("7450");
        cmd.Has("new-api-key").Should().BeTrue();
        cmd.Has("bind").Should().BeFalse();
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("install", "--server-subnet")]
    [InlineData("install", "--nope", "x")]
    [InlineData("install", "stray")]
    [InlineData("uninstall", "--server-subnet", "10.0.0.0/24")]
    public void Rejects(params string[] args)
    {
        CommandLine.TryParse(args, out var cmd, out var error).Should().BeFalse();
        cmd.Should().BeNull();
        error.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("help")]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("/?")]
    public void Help(string arg)
    {
        CommandLine.TryParse([arg], out var cmd, out _).Should().BeTrue();
        cmd!.Name.Should().Be("help");
    }
}
