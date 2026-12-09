using System.Security.Cryptography;
using System.Text;
using SysLense.Contracts;

namespace SysLense.Agent.Api;

/// <summary>API key generation, constant-time verification against the stored SHA-256 hash, and the copy for the App.</summary>
internal static class ApiKey
{
    public const string HeaderName = "X-Api-Key";

    /// <summary>Creates a new random key (256 bits, base64url).</summary>
    public static string Generate() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>Lower-case hex SHA-256 of the key's UTF-8 bytes.</summary>
    public static string Hash(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>
    /// The key protected with DPAPI (LocalMachine) for the App on this server (<see cref="LocalAgentLink"/>). Only
    /// processes that can read the Administrators/SYSTEM-only agent.json can use it.
    /// </summary>
    public static string ProtectForLocalApp(string key) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(LocalAgentLink.SecretEntropy),
            DataProtectionScope.LocalMachine));

    /// <summary>True if <paramref name="presented"/> hashes to <paramref name="expectedSha256Hex"/>. False if either is missing.</summary>
    public static bool Verify(string? presented, string? expectedSha256Hex)
    {
        if (string.IsNullOrEmpty(presented) || string.IsNullOrEmpty(expectedSha256Hex) || expectedSha256Hex.Length != 64)
        {
            return false;
        }

        byte[] expected;
        try
        {
            expected = Convert.FromHexString(expectedSha256Hex);
        }
        catch (FormatException)
        {
            return false;
        }

        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
