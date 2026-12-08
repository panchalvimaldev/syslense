using System.Globalization;
using System.Net;
using Microsoft.Extensions.Options;

namespace SysLense.Agent.Configuration;

/// <summary>Validates <see cref="AgentOptions"/> at startup so misconfiguration fails fast with a clear message.</summary>
internal sealed class AgentOptionsValidator : IValidateOptions<AgentOptions>
{
    public ValidateOptionsResult Validate(string? name, AgentOptions options)
    {
        var errors = Validate(options);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    internal static List<string> Validate(AgentOptions o)
    {
        var errors = new List<string>();

        void Range(string field, long value, long min, long max)
        {
            if (value < min || value > max)
            {
                errors.Add(string.Create(CultureInfo.InvariantCulture,
                    $"SysLense:{field} must be between {min} and {max} (was {value})."));
            }
        }

        Range("Storage:RetentionDays", o.Storage.RetentionDays, 1, 365);
        Range("Storage:MaxSizeMb", o.Storage.MaxSizeMb, 16, 1024 * 1024);
        Range("Storage:MaintenanceIntervalMinutes", o.Storage.MaintenanceIntervalMinutes, 1, 1440);

        Range("Api:Port", o.Api.Port, 1, 65535);
        Range("Api:RequestsPerMinute", o.Api.RequestsPerMinute, 1, 100_000);
        Range("Api:MaxPageSize", o.Api.MaxPageSize, 1, 50_000);
        Range("Api:DefaultPageSize", o.Api.DefaultPageSize, 1, o.Api.MaxPageSize);
        if (!IPAddress.TryParse(o.Api.BindAddress, out _))
        {
            errors.Add($"SysLense:Api:BindAddress '{o.Api.BindAddress}' is not an IP address.");
        }

        if (!string.IsNullOrEmpty(o.Api.ApiKeySha256) && !IsHex(o.Api.ApiKeySha256, 64))
        {
            errors.Add("SysLense:Api:ApiKeySha256 must be 64 hex characters (SHA-256).");
        }

        foreach (var t in o.Api.ClientCertificateThumbprints)
        {
            if (!IsHex(t, 40) && !IsHex(t, 64))
            {
                errors.Add($"SysLense:Api:ClientCertificateThumbprints entry '{t}' is not a SHA-1 or SHA-256 hex thumbprint.");
            }
        }

        var c = o.Collectors;
        Range("Collectors:Counters:IntervalSeconds", c.Counters.IntervalSeconds, 1, 60);
        Range("Collectors:Network:IntervalSeconds", c.Network.IntervalSeconds, 1, 60);
        Range("Collectors:Processes:IntervalSeconds", c.Processes.IntervalSeconds, 10, 3600);
        Range("Collectors:Processes:Top", c.Processes.Top, 1, 100);
        Range("Collectors:DiskSpace:IntervalSeconds", c.DiskSpace.IntervalSeconds, 60, 86_400);
        Range("Collectors:HostSnapshot:IntervalSeconds", c.HostSnapshot.IntervalSeconds, 60, 86_400);

        return errors;
    }

    internal static bool IsHex(string s, int length) =>
        s.Length == length && s.All(char.IsAsciiHexDigit);
}
