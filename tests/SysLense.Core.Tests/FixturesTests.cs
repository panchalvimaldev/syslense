namespace SysLense.Core.Tests;

public class FixturesTests
{
    [Fact]
    public void FixturesFolder_IsCopiedNextToTestAssembly()
    {
        var readme = Path.Combine(AppContext.BaseDirectory, "fixtures", "README.md");
        File.Exists(readme).Should().BeTrue($"shared fixtures should be copied to {readme}");
    }
}
