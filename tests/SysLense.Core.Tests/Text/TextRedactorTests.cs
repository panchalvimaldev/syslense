using SysLense.Core.Text;

namespace SysLense.Core.Tests.Text;

public class TextRedactorTests
{
    [Theory]
    [InlineData("Server=db01;User Id=svc;Password=Fixture-Pw;", "Server=db01;User Id=svc;Password=***;")]
    [InlineData("pwd: \"two words\" next", "pwd: *** next")]
    [InlineData("api_key = 'abc123' and client-secret=xyz", "api_key = *** and client-secret=***")]
    [InlineData("GET /cb?access_token=eyJabc&state=1", "GET /cb?access_token=***&state=1")]
    [InlineData("AccountKey=abc/def+ghi==;EndpointSuffix=core.windows.net", "AccountKey=***;EndpointSuffix=core.windows.net")]
    [InlineData("Authorization: Bearer abcdefgh12345678", "Authorization: Bearer ***")]
    [InlineData("copy to https://backup:Fixture-Pw@offsite.example.net/vault", "copy to https://***@offsite.example.net/vault")]
    [InlineData("sqlcmd -S db01 -U sa -P Fixture-Pw -Q \"SELECT 1\"", "sqlcmd -S db01 -U sa -P *** -Q \"SELECT 1\"")]
    [InlineData("tool.exe --password \"a b\" --target x", "tool.exe --password *** --target x")]
    [InlineData("deploy.ps1 -Password Fixture-Pw", "deploy.ps1 -Password ***")]
    [InlineData("netstat -p tcp", "netstat -p tcp")]
    [InlineData("nothing secret here", "nothing secret here")]
    public void Credentials_AreAlwaysMasked(string text, string expected) => TextRedactor.MaskCredentials(text).Should().Be(expected);

    [Fact]
    public void Emails_AreMaskedByDefault_AndCanBeKept()
    {
        TextRedactor.Default.Redact("mail to someone@example.com failed").Should().Be("mail to *** failed");
        new TextRedactor(null, maskEmails: false).Redact("mail to someone@example.com failed").Should().Be("mail to someone@example.com failed");
    }

    [Fact]
    public void CustomPatterns_AreApplied_AfterTheBuiltInRules_AndTextIsTruncated()
    {
        var redactor = new TextRedactor([@"\bPAT-\d+\b"], maskEmails: true).With([@"\bcustomer \d+\b"]);

        redactor.Redact("PAT-12345 viewed customer 77, password=x").Should().Be("*** viewed ***, password=***");
        redactor.Redact("0123456789", maxLength: 4).Should().Be("0123");
        redactor.Redact(null).Should().BeNull();
        redactor.Redact(string.Empty).Should().BeEmpty();
    }

    [Fact]
    public void ASlowPattern_FailsClosed()
    {
        var redactor = new TextRedactor([@"^(a+)+$"], maskEmails: false);

        redactor.Redact(new string('a', 40) + "!").Should().Be(TextRedactor.TimedOut);
    }

    [Fact]
    public void InvalidPatterns_AreReported()
    {
        TextRedactor.Validate("(unclosed").Should().NotBeNull();
        TextRedactor.Validate(@"\d+").Should().BeNull();
    }
}
