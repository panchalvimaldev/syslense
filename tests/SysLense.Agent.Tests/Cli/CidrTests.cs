using SysLense.Agent.Cli;

namespace SysLense.Agent.Tests.Cli;

public class CidrTests
{
    [Theory]
    [InlineData("10.0.0.0/24", "10.0.0.0/24")]
    [InlineData("10.0.0.57/24", "10.0.0.0/24")]
    [InlineData("192.168.1.10/32", "192.168.1.10/32")]
    [InlineData("172.16.0.0/12", "172.16.0.0/12")]
    [InlineData("fd00::1/64", "fd00::/64")]
    public void Parses_AndNormalises(string text, string expected)
    {
        Cidr.TryParse(text, out var cidr, out _).Should().BeTrue();
        cidr!.ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("10.0.0.0")]
    [InlineData("10.0.0.0/0")]          // would open the API to everyone
    [InlineData("::/0")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10/8")]                // shorthand IPv4 accepted by IPAddress.Parse, rejected here
    [InlineData("10.0.0.0/24 action=allow")]
    [InlineData(" 10.0.0.0/24")]
    [InlineData("10.0.0.0/2a")]
    [InlineData("10.0.0.0/24/8")]
    [InlineData("fe80::1%3/64")]
    [InlineData("any")]
    [InlineData("LocalSubnet")]
    public void Rejects(string? text)
    {
        Cidr.TryParse(text, out var cidr, out var error).Should().BeFalse();
        cidr.Should().BeNull();
        error.Should().NotBeEmpty();
    }
}
