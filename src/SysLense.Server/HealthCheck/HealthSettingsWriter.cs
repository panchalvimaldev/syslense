using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SysLense.Core.HealthCheck;
using SysLense.Server.Configuration;
using SysLense.Server.Hosting;

namespace SysLense.Server.HealthCheck;

/// <summary>
/// Saves the health check settings (Settings page) to <c>SysLense:Health</c> in &lt;data&gt;\server.json. The file is
/// reloaded on change, so the next run uses them; other sections of the file are kept as they are.
/// </summary>
internal sealed class HealthSettingsWriter(ServerDataDirectory data)
{
    private static readonly JsonSerializerOptions s_write = new() { WriteIndented = true };

    private readonly Lock _lock = new();

    public string FilePath => ServerPaths.ConfigFile(data.Path);

    /// <summary>Validates and writes the settings; returns the problems instead if they are not valid.</summary>
    public IReadOnlyList<string> Save(HealthSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = settings.Validate();
        if (errors.Count > 0)
        {
            return errors;
        }

        lock (_lock)
        {
            var root = File.Exists(FilePath) && JsonNode.Parse(File.ReadAllText(FilePath),
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is JsonObject o
                ? o
                : [];
            if (root[ServerOptions.SectionName] is not JsonObject section)
            {
                section = [];
                root[ServerOptions.SectionName] = section;
            }

            section["Health"] = ToJson(settings);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, root.ToJsonString(s_write));
            File.Move(temp, FilePath, overwrite: true);
        }

        return [];
    }

    internal static JsonObject ToJson(HealthSettings s) => new()
    {
        ["BusinessDays"] = s.BusinessDays,
        ["BusinessStart"] = Time(s.BusinessStart),
        ["BusinessEnd"] = Time(s.BusinessEnd),
        ["CpuBurstPct"] = s.CpuBurstPct,
        ["CpuBurstMinutes"] = s.CpuBurstMinutes,
        ["PageLifeDropPct"] = s.PageLifeDropPct,
        ["MemoryCommitPct"] = s.MemoryCommitPct,
        ["SqlMemorySharePct"] = s.SqlMemorySharePct,
        ["DiskFullWarnDays"] = s.DiskFullWarnDays,
        ["DiskFullUrgentDays"] = s.DiskFullUrgentDays,
        ["SlowQueryMs"] = s.SlowQueryMs,
        ["HeavyJobMinutes"] = s.HeavyJobMinutes,
        ["ForwardedRecordsPct"] = s.ForwardedRecordsPct,
        ["TableScansPerDay"] = s.TableScansPerDay,
        ["IndexReadsPerDay"] = s.IndexReadsPerDay,
        ["SlowerRatio"] = s.SlowerRatio,
        ["JobHistoryMinDays"] = s.JobHistoryMinDays,
        ["DailyRun"] = s.DailyRun,
        ["DailyAt"] = Time(s.DailyAt),
        ["DailyPeriodDays"] = s.DailyPeriodDays,
    };

    private static string Time(TimeOnly t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);
}
