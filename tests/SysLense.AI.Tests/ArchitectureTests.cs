namespace SysLense.AI.Tests;

public class ArchitectureTests
{
    [Fact]
    public void Ai_DoesNotReferenceHostsOrAgent()
    {
        typeof(AssemblyMarker).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .Should().NotContain(name => name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
                                         || name.StartsWith("syslense-", StringComparison.Ordinal));
    }
}
