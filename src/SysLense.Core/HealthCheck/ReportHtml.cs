using System.Globalization;
using System.Net;
using System.Text;
using SysLense.Core.Formatting;
using SysLense.Core.Timeline;

namespace SysLense.Core.HealthCheck;

/// <summary>
/// Renders a <see cref="HealthReport"/> as HTML (SPEC §6.3): one self-contained file for export (inline CSS and SVG,
/// no scripts, nothing loaded from elsewhere) and the same sections for the web page.
/// </summary>
public static class ReportHtml
{
    /// <summary>The CSS the sections use; the export inlines it, the web page includes it once.</summary>
    public const string Css = """
        .slr{font-family:Segoe UI,system-ui,sans-serif;color:#1f2328;line-height:1.45;max-width:980px}
        .slr h1{font-size:1.5rem;margin:.2rem 0}.slr h2{font-size:1.2rem;margin:1.6rem 0 .5rem;border-bottom:1px solid #d0d7de;padding-bottom:.2rem}
        .slr h3{font-size:1rem;margin:.9rem 0 .3rem}.slr .muted{color:#59636e}.slr table{border-collapse:collapse;margin:.4rem 0}
        .slr td,.slr th{border:1px solid #d0d7de;padding:.25rem .55rem;text-align:left;vertical-align:top}.slr th{background:#f6f8fa}
        .slr td.n{text-align:right;font-variant-numeric:tabular-nums}
        .slr .state{display:inline-block;padding:.3rem .7rem;border-radius:.4rem;font-weight:600}
        .slr .Healthy{background:#dafbe1;color:#1a7f37}.slr .WorthALook{background:#fff8c5;color:#7d4e00}.slr .NeedsAttention{background:#ffebe9;color:#a40e26}
        .slr .sev{display:inline-block;min-width:4.2rem;text-align:center;border-radius:.3rem;padding:0 .35rem;font-size:.8rem;font-weight:600;margin-right:.4rem}
        .slr .High{background:#ffebe9;color:#a40e26}.slr .Medium{background:#fff8c5;color:#7d4e00}.slr .Low{background:#ddf4ff;color:#0550ae}
        .slr .finding{border:1px solid #d0d7de;border-radius:.4rem;padding:.6rem .8rem;margin:.6rem 0}
        .slr pre{background:#f6f8fa;border:1px solid #d0d7de;border-radius:.3rem;padding:.5rem;overflow-x:auto;font-size:.82rem;white-space:pre}
        .slr .chart{margin:.3rem 0 .8rem}.slr svg text{font-size:10px;fill:#59636e}
        .slr ul{margin:.2rem 0 .4rem 1.2rem;padding:0}
        """;

    /// <summary>The whole report as one HTML file.</summary>
    public static string Document(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
            .Append("<title>").Append(E($"SysLense health check — {report.Server.Name} — {Local(report, report.CreatedUtc):yyyy-MM-dd HH:mm}")).Append("</title>")
            .Append("<style>body{margin:1.5rem}").Append(Css).Append("</style></head><body><div class=\"slr\">")
            .Append(Header(report)).Append(Summary(report)).Append(Resources(report)).Append(MomentsSection(report))
            .Append(Findings(report)).Append(Top(report)).Append(SizingSection(report)).Append(Ignored(report)).Append(CoverageSection(report))
            .Append("<p class=\"muted\">Made by SysLense. Scripts are suggestions: read and test them before running anything.</p></div></body></html>");
        return sb.ToString();
    }

    /// <summary>Title, server and period.</summary>
    public static string Header(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var s = report.Server;
        var facts = new List<string>();
        if (s.Os is not null)
        {
            facts.Add(s.Os);
        }

        if (s.LogicalCpus is { } cpus)
        {
            facts.Add(Inv($"{cpus} logical CPUs"));
        }

        if (s.RamBytes is { } ram)
        {
            facts.Add(Units.Bytes(ram) + " RAM");
        }

        facts.AddRange(s.SqlServer.Select(q => "SQL Server: " + q));
        if (s.Sites.Count > 0)
        {
            facts.Add("IIS sites: " + string.Join(", ", s.Sites));
        }

        return $"<h1>Health check — {E(s.Name)}</h1>"
            + $"<p class=\"muted\">{E(Period(report))} · business hours {E(s.BusinessHours)} · {E(report.Trigger)} run{(report.Anonymised ? " · anonymised" : string.Empty)}</p>"
            + (facts.Count > 0 ? $"<p>{E(string.Join(" · ", facts))}</p>" : string.Empty);
    }

    /// <summary>Section 1: the state, the headline and the top actions.</summary>
    public static string Summary(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var s = report.Summary;
        var sb = new StringBuilder("<h2>Summary</h2>");
        sb.Append(CultureInfo.InvariantCulture, $"<p><span class=\"state {s.State}\">{E(StateText(s.State))}</span> {E(s.Headline)}</p>");
        if (s.TopActions.Count > 0)
        {
            sb.Append("<p><b>Do first:</b></p><ol>");
            foreach (var a in s.TopActions)
            {
                sb.Append("<li>").Append(E(a)).Append("</li>");
            }

            sb.Append("</ol>");
        }

        return sb.ToString();
    }

    /// <summary>Section 2: resource usage, transfer, disks and the hourly charts.</summary>
    public static string Resources(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var r = report.Resources;
        var sb = new StringBuilder("<h2>Resource usage</h2>");
        if (r.Rows.Count > 0)
        {
            sb.Append("<table><tr><th></th><th>Average</th><th>Busy (95th percentile)</th><th>Peak</th></tr>");
            foreach (var row in r.Rows)
            {
                sb.Append(CultureInfo.InvariantCulture,
                    $"<tr><td>{E(row.Name)}</td><td class=\"n\">{E(Units.Number(row.Avg, row.Unit))}</td><td class=\"n\">{E(Units.Number(row.P95, row.Unit))}</td><td class=\"n\">{E(Units.Number(row.Peak, row.Unit))}</td></tr>");
            }

            sb.Append("</table>");
        }

        if (r.Transfer is { } t)
        {
            sb.Append("<p>Data moved per month: <b>").Append(E(Units.Bytes(t.TotalBytes))).Append("</b>");
            if (t.WebBytes is { } web)
            {
                sb.Append(" (web ").Append(E(Units.Bytes(web))).Append(t.WebIncomplete ? " or more — some sites do not log bytes" : string.Empty)
                    .Append(", other ").Append(E(Units.Bytes(t.OtherBytes ?? 0))).Append(')');
            }

            sb.Append("</p>");
        }

        if (r.Disks.Count > 0)
        {
            sb.Append("<table><tr><th>Disk</th><th>Used</th><th>Size</th><th>Growth a day</th><th>Full in</th></tr>");
            foreach (var d in r.Disks)
            {
                sb.Append(CultureInfo.InvariantCulture,
                    $"<tr><td>{E(d.Volume)}</td><td class=\"n\">{E(Units.Bytes(d.UsedBytes))} ({d.UsedPct:0}%)</td><td class=\"n\">{E(Units.Bytes(d.TotalBytes))}</td>"
                    + $"<td class=\"n\">{(d.GrowthPerDayBytes is { } g ? E(Units.Bytes(g)) : "–")}</td><td class=\"n\">{(d.DaysUntilFull is { } days ? E(Inv($"{days:0} days")) : "–")}</td></tr>");
            }

            sb.Append("</table>");
        }

        foreach (var chart in r.Charts)
        {
            sb.Append(Svg(chart, Zone(report)));
        }

        return sb.ToString();
    }

    /// <summary>Section 3: the worst moments and what was running.</summary>
    public static string MomentsSection(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Moments.Count == 0)
        {
            return "<h2>Worst moments</h2><p class=\"muted\">No CPU bursts, page life drops, memory or disk latency periods worth a closer look.</p>";
        }

        var sb = new StringBuilder("<h2>Worst moments</h2>");
        foreach (var m in report.Moments)
        {
            sb.Append("<h3>").Append(E(m.Title)).Append(" — ").Append(E(Span(report, m.FromUtc, m.ToUtc))).Append("</h3>")
                .Append("<p>").Append(E(m.WhatHappened)).Append("</p>");
            if (m.Chart is not null)
            {
                sb.Append(Svg(m.Chart, Zone(report)));
            }

            if (m.Running.Count > 0)
            {
                sb.Append("<p><b>What was running:</b></p><ul>");
                foreach (var item in m.Running)
                {
                    sb.Append("<li>").Append(E(item.Text)).Append("</li>");
                }

                sb.Append("</ul>");
            }
        }

        return sb.ToString();
    }

    /// <summary>Section 4: the findings, most important first.</summary>
    public static string Findings(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Findings.Count == 0)
        {
            return "<h2>Findings</h2><p>No findings.</p>";
        }

        return "<h2>Findings</h2>" + string.Concat(report.Findings.Select(Finding));
    }

    /// <summary>One finding: severity, title, evidence, why, what to do, steps and the script.</summary>
    public static string Finding(Finding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        var sb = new StringBuilder("<div class=\"finding\">");
        sb.Append(CultureInfo.InvariantCulture, $"<h3><span class=\"sev {finding.Severity}\">{finding.Severity}</span>{E(finding.Title)}</h3>");
        if (finding.Evidence.Count > 0)
        {
            sb.Append("<ul>");
            foreach (var e in finding.Evidence)
            {
                sb.Append("<li>").Append(E(e)).Append("</li>");
            }

            sb.Append("</ul>");
        }

        sb.Append("<p><b>Why it matters:</b> ").Append(E(finding.Why)).Append("</p><p><b>What to do:</b> ").Append(E(finding.Action)).Append("</p>");
        if (finding.Steps.Count > 0)
        {
            sb.Append("<ol>");
            foreach (var step in finding.Steps)
            {
                sb.Append("<li>").Append(E(step)).Append("</li>");
            }

            sb.Append("</ol>");
        }

        if (finding.Script is { Length: > 0 } script)
        {
            sb.Append("<p class=\"muted\">Suggested ").Append(E(finding.ScriptLanguage ?? "script")).Append(" (not run by SysLense; review before use):</p><pre>")
                .Append(E(script)).Append("</pre>");
        }

        return sb.Append("</div>").ToString();
    }

    /// <summary>Section 5: the busiest URLs and heaviest queries.</summary>
    public static string Top(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Top is not { } top)
        {
            return string.Empty;
        }

        var sb = new StringBuilder("<h2>Top activity</h2>");
        if (top.Urls.Count > 0)
        {
            sb.Append("<h3>URLs using the most server time</h3>").Append(List(top.Urls));
        }

        if (top.Queries.Count > 0)
        {
            sb.Append("<h3>Queries with the most total duration</h3>").Append(List(top.Queries));
        }

        return sb.ToString();
    }

    /// <summary>Section 6: the server size needed.</summary>
    public static string SizingSection(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var s = report.Sizing;
        var lines = new[] { ("CPU", s.Cpu), ("RAM", s.Ram), ("Disk", s.Disk), ("Bandwidth", s.Bandwidth) }.Where(l => l.Item2 is not null).ToList();
        if (lines.Count == 0)
        {
            return "<h2>Server size needed</h2><p class=\"muted\">Not enough data yet.</p>";
        }

        var sb = new StringBuilder("<h2>Server size needed</h2><table>");
        foreach (var (label, line) in lines)
        {
            sb.Append("<tr><th>").Append(label).Append("</th><td><b>").Append(E(line!.Recommendation)).Append("</b></td><td>").Append(E(line.Reason)).Append("</td></tr>");
        }

        return sb.Append("</table><p class=\"muted\">For a new or resized server, measured over this period with headroom; check it against plans for growth.</p>").ToString();
    }

    /// <summary>Section 7: findings marked as expected, with the note.</summary>
    public static string Ignored(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Ignored.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder("<h2>Ignored, with your note</h2><ul>");
        foreach (var i in report.Ignored)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<li><span class=\"sev {i.Finding.Severity}\">{i.Finding.Severity}</span>{E(i.Finding.Title)} — <i>{E(i.Note)}</i></li>");
        }

        return sb.Append("</ul>").ToString();
    }

    /// <summary>Section 8: what data the report is based on.</summary>
    public static string CoverageSection(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var c = report.Coverage;
        var sb = new StringBuilder("<h2>Data coverage</h2>");
        sb.Append("<p>").Append(c.DataFromUtc is { } f && c.DataToUtc is { } t
            ? E("Counters from " + Span(report, f, t) + ".")
            : "No counters in this period.").Append("</p>");
        if (c.Gaps.Count > 0)
        {
            sb.Append("<p><b>Gaps:</b></p>").Append(List(c.Gaps));
        }

        var missing = c.Sources.Where(s => !s.Available).ToList();
        if (missing.Count > 0)
        {
            sb.Append("<p><b>Not available:</b></p><ul>");
            foreach (var s in missing)
            {
                sb.Append("<li>").Append(E(s.Check)).Append(": ").Append(E(s.Detail)).Append("</li>");
            }

            sb.Append("</ul>");
        }

        if (c.Notes.Count > 0)
        {
            sb.Append("<p><b>Notes:</b></p>").Append(List(c.Notes));
        }

        return sb.ToString();
    }

    /// <summary>A line chart as inline SVG: average line, maximum as a light band, guide line and the marked moment.</summary>
    public static string Svg(Chart chart, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(chart);
        ArgumentNullException.ThrowIfNull(zone);
        if (chart.Points.Count == 0)
        {
            return string.Empty;
        }

        const double W = 640, H = 150, L = 44, R = 8, T = 8, B = 22;
        var pts = chart.Points.OrderBy(p => p.TimeUtc).ToList();
        var x0 = pts[0].TimeUtc;
        var x1 = pts[^1].TimeUtc;
        var span = Math.Max(1, (x1 - x0).TotalSeconds);
        var top = Math.Max(chart.Guide ?? 0, pts.Max(p => Math.Max(p.Max, p.Avg)));
        top = top <= 0 ? 1 : NiceCeiling(top);
        double X(DateTime t) => L + (W - L - R) * (t - x0).TotalSeconds / span;
        double Y(double v) => T + (H - T - B) * (1 - Math.Clamp(v / top, 0, 1));

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"<div class=\"chart\"><div><b>{E(chart.Title)}</b> <span class=\"muted\">({E(chart.Unit)}; line = average, band = {(chart.Title == ChartTitles.PageLife ? "lowest" : "maximum")})</span></div>");
        sb.Append(CultureInfo.InvariantCulture, $"<svg role=\"img\" aria-label=\"{E(chart.Title)}\" viewBox=\"0 0 {W} {H}\" width=\"100%\" style=\"max-width:{W}px\" xmlns=\"http://www.w3.org/2000/svg\">");
        if (chart.MarkFromUtc is { } mf && chart.MarkToUtc is { } mt)
        {
            double a = Math.Clamp(X(mf), L, W - R), b = Math.Clamp(X(mt), L, W - R);
            sb.Append(CultureInfo.InvariantCulture, $"<rect x=\"{a:0.#}\" y=\"{T}\" width=\"{Math.Max(2, b - a):0.#}\" height=\"{H - T - B}\" fill=\"#ffebe9\"/>");
        }

        foreach (var frac in new[] { 0.0, 0.5, 1.0 })
        {
            var y = Y(top * frac);
            sb.Append(CultureInfo.InvariantCulture, $"<line x1=\"{L}\" x2=\"{W - R}\" y1=\"{y:0.#}\" y2=\"{y:0.#}\" stroke=\"#eaeef2\"/>")
                .Append(CultureInfo.InvariantCulture, $"<text x=\"{L - 4}\" y=\"{y + 3:0.#}\" text-anchor=\"end\">{E(Units.Number(top * frac))}</text>");
        }

        var band = string.Join(' ', pts.Select(p => Inv($"{X(p.TimeUtc):0.#},{Y(p.Max):0.#}")))
            + " " + string.Join(' ', pts.AsEnumerable().Reverse().Select(p => Inv($"{X(p.TimeUtc):0.#},{Y(p.Avg):0.#}")));
        sb.Append("<polygon points=\"").Append(band).Append("\" fill=\"#ddf4ff\"/>");
        sb.Append("<polyline points=\"").Append(string.Join(' ', pts.Select(p => Inv($"{X(p.TimeUtc):0.#},{Y(p.Avg):0.#}"))))
            .Append("\" fill=\"none\" stroke=\"#0969da\" stroke-width=\"1.5\"/>");
        if (chart.Guide is { } guide)
        {
            var gy = Y(guide);
            sb.Append(CultureInfo.InvariantCulture, $"<line x1=\"{L}\" x2=\"{W - R}\" y1=\"{gy:0.#}\" y2=\"{gy:0.#}\" stroke=\"#bf8700\" stroke-dasharray=\"4 3\"/>");
        }

        var format = (x1 - x0).TotalHours > 36 ? "ddd MM-dd" : "HH:mm";
        foreach (var frac in new[] { 0.0, 0.5, 1.0 })
        {
            var t = x0.AddSeconds(span * frac);
            var anchor = frac == 0 ? "start" : frac == 1 ? "end" : "middle";
            sb.Append(CultureInfo.InvariantCulture, $"<text x=\"{X(t):0.#}\" y=\"{H - 6}\" text-anchor=\"{anchor}\">{E(ToLocal(zone, t).ToString(format, CultureInfo.InvariantCulture))}</text>");
        }

        return sb.Append("</svg></div>").ToString();
    }

    /// <summary>"Healthy", "Worth a look", "Needs attention".</summary>
    public static string StateText(OverallState state) => state switch
    {
        OverallState.Healthy => "Healthy",
        OverallState.WorthALook => "Worth a look",
        _ => "Needs attention",
    };

    /// <summary>"Mon 2025-11-17 08:00 – Tue 2025-11-18 08:00 (W. Europe Standard Time)".</summary>
    public static string Period(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return Span(report, report.FromUtc, report.ToUtc) + " (" + report.TimeZoneId + ")";
    }

    private static string Span(HealthReport report, DateTime fromUtc, DateTime toUtc)
    {
        DateTime a = Local(report, fromUtc), b = Local(report, toUtc);
        return a.Date == b.Date
            ? Inv($"{a:ddd yyyy-MM-dd HH:mm}–{b:HH:mm}")
            : Inv($"{a:ddd yyyy-MM-dd HH:mm} – {b:ddd yyyy-MM-dd HH:mm}");
    }

    private static TimeZoneInfo Zone(HealthReport report) => DisplayTimeZone.Resolve(report.TimeZoneId);

    private static DateTime Local(HealthReport report, DateTime utc) => ToLocal(Zone(report), utc);

    private static DateTime ToLocal(TimeZoneInfo zone, DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

    private static string List(IEnumerable<string> items) => "<ul>" + string.Concat(items.Select(i => "<li>" + E(i) + "</li>")) + "</ul>";

    private static double NiceCeiling(double value)
    {
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (var step in new[] { 1, 2, 2.5, 5, 10 })
        {
            if (step * magnitude >= value)
            {
                return step * magnitude;
            }
        }

        return 10 * magnitude;
    }

    private static string E(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    private static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
