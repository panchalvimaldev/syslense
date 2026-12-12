using SysLense.Agent.Cli;
using SysLense.Server.Hosting;

namespace SysLense.Server.Tests.Configuration;

public class ServiceNameTests
{
    [Fact]
    public void TheInstaller_RegistersTheApp_UnderTheNameItRunsAs() =>
        ServiceDefinition.App.Name.Should().Be(ServerHost.ServiceName);
}
