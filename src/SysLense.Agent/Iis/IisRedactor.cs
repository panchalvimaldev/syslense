using System.Security.Cryptography;
using System.Text;

namespace SysLense.Agent.Iis;

/// <summary>
/// Redaction applied before anything from IIS logs is buffered (SPEC §12): query strings keep only allow-listed
/// keys, user names are dropped unless enabled, client IPs can be replaced by a salted hash.
/// </summary>
internal sealed class IisRedactor
{
    public const int MaxUserAgentLength = 256;
    public const int MaxQueryLength = 512;

    private readonly HashSet<string> _allowedQueryKeys;
    private readonly byte[]? _ipSalt;
    private readonly bool _keepUserNames;

    public IisRedactor(IEnumerable<string> allowedQueryKeys, bool keepUserNames, byte[]? ipSalt)
    {
        _allowedQueryKeys = new HashSet<string>(allowedQueryKeys, StringComparer.OrdinalIgnoreCase);
        _keepUserNames = keepUserNames;
        _ipSalt = ipSalt;
    }

    /// <summary>Allow-listed <c>key=value</c> pairs only; other keys are dropped entirely. Null if nothing remains.</summary>
    public string? Query(string? query)
    {
        if (string.IsNullOrEmpty(query) || _allowedQueryKeys.Count == 0)
        {
            return null;
        }

        var kept = new List<string>();
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            var key = eq < 0 ? pair : pair[..eq];
            if (_allowedQueryKeys.Contains(key))
            {
                kept.Add(pair);
            }
        }

        if (kept.Count == 0)
        {
            return null;
        }

        var result = string.Join('&', kept);
        return result.Length <= MaxQueryLength ? result : result[..MaxQueryLength];
    }

    public string? UserName(string? user) => _keepUserNames ? user : null;

    /// <summary>The client IP, or <c>h:</c> + the first 12 hex chars of HMAC-SHA256(salt, ip) when hashing is on.</summary>
    public string? Client(string? ip)
    {
        if (ip is null || _ipSalt is null)
        {
            return ip;
        }

        var mac = HMACSHA256.HashData(_ipSalt, Encoding.ASCII.GetBytes(ip));
        return "h:" + Convert.ToHexStringLower(mac.AsSpan(0, 6));
    }

    public static string? UserAgent(string? userAgent) =>
        userAgent is null || userAgent.Length <= MaxUserAgentLength ? userAgent : userAgent[..MaxUserAgentLength];
}
