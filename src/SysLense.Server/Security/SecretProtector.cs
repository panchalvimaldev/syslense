using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace SysLense.Server.Security;

/// <summary>Encrypts secrets at rest (SPEC §12: DPAPI, LocalMachine scope on Windows).</summary>
internal interface ISecretProtector
{
    byte[] Protect(byte[] plaintext);

    byte[] Unprotect(byte[] protectedData);
}

internal static class SecretProtectorExtensions
{
    public static string ProtectString(this ISecretProtector protector, string plaintext) =>
        Convert.ToBase64String(protector.Protect(Encoding.UTF8.GetBytes(plaintext)));

    public static string UnprotectString(this ISecretProtector protector, string protectedBase64) =>
        Encoding.UTF8.GetString(protector.Unprotect(Convert.FromBase64String(protectedBase64)));
}

/// <summary>DPAPI with LocalMachine scope, so the Windows service and an administrator CLI can both decrypt.</summary>
[SupportedOSPlatform("windows")]
internal sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] s_entropy = Encoding.UTF8.GetBytes(Contracts.LocalAgentLink.SecretEntropy);

    public byte[] Protect(byte[] plaintext) => ProtectedData.Protect(plaintext, s_entropy, DataProtectionScope.LocalMachine);

    public byte[] Unprotect(byte[] protectedData) => ProtectedData.Unprotect(protectedData, s_entropy, DataProtectionScope.LocalMachine);
}

/// <summary>Used on non-Windows hosts, where DPAPI does not exist. The Server targets Windows (SPEC §1).</summary>
internal sealed class UnsupportedSecretProtector : ISecretProtector
{
    public byte[] Protect(byte[] plaintext) => throw new PlatformNotSupportedException("Secret protection requires Windows DPAPI.");

    public byte[] Unprotect(byte[] protectedData) => throw new PlatformNotSupportedException("Secret protection requires Windows DPAPI.");
}

internal static class SecretProtectorFactory
{
    public static ISecretProtector Create() =>
        OperatingSystem.IsWindows() ? new DpapiSecretProtector() : new UnsupportedSecretProtector();
}
