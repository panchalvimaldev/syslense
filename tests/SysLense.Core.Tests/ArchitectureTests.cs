using System.Reflection;
using SysLense.Contracts;

namespace SysLense.Core.Tests;

/// <summary>Guards the layering rules from AGENTS.md / SPEC §4: analysis logic stays pure, hosts stay thin.</summary>
public class ArchitectureTests
{
    private static readonly string[] s_forbiddenForPureLibraries =
    [
        "Microsoft.AspNetCore",
        "SysLense.Agent",
        "SysLense.Server",
        "syslense-agent",
        "syslense-server",
        "Microsoft.Data.SqlClient",
        "System.Diagnostics.PerformanceCounter",
        "System.Diagnostics.EventLog",
    ];

    [Fact]
    public void Core_DoesNotReferenceHostsOrSystemAccessLibraries()
    {
        ReferencedNames(typeof(AssemblyMarker).Assembly)
            .Should().NotContain(name => s_forbiddenForPureLibraries.Any(f => name.StartsWith(f, StringComparison.Ordinal)));
    }

    [Fact]
    public void Contracts_DoesNotReferenceOtherSysLenseAssemblies()
    {
        ReferencedNames(typeof(ContractVersion).Assembly)
            .Should().NotContain(name => name.StartsWith("SysLense", StringComparison.Ordinal)
                                         || name.StartsWith("syslense", StringComparison.Ordinal));
    }

    [Fact]
    public void ContractVersion_IsPositiveAndMatchesApiPrefix()
    {
        ContractVersion.Current.Should().BePositive();
        ContractVersion.ApiPrefix.Should().Be(FormattableString.Invariant($"/v{ContractVersion.Current}"));
    }

    private static IEnumerable<string> ReferencedNames(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty);
}
