namespace SysLense.Agent.Iis;

/// <summary>
/// Turns URL stems into aggregation keys: path segments that are identifiers become placeholders, so
/// <c>/Order/Details/12345</c> and <c>/Order/Details/67890</c> both count as <c>/Order/Details/{id}</c>. Also removes
/// personal data that can appear in paths (e-mail addresses).
/// </summary>
internal static class UrlNormalizer
{
    public const int MaxLength = 300;

    public static string Normalize(string stem)
    {
        if (string.IsNullOrEmpty(stem))
        {
            return "/";
        }

        var segments = stem.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = Segment(segments[i]);
        }

        var result = string.Join('/', segments);
        return result.Length <= MaxLength ? result : result[..(MaxLength - 1)] + "…";
    }

    /// <summary>For raw samples: the stem as logged, except path segments holding an e-mail address (SPEC §12).</summary>
    public static string MaskPersonal(string stem) =>
        stem.Contains('@', StringComparison.Ordinal)
            ? string.Join('/', stem.Split('/').Select(s => s.Contains('@', StringComparison.Ordinal) ? "{email}" : s))
            : stem;

    internal static string Segment(string s)
    {
        if (s.Length == 0)
        {
            return s;
        }

        if (s.Contains('@', StringComparison.Ordinal))
        {
            return "{email}";
        }

        // "12345.pdf" → "{id}.pdf": keep a short alphabetic extension.
        var dot = s.LastIndexOf('.');
        if (dot > 0 && s.Length - dot - 1 is > 0 and <= 5 && IsAll(s.AsSpan(dot + 1), char.IsAsciiLetter))
        {
            var name = s[..dot];
            var normalized = Identifier(name);
            return normalized is null ? s : normalized + s[dot..];
        }

        return Identifier(s) ?? s;
    }

    /// <summary>A placeholder if the whole segment is an identifier; otherwise null.</summary>
    private static string? Identifier(string s)
    {
        if (s.Length == 0)
        {
            return null;
        }

        if (IsAll(s, char.IsAsciiDigit))
        {
            return "{id}";
        }

        if (Guid.TryParse(s, out _))
        {
            return "{guid}";
        }

        if (s.Length >= 16 && IsAll(s, char.IsAsciiHexDigit))
        {
            return "{hex}";
        }

        if (s.Length == 10 && DateOnly.TryParseExact(s, "yyyy-MM-dd", out _))
        {
            return "{date}";
        }

        // Long opaque tokens (session ids, base64): letters and digits mixed, no word structure.
        if (s.Length >= 24 && s.Any(char.IsAsciiDigit) && s.Any(char.IsAsciiLetter)
            && IsAll(s, c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '='))
        {
            return "{token}";
        }

        return null;
    }

    private static bool IsAll(ReadOnlySpan<char> s, Func<char, bool> predicate)
    {
        foreach (var c in s)
        {
            if (!predicate(c))
            {
                return false;
            }
        }

        return true;
    }
}
