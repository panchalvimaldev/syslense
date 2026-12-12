using System.Security.Claims;
using FluentAssertions;
using SysLense.Server.Configuration;
using SysLense.Server.Hosting;
using Xunit;

namespace SysLense.Server.Tests.Ui;

public sealed class UiAccessTests
{
    private static readonly IReadOnlySet<string> s_admins = UiAccess.AllowedSids(new UiOptions());

    private static ClaimsPrincipal User(bool authenticated, params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), authenticated ? "Negotiate" : null));

    [Fact]
    public void Default_AllowsOnlyAdministrators() =>
        s_admins.Should().BeEquivalentTo([UiAuthentication.AdministratorsSid]);

    [Fact]
    public void AnAdministrator_IsAllowed_AlsoWhenUacMadeTheGroupDenyOnly()
    {
        UiAccess.IsAllowed(User(true, (ClaimTypes.GroupSid, "S-1-5-32-544")), s_admins).Should().BeTrue();
        UiAccess.IsAllowed(User(true, (UiAccess.DenyOnlySid, "S-1-5-32-544")), s_admins).Should().BeTrue();
    }

    [Fact]
    public void OtherUsers_AndAnonymous_AreNotAllowed()
    {
        UiAccess.IsAllowed(User(true, (ClaimTypes.GroupSid, "S-1-5-32-545")), s_admins).Should().BeFalse();
        UiAccess.IsAllowed(User(false, (ClaimTypes.GroupSid, "S-1-5-32-544")), s_admins).Should().BeFalse();
    }

    [Fact]
    public void ConfiguredGroups_ReplaceTheDefault()
    {
        var allowed = UiAccess.AllowedSids(new UiOptions { AllowedGroups = ["S-1-5-21-1-2-3-1001"] });

        UiAccess.IsAllowed(User(true, (ClaimTypes.GroupSid, "S-1-5-21-1-2-3-1001")), allowed).Should().BeTrue();
        UiAccess.IsAllowed(User(true, (ClaimTypes.GroupSid, "S-1-5-32-544")), allowed).Should().BeFalse();
    }

    [Fact]
    public void WindowsSignIn_UsesHttp1()
    {
        UiAccess.Protocols(new UiOptions()).Should().Be(Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1);
        UiAccess.Protocols(new UiOptions { Authentication = UiAuthentication.None })
            .Should().Be(Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2);
    }
}
