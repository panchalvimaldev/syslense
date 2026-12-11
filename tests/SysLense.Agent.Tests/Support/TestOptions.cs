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

    /// <summary>Fixed settings for components that follow agent.json while running.</summary>
    public static LiveAgentOptions Live(Action<AgentOptions>? configure = null) => LiveAgentOptions.Fixed(Create(configure).Value);
}
