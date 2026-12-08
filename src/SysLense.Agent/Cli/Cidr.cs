using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace SysLense.Agent.Cli;

/// <summary>A strictly parsed IPv4/IPv6 network in CIDR notation (used for the firewall rule's remote subnet).</summary>
internal sealed record Cidr(IPAddress Network, int PrefixLength)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Network}/{PrefixLength}");

    /// <summary>
    /// Parses "a.b.c.d/n" or "ipv6/n". Host bits are cleared (10.0.0.5/24 → 10.0.0.0/24). Rejects /0 (would open the
    /// API to every address), shorthand IPv4 forms like "10/8", scope ids and any extra characters.
    /// </summary>
    public static bool TryParse(string? text, out Cidr? cidr, out string error)
    {
        cidr = null;
        error = string.Empty;
        if (string.IsNullOrEmpty(text) || text.Length > 64 || text.Trim() != text)
        {
            error = "Expected a subnet like 10.0.0.0/24.";
            return false;
        }

        var slash = text.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash != text.LastIndexOf('/'))
        {
            error = "Expected a subnet with a prefix length, like 10.0.0.0/24.";
            return false;
        }

        var addressText = text[..slash];
        var prefixText = text[(slash + 1)..];
        var isV4Text = addressText.Count(c => c == '.') == 3 && addressText.All(c => char.IsAsciiDigit(c) || c == '.');
        var isV6Text = addressText.Contains(':', StringComparison.Ordinal) && addressText.All(c => char.IsAsciiHexDigit(c) || c is ':' or '.');
        if ((!isV4Text && !isV6Text) || !IPAddress.TryParse(addressText, out var address))
        {
            error = $"'{addressText}' is not a valid IPv4 or IPv6 address.";
            return false;
        }

        var maxPrefix = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefixText.Length is 0 or > 3 || !prefixText.All(char.IsAsciiDigit)
            || !int.TryParse(prefixText, NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
            || prefix < 1 || prefix > maxPrefix)
        {
            error = string.Create(CultureInfo.InvariantCulture, $"Prefix length must be between 1 and {maxPrefix}.");
            return false;
        }

        var bytes = address.GetAddressBytes();
        for (var bit = prefix; bit < bytes.Length * 8; bit++)
        {
            bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        }

        cidr = new Cidr(new IPAddress(bytes), prefix);
        return true;
    }
}
