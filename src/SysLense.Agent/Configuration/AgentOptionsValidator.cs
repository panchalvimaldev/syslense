using SysLense.Core.Logs;
using SysLense.Core.Text;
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
        if (!IPAddress.TryParse(o.Api.BindAddress, out var bind) || !IPAddress.IsLoopback(bind))
        {
            errors.Add($"SysLense:Api:BindAddress '{o.Api.BindAddress}' must be a loopback address: the App reads the Agent on the same server (SPEC §2).");
        }

        if (!string.IsNullOrEmpty(o.Api.ApiKeySha256) && !IsHex(o.Api.ApiKeySha256, 64))
        {
            errors.Add("SysLense:Api:ApiKeySha256 must be 64 hex characters (SHA-256).");
        }

        var c = o.Collectors;
        Range("Collectors:Counters:IntervalSeconds", c.Counters.IntervalSeconds, 1, 60);
        Range("Collectors:Network:IntervalSeconds", c.Network.IntervalSeconds, 1, 60);
        Range("Collectors:Processes:IntervalSeconds", c.Processes.IntervalSeconds, 10, 3600);
        Range("Collectors:Processes:Top", c.Processes.Top, 1, 100);
        Range("Collectors:DiskSpace:IntervalSeconds", c.DiskSpace.IntervalSeconds, 60, 86_400);
        Range("Collectors:HostSnapshot:IntervalSeconds", c.HostSnapshot.IntervalSeconds, 60, 86_400);
        Range("Collectors:Iis:IntervalSeconds", c.Iis.IntervalSeconds, 5, 3600);
        Range("Collectors:Iis:BackfillHours", c.Iis.BackfillHours, 0, 24 * 14);
        Range("Collectors:Iis:FlushDelaySeconds", c.Iis.FlushDelaySeconds, 0, 3600);
        Range("Collectors:Iis:MaxLinesPerRun", c.Iis.MaxLinesPerRun, 1000, 10_000_000);
        Range("Collectors:Iis:SlowRequestMs", c.Iis.SlowRequestMs, 1, 3_600_000);
        Range("Collectors:Iis:SlowestPerMinute", c.Iis.SlowestPerMinute, 0, 100);
        Range("Collectors:Iis:MaxErrorSamplesPerMinute", c.Iis.MaxErrorSamplesPerMinute, 0, 10_000);
        Range("Collectors:Iis:MaxSlowSamplesPerMinute", c.Iis.MaxSlowSamplesPerMinute, 0, 10_000);
        Range("Collectors:Iis:MaxUrlsPerMinute", c.Iis.MaxUrlsPerMinute, 1, 10_000);
        Range("Collectors:Iis:MaxClientsPerMinute", c.Iis.MaxClientsPerMinute, 1, 10_000);
        Range("Collectors:Iis:SitesIntervalMinutes", c.Iis.SitesIntervalMinutes, 1, 1440);

        var q = c.Sql;
        Range("Collectors:Sql:IntervalSeconds", q.IntervalSeconds, 5, 300);
        Range("Collectors:Sql:LongRunningMs", q.LongRunningMs, 0, 3_600_000);
        Range("Collectors:Sql:MemoryMinutes", q.MemoryMinutes, 1, 1440);
        Range("Collectors:Sql:QueryStatsMinutes", q.QueryStatsMinutes, 5, 1440);
        Range("Collectors:Sql:TopQueries", q.TopQueries, 1, 1000);
        Range("Collectors:Sql:JobsMinutes", q.JobsMinutes, 1, 1440);
        Range("Collectors:Sql:BackupsMinutes", q.BackupsMinutes, 1, 1440);
        Range("Collectors:Sql:ErrorLogMinutes", q.ErrorLogMinutes, 1, 1440);
        Range("Collectors:Sql:ConfigHours", q.ConfigHours, 1, 168);
        Range("Collectors:Sql:OffPeakStartHour", q.OffPeakStartHour, 0, 23);
        Range("Collectors:Sql:OffPeakEndHour", q.OffPeakEndHour, 0, 24);
        Range("Collectors:Sql:FragmentationMinPages", q.FragmentationMinPages, 1, int.MaxValue);
        Range("Collectors:Sql:HeapDetailedMaxPages", q.HeapDetailedMaxPages, 0, int.MaxValue);
        Range("Collectors:Sql:CommandTimeoutSeconds", q.CommandTimeoutSeconds, 1, 600);
        Range("Collectors:Sql:MaintenanceCommandTimeoutSeconds", q.MaintenanceCommandTimeoutSeconds, 30, 86_400);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in q.Instances)
        {
            if (string.IsNullOrWhiteSpace(i.Name) || i.Name.Length > 128 || !names.Add(i.Name))
            {
                errors.Add($"SysLense:Collectors:Sql:Instances: every instance needs a unique Name of at most 128 characters ('{i.Name}').");
            }

            if (Sql.SqlTarget.Validate(i.Server) is { } serverError)
            {
                errors.Add($"SysLense:Collectors:Sql:Instances '{i.Name}': {serverError}");
            }

            if (i.Authentication is not ("Windows" or "Sql"))
            {
                errors.Add($"SysLense:Collectors:Sql:Instances '{i.Name}': Authentication must be Windows or Sql.");
            }
            else if (i.Authentication == "Sql" && (string.IsNullOrWhiteSpace(i.UserName) || string.IsNullOrWhiteSpace(i.PasswordProtected)))
            {
                errors.Add($"SysLense:Collectors:Sql:Instances '{i.Name}': Sql authentication needs UserName and PasswordProtected (use 'syslense-agent sql-add').");
            }

            if (i.Encrypt is not ("Optional" or "Mandatory" or "Strict"))
            {
                errors.Add($"SysLense:Collectors:Sql:Instances '{i.Name}': Encrypt must be Optional, Mandatory or Strict.");
            }
        }

        var ev = c.EventLog;
        Range("Collectors:EventLog:IntervalSeconds", ev.IntervalSeconds, 5, 3600);
        Range("Collectors:EventLog:BackfillHours", ev.BackfillHours, 0, 24 * 30);
        Range("Collectors:EventLog:MaxEventsPerRun", ev.MaxEventsPerRun, 10, 100_000);
        Range("Collectors:EventLog:MaxMessageLength", ev.MaxMessageLength, 100, 32_000);
        Regexes("Collectors:EventLog:Redact", ev.Redact);
        foreach (var channel in ev.Channels.Where(string.IsNullOrWhiteSpace))
        {
            errors.Add($"SysLense:Collectors:EventLog:Channels: empty channel name '{channel}'.");
        }

        var al = c.AppLogs;
        Range("Collectors:AppLogs:IntervalSeconds", al.IntervalSeconds, 5, 3600);
        Range("Collectors:AppLogs:BackfillHours", al.BackfillHours, 0, 24 * 30);
        Range("Collectors:AppLogs:MaxLinesPerRun", al.MaxLinesPerRun, 1000, 10_000_000);
        Range("Collectors:AppLogs:MaxFilesPerSource", al.MaxFilesPerSource, 1, 1000);
        Range("Collectors:AppLogs:MaxEntriesPerMinute", al.MaxEntriesPerMinute, 1, 100_000);
        Range("Collectors:AppLogs:MaxLinesPerEntry", al.MaxLinesPerEntry, 0, 10_000);
        Range("Collectors:AppLogs:MaxMessageLength", al.MaxMessageLength, 100, 64_000);
        Range("Collectors:AppLogs:StatusIntervalMinutes", al.StatusIntervalMinutes, 1, 1440);
        Regexes("Collectors:AppLogs:Redact", al.Redact);
        var sourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in al.Sources)
        {
            var prefix = $"SysLense:Collectors:AppLogs:Sources '{s.Name}'";
            if (string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 64 || !sourceNames.Add(s.Name))
            {
                errors.Add($"SysLense:Collectors:AppLogs:Sources: every source needs a unique Name of at most 64 characters ('{s.Name}').");
            }

            if (string.IsNullOrWhiteSpace(s.Folder))
            {
                errors.Add($"{prefix}: Folder is required.");
            }

            if (string.IsNullOrWhiteSpace(s.FilePattern) || s.FilePattern.IndexOfAny(['\\', '/']) >= 0)
            {
                errors.Add($"{prefix}: FilePattern must be a file name pattern such as *.log (no folders).");
            }

            if (AppLogFormat.Validate(s) is { } formatError)
            {
                errors.Add($"{prefix}: {formatError}");
            }

            Regexes($"Collectors:AppLogs:Sources '{s.Name}':Redact", s.Redact);
        }

        var st = c.ScheduledTasks;
        Range("Collectors:ScheduledTasks:IntervalSeconds", st.IntervalSeconds, 10, 3600);
        Range("Collectors:ScheduledTasks:SnapshotIntervalMinutes", st.SnapshotIntervalMinutes, 5, 1440);
        foreach (var folder in st.ExcludeFolders.Where(f => !f.StartsWith('\\')))
        {
            errors.Add($"SysLense:Collectors:ScheduledTasks:ExcludeFolders: '{folder}' must be a task folder path starting with \\.");
        }

        return errors;

        void Regexes(string field, IEnumerable<string> patterns)
        {
            foreach (var p in patterns)
            {
                if (TextRedactor.Validate(p) is { } error)
                {
                    errors.Add($"SysLense:{field}: '{p}' is not a valid regular expression: {error}");
                }
            }
        }
    }

    internal static bool IsHex(string s, int length) =>
        s.Length == length && s.All(char.IsAsciiHexDigit);
}
