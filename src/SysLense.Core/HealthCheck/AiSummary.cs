using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SysLense.Core.Formatting;
using SysLense.Core.Text;

namespace SysLense.Core.HealthCheck;

/// <summary>
/// "Copy for AI" (SPEC §6.4): a redacted plain-text summary of a report for the user to read and, if they choose,
/// paste into an AI assistant they trust. SysLense sends it nowhere. Names and IP addresses are replaced by generic
/// labels (the Anonymise option), and SQL string literals, URL query strings and credentials are masked.
/// </summary>
public static partial class AiSummary
{
    /// <summary>The suggested question at the top.</summary>
    public const string Question =
        "You are a Windows/IIS/SQL Server performance expert. Based on this health check, what should I fix first and how?";

    /// <summary>The text for <paramref name="report"/> (anonymised first if it is not already).</summary>
    public static string Build(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var r = Anonymiser.Anonymise(report);
        var zone = Timeline.DisplayTimeZone.Resolve(r.TimeZoneId);
        string At(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).ToString("ddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        var sb = new StringBuilder();
        sb.AppendLine(Question).AppendLine();
        sb.AppendLine("SysLense health check (redacted: names and IP addresses are replaced by labels such as server-1, database-1, ip-1; SQL literals by ?).");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Period: {At(r.FromUtc)} – {At(r.ToUtc)}, server local time ({r.TimeZoneId}); business hours {r.Server.BusinessHours}.");
        sb.Append(CultureInfo.InvariantCulture, $"Server: {r.Server.Name}");
        if (r.Server.Os is { } os)
        {
            sb.Append(", ").Append(os);
        }

        if (r.Server.LogicalCpus is { } cpus)
        {
            sb.Append(CultureInfo.InvariantCulture, $", {cpus} logical CPUs");
        }

        if (r.Server.RamBytes is { } ram)
        {
            sb.Append(", ").Append(Units.Bytes(ram)).Append(" RAM");
        }

        sb.AppendLine(".");
        foreach (var sql in r.Server.SqlServer)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"SQL Server: {sql}.");
        }

        if (r.Server.Sites.Count > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"IIS sites: {r.Server.Sites.Count}.");
        }

        sb.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"Overall: {ReportHtml.StateText(r.Summary.State)}: {r.Summary.Headline}");

        if (r.Resources.Rows.Count > 0)
        {
            sb.AppendLine().AppendLine("Key numbers (average / busy time, 95th percentile / peak):");
            foreach (var row in r.Resources.Rows)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {row.Name}: {Units.Number(row.Avg, row.Unit)} / {Units.Number(row.P95, row.Unit)} / {Units.Number(row.Peak, row.Unit)}");
            }
        }

        if (r.Resources.Transfer is { } t)
        {
            sb.Append("- Data moved per month: ").Append(Units.Bytes(t.TotalBytes));
            if (t.WebBytes is { } web)
            {
                sb.Append(" (web ").Append(Units.Bytes(web)).Append(t.WebIncomplete ? " or more" : string.Empty).Append(", other ").Append(Units.Bytes(t.OtherBytes ?? 0)).Append(')');
            }

            sb.AppendLine();
        }

        foreach (var d in r.Resources.Disks)
        {
            var growth = d.GrowthPerDayBytes is > 0 ? ", growing " + Units.Bytes(d.GrowthPerDayBytes.Value) + " a day" : string.Empty;
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Disk {d.Volume}: {Units.Bytes(d.UsedBytes)} of {Units.Bytes(d.TotalBytes)} used{growth}");
        }

        if (r.Moments.Count > 0)
        {
            sb.AppendLine().AppendLine("Worst moments:");
            foreach (var m in r.Moments)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {At(m.FromUtc)}: {m.Title}. {m.WhatHappened}");
                foreach (var item in m.Running.Take(5))
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"    running: {item.Text}");
                }
            }
        }

        sb.AppendLine().AppendLine(r.Findings.Count == 0 ? "Findings: none." : "Findings (most important first):");
        var n = 0;
        foreach (var f in r.Findings)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"{++n}. [{f.Severity}] {f.Title}");
            foreach (var e in f.Evidence)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"   - {e}");
            }

            sb.AppendLine(CultureInfo.InvariantCulture, $"   Suggested: {f.Action}");
        }

        if (r.Top is { } top)
        {
            if (top.Urls.Count > 0)
            {
                sb.AppendLine().AppendLine("Busiest URLs (by server time):");
                top.Urls.ToList().ForEach(u => sb.AppendLine("- " + u));
            }

            if (top.Queries.Count > 0)
            {
                sb.AppendLine().AppendLine("Heaviest queries (by total duration):");
                top.Queries.ToList().ForEach(q => sb.AppendLine("- " + q));
            }
        }

        if (r.Sizing is { } s && (s.Cpu ?? s.Ram ?? s.Disk ?? s.Bandwidth) is not null)
        {
            sb.AppendLine().AppendLine("Server size needed:");
            foreach (var (label, line) in new[] { ("CPU", s.Cpu), ("RAM", s.Ram), ("Disk", s.Disk), ("Bandwidth", s.Bandwidth) })
            {
                if (line is not null)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"- {label}: {line.Recommendation}. {line.Reason}");
                }
            }
        }

        return Redact(sb.ToString());
    }

    /// <summary>The last pass: SQL string literals, URL query strings and credentials.</summary>
    internal static string Redact(string text)
    {
        var result = SqlString().Replace(text, "'?'");
        result = QueryString().Replace(result, "$1?…");
        return TextRedactor.Default.Redact(result) ?? string.Empty;
    }

    [GeneratedRegex(@"N?'(?:[^'\r\n]|'')*'", RegexOptions.CultureInvariant)]
    private static partial Regex SqlString();

    [GeneratedRegex(@"(/[^\s?""']*)\?[^\s""']+", RegexOptions.CultureInvariant)]
    private static partial Regex QueryString();
}
