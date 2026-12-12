using SysLense.Core.HealthCheck;

namespace SysLense.Server.Storage;

/// <summary>Health check reports (the last <see cref="KeepReports"/>) and server notes ("mark as expected", SPEC §6.5).</summary>
internal sealed partial class DuckDbStore
{
    /// <summary>Reports kept; older ones are removed when a new one is saved.</summary>
    public const int KeepReports = 50;

    private const string HealthSchema = """
        CREATE TABLE IF NOT EXISTS health_reports (
            id VARCHAR PRIMARY KEY, created_utc TIMESTAMP NOT NULL, from_utc TIMESTAMP NOT NULL, to_utc TIMESTAMP NOT NULL,
            trigger VARCHAR NOT NULL, state VARCHAR NOT NULL, headline VARCHAR NOT NULL, high INTEGER NOT NULL, medium INTEGER NOT NULL,
            low INTEGER NOT NULL, json VARCHAR NOT NULL);
        CREATE TABLE IF NOT EXISTS server_notes (
            key VARCHAR PRIMARY KEY, title VARCHAR NOT NULL, note VARCHAR NOT NULL, updated_utc TIMESTAMP NOT NULL);
        """;

    /// <summary>Saves a report and keeps only the newest <see cref="KeepReports"/>.</summary>
    public Task SaveHealthReportAsync(HealthReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        var s = report.Summary;
        return WriteAsync(async conn =>
        {
            await ExecAsync(conn, """
                INSERT OR REPLACE INTO health_reports VALUES ($id, $created, $from, $to, $trigger, $state, $headline, $high, $medium, $low, $json);
                """, cancellationToken, ("id", report.Id), ("created", report.CreatedUtc), ("from", report.FromUtc), ("to", report.ToUtc),
                ("trigger", report.Trigger), ("state", s.State.ToString()), ("headline", s.Headline), ("high", s.High), ("medium", s.Medium),
                ("low", s.Low), ("json", ReportJson.Serialize(report))).ConfigureAwait(false);
            await ExecAsync(conn, """
                DELETE FROM health_reports WHERE id NOT IN (SELECT id FROM health_reports ORDER BY created_utc DESC, id DESC LIMIT $keep);
                """, cancellationToken, ("keep", (long)KeepReports)).ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <summary>The saved reports, newest first, without their content.</summary>
    public Task<IReadOnlyList<HealthReportInfo>> ListHealthReportsAsync(CancellationToken cancellationToken) =>
        ReadAsync("""
            SELECT id, created_utc, from_utc, to_utc, trigger, state, headline, high, medium, low
            FROM health_reports ORDER BY created_utc DESC, id DESC;
            """, r => new HealthReportInfo(r.GetString(0), Utc(r.GetDateTime(1)), Utc(r.GetDateTime(2)), Utc(r.GetDateTime(3)), r.GetString(4),
                Enum.TryParse<OverallState>(r.GetString(5), out var state) ? state : OverallState.WorthALook, r.GetString(6), r.GetInt32(7),
                r.GetInt32(8), r.GetInt32(9)), cancellationToken);

    /// <summary>A saved report, or null.</summary>
    public async Task<HealthReport?> GetHealthReportAsync(string id, CancellationToken cancellationToken)
    {
        var json = await ReadAsync("SELECT json FROM health_reports WHERE id = $id;", r => r.GetString(0), cancellationToken, ("id", id))
            .ConfigureAwait(false);
        return json.Count == 0 ? null : ReportJson.Deserialize(json[0]);
    }

    /// <summary>The newest report, or null.</summary>
    public async Task<HealthReport?> GetLatestHealthReportAsync(CancellationToken cancellationToken)
    {
        var json = await ReadAsync("SELECT json FROM health_reports ORDER BY created_utc DESC, id DESC LIMIT 1;", r => r.GetString(0), cancellationToken)
            .ConfigureAwait(false);
        return json.Count == 0 ? null : ReportJson.Deserialize(json[0]);
    }

    /// <summary>All server notes, by key.</summary>
    public Task<IReadOnlyList<ServerNote>> GetServerNotesAsync(CancellationToken cancellationToken) =>
        ReadAsync("SELECT key, title, note, updated_utc FROM server_notes ORDER BY title, key;",
            r => new ServerNote(r.GetString(0), r.GetString(1), r.GetString(2), Utc(r.GetDateTime(3))), cancellationToken);

    /// <summary>Adds or replaces the note for a finding key: the finding is then listed under "Ignored, with your note".</summary>
    public Task SaveServerNoteAsync(ServerNote note, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(note);
        return WriteAsync(conn => ExecAsync(conn, "INSERT OR REPLACE INTO server_notes VALUES ($key, $title, $note, $at);", cancellationToken,
            ("key", note.Key), ("title", note.Title), ("note", note.Note), ("at", note.UpdatedUtc)), cancellationToken);
    }

    /// <summary>Removes a note: the finding shows again in the next report.</summary>
    public Task DeleteServerNoteAsync(string key, CancellationToken cancellationToken) =>
        WriteAsync(conn => ExecAsync(conn, "DELETE FROM server_notes WHERE key = $key;", cancellationToken, ("key", key)), cancellationToken);
}

/// <summary>A saved report as the list of past reports shows it.</summary>
internal sealed record HealthReportInfo(string Id, DateTime CreatedUtc, DateTime FromUtc, DateTime ToUtc, string Trigger, OverallState State,
    string Headline, int High, int Medium, int Low);
