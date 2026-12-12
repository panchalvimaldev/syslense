using System.Text;
using SysLense.Core.HealthCheck;
using SysLense.Server.Storage;

namespace SysLense.Server.HealthCheck;

/// <summary>The report export: one self-contained HTML file (SPEC §6.3), optionally anonymised (SPEC §6.4).</summary>
internal static class HealthReportEndpoints
{
    public const string ExportPrefix = "/health-check/report/";

    /// <summary>The export URL of a report.</summary>
    public static string ExportUrl(string id, bool anonymise) =>
        ExportPrefix + Uri.EscapeDataString(id) + ".html" + (anonymise ? "?anonymise=true" : string.Empty);

    public static IEndpointRouteBuilder MapHealthReportExport(this IEndpointRouteBuilder app)
    {
        app.MapGet(ExportPrefix + "{id}.html", async (string id, bool? anonymise, DuckDbStore store, CancellationToken ct) =>
        {
            var report = await store.GetHealthReportAsync(id, ct).ConfigureAwait(false);
            if (report is null)
            {
                return Results.NotFound();
            }

            if (anonymise == true)
            {
                report = Anonymiser.Anonymise(report);
            }

            var html = ReportHtml.Document(report);
            var file = "syslense-health-" + report.Id + (report.Anonymised ? "-anonymised" : string.Empty) + ".html";
            return Results.File(Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8", file);
        });
        return app;
    }
}
