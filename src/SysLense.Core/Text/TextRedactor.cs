using System.Text.RegularExpressions;

namespace SysLense.Core.Text;

/// <summary>
/// Redacts free text before it is stored (SPEC §12): event log messages, custom log lines and task arguments.
/// Always masks credentials (password/secret/token assignments, bearer tokens, credentials in URLs, <c>-P</c>
/// command-line passwords); optionally e-mail addresses; then applies configured regexes. Fails closed: if a
/// configured regex times out, the whole text is replaced.
/// </summary>
public sealed partial class TextRedactor
{
    /// <summary>Replacement text for masked values.</summary>
    public const string Mask = "***";
    /// <summary>Whole-text replacement when a configured pattern times out (fails closed).</summary>
    public const string TimedOut = "[redacted: redaction rule timed out]";

    private static readonly TimeSpan s_timeout = TimeSpan.FromMilliseconds(250);
    private readonly IReadOnlyList<Regex> _custom;
    private readonly bool _maskEmails;

    /// <summary>A redactor applying the built-in rules, then <paramref name="patterns"/> (regexes; matches become ***).</summary>
    /// <param name="patterns">Additional regular expressions.</param>
    /// <param name="maskEmails">Also mask e-mail addresses.</param>
    public TextRedactor(IEnumerable<string>? patterns, bool maskEmails)
    {
        _custom = (patterns ?? []).Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => new Regex(p, RegexOptions.CultureInvariant | RegexOptions.Compiled, s_timeout))
            .ToList();
        _maskEmails = maskEmails;
    }

    /// <summary>A redactor with only the built-in rules.</summary>
    public static TextRedactor Default { get; } = new(null, maskEmails: true);

    /// <summary>Error text if <paramref name="pattern"/> is not a valid regular expression, else null.</summary>
    public static string? Validate(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.CultureInvariant, s_timeout);
            return null;
        }
        catch (ArgumentException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>A redactor that applies this one's rules plus <paramref name="extra"/>.</summary>
    public TextRedactor With(IEnumerable<string>? extra, bool? maskEmails = null) =>
        new([.. _custom.Select(r => r.ToString()), .. extra ?? []], maskEmails ?? _maskEmails);

    /// <summary>Masked <paramref name="text"/>, cut to <paramref name="maxLength"/> characters.</summary>
    /// <param name="text">Text to redact; null stays null.</param>
    /// <param name="maxLength">Maximum length of the result.</param>
    public string? Redact(string? text, int maxLength = int.MaxValue)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var masked = MaskCredentials(text);
        if (_maskEmails)
        {
            masked = Email().Replace(masked, Mask);
        }

        try
        {
            foreach (var r in _custom)
            {
                masked = r.Replace(masked, Mask);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return TimedOut;
        }

        return masked.Length > maxLength ? masked[..maxLength] : masked;
    }

    /// <summary>Masks credential values; keys stay so the reader knows something was there.</summary>
    public static string MaskCredentials(string text)
    {
        var masked = UrlCredentials().Replace(text, "${scheme}" + Mask + "@");
        masked = Bearer().Replace(masked, "${key} " + Mask);
        masked = Assignment().Replace(masked, m => m.Groups["key"].Value + m.Groups["sep"].Value + Mask);
        masked = CommandLinePassword().Replace(masked, "${flag} " + Mask);
        return masked;
    }

    [GeneratedRegex(@"(?<scheme>\b[a-z][a-z0-9+.\-]*://)[^\s/@:]+:[^\s/@]+@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentials();

    [GeneratedRegex(@"(?<key>\b(?:Bearer|Basic))\s+[A-Za-z0-9\-._~+/]{8,}=*", RegexOptions.CultureInvariant)]
    private static partial Regex Bearer();

    // password=x, pwd: "x", api_key = 'x', client-secret=x, token=x, access_token=x, PASSWORD=x; (connection strings).
    [GeneratedRegex(
        @"(?<key>\b(?:password|passwd|pwd|pass|secret|client[_\-]?secret|api[_\-]?key|apikey|access[_\-]?key|token|access[_\-]?token|refresh[_\-]?token|sharedaccesskey|accountkey|sig))(?<sep>\s*[:=]\s*)(?:""[^""]*""|'[^']*'|[^\s;,&""']+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Assignment();

    [GeneratedRegex(@"(?<flag>(?<=\s|^)(?:-P|/P|--password|/password|-Password))\s+(?:""[^""]*""|'[^']*'|\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex CommandLinePassword();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Email();
}
