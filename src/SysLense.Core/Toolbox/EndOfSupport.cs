namespace SysLense.Core.Toolbox;

/// <summary>Microsoft support end dates for one product version.</summary>
public sealed record SupportDates(string Product, DateOnly MainstreamEnd, DateOnly ExtendedEnd);

/// <summary>Where a product version stands on a given day.</summary>
public enum SupportState
{
    /// <summary>Mainstream support.</summary>
    Mainstream,
    /// <summary>Extended support only: security fixes, no other fixes.</summary>
    Extended,
    /// <summary>Extended support ends within <see cref="EndOfSupport.SoonDays"/> days.</summary>
    EndingSoon,
    /// <summary>No more security updates.</summary>
    Ended,
    /// <summary>Not in the table shipped with this version of SysLense.</summary>
    Unknown,
}

/// <summary>The support status of an installed product.</summary>
public sealed record SupportStatus(string Installed, SupportDates? Dates, SupportState State, int? DaysToExtendedEnd);

/// <summary>
/// Support end dates for Windows Server and SQL Server (SPEC §5 <c>end_of_support</c>), shipped with the tool: no
/// lookup is made online. Source: the Microsoft Lifecycle pages. Review the table with every release
/// (<see cref="TableAsOf"/>).
/// </summary>
public static class EndOfSupport
{
    /// <summary>When the table was last checked against the Microsoft Lifecycle pages.</summary>
    public static readonly DateOnly TableAsOf = new(2026, 12, 11);

    /// <summary>Extended support ending within this many days counts as "ending soon".</summary>
    public const int SoonDays = 365;

    private static readonly Dictionary<int, SupportDates> s_windowsByBuild = new()
    {
        [9200] = new("Windows Server 2012", new(2018, 10, 9), new(2023, 10, 10)),
        [9600] = new("Windows Server 2012 R2", new(2018, 10, 9), new(2023, 10, 10)),
        [14393] = new("Windows Server 2016", new(2022, 1, 11), new(2027, 1, 12)),
        [17763] = new("Windows Server 2019", new(2024, 1, 9), new(2029, 1, 9)),
        [20348] = new("Windows Server 2022", new(2026, 10, 13), new(2031, 10, 14)),
        [26100] = new("Windows Server 2025", new(2029, 11, 13), new(2034, 11, 14)),
    };

    private static readonly Dictionary<int, SupportDates> s_sqlByMajor = new()
    {
        [11] = new("SQL Server 2012", new(2017, 7, 11), new(2022, 7, 12)),
        [12] = new("SQL Server 2014", new(2019, 7, 9), new(2024, 7, 9)),
        [13] = new("SQL Server 2016", new(2021, 7, 13), new(2026, 7, 14)),
        [14] = new("SQL Server 2017", new(2022, 10, 11), new(2027, 10, 12)),
        [15] = new("SQL Server 2019", new(2025, 2, 28), new(2030, 1, 8)),
        [16] = new("SQL Server 2022", new(2028, 1, 11), new(2033, 1, 11)),
    };

    /// <summary>
    /// Windows Server by build number. <paramref name="productName"/> must name a server edition: client Windows
    /// shares build numbers (e.g. 26100) and has other dates.
    /// </summary>
    public static SupportStatus Windows(string productName, int build, DateOnly today) =>
        Status(productName, productName?.Contains("Server", StringComparison.OrdinalIgnoreCase) == true ? s_windowsByBuild.GetValueOrDefault(build) : null, today);

    /// <summary>SQL Server by major version (13 = 2016, 16 = 2022).</summary>
    public static SupportStatus SqlServer(string installed, int majorVersion, DateOnly today) =>
        Status(installed, s_sqlByMajor.GetValueOrDefault(majorVersion), today);

    private static SupportStatus Status(string installed, SupportDates? dates, DateOnly today)
    {
        if (dates is null)
        {
            return new SupportStatus(installed, null, SupportState.Unknown, null);
        }

        var days = dates.ExtendedEnd.DayNumber - today.DayNumber;
        var state = days < 0 ? SupportState.Ended
            : days <= SoonDays ? SupportState.EndingSoon
            : today > dates.MainstreamEnd ? SupportState.Extended
            : SupportState.Mainstream;
        return new SupportStatus(installed, dates, state, days);
    }
}
