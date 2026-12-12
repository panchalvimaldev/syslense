using SysLense.Core.HealthCheck;

namespace SysLense.Core.Tests.HealthCheck;

public sealed class HealthSettingsTests
{
    [Fact]
    public void Defaults_AreValid() => new HealthSettings().Validate().Should().BeEmpty();

    [Fact]
    public void BadValues_AreNamed()
    {
        var errors = new HealthSettings { BusinessDays = "Someday", CpuBurstPct = 0, SlowQueryMs = -1 }.Validate();

        errors.Should().Contain(e => e.Contains("BusinessDays", StringComparison.Ordinal)).And.Contain(e => e.Contains("CpuBurstPct", StringComparison.Ordinal))
            .And.Contain(e => e.Contains("SlowQueryMs", StringComparison.Ordinal));
    }

    [Fact]
    public void BusinessHours_CountOnlyTheWorkingPart()
    {
        var hours = new HealthSettings().Hours;
        var friday = new DateTime(2026, 11, 27);

        hours.Overlap(friday.AddHours(1), friday.AddHours(9.5)).Should().Be(TimeSpan.FromHours(1.5));
        hours.Overlap(friday.AddHours(17), friday.AddDays(3).AddHours(9)).Should().Be(TimeSpan.FromHours(2), "the weekend does not count");
    }
}
