namespace SysLense.Contracts.Payloads;

/// <summary>
/// Per-minute request aggregate for one IIS site. <see cref="Url"/> null (and <see cref="Method"/> empty) is the
/// site-wide total for the minute, with an exact p95; other rows are per method + normalised URL.
/// </summary>
/// <param name="SiteId">IIS site id (see <see cref="IisSitesPayload"/> for names).</param>
/// <param name="Method">HTTP method; empty for the site total.</param>
/// <param name="Url">Normalised URL stem (ids → <c>{id}</c>, no query string); null for the site total; <c>{other}</c> for the folded tail.</param>
/// <param name="MinuteUtc">Start of the minute (log timestamps are UTC).</param>
/// <param name="Count">Requests.</param>
/// <param name="Status2xx">2xx responses.</param>
/// <param name="Status3xx">3xx responses.</param>
/// <param name="Status4xx">4xx responses.</param>
/// <param name="Status5xx">5xx responses.</param>
/// <param name="TimeAvgMs">Average time-taken; null if the log has no <c>time-taken</c> field.</param>
/// <param name="TimeP95Ms">95th percentile time-taken (nearest rank).</param>
/// <param name="TimeMaxMs">Maximum time-taken.</param>
/// <param name="TimeSumMs">Total time-taken (for attribution: which URL consumed the time).</param>
/// <param name="BytesSent">Total <c>sc-bytes</c>; null if the field is not logged.</param>
/// <param name="BytesReceived">Total <c>cs-bytes</c>; null if the field is not logged.</param>
public sealed record IisRequestAggregate(
    int SiteId,
    string Method,
    string? Url,
    DateTime MinuteUtc,
    int Count,
    int Status2xx,
    int Status3xx,
    int Status4xx,
    int Status5xx,
    double? TimeAvgMs,
    double? TimeP95Ms,
    double? TimeMaxMs,
    double? TimeSumMs,
    long? BytesSent,
    long? BytesReceived);

/// <summary>Payload of <see cref="BatchKinds.IisRequests"/>.</summary>
/// <param name="Rows">Aggregates.</param>
public sealed record IisRequestsPayload(IReadOnlyList<IisRequestAggregate> Rows);

/// <summary>A URL and how often it was requested.</summary>
/// <param name="Url">Normalised URL stem.</param>
/// <param name="Count">Requests.</param>
public sealed record IisUrlCount(string Url, int Count);

/// <summary>
/// Per-minute activity of one client on one site (the busiest clients only). Feeds storm (APP-REQ-001) and
/// scanner (SEC-BOT-001) detection.
/// </summary>
/// <param name="SiteId">IIS site id.</param>
/// <param name="Client">Client IP (or forwarded-for IP), or <c>h:</c> + a salted hash when IP hashing is on.</param>
/// <param name="MinuteUtc">Start of the minute.</param>
/// <param name="Count">Requests.</param>
/// <param name="Status4xx">4xx responses.</param>
/// <param name="Status404">404 responses.</param>
/// <param name="Status5xx">5xx responses.</param>
/// <param name="TimeSumMs">Total time-taken; null if not logged.</param>
/// <param name="TimeMaxMs">Maximum time-taken.</param>
/// <param name="BytesSent">Total <c>sc-bytes</c>; null if not logged.</param>
/// <param name="DistinctUrls">Distinct normalised URLs requested.</param>
/// <param name="TopUrls">Up to five most requested URLs.</param>
/// <param name="UserAgent">The client's most frequent user agent (truncated).</param>
public sealed record IisClientAggregate(
    int SiteId,
    string Client,
    DateTime MinuteUtc,
    int Count,
    int Status4xx,
    int Status404,
    int Status5xx,
    double? TimeSumMs,
    double? TimeMaxMs,
    long? BytesSent,
    int DistinctUrls,
    IReadOnlyList<IisUrlCount> TopUrls,
    string? UserAgent);

/// <summary>Payload of <see cref="BatchKinds.IisClients"/>.</summary>
/// <param name="Rows">Aggregates.</param>
public sealed record IisClientsPayload(IReadOnlyList<IisClientAggregate> Rows);

/// <summary>Why a request was kept as a raw sample.</summary>
public static class IisSampleReasons
{
    /// <summary>Among the slowest requests of its site-minute.</summary>
    public const string Slowest = "slowest";

    /// <summary>Server error.</summary>
    public const string ServerError = "5xx";

    /// <summary>Over the slow-request threshold.</summary>
    public const string Slow = "slow";
}

/// <summary>One logged request kept verbatim (after redaction: no query values unless allow-listed, no user name by default).</summary>
/// <param name="TimestampUtc">Log timestamp (UTC).</param>
/// <param name="SiteId">IIS site id.</param>
/// <param name="Method">HTTP method.</param>
/// <param name="UriStem">URL stem as logged (not normalised).</param>
/// <param name="UriQuery">Redacted query string: allow-listed keys only, other values dropped; null if none.</param>
/// <param name="Host">Host header, if logged.</param>
/// <param name="Status">HTTP status.</param>
/// <param name="SubStatus">IIS sub-status.</param>
/// <param name="Win32Status">Win32 status.</param>
/// <param name="TimeTakenMs">Time-taken; null if not logged.</param>
/// <param name="BytesSent">sc-bytes; null if not logged.</param>
/// <param name="BytesReceived">cs-bytes; null if not logged.</param>
/// <param name="Client">Client IP, or a salted hash.</param>
/// <param name="UserName">Authenticated user; null unless explicitly enabled (SPEC §12).</param>
/// <param name="UserAgent">User agent (truncated).</param>
/// <param name="Reasons">Why it was kept (<see cref="IisSampleReasons"/>).</param>
public sealed record IisRequestSample(
    DateTime TimestampUtc,
    int SiteId,
    string Method,
    string UriStem,
    string? UriQuery,
    string? Host,
    int Status,
    int SubStatus,
    int Win32Status,
    int? TimeTakenMs,
    long? BytesSent,
    long? BytesReceived,
    string? Client,
    string? UserName,
    string? UserAgent,
    IReadOnlyList<string> Reasons);

/// <summary>Payload of <see cref="BatchKinds.IisSamples"/>.</summary>
/// <param name="Samples">Samples.</param>
public sealed record IisSamplesPayload(IReadOnlyList<IisRequestSample> Samples);

/// <summary>Logging configuration and tail status of one IIS site.</summary>
/// <param name="SiteId">IIS site id.</param>
/// <param name="Name">Site name.</param>
/// <param name="LogDirectory">Resolved log folder (…\W3SVC{id}); null if logging is off or not to files.</param>
/// <param name="LogFormat">Configured format (W3C, IIS, NCSA, Custom).</param>
/// <param name="LoggingEnabled">False if logging is disabled for the site.</param>
/// <param name="ConfiguredFields">W3C fields enabled in applicationHost.config (e.g. <c>sc-bytes</c>).</param>
/// <param name="ObservedFields">Fields of the most recent <c>#Fields</c> directive read; empty if no log read yet.</param>
/// <param name="MissingUsefulFields">Of <c>time-taken</c>, <c>sc-bytes</c>, <c>cs-bytes</c>, <c>cs-host</c>: those not logged.</param>
/// <param name="CurrentFile">File being tailed.</param>
/// <param name="LastLogWriteUtc">Last write to the site's newest log file.</param>
/// <param name="BytesBehind">Log bytes not yet read (backlog).</param>
/// <param name="LinesParsed">Lines parsed since the agent started.</param>
/// <param name="LinesRejected">Malformed lines since the agent started.</param>
/// <param name="Problem">Why the site is not (fully) collected, if so.</param>
/// <param name="Bindings">The site's bindings (protocol and ip:port:host), from applicationHost.config. Null from agents before Phase T.</param>
/// <param name="RequestFiltering">File extension filtering in effect for the site (server level plus its location section). Null from agents before Phase T.</param>
public sealed record IisSiteInfo(
    int SiteId,
    string Name,
    string? LogDirectory,
    string LogFormat,
    bool LoggingEnabled,
    IReadOnlyList<string> ConfiguredFields,
    IReadOnlyList<string> ObservedFields,
    IReadOnlyList<string> MissingUsefulFields,
    string? CurrentFile,
    DateTime? LastLogWriteUtc,
    long? BytesBehind,
    long LinesParsed,
    long LinesRejected,
    string? Problem,
    IReadOnlyList<IisBinding>? Bindings = null,
    IisRequestFiltering? RequestFiltering = null);

/// <summary>One IIS binding. <paramref name="BindingInformation"/> is <c>ip:port:host</c>; <c>*</c> means all unassigned addresses.</summary>
public sealed record IisBinding(string Protocol, string BindingInformation);

/// <summary>
/// Request filtering by file extension (<c>system.webServer/security/requestFiltering/fileExtensions</c>), as set in
/// applicationHost.config. A site's own web.config can change it further; that file is not read.
/// </summary>
/// <param name="AllowUnlisted">False: only <paramref name="AllowedExtensions"/> are served.</param>
/// <param name="DeniedExtensions">Extensions IIS refuses, lower case with the dot.</param>
/// <param name="AllowedExtensions">Extensions explicitly allowed, lower case with the dot.</param>
public sealed record IisRequestFiltering(bool AllowUnlisted, IReadOnlyList<string> DeniedExtensions, IReadOnlyList<string> AllowedExtensions);

/// <summary>Payload of <see cref="BatchKinds.IisSites"/> (hourly and on change).</summary>
/// <param name="TimestampUtc">When it was taken.</param>
/// <param name="IisInstalled">False if no IIS configuration was found (nothing to collect; not an error).</param>
/// <param name="Sites">Sites.</param>
/// <param name="Problem">A problem affecting all sites (e.g. configuration unreadable), if any.</param>
public sealed record IisSitesPayload(DateTime TimestampUtc, bool IisInstalled, IReadOnlyList<IisSiteInfo> Sites, string? Problem);
