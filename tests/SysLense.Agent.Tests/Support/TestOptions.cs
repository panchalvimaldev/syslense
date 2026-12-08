using Microsoft.Extensions.Options;
using SysLense.Agent.Configuration;

namespace SysLense.Agent.Tests.Support;

internal static class TestOptions
{
    public static IOptions<AgentOptions> Create(Action<AgentOptions>? configure = null)
    {
        var o = new AgentOptions();
        configure?.Invoke(o);
        return Options.Create(o);
    }
}
