using System.Globalization;
using System.Net;
using Microsoft.Extensions.Options;

namespace SysLense.Server.Configuration;

internal sealed class ServerOptionsValidator : IValidateOptions<ServerOptions>
{
    public ValidateOptionsResult Validate(string? name, ServerOptions options)
    {
        var errors = Validate(options);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    internal static List<string> Validate(ServerOptions o)
    {
        var errors = new List<string>();

        void Range(string field, long value, long min, long max)
        {
            if (value < min || value > max)
            {
                errors.Add(string.Create(CultureInfo.InvariantCulture, $"SysLense:{field} must be between {min} and {max} (was {value})."));
            }
        }

        Range("Ui:Port", o.Ui.Port, 1, 65535);
        if (!IPAddress.TryParse(o.Ui.BindAddress, out var bind))
        {
            errors.Add($"SysLense:Ui:BindAddress '{o.Ui.BindAddress}' is not an IP address.");
        }
        else if (!IPAddress.IsLoopback(bind) && !o.Ui.AllowRemote)
        {
            errors.Add("SysLense:Ui:BindAddress must be a loopback address: the UI has no authentication yet. " +
                       "Set SysLense:Ui:AllowRemote=true only behind your own access control.");
        }

        Range("Ingest:DefaultPullIntervalSeconds", o.Ingest.DefaultPullIntervalSeconds, 10, 86_400);
        Range("Ingest:PageSize", o.Ingest.PageSize, 1, 5000);
        Range("Ingest:MaxPagesPerCycle", o.Ingest.MaxPagesPerCycle, 1, 1000);
        Range("Ingest:RequestTimeoutSeconds", o.Ingest.RequestTimeoutSeconds, 5, 600);
        Range("Retention:Days", o.Retention.Days, 1, 3650);
        Range("Retention:IntervalHours", o.Retention.IntervalHours, 1, 168);
        Range("Retention:MaxSizeMb", o.Retention.MaxSizeMb, 64, 1024 * 1024);
        Range("Storage:MemoryLimitMb", o.Storage.MemoryLimitMb, 128, 1024 * 1024);
        Range("Storage:Threads", o.Storage.Threads, 0, 256);

        var a = o.Agent;
        if (!string.IsNullOrWhiteSpace(a.Url) && !AgentConfigRules.TryParseUrl(a.Url, out _, out var urlError))
        {
            errors.Add($"SysLense:Agent:Url: {urlError}");
        }

        if (!string.IsNullOrWhiteSpace(a.CertificateThumbprint) && !AgentConfigRules.IsValidThumbprint(a.CertificateThumbprint))
        {
            errors.Add("SysLense:Agent:CertificateThumbprint must be a SHA-1 (40) or SHA-256 (64) hex thumbprint.");
        }

        if (a.PullIntervalSeconds is { } p)
        {
            Range("Agent:PullIntervalSeconds", p, 10, 86_400);
        }

        return errors;
    }
}

/// <summary>Validation rules for the Agent connection.</summary>
internal static class AgentConfigRules
{
    public static bool IsValidThumbprint(string? thumbprint)
    {
        var t = NormalizeThumbprint(thumbprint);
        return t.Length is 40 or 64 && t.All(char.IsAsciiHexDigit);
    }

    /// <summary>Upper-case hex without separators (accepts "AB:CD …" and spaced forms).</summary>
    public static string NormalizeThumbprint(string? thumbprint) =>
        new string((thumbprint ?? string.Empty).Where(c => c is not (' ' or ':' or '-')).ToArray()).ToUpperInvariant();

    /// <summary>Agent URLs must be absolute https URLs without credentials, query or fragment.</summary>
    public static bool TryParseUrl(string? text, out Uri? uri, out string error)
    {
        error = string.Empty;
        if (!Uri.TryCreate(text, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            error = "Url must be an absolute https:// URL, e.g. https://127.0.0.1:7444.";
            uri = null;
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || uri.AbsolutePath != "/")
        {
            error = "Url must be just scheme, host and port (no path, credentials, query or fragment).";
            uri = null;
            return false;
        }

        return true;
    }
}
