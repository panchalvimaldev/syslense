using System.Security.AccessControl;
using System.Security.Principal;

namespace SysLense.Agent.Windows;

/// <summary>Creates the data folder with an ACL that grants access to Administrators and SYSTEM only (SPEC §5.7).</summary>
internal static class DataDirectorySecurity
{
    public static void EnsureSecured(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        var dir = new DirectoryInfo(path);
        if (dir.Exists)
        {
            dir.SetAccessControl(security);
        }
        else
        {
            dir.Create(security);
        }
    }

    /// <summary>True when running as SYSTEM or in an elevated administrator token.</summary>
    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
