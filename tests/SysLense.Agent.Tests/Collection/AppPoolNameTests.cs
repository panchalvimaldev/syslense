using SysLense.Agent.Collection;

namespace SysLense.Agent.Tests.Collection;

public class AppPoolNameTests
{
    [Theory]
    [InlineData("c:\\windows\\system32\\inetsrv\\w3wp.exe -ap \"DefaultAppPool\" -v \"v4.0\" -l \"webengine4.dll\" -a \\\\.\\pipe\\iisipm -h \"C:\\inetpub\\temp\\apppools\\DefaultAppPool\\DefaultAppPool.config\" -w \"\" -m 0", "DefaultAppPool")]
    [InlineData("w3wp.exe -ap \"My App Pool\" -v \"v4.0\"", "My App Pool")]
    [InlineData("w3wp.exe -AP Pool2 -v v4.0", "Pool2")]
    [InlineData("\"C:\\Windows\\SysWOW64\\inetsrv\\w3wp.exe\" -debug -ap \"Pool.With.Dots\"", "Pool.With.Dots")]
    public void Parses(string commandLine, string expected) =>
        AppPoolName.FromCommandLine(commandLine).Should().Be(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("w3wp.exe -v v4.0")]
    [InlineData("w3wp.exe -ap")]
    [InlineData("w3wp.exe -ap \"\" -v v4.0")]
    public void ReturnsNull_WhenAbsent(string? commandLine) =>
        AppPoolName.FromCommandLine(commandLine).Should().BeNull();
}
