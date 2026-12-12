using System.Security.Claims;
using System.Security.Principal;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using SysLense.Server.Configuration;

namespace SysLense.Server.Hosting;

/// <summary>
/// Who may open the web page (SPEC §8): with <c>Ui:Authentication = Windows</c> (default), a Windows sign-in
/// (Negotiate: Kerberos or NTLM) by a member of one of <c>Ui:AllowedGroups</c> (default: local Administrators).
/// <c>None</c> is allowed only on a loopback address.
/// </summary>
internal static class UiAccess
{
    /// <summary>Policy name; also the fallback policy for every endpoint.</summary>
    public const string Policy = "SysLenseUser";

    /// <summary>Claim type Windows uses for groups that only deny access (the Administrators group in a UAC-filtered token).</summary>
    public const string DenyOnlySid = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/denyonlysid";

    public static bool WindowsSignIn(UiOptions ui) =>
        !string.Equals(ui.Authentication, UiAuthentication.None, StringComparison.OrdinalIgnoreCase);

    /// <summary>The group SIDs allowed in: the configured groups (SIDs or names such as <c>DOMAIN\Group</c>), or Administrators.</summary>
    public static IReadOnlySet<string> AllowedSids(UiOptions ui)
    {
        ArgumentNullException.ThrowIfNull(ui);
        var groups = ui.AllowedGroups is { Length: > 0 } g ? g : [UiAuthentication.AdministratorsSid];
        return groups.Select(ToSid).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the signed-in user is in one of the allowed groups. Both group and deny-only group SIDs count: when UAC
    /// filters an administrator's token, Administrators is deny-only, yet the person is an administrator.
    /// </summary>
    public static bool IsAllowed(ClaimsPrincipal user, IReadOnlySet<string> allowedSids)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(allowedSids);
        return user.Identity?.IsAuthenticated == true
            && user.Claims.Any(c => c.Type is ClaimTypes.GroupSid or ClaimTypes.PrimaryGroupSid or DenyOnlySid or ClaimTypes.PrimarySid
                && allowedSids.Contains(c.Value));
    }

    /// <summary>Adds Negotiate sign-in and the group policy, when Windows sign-in is on.</summary>
    public static void AddUiAccess(this IServiceCollection services, UiOptions ui)
    {
        if (!WindowsSignIn(ui))
        {
            services.AddAuthentication();
            services.AddAuthorization();
            return;
        }

        var allowed = AllowedSids(ui);
        services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
        services.AddAuthorizationBuilder()
            .AddPolicy(Policy, p => p.RequireAuthenticatedUser().RequireAssertion(c => IsAllowed(c.User, allowed)))
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(c => IsAllowed(c.User, allowed)).Build());
    }

    /// <summary>Negotiate does not work over HTTP/2, so the page is served over HTTP/1.1 when Windows sign-in is on.</summary>
    public static HttpProtocols Protocols(UiOptions ui) => WindowsSignIn(ui) ? HttpProtocols.Http1 : HttpProtocols.Http1AndHttp2;

    private static string ToSid(string group)
    {
        var value = group.Trim();
        if (value.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) || !OperatingSystem.IsWindows())
        {
            return value;
        }

        try
        {
            return new NTAccount(value).Translate(typeof(SecurityIdentifier)).Value;
        }
        catch (IdentityNotMappedException)
        {
            // Unknown group: kept as given, so it matches nothing rather than failing the start.
            return value;
        }
    }
}
