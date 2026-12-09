using SysLense.Contracts.Payloads;
using SysLense.Core.Iis;

namespace SysLense.Core.Tests.Iis;

public class IisLoggingAdviceTests
{
    private static readonly string[] DefaultFields = [.. IisLogFields.FlagsToFields(IisLogFields.DefaultFlags)];

    [Fact]
    public void NothingMissing_NoAdvice() =>
        IisLoggingAdvice.ForSite("app", DefaultFields, []).Should().BeNull();

    [Fact]
    public void Script_KeepsExistingFields_AndAddsTheMissingOnes()
    {
        var advice = IisLoggingAdvice.ForSite("Default Web Site", [.. DefaultFields, "X-Forwarded-For"], ["sc-bytes", "cs-bytes", "cs-host"])!;

        advice.RuleId.Should().Be("IIS-CFG-001");
        advice.Title.Should().Contain("Default Web Site").And.Contain("sc-bytes");
        advice.Impact.Should().HaveCount(3).And.Contain(i => i.StartsWith("sc-bytes:", StringComparison.Ordinal));
        advice.Script.Should().Contain(
            """appcmd.exe set site /site.name:"Default Web Site" /logFile.logExtFileFlags:"Date,Time,ServerIP,Method,UriStem,UriQuery,ServerPort,UserName,ClientIP,UserAgent,Referer,Host,HttpStatus,HttpSubStatus,Win32Status,BytesSent,BytesRecv,TimeTaken" """.TrimEnd());
        advice.Script.Should().NotContain("X-Forwarded-For", "custom fields are not flags");
    }

    [Fact]
    public void QuotesInTheSiteName_CannotBreakTheCommand()
    {
        var advice = IisLoggingAdvice.ForSite("evil\" & del *", ["date"], ["time-taken"])!;
        advice.Script.Should().Contain("/site.name:\"evil & del *\"");
    }

    [Fact]
    public void FieldTable_RoundTrips()
    {
        IisLogFields.All.Should().OnlyContain(x => IisLogFields.FlagFor(x.Field) == x.Flag);
        IisLogFields.MissingUseful(DefaultFields).Should().Equal("sc-bytes", "cs-bytes", "cs-host");
    }
}
