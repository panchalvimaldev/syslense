# Decisions log

Small decisions taken during implementation that the spec leaves open, or where the spec could not be
followed literally. Newest at the bottom of each phase. Format: **D-NNN — title** · phase · rationale.

## Phase 0 — Scaffold

**D-001 — Classic `SysLense.sln` instead of `.slnx`.** Phase 0.
.NET 10 `dotnet new sln` defaults to `.slnx`; SPEC §4 names `SysLense.sln`, so the solution was created with
`--format sln`. Can be migrated later with `dotnet sln migrate` if desired.

**D-002 — Central package management.** Phase 0.
All versions live in `Directory.Packages.props` (with transitive pinning), so licences can be reviewed in one
place and every package is listed once in `THIRD-PARTY-NOTICES.md`. `nuget.config` clears inherited sources and
uses nuget.org only, so builds do not depend on machine-level feeds.

**D-003 — FluentAssertions pinned to `[7.2.2]`.** Phase 0.
SPEC §3 asks for FluentAssertions, but v8+ is under a commercial Xceed licence, which breaks the
MIT/Apache/BSD rule. 7.2.2 is the last Apache-2.0 release; the version is pinned with an exact range so it cannot
float up. If a 7.x fix is ever needed, switch to **AwesomeAssertions** (Apache-2.0 community fork, same API).

**D-004 — xUnit v3 on Microsoft.Testing.Platform.** Phase 0.
xunit.v3 4.x runs on Microsoft.Testing.Platform (MTP). The .NET 10 SDK no longer drives MTP through the legacy
VSTest bridge, so `global.json` opts `dotnet test` into MTP (`"test": { "runner": "Microsoft.Testing.Platform" }`).
`dotnet test` from the repo root runs every test project. `Microsoft.NET.Test.Sdk` and
`xunit.runner.visualstudio` are still referenced so IDE test explorers that use VSTest keep discovering tests.
`Microsoft.Testing.Extensions.TrxReport` (MIT) was added so CI can publish `.trx` results.
Note: with MTP, `dotnet test` filter syntax differs from VSTest (`--filter-class`, `--filter-method`, etc.).

**D-005 — SDK pin.** Phase 0.
`global.json` requires SDK `10.0.100` or a later 10.0 feature band (`rollForward: latestFeature`), no previews.

**D-006 — One TFM (`net10.0`), Agent marked Windows-only by attribute.** Phase 0.
SPEC §3 wants a single `TargetFramework` in `Directory.Build.props`. `net10.0-windows` everywhere would make
Contracts/Core/AI Windows-only for no reason, so all projects target `net10.0` and the Agent (and its tests) carry
an assembly-level `[SupportedOSPlatform("windows")]`. CA1416 is set to `error`, so Windows-only APIs
(PerformanceCounter, EventLog, Task Scheduler) cannot leak into the pure libraries.

**D-007 — Analyzer strictness.** Phase 0.
`AnalysisMode=Recommended`, `EnforceCodeStyleInBuild=true`, and warnings as errors. Culture-sensitivity rules
(CA1304/1305/1307/1309/1310) are raised to warnings (and so errors) on purpose: non-English Windows is a supported
target (AGENTS.md). XML docs are required on public API of the libraries (Contracts, Core, AI) but not on the two
hosts or on tests. Tests suppress CA1707 (underscored test names), CA1515 and CA2007.

**D-008 — Executable names `syslense-agent` / `syslense-server`.** Phase 0.
Set as `AssemblyName` so the built exes match the CLI names in SPEC §13. Root namespaces stay `SysLense.Agent` /
`SysLense.Server`.

**D-009 — Phase 0 placeholders.** Phase 0.
The Agent is a Worker Service registered with `AddWindowsService` that runs a no-op `AgentHeartbeat` (replaced by
the collector scheduler in Phase 1). The Server is a minimal ASP.NET Core app with only `GET /healthz`, bound to
`http://localhost:5080` (loopback only). The HTTPS endpoint on 7443 (SPEC §13) and the Blazor UI come in Phase 2.

**D-010 — Agent runtime footprint settings.** Phase 0.
The Agent uses workstation, non-concurrent GC to keep its memory and thread count low (the < 100 MB RAM target,
SPEC §5.7). To be checked against real measurements in Phase 1 and the Phase 11 soak.

**D-011 — Shared fixtures folder.** Phase 0.
`tests/fixtures/` is shared by all test projects and copied to `<test output>/fixtures/` by
`tests/Directory.Build.props`. Fixtures are byte-exact (`-text` in `.gitattributes`, editorconfig rules unset), so
line endings and encodings in IIS logs and the like are tested exactly as captured. Anonymisation rules are in
`tests/fixtures/README.md`.

**D-012 — Architecture tests.** Phase 0.
`SysLense.Core.Tests/ArchitectureTests` and `SysLense.AI.Tests/ArchitectureTests` check that Core, AI and
Contracts never reference ASP.NET Core, the hosts, or system-access libraries (SqlClient, PerformanceCounter,
EventLog). This enforces "analysis logic lives in Core/AI; hosts stay thin" from AGENTS.md.

**D-013 — CI.** Phase 0.
GitHub Actions on `windows-latest`: restore, Release build, test with TRX upload. The .NET CLI telemetry opt-out
is set in the workflow. No SQL Server integration tests yet; the CI-secret test instance (SPEC §3) is wired in
during Phase 4.

## Phase 1 — Agent: perf counters, storage, pull API

**D-014 — PDH with English counter names instead of `System.Diagnostics.PerformanceCounter`.** Phase 1.
SPEC §3 lists `System.Diagnostics.PerformanceCounter`. On non-English Windows that class needs localized
category and counter names, which AGENTS.md says must not break us. The Agent therefore calls `pdh.dll` directly
with `PdhAddEnglishCounterW`, which takes English paths on any display language, and reads wildcard instances with
`PdhGetFormattedCounterArrayW`. This needs no package, is lighter, and lets one query sample all counters at once.
A counter that cannot be added (for example, no page file) is reported as `Degraded` in health, not as a failure.

**D-015 — CPU from `Processor Information(*)`.** Phase 1.
`Processor Information` covers machines with more than 64 logical processors (processor groups), which
`Processor` does not. `_Total` becomes `cpu.total.pct`. The "per-core summary" (SPEC §5.1) is the busiest logical
processor at each sample, stored as `cpu.core.max.pct`. Per-group totals such as `0,_Total` are ignored.

**D-016 — Network totals from interface statistics, not counters.** Phase 1.
`NetworkInterface.GetIPStatistics()` gives the 64-bit cumulative byte counters from `GetIfEntry2`, so per-minute
totals are exact, as SPEC §5.1 asks.
- If a counter goes backwards, it is treated as a reset and the new value is counted as the delta.
- A 32-bit wrap is recognised only when the previous value was in the upper half of the 32-bit range and the
  implied throughput is at most 100 Gbit/s.
- Loopback and tunnel adapters are excluded. Adapters that are not Up are skipped.
- Each minute stores the rate (avg/min/max over the 5 s intervals) and `sum`, the exact bytes.

**D-017 — The pure collection logic lives in the Agent, not in Core.** Phase 1.
Minute aggregation, cumulative deltas, process CPU, app-pool parsing and back-off are pure and unit-tested, but
they live in `SysLense.Agent/Collection`, not `SysLense.Core`. Core will hold the analysis engine (rules,
correlation, sizing), and the Agent must not carry it (footprint). None of this code analyses anything; it only
shapes raw samples. The Windows-specific code is confined to `SysLense.Agent/Windows`.

**D-018 — The pull API is hosted in the Agent with Kestrel (slim builder).** Phase 1.
The Agent uses `WebApplication.CreateSlimBuilder` plus `AddWindowsService`. Measured in Development mode on this
machine over 75 s: 0.34% average CPU (startup included), 70 MB working set and 23 MB private bytes, within the
SPEC §5.7 targets.
- If there is no usable certificate, or `Api:Enabled=false`, Kestrel is replaced by a no-op server. The collectors
  keep running and the reason is logged.
- The defaults are TLS 1.2/1.3 only, at most 32 connections, a 1 KB request body limit and no `Server` header.

**D-019 — API authentication.** Phase 1.
- The key is sent in the `X-Api-Key` header. The Agent stores only its SHA-256 (hex) and compares in constant
  time.
- With no key configured, every request is refused (fail closed).
- The key is 256 random bits, base64url-encoded. Since Phase 5.1 it is never printed (D-076).
- (Removed in Phase 5.1, D-078.) Optional mTLS used a thumbprint allow-list. Kestrel required the client
  certificate during the handshake, and the middleware checked it again.
- Rate limiting is a fixed window per remote IP (default 120/min).
- Every request after rate limiting is audited to the `pull_audit` table, including 401/403 responses.
- Because the stored value is a hash, it is not a secret that needs DPAPI. DPAPI will be used on the Server side
  for the plaintext key (Phase 2).

**D-020 — TLS certificate.** Phase 1.
`install` creates a self-signed ECDSA P-256 certificate:
- Subject alternative names: machine name, FQDN and localhost.
- Extended key usage: serverAuth. Valid for 5 years.
- Stored in `LocalMachine\My` with a non-exportable machine key. Only its thumbprint goes into the config file.

Development mode (`Api:AllowEphemeralCertificate`) creates an in-memory certificate instead. It is re-imported from
PKCS#12, because SChannel cannot use ephemeral CNG keys.

**D-021 — Default API port 7444.** Phase 1.
The spec does not set an Agent port. The Server UI uses 7443 (SPEC §13), so the Agent defaults to 7444 and
`--port` can change it.

**D-022 — Service account and identity.** Phase 1.
- The service key is `SysLenseAgent` and the display name is "SysLense Agent". The Phase 0 placeholder name, which
  contained a space, was changed before anything shipped.
- The service runs as LocalSystem for now: it needs to read counters, all processes and (later) event logs.
  Moving to a virtual account (`NT SERVICE\SysLenseAgent`) with Performance Monitor Users / Event Log Readers is
  a Phase 11 hardening item.

**D-023 — Firewall rule.** Phase 1. *Superseded by D-077 (Phase 5.1): no firewall rule; the API is loopback-only.*
- `netsh` is run without a shell. The rule name `SysLense-Agent-API` contains no spaces.
- The `--server-subnet` value is strictly validated. `/0`, IPv4 shorthand, scope ids and any extra tokens are
  rejected, so they cannot reach the netsh command line.
- The rule uses `profile=any`, because cloud VMs often sit on the "Public" profile. Access is limited by
  `remoteip=<subnet>` and `program=<exe>` instead.

**D-024 — Storage layout.** Phase 1.
- One table, `batches(id AUTOINCREMENT, kind, created_utc, payload JSON text)`. The `id` is the cursor;
  AUTOINCREMENT guarantees ids are never reused after pruning.
- WAL mode, `synchronous=NORMAL`, `auto_vacuum=INCREMENTAL`. Writes are serialized in-process.
- Every 10 minutes, pruning deletes by age, then by size cap (oldest first), then runs
  `incremental_vacuum` and a WAL checkpoint.
- The size cap counts used pages, not free pages.
- Payloads are stored uncompressed: about 15 MB/day, so 14 days of perf data is well under the 2 GB cap. The API
  gzips responses.

**D-025 — The machine config file is reloaded on change.** Phase 1.
`%ProgramData%\SysLense\agent.json` is loaded after the appsettings files, so environment variables and the
command line still override it. It uses `reloadOnChange`, so `api-key` rotation takes effect without a restart.
Settings that need a restart (port, certificate) are documented in `docs/AGENT.md`.

**D-026 — Windows 11 reports "Windows 10" in the registry ProductName.** Phase 1.
`HostSnapshotPayload` keeps the raw `ProductName` and also carries `OsBuild` / `OsUpdateRevision`. Server versions
(2016 = 14393, 2019 = 17763, 2022 = 20348, 2025 = 26100) report correctly, but the SYS-OS-001 end-of-support rule
(Phase 7) must key on the build number, not the product name.

**D-027 — The ServerSizer logic was not available to port.** Phase 1.
SPEC §14 says "port proven logic from the ServerSizer spec", but that spec and its code are not in this repo.
Aggregation, network deltas and resets, and process CPU were implemented from SPEC §5.1 and covered by tests. If
the ServerSizer code turns up, compare it with `SysLense.Agent/Collection`.

**D-028 — Single-file publish profile.** Phase 1.
`Properties/PublishProfiles/win-x64.pubxml` produces one self-contained `syslense-agent.exe` (about 52 MB, native
SQLite bundled) plus `appsettings.json` in `artifacts/agent/win-x64/`. Trimming is not enabled yet, because
ASP.NET Core and Microsoft.Data.Sqlite trimming needs validation. That is left to Phase 11.

**D-029 — SQLite is public domain.** Phase 1.
The native SQLite engine bundled by SQLitePCLRaw is in the public domain, which falls outside the literal
MIT/Apache/BSD list. Public domain places no conditions at all, so it is at least as permissive as those
licences, and SQLite is the engine behind `Microsoft.Data.Sqlite`, which SPEC §3 names explicitly. It is recorded
in THIRD-PARTY-NOTICES.md. The SQLitePCLRaw wrappers are Apache-2.0.

**D-030 — DuckDB layout and access.** Phase 2.
- **One file per installation.** It lives at `<data>\syslense.duckdb`, using DuckDB.NET 1.5.6.1 (MIT).
- **Connections.** One root connection stays open for the life of the process and keeps the database instance
  alive. Each operation opens its own connection to the same file, which DuckDB.NET shares in-process.
  `Duplicate()` was the first plan, but it only works for in-memory databases.
- **Writes.** Writes are serialised by a semaphore, because DuckDB has a single writer.
- **Ingest.** Each pulled page is one transaction: appenders for the rows, then the cursor update. A test confirms
  that appender rows roll back with the transaction.
- **Schema.** A `schema_info` table holds the schema version for future migrations.
- **Metrics table.** It is long-format (agent, metric, instance, minute, avg, min, max, samples, sum), so new
  metrics need no schema change. A null instance is stored as `''`.
- **One process only.** DuckDB allows one writing process. The CLI therefore never opens the database; it only
  edits `server.json`.

**D-031 — Agents are configured in `<data>\server.json`.** Phase 2. *Superseded by D-076 (Phase 5.1): the App
finds the local Agent by itself; `server.json` is optional and only holds the user's own settings.*
- The CLI manages the file; it is not stored in the database. It is a configuration source added after the
  appsettings files, with `reloadOnChange`.
- That makes agent changes work while the server runs. It also follows the same pattern as the agent's
  `agent.json` (D-025), and keeps configuration editable even when the server is stopped or the database is
  locked.
- Collected data is keyed by a generated agent id (a GUID), not by name, so renaming an agent keeps its history.
- Removing an agent keeps its data until retention removes it.
- SPEC §11 Settings → agents (in the UI) comes with UI authentication, see D-034.

**D-032 — API keys are DPAPI-protected and never passed as arguments.** Phase 2. *Partly superseded by D-076 (Phase 5.1): the key is no longer typed in; the Agent stores the DPAPI copy itself. Storage scope and entropy are unchanged.*
- **Storage.** Keys are stored with `ProtectedData` (scope LocalMachine, entropy `SysLense.Server.Secrets.v1`).
  Any process on the machine that can read the file can decrypt them. Two things protect the file:
  - The default data folder is created with an Administrators + SYSTEM ACL when the server is first run elevated.
  - LocalMachine scope means the service account and an elevated admin CLI can both decrypt.
- **Input.** `agent add` and `agent set-key` read the key from redirected standard input, or from a no-echo
  prompt. Any `--api-key` or `--key` argument is refused, because command lines end up in shell history and process
  lists.
- **Other machines.** A copied `server.json` cannot be decrypted on another machine. The pull then fails with "set
  it again with agent set-key".

**D-033 — Pull semantics.** Phase 2.
- **Order.** Health first, then pages from the stored cursor. Items at or below the cursor are skipped, so a retry
  after a lost response never duplicates rows.
- **Gaps.** A gap is recorded when the agent's oldest available cursor is above cursor + 1, meaning data was pruned
  before it was pulled. On the very first pull this is recorded as an "initial backfill" event instead.
- **Agent reset.** When the agent's latest cursor is below the stored cursor, the agent buffer was recreated
  (reinstall or purge). The cursor resets to 0 and an `agent_reset` event is recorded.
- **Connection states.** Online means a success within 2.5 intervals; stale means within 10; offline is anything
  older. Unreachable means the last attempt failed after the last success.
- **Retries.** Back-off is interval × 2^(n−1), capped at 15 min, but never below the interval itself.

**D-034 — The UI is loopback-only until it has authentication.** Phase 2.
- **Why.** SPEC §12 requires authenticated access to collected data, and Phase 2 has no user model. Binding to a
  non-loopback address is therefore a configuration error unless `SysLense:Ui:AllowRemote=true` is set.
- **Using AllowRemote.** It is meant only behind the customer's own access control, such as a reverse proxy with
  authentication. It also needs `AllowedHosts` to include the host name used.
- **Further protection:**
  - `AllowedHosts` defaults to `localhost;127.0.0.1;[::1]`, which defeats DNS rebinding.
  - Strict CSP (`default-src 'self'`, `frame-ancestors 'none'`). Blazor's own frame-ancestors header is disabled
    to avoid a second CSP header.
  - HSTS outside Development.
- **UI certificate.** If `Ui:CertificateThumbprint` is not set, a self-signed ECDSA certificate (`localhost`,
  machine name, 127.0.0.1, ::1; 2 years) is generated and stored as a DPAPI-protected PFX. Browsers warn about it
  until it is trusted or replaced. It is renewed automatically within 14 days of expiry.
- **Later.** UI authentication (Windows auth is the likely default) is planned for Phase 11 hardening, or earlier if
  remote access is needed.

**D-035 — Custom SVG charts, no chart library.** Phase 2.
- **Rendering.** Charts are server-rendered SVG in Blazor components. Plots use a 1000-unit-wide viewBox with
  `preserveAspectRatio="none"` and non-scaling strokes. Axis labels are HTML positioned in percent.
- **Interaction.** Drag-to-zoom and hover go through one ~80-line local ES module (`wwwroot/js/timeline.js`) that
  calls back into .NET.
- **Why not a library.** A chart library would mean JS licence review, a bigger attack surface, and a CDN
  temptation. Our needs are small: lines, bands, gaps and crosshairs.
- **Data volume.** Series are bucketed in DuckDB to at most 480 points per chart (`BucketPolicy`, 1 min to 1 day).
  Each bucket is the average of minute averages, the minimum of minima and the maximum of maxima, so peaks survive
  zooming out.
- **Time zones.** Times are shown in the agent's time zone by default (from its health / host snapshot), with a UTC
  toggle. Ticks align to round local times, including half-hour offsets and DST.

**D-036 — What the Phase 2 lanes show.** Phase 2.
- **CPU:** total, plus the busiest core.
- **Memory:** used = (RAM − available) as % of RAM, and committed bytes as % of RAM. Commit can exceed 100%, which
  signals page-file pressure. If no host snapshot exists yet, the Overview shows free GB.
- **Disk latency:** `_Total` read and write (ms).
- **Network:** in and out summed across adapters, in decimal Mbps (bytes × 8 / 10⁶).
- **Not yet:** PLE, requests/sec and p95 time-taken (SPEC §11) need the IIS and SQL collectors (Phases 3–4). Event
  markers come in Phase 6.

**D-037 — Network adapters: filter layers excluded; virtual adapters may still overlap.** Phase 2 (agent fix).
- **The bug.** `NetworkInterface.GetAllNetworkInterfaces()` also lists NDIS filter layers (for example
  "Wi-Fi-QoS Packet Scheduler-0000"), each carrying the same bytes as the adapter underneath. Live testing showed
  totals about 6× too high.
- **The fix.** The agent reads `GetIfTable2` and skips interfaces with the `FilterInterface` flag.
- **Known overlap.** VPN adapters (and Hyper-V `vEthernet` over a physical NIC) can still carry the same traffic
  twice. This is left as is, because which adapter is "real" depends on the setup.
- **Later.** A per-adapter view, and a hardware-only total using the `HardwareInterface` flag, are candidates for
  the Sizing module (Phase 8), where monthly transfer must be exact.

**D-038 — Parquet archiving is deferred.** Phase 2. *Superseded by D-079 (Phase 5.1): long-term history is out of v1 scope; there is no Parquet archiving.*
- SPEC §6 says older data is "compacted to Parquet monthly".
- At the Phase 1 data rate (about 2–4 MB of metrics per server per month in DuckDB's columnar format), 13 months
  of tables is small. Parquet export adds file management without a present benefit.
- Retention deletes expired rows and checkpoints instead. Parquet archiving can be added with the reports in
  Phase 8, or with hardening in Phase 11, once real database sizes are known from the soak test.

**D-039 — There is no Server service installer yet.** Phase 2.
- The Server already runs as a Windows service (`AddWindowsService`, service name `SysLenseServer`).
- Installing it (service, URL, certificate, data ACL) belongs with the installers in Phase 11. Until then:
  - run `syslense-server` interactively, or
  - register it with `sc.exe create SysLenseServer binPath= "...\syslense-server.exe"`.
- See `docs/SERVER.md`.

**D-040 — The SysLense.Server.Tests project.** Phase 2.
- **Scope.** The project is Windows-only: DPAPI, and the real Agent API for end-to-end tests. It references both the
  Server and the Agent. The Agent grants it `InternalsVisibleTo`.
- **appsettings.json.** Both referenced apps publish an `appsettings.json` into the test folder. An after-build
  target copies the Server's copy last, to keep tests deterministic, and the test agent uses its own content root.
- **Analyzer.** CA1849 (sync I/O in async methods) is suppressed for test arrange/assert code only.

**D-041 — The health score and findings on the Overview are deferred.** Phase 2.
SPEC §11 lists a "health score" and "open findings by severity" on the Overview. Both depend on the rule engine
(Phase 7). The Phase 2 Overview shows connection state and warnings from `AgentStateEvaluator` instead.

**D-042 — IIS parsing and aggregation run in the Agent, not in Core.** Phase 3.
- AGENTS.md puts analysis logic in Core and AI. Parsing W3C lines and summing them per minute is collection, not
  analysis.
- Doing it in the Agent keeps the wire volume and the server's DuckDB small: about 1 row per URL per minute
  instead of one per request. It also means raw query strings and user names never leave the server they were
  logged on.
- The code is pure and unit-tested (`SysLense.Agent/Iis`). The Agent does not reference Core, to stay small.
  Anything both sides need, such as the W3C field ↔ flag table, lives in Contracts.

**D-043 — Tail positions are committed with the data.** Phase 3.
- Each collector run writes its batches and every site's tail state in one SQLite transaction
  (`IBatchStore.CommitAsync`, `collector_state` table).
- A minute is emitted only once it is complete: when a later minute has been read, or `FlushDelaySeconds` (120)
  after it ended.
- The saved offset is the first line of the earliest still-open minute. After a crash, those lines are read again
  and the minute is emitted once.
- A clean shutdown emits open minutes and saves the read position. A minute can then arrive in two parts, and the
  Server merges them by summing counts. Rows are not deduplicated, because each part holds different requests.

**D-044 — How the Server merges IIS minutes.** Phase 3.
- **Counts, sums and bytes** are added.
- **p95** of a merged minute, or of all sites together, is the maximum of the parts. This is conservative: an exact
  merge would need the raw distribution.
- **On the timeline**, a bucket's p95 is the request-weighted mean of the minute p95s, with the band showing the
  minute minimum and maximum.
- **Minutes without rows** inside a bucket count as zero requests (IIS logs every request). Buckets with no rows at
  all are gaps.

**D-045 — The client is taken from X-Forwarded-For when it is logged.** Phase 3.
- When a site logs `X-Forwarded-For` (or `CF-Connecting-IP`) as a custom field, the first address in it is the
  client. Otherwise `c-ip` is.
- Behind a load balancer or reverse proxy, `c-ip` is the proxy, which would make per-client analysis (storms,
  scanners) meaningless.
- A spoofed header can only misattribute that client's own requests.

**D-046 — IIS redaction defaults.** Phase 3.
- Query strings keep only allow-listed keys, and the list is empty by default. Query strings often carry tokens and
  personal data.
- `cs-username` is dropped unless `IncludeUserNames` is set.
- E-mail addresses in URL paths become `{email}`, in aggregates and in samples. Other ids stay in sample URLs,
  because they are the evidence for a slow request.
- Client IPs are kept by default, because SEC-BOT-001 and APP-REQ-001 need them. `HashClientIps` replaces them with
  `h:` + 12 hex characters of an HMAC-SHA256 with a random per-install salt, kept in `collector_state`. Hashes are
  stable for one agent but cannot be matched across installs or reversed by lookup.
- On the Server, samples and client rows follow the 30-day raw-sample retention, not the 13-month metric
  retention.

**D-047 — Unsupported IIS logging setups are reported, not collected.** Phase 3.
- These setups are not collected:
  - server-wide central logging (`centralLogFileMode` CentralW3C or CentralBinary);
  - non-W3C formats (IIS, NCSA, custom);
  - ETW-only targets;
  - disabled logging.
- Each appears in the sites snapshot and on the Requests page with the reason and what to change.
- Central W3C logging can be added later if a customer needs it. It adds `s-sitename` to every line and puts all
  sites in one file.

**D-048 — The IIS-CFG-001 fix is shown now; the rule finding comes in Phase 7.** Phase 3.
- SPEC §5.2 asks the collector to "raise a finding with the exact fix". Findings, with status, evidence and
  verification, belong to the rule engine in Phase 7.
- Phase 3 detects the missing fields: configured fields from applicationHost.config, and observed fields from the
  logs' `#Fields`. The latter wins, because it is what IIS actually writes.
- The advice and exact `appcmd` script come from pure Core code (`IisLoggingAdvice`) and are shown on the Requests
  page and the Overview. Phase 7 wraps the same advice in a finding.

**D-049 — Client aggregates are the evidence model for storms and scanners.** Phase 3.
- Per-client, per-minute rows (top URLs, 404s, distinct URLs, time, bytes, user agent) let Phase 7 detect
  APP-REQ-001 (one client and one URL called hundreds of times in a few minutes) and SEC-BOT-001 (many distinct
  404s) on the Server. No raw request needs to be stored.
- Top URLs per client are capped at 5 per minute. Merged counts over a window are therefore lower bounds, which the
  UI says.

**D-050 — The acceptance-scenario IIS fixture is deferred to Phase 7.** Phase 3.
- SPEC §15 describes about 978 calls from one client in 15 minutes. The Phase 3 fixtures are small, hand-checked
  logs that cover every parsing edge case.
- Phase 7, which implements the rules that must fire on it, will generate the full acceptance log with a seeded
  generator, using the same anonymised IP ranges.

**D-051 — The Requests page shows req/s on the timeline, with adaptive units elsewhere.** Phase 3.
- The timeline lane uses req/s, as SPEC §11 says.
- Totals on the Requests page use `Units.Rate`, which switches to req/min or req/h at low traffic, so a quiet site
  does not read as "0 req/s".

## Phase 4 — SQL collector

**D-052 — SqlClient uses managed networking only; the native SNI DLL is not shipped.** Phase 4 (user decision).
- `Microsoft.Data.SqlClient.SNI.runtime` is under a proprietary Microsoft licence, which AGENTS.md does not allow.
  It is referenced with `ExcludeAssets="all"`. `Switch.Microsoft.Data.SqlClient.UseManagedNetworkingOnWindows` is
  set in the runtime configuration, and again in code.
- Managed networking supports TCP and named pipes only. Shared memory (`lpc:`) and `(localdb)\…` names are refused
  by validation, with the alternative given.
- Discovery picks TCP (configured static port, else the current dynamic port, so SQL Browser is not needed), then
  named pipes. An instance with only shared memory enabled is reported with how to enable TCP/IP or Named Pipes;
  it never crashes anything.
- Managed networking mis-parses `np:\\.\pipe\…`: it reports a LocalDB runtime error (error 50). The bare pipe path
  connects. `SqlTarget.DataSource` therefore drops the `np:` prefix; both forms are accepted in configuration.

**D-053 — The agent logs in as its service SID by default.** Phase 4.
- `install` runs `sc sidtype SysLenseAgent unrestricted`, so the LocalSystem service carries
  `NT SERVICE\SysLenseAgent` in its token. SQL Server can then grant read access to that SID instead of to the
  machine account, which every LocalSystem service shares.
- SQL authentication is supported for remote or non-domain servers. The password is read from standard input
  (`--password-stdin`, never an argument) and stored DPAPI-protected (LocalMachine, with entropy) in `agent.json`.

**D-054 — The login script is printed, never run.** Phase 4.
- The original plan had a `sql-setup --run` option. It is dropped: AGENTS.md says the tool never executes
  scripts against monitored systems.
- `sql-setup` prints the T-SQL; an administrator reviews and runs it. The script grants only read permissions,
  and a test asserts it contains no ALTER, CONTROL, INSERT, UPDATE or DELETE grant.

**D-055 — The plan cache is always collected; Query Store is added where it is on.** Phase 4 (deviation from
SPEC §5.3's "else").
- Query Store is per database; the plan cache is per instance. The plan cache cannot be attributed cheaply to
  "databases without Query Store", because ad-hoc text has no database id and plan attributes are expensive.
- So the plan cache delta is taken hourly for the whole instance: the 5,000 entries with the most CPU, grouped by
  query hash, keeping the union of the top 50 by CPU, duration, reads and executions. Query Store is pulled hourly
  for each database where it is on, for completed intervals only, with a persisted watermark.
- The two sources are stored and shown separately, because they overlap.
- Plan cache rules: entries evicted between two snapshots lose their interval; entries cached after the previous
  snapshot count fully; a recompiled entry (same key, new creation time) counts as new.

**D-056 — Server-local times are converted where they are read.** Phase 4.
- DMV and msdb times are server local time. For local instances, the agent converts them with Windows time zone
  rules, which are correct across DST changes. For remote instances it uses the server's current UTC offset, so
  rows from before a DST change can be off by one hour.
- `backupset` rows use their own `time_zone` column (15-minute units) when it is known.

**D-057 — Queries never wait on the workload.** Phase 4.
- Every batch starts with `SET LOCK_TIMEOUT 5000; SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; SET
  DEADLOCK_PRIORITY LOW`. Connections use `ApplicationIntent=ReadOnly` and a pool of at most 4.
- A database that fails during per-database collection (offline, no user, lock timeout) is skipped for the day.
  The others continue, and the collector reports itself degraded.
- Statement text from requests, the plan cache and Query Store is redacted in the agent with a T-SQL tokenizer:
  literals become placeholders and comments are removed. SQL Agent step commands and job messages have passwords
  masked.

**D-058 — The error log is read from the ERRORLOG file, for local instances only.** Phase 4.
- `xp_readerrorlog` needs securityadmin, which is far more than read-only. The agent (LocalSystem) instead reads
  the path SQL Server reports (`SERVERPROPERTY('ErrorLogFileName')`) incrementally: UTF-16, sharing the file, and
  finishing `ERRORLOG.1` after a cycle. The first read keeps 24 hours.
- Remote instances have no error log in SysLense.
- Failed logins keep only the reason, without the user name or client address. A deadlock graph (trace flag 1222)
  becomes one entry, without its statements.

**D-059 — Extended Events are deferred.** Phase 4.
- SPEC §5.3 makes an XE session for deadlocks and long queries optional, and it may only be created with consent,
  through a documented script.
- Phase 4 relies on the error log (1205, and trace flag 1222 output), blocking samples and counters. The XE script
  and reader can follow when a rule needs them.

**D-060 — Off-peak work uses the agent machine's local time and resumes per database.** Phase 4.
- The default off-peak window is 01:00–05:00 and may wrap past midnight; start = end means always.
- Index usage runs once a day. Fragmentation runs on `FragmentationDay`: LIMITED mode for indexes of at least
  1,000 pages. Heaps of at least 128 pages are scanned for forwarded records: DETAILED up to 131,072 pages
  (1 GB), else SAMPLED.
- Progress (`day|complete|db…`) is committed with each database's batch, so a restart does not repeat work.

**D-061 — SQL integration tests use the developer's LocalDB.** Phase 4.
- The tests find `MSSQLLocalDB` through `sqllocaldb info` and connect by its pipe; `SYSLENSE_TEST_SQL` can name
  another instance. They create a uniquely named scratch database (tables, indexes, heap with forwarded records,
  Query Store on), run every reader query and collector against it, then drop it.
- They run as the current user; no login is created on the developer's instance. The low-privilege paths (missing
  permissions, unreachable instances) are covered by unit tests with a fake reader.
- LocalDB has no performance counters. The collector reports that as degraded and takes memory totals from
  `sys.dm_os_sys_info`; the tests check counters only when present.

**D-062 — SQL data on the Server: events in tables, snapshots as JSON.** Phase 4.
- Waits, request samples, queries, job runs, backups and error log entries are tables. Status, memory,
  configuration, jobs, indexes and fragmentation are stored whole in `sql_snapshots`, like `iis_sites`, and read
  back as their contract types.
- Retention: request samples and status/memory snapshots follow `RawSamplesDays` (30). Top queries follow the new
  `QueryStatsDays` (90), because they are large. Everything else follows `MetricsDays`.
- SQL counters are stored in `metrics`, with the SQL instance name as the instance, so the timeline code is reused.

**D-063 — SQL-CFG-001 and the cross-database index comparison are shown now; findings come in Phase 7.** Phase 4.
- As with IIS-CFG-001 (D-048), the Query Store advice and its script come from pure Core code (`QueryStoreAdvice`)
  and are shown on the SQL Server page and the Overview.
- `IndexComparison` matches indexes across databases by definition: type, uniqueness, keys in order, included
  columns as a set, and filter. Names often differ between tenant clones (e.g. `Temp_Test1`). Databases
  without the table do not count as missing the index.
- SQL-IDX-001/002 in Phase 7 build on this.
- Auto-discovered instances are monitored too: `AutoDiscover`, on by default. The `Configured` flag in the status
  only says where an instance came from.
## Phase 5 — Event log, application logs, scheduled tasks

**D-064 — A log file is identified by its first line, not its name.** Phase 5.
- Each file of a source keeps its own position. The position is stored with the file's name and a SHA-256 hash of
  its first line.
- After rename-rolling (`app.log` → `app.log.1`), the renamed file still matches by hash and keeps its position;
  the new `app.log` starts at 0. Nothing is read twice.
- A different file with the same first line (a fixed header) is not taken for a rename if it is shorter than the
  saved position.
- A file the writer holds exclusively keeps its saved position and is retried next pass.

**D-065 — The last entry of a file waits until the file has been quiet for one pass.** Phase 5.
- A stack trace may still be being written when the agent reads. The last entry is emitted once a pass finds the
  file unchanged (one interval later, 30 s by default), so entries are never split.
- Lines after `MaxLinesPerEntry` are dropped without being counted as rejected.

**D-066 — Only generic log presets are built in; application-specific formats are configuration.** Phase 5
(user correction; AGENTS.md hard rule, SPEC §5.5). Supersedes an earlier draft that shipped a preset for one
in-house tool.
- Presets: `Generic`, `Serilog`, `NLog`, `Log4Net` (default layouts), `Clef` and `JsonLines`. None carries event
  or job rules: what counts as an event is specific to each application.
- Everything else (patterns, jobs, events) comes from the user, through `agent.json`, `applog-add`, or the log
  source wizard.
- `docs/examples/` holds illustrative configs for made-up tools. Tests check them against fixtures so they stay
  correct, but nothing loads them by default.
- Product code, presets, prompts and UI name no customer, application, database, job or tool. Fixture names are
  made up and appear only in tests.

**D-067 — Task Scheduler's COM interfaces are declared with getters only.** Phase 5.
- The agent declares its own `[ComImport]` interfaces. Methods that change tasks are either left out (those after the
  last getter used) or kept only as parameterless `Reserved…` placeholders that hold their vtable slot (Run,
  put_Enabled, CreateFolder, DeleteFolder…). Changing a task would take new interop code, not a wrong call.
- Task XML is parsed for actions and triggers. Passwords in arguments are masked, and actions are cut to 500
  characters.

**D-068 — Task runs are inferred from successive checks.** Phase 5.
- Task Scheduler's API gives only the last run time and result. A run is recorded when the last run time changes
  or a task stops running.
- The end is accurate to the check interval (60 s). A run that starts and ends between two checks has no end time.
  The Operational event log would be exact, but it is often disabled and is verbose.
- Runs before the first check are not reported; the task list carries the last run.

**D-069 — Events are classified by provider and event id only.** Phase 5.
- Message text is localised, so classification never depends on it and works on non-English Windows.
- Only Critical, Error and Warning events are read, plus a short list of notable informational ones (startup,
  shutdown, app pool recycles, installs).
- Positions are `EventRecordID` per channel. A cleared log (the newest id goes backwards) restarts from the backfill
  window.

**D-070 — Application logs: notable entries are stored, everything is counted.** Phase 5.
- Entries at `MinLevel` (Warning) and above, and entries matched by an event rule, are sent. All entries are
  counted per source and minute, with a per-minute cap and a `Dropped` count, so a flood cannot fill the buffer.
- A minute may arrive in parts (passes are 30 s apart); the server sums the rows.
- On the server, entries tagged by an event rule (job history) and the counts follow `MetricsDays`; other entries
  follow `RawSamplesDays`, like IIS samples.
- E-mail addresses are masked by default in log and event text (`MaskEmails`); credentials are always masked.

**D-071 — JSON-lines presets (CLEF and generic JSON lines) ship too.** Phase 5 (addition).
- JSON-lines support had to be built for §5.5 anyway. CLEF is the most common JSON log format on .NET servers, so
  a preset costs nothing: message templates are rendered and `@x` exceptions kept. `JsonLines` recognises common
  property names of other JSON loggers; `Fields` maps the rest.

**D-072 — The Agent references Core for log parsing and redaction.** Phase 5.
- The log source wizard on the Server must parse a sample exactly as the agent will. The parser (`AppLogFormat`,
  `AppLogValues`, `AppLogJobs`) and `TextRedactor` therefore moved to `SysLense.Core` (pure, no I/O), and the
  Agent references Core. One implementation means the wizard cannot drift from the agent.
- Core stays free of Agent, Server, ASP.NET, SqlClient and EventLog references (ArchitectureTests). The agent's
  footprint is unchanged: Core adds no packages.

**D-073 — The log source wizard generates configuration; it never pushes it.** *(Changed by D-086: the App now saves sources into agent.json.)* Phase 5 (user decision:
"Generate config").
- The wizard runs on the Server, tests the definition live against pasted lines, and outputs JSON plus the
  `syslense-agent applog-add --file source.json` command.
- The agent's pull API stays read-only: no endpoint changes agent configuration. `applog-add` runs on the
  monitored server in an elevated prompt, validates the definition as the service does, and replaces a source
  with the same name. `applog-remove` deletes one.
- Pasted samples are kept in the page's memory only and redacted in the preview.

**D-074 — Job runs are sent as `<job>:<phase>` events and paired on the Server.** Phase 5 (SPEC §5.5 job
extraction).
- A job's `Start`, `End` and `Failed` patterns become event rules named `job:start`, `job:end` and `job:failed`,
  tried before other event rules. The agent stays stateless about runs, and the entries reuse the existing
  `applog.entries` contract and its retention (job history follows `MetricsDays`, D-070).
- `AppLogJobs.Runs` (Core) pairs them per source, job and instance (the `job` named group). An end without a start
  starts at end − logged duration. A second start before an end closes the first run as "no end logged". Open
  runs are "running".
- The Events & logs page looks back one day before the window, so long runs that started earlier still pair.
- `:` is therefore not allowed in event rule names, and job names are limited to letters, digits, `_`, `-` and
  `.`.

**D-075 — The SPEC §15 reference scenario fixtures come with the rule engine.** Phase 5 (deviation, recorded).
- SPEC §15 puts acceptance fixtures in `tests/fixtures/reference-scenario/`, and they are only exercised by the
  Phase 7 rules. Until then, unit fixtures stay in per-collector folders (`iis/`, `sql/`, `customlogs/`, …).
- They already follow the §15 rules: made-up names (TenantA/B/C, SampleApp, ExampleArchiver) and documentation IP
  ranges only. The reference and generalisation scenarios will be assembled from them in Phase 7.

## Phase 5.1 — Simplification

**D-076 — The App finds the local Agent through the Agent's own `agent.json`.** Phase 5.1 (SPEC §2).
- **Why.** Both services run on the same server, so there should be nothing to register and no key to copy.
- **How.** `syslense-agent install` (and `api-key`) writes the API key twice into
  `%ProgramData%\SysLense\agent.json`, which only Administrators and SYSTEM can read: its SHA-256 (checked by the
  Agent) and a DPAPI LocalMachine copy (`Api:LocalApiKeyProtected`, entropy `SysLense.Server.Secrets.v1`). The App
  reads the port, certificate thumbprint and protected key from that file, re-reading it when it changes. The key
  is never printed.
- **Overrides.** `SysLense:Agent` (`Enabled`, `ConfigFile`, `Url`, `CertificateThumbprint`, `ApiKeyProtected`,
  `PullIntervalSeconds`) in appsettings, `server.json` or environment variables; mainly for development.
- **Problems are shown, not thrown.** No file, API disabled, half set up or unreadable: the Overview shows "Not
  collecting yet" with the reason, the log has one warning, and `syslense-server status` prints it.
- **Store unchanged.** Data stays keyed by agent id; the local Agent always has id `local`. Working ingest and
  storage code is kept as is.

**D-077 — The Agent API listens on loopback only; no firewall rule.** Phase 5.1.
- `Api:BindAddress` defaults to 127.0.0.1, and a non-loopback address is a configuration error.
- `install --server-subnet` and `--bind`, the firewall rule and the CIDR parser are removed. `uninstall` only
  removes the service (and, with `--purge`, the certificate and data).

**D-078 — mTLS (client certificates) is removed.** Phase 5.1 (SPEC §1.2 / §11).
Nothing but the App on the same server can reach the API, so the API key over pinned TLS is enough.
`Api:ClientCertificateThumbprints` and the `pull_audit.client_cert` column are gone (an existing buffer keeps the
unused column; new buffers do not create it).

**D-079 — One retention setting: `Retention:Days` = 45.** Phase 5.1 (SPEC §4).
- It replaces the four Phase 2–5 settings (metrics 396 days, raw samples 30, query statistics 90, unknown
  batches 90). Long-term history is out of v1 scope (SPEC §1.2), so there is no Parquet archiving.
- **Deferred (done in M2, D-088):** the "size-capped" part of SPEC §4 for the App's DuckDB store. It comes with the hardening in a
  later phase, once real database sizes are measured. The Agent's buffer already has a size cap.
- The Agent's buffer keeps its own 14-day rolling retention: it is a buffer, not the analysis store.

**D-080 — The App's agent CLI is replaced by `syslense-server status`.** Phase 5.1.
`agent add/list/test/set-key/enable/disable/remove` and the `server.json` writer are removed. `status` shows
where the Agent's settings were read from and checks the connection (exit code 1 when it cannot be used). The page
pickers for choosing a server are removed; every page shows this server.

**D-081 — Project names stay `SysLense.Server` / `syslense-server`.** Phase 5.1 (deviation, recorded).
The simplified SPEC calls it "the App". Renaming projects, namespaces, the executable and the service now would
touch every file without changing behaviour; it is left for the packaging phase (single `syslense` CLI, Phase 10).
The UI and docs say "App".

**D-082 — The "no customer names" guard test.** Phase 5.1.
- `tests/SysLense.Core.Tests/NoCustomerNamesTests.cs` scans every `.cs`, `.razor`, `.json`, `.css`, `.js`,
  `.csproj`, `.props`, `.html` and `.txt` file under `src/` (not `bin`/`obj`) for the made-up fixture names
  (TenantA/B/C, SampleApp, ExampleArchiver, SyncWorker, WebAppPool, the reference-scenario URLs) and for
  documentation-range IP addresses, which only fixtures use.
- Real names must never be committed, not even in a test. Whoever knows them can list them, one per line, in
  the git-ignored `tests/forbidden-names.local.txt`; the test adds them when the file exists.

**D-083 — `Microsoft.Bcl.Cryptography` is pinned to 10.0.16.** Phase M2 (advisory GHSA-jhxf-6qff-p2jg, CVE-2026-128145).
- 10.0.0–10.0.15 has a high-severity denial-of-service advisory. 10.0.15 came in transitively through
  `Microsoft.Data.SqlClient` 8.0.0, so restore failed (NU1903 is an error: warnings are errors).
- Fixed by central transitive pinning in `Directory.Packages.props`, with no `NoWarn` and no SqlClient upgrade.
  `dotnet list package --vulnerable --include-transitive` now reports nothing for every project.
- The same advisory covers the .NET runtime up to 10.0.15. Build and run on runtime/SDK 10.0.16 or later; a
  self-contained publish bundles the runtime of the SDK that builds it.

**D-084 — Root cause of the flaky `PlanCache_AndStatementTexts_AreRedacted`.** Phase M2.
- The test ran a query, then read the plan cache and expected to find it. Under memory pressure SQL Server
  evicts unused plans within seconds. On the development machine (0.9 GB of 15.8 GB RAM free) LocalDB's plan
  cache was trimmed every second: polling `sys.dm_exec_query_stats` showed 0 plans while LocalDB reported
  "available physical memory is running low". The test only passed when the read beat the eviction.
- A second cause of slowness: LocalDB and Express create databases with `AUTO_CLOSE ON`, so every unpooled
  connection restarted the test database.
- **Fix (no retry, no skip):** the test keeps its query's plan in use while it reads. One connection runs the
  query followed by `WAITFOR DELAY`; a plan of an executing batch cannot be evicted. The test waits until that
  session is in `WAITFOR`, reads the cache, then cancels the batch. `GROUP BY` keeps simple parameterization
  from rewriting the cached text. The fixture sets `AUTO_CLOSE OFF`.
- **Proof:** the whole Agent test assembly (364 tests) passed 20 runs in a row.

**D-085 — Long-running SQL requests: threshold 500 ms.** Phase M2 (user decision Q3).
The existing filter stays (only requests that are long-running, blocked or blocking are stored);
`Collectors:Sql:LongRunningMs` defaults to 500 instead of 1000.

**D-086 — The App saves custom log sources into the Agent's configuration.** Phase M2 (user decision Q4).
**Changes D-073.**
- Settings → Custom log sources hosts the log source editor (the former wizard). **Save** validates the source
  with `AppLogSourceRules` (`SysLense.Core`, shared with the Agent), then writes it into `agent.json`
  (`AgentConfigWriter`). Only `SysLense:Collectors:AppLogs:Sources` changes; API key, certificate and SQL
  settings are kept. The file is written to a temporary file and replaced in one step, with an ACL that gives
  only Administrators and SYSTEM (the Agent's service account) access. **Remove** deletes a source.
- The pull API stays read-only; the App writes the file, not an endpoint.
- **The Agent validates on reload and keeps the old configuration if the new one is invalid**
  (`LiveAgentOptions`). The rejection is logged and shown as a degraded `applogs` collector until the file is
  fixed. Before M2 the log collector read its options once at start, so "picks up changes automatically" was
  not true, and an invalid reload would have made the options monitor throw.
- The log collector now runs even when no source is configured, so a source saved later is read without a
  restart.
- `syslense-agent applog-add/remove` keep working the same way.

**D-087 — Two services and continuous collection stay.** Phase M2 (user decisions Q1, Q2).
- The Agent and the App remain two Windows services linked over 127.0.0.1 (pinned TLS, API key). "One install"
  (SPEC §9) is handled by packaging in Phase R.
- IIS logs, SQL Agent jobs, Windows events, scheduled tasks and custom logs stay continuously collected and
  imported. Checks read on demand only what is not collected (SPEC §5 gaps).
- The web UI listens on 127.0.0.1 only by default (`Ui:BindAddress`; anything else needs `Ui:AllowRemote`).
  Windows sign-in comes in Phase H.

**D-088 — The App's store is size-capped: `Retention:MaxSizeMb` = 2048.** Phase M2. Completes D-079.
- Every `Retention:IntervalHours` (6), after age retention (45 days), `RetentionService` measures the space used by data
  (`pragma_database_size`: used blocks × block size, after a checkpoint so the WAL is counted). While it is over
  the cap, the oldest whole day of every kind of data is deleted, one day at a time.
- The most recent day is never deleted, so a cap set too low cannot empty the store; the service then logs a
  warning. Freed blocks are reused by DuckDB, so the file stops growing rather than shrinking.
- Range 64–1,048,576 MB.

**D-089 — The UI has three pages.** Phase M2 (SPEC §7).
- **Overview:** the server card (state, warnings, IIS/SQL/log hints, fullest volume) and the last 24 hours as
  charts: CPU, memory, SQL Server memory (total vs target), page life expectancy, disk latency, IIS
  requests/s. Lanes without data (no IIS, no SQL Server) are left out. A "latest health check" placeholder links
  to the Health check page. The sparklines are gone; the chart has hover only (no drag-to-zoom).
- **Health check:** a placeholder until Phase H.
- **Settings:** custom log sources (D-086); pointers for SQL Server setup; data kept (retention days and size
  cap); a placeholder for business hours, thresholds and notes.
- Deleted: the Timeline, Requests, SQL Server and Events & logs pages, `RequestTable`, `SampleTable`,
  `Sparkline`, `TimeRangeQuery` and the zoom code in `timeline.js`. Their queries in `DashboardQueries*` stay;
  the checks of Phase T use them, and their data is now tested directly on the queries.
- `SysLense.AI` and `SysLense.AI.Tests` are deleted (no built-in AI).

**D-090 — How "no outbound connections" is tested.** Phase M2 (SPEC §11.3).
- `NoOutboundConnectionsTests` (Server tests) runs the real Agent: every collector reading this machine, and
  the pull API on 127.0.0.1 HTTPS. It also runs the real App, pulling every 10 s and rendering all three pages.
  It waits until every collector has run and the App has imported.
- An `EventListener` records the runtime's own telemetry, process-wide: socket connects (`System.Net.Sockets`),
  DNS lookups (`System.Net.NameResolution`) and HTTP requests (`System.Net.Http`). Each target must be on this
  machine: loopback, an address of one of its own network interfaces, or its own name. An empty host name
  is how the runtime asks for its own addresses, so it counts as local.
- The test also requires that the loopback pull was seen, so an audit that records nothing fails.
- The health check joins the cycle when it exists (Phase H).

**D-091 — Test runs send no telemetry; the IIS parsing speed test measures CPU time.** Phase M2.
- On its first full `dotnet test` run, `NoOutboundConnectionsTests` failed on a real connection to an Azure
  address on port 443. The call stack showed it was not SysLense: xunit v3 runs on Microsoft.Testing.Platform, and
  its telemetry extension (`Microsoft.Testing.Extensions.Telemetry`, via Application Insights) sends usage data
  from inside the test process when started by `dotnet test`.
- `tests/Directory.Build.targets` removes that extension's `TestingPlatformBuilderHook`, so it is never
  registered. This works on every machine without an environment variable.
- The audit now records the call stack of every outbound connect, so a failure names its cause.
- `SiteLogTailTests.ParsesAHundredThousandLines_Quickly` measured wall-clock time. It took about 2 s alone, and
  14 s when the new end-to-end test ran the real collectors in parallel. It now measures the process's CPU time
  (`Environment.CpuUsage`), which is what the < 1% CPU target is about. Its class runs alone in its assembly. The
  10 s limit is unchanged.

**D-092 — Toolbox design.** Phase T (SPEC §5).
- The contract (`ICheck`, `CheckRequest`, `CheckResult`, limits) and all pure logic live in `SysLense.Core/Toolbox`
  and are unit-tested there. The checks live in `SysLense.Server/Toolbox`: thin classes that read the App's
  DuckDB store and call the Core helpers. They reuse the existing store queries where they fit; for the rest
  the store has one SELECT-only helper (`DuckDbStore.ReadAsync`), so each check keeps its own query next to its
  logic instead of adding ~15 single-use store methods.
- Checks read the local Agent's data (`LocalAgent.Id`; SPEC §2, one server). SQL Server results are grouped per
  instance.
- Window: default the last 24 hours, at most 45 days (a longer request is shortened, with a note); `from` must be
  before `to`. Lists: 10 rows by default, 100 at most; statement and message texts are clipped.
- A missing source gives `available: false` and a reason, never an exception. `ToolboxRunner` also turns any
  failure or a run over 30 s into "not available". Typical runs on the test data take well under 1 s.
- Result data is plain objects written as JSON with reflection (`ToolboxJson`), allowed in the App (not
  trimmed). The health check (Phase H) and "Copy for AI" will use the same results.
- The developer page `/dev/toolbox` is a normal page that is not in the menu. Its parameters are query-string
  values, so a GET renders the result (used by the smoke test). It exists only in the Development environment or
  with `Ui:DevToolbox` = true (default false): otherwise a middleware answers 404 for `/dev/toolbox`, and the page
  renders nothing if reached by in-app navigation. A test checks the 404 in a default Production setup.

**D-093 — Toolbox heuristics and thresholds.** Phase T. All are generic: no product, customer or path names.
- `find_spikes` periods: CPU ≥ 80%, memory ≥ 90% of RAM used, disk latency ≥ 20 ms (worse of read and write);
  network uses the window's own p95. Minutes up to 2 apart join one period; periods rank by peak × length.
  Page life: drops of 50% or more against the highest value of the previous 30 minutes, merged within that time.
- `resource_summary`: statistics over per-minute averages; the peak is the highest per-minute maximum. Bytes
  moved = per-minute rate × 60 s; the monthly figure scales the minutes with data to 30 days.
- `iis_scanners`: a client counts as a scanner only if, in some period of 10 minutes, it got at least 50 404s
  **and** at least 80% of its requests in that period were 404s. The period slides minute by minute over the
  client's per-minute rows (all sites summed), so a burst that crosses a 10-minute boundary still counts. The three
  numbers are settings: `Toolbox:ScannerMinNotFound` (50), `Toolbox:ScannerMinNotFoundPct` (80),
  `Toolbox:ScannerWindowMinutes` (10). The first rule (20 or more 404s over the whole window) also flagged busy
  normal users with a few broken links, and ignored how fast the 404s came. Path classes: backup/archive files (extensions such as `.bak`,
  `.old`, `.zip`, `.7z`, `.tar`, `.gz`, `.sql`, `.mdf`, `.dump`, or a file name containing backup, bak, dump or
  archive); hidden files (`.git`, `.svn`, `.env`, `.htaccess`, `.ssh` and similar path segments, and `web.config`);
  admin pages (`wp-admin`, `wp-login.php`, `phpmyadmin`, `admin.php`, `xmlrpc.php`, `cgi-bin`). Risky extensions =
  the backup/archive extensions plus `.config`, `.log`, `.env`, `.ps1`, `.bat`, `.cmd`.
- `iis_config`: an http/https binding without a host name answers any name: on all unassigned addresses (`*`
  or empty) or on one IP ("bare IP").
- `sql_jobs`: "succeeded with error text" = a succeeded step whose message has severity ≥ 11 or contains
  "error" or "failed". Overlaps: job outcomes of different jobs overlapping by 1 minute or more.
- `sql_index_usage`: unused = nonclustered, not unique, not a primary key, not disabled, no seeks, scans or
  lookups since SQL Server started. Temporary-looking names: a name part `tmp`, `temp`, `test`, `copy`, `old`,
  `new`, `bak`, `todo`, `delete me` or `dta` (alone or followed by digits), and the tuning-advisor prefixes `_dta_`
  and `missing_index`.
- `sql_index_maintenance` without CommandLog: SQL Agent jobs or steps whose names contain index, reorg,
  rebuild, maint, optimize/optimise or statistic.
- `end_of_support`: dates as published by the vendor, table dated 2026-12-11; "ending soon" = extended support
  ends within 365 days. The check notes when the table is more than a year old.

**D-094 — Bindings, request filtering and CommandLog are collected by the Agent.** Phase T.
- STATUS §5 planned to read them on demand. Decision Q2 keeps continuous reading, with on-demand reads only for
  gaps, and an on-demand path would need a new Agent API. They are small and change rarely, so the Agent sends
  them with what it already collects:
  - Bindings and request filtering ride in the hourly IIS sites snapshot (new optional fields; older Apps
    ignore them). The server-wide `system.webServer/security/requestFiltering/fileExtensions` is merged with the
    site's `<location>` (`clear`, `remove`, `add allowed=…`, `allowUnlisted`). `web.config` files are not read.
  - `dbo.CommandLog` is read on the backups cadence, by ID cursor, per database in `CommandLogDatabases`
    (default `master`, `msdb`); the first read goes back as far as the backups backfill. The probe checks the
    table exists and the login may SELECT it; otherwise nothing is read. Error messages are masked like job
    step messages.
- The `sql-setup` script grants SELECT on `dbo.CommandLog` only where the table exists, through `EXEC`, so the
  script still runs on servers without it.

**D-095 — Rules read the checks' JSON, in Core.** Phase H.
- `HealthRules`, `Moments`, `Sizing`, `ReportBuilder`, `ReportHtml`, `AiSummary` and `Anonymiser` live in
  `SysLense.Core` and see only check outputs (JSON), never the store. The rules are static methods in one list;
  there is no plug-in system.

**D-096 — A health check runs in two stages.** Phase H.
- Stage 1 runs every check over the whole period. `Moments.Pick` then chooses at most 6 worst moments (3 per
  kind), and stage 2 runs the window checks on each, to say what was running.
- Custom logs of a moment are read up to 24 hours past its end, so a job that ended later is not shown as
  "still running". One run at a time.

**D-097 — Checks extended rather than duplicated.** Phase H. The rules needed data the checks did not give:
request storms, URLs called together, a `find_spikes` threshold, job run times, maintenance sessions and profile,
and index differences between databases. They were added to the existing checks, so the developer page shows them.

**D-098 — A slow-query rule, not listed in SPEC §6.2.** Phase H. SPEC §11.2 requires the health check to find one
slow query on a healthy server, and no listed rule does. `sql-slow-query`: average of 1 s or more, at least 2 runs.

**D-099 — Sizing formulas.** Phase H. In RULES.md, "Server size". SPEC §6.3 gives the targets; added here: the
worst sustained burst must fit under 95% and the peak minute under 90% (the upper vCPU value), SQL Server's
need is its data + 20% + 1 GB, and results are rounded up to common sizes.

**D-100 — Windows sign-in for the UI.** Phase H; replaces the "no authentication yet" part of D-034.
- Negotiate, required for every endpoint except `/healthz`. HTTP/1.1 only while it is on, because Negotiate does
  not work over HTTP/2.
- Default: the local Administrators group. Membership also counts when UAC has filtered the group out of the
  token (a deny-only SID), so an administrator needs no elevated browser.
- `None` is allowed on loopback only.

**D-101 — Health settings are saved in `server.json`.** Phase H. The App writes only the `SysLense:Health`
section and keeps the rest. The file reloads, so no restart is needed. Comments in the file are lost on save.

**D-102 — Reports and notes.** Phase H. Reports are stored as JSON in `health_reports` (the last 50), outside
retention by age. A note belongs to a finding's key (rule + object), not its numbers, and applies from the next
report on; stored reports do not change.

**D-103 — Anonymising by known names.** Phase H.
- Names come from the check outputs, all index snapshots and the SQL text shown, and are replaced everywhere in
  the report. IP addresses (IPv4 and IPv6) are found by pattern.
- Ordinary words used as names ("Users", "web") are replaced only where they are written as identifiers.
- "Copy for AI" also removes SQL literals and URL query strings.
- Not replaced: job names, custom log source names, URL paths, column names and file paths. SPEC §6.3 does not
  list them, and the advice needs them. The UI asks the user to read the text first.

**D-104 — One zip and `syslense install`, no MSI.** Phase R; replaces D-028 and D-039. *Replaced by D-108 the same day.*
- SPEC §9 allows either. A zip needs no extra tool and no extra licence. `syslense.cmd` is a thin launcher; the work
  is in the Agent's executable (`install-all`, `uninstall-all`), which already had the service and certificate code.
- Both programs are published self-contained in their own folder, not as single files: a single file unpacks its
  native libraries to a temporary folder at run time, which LocalSystem services should not do and uninstall
  would miss. The runtime version is pinned in `package.ps1` (10.0.16, for GHSA-jhxf-6qff-p2jg).
- Install copies the files to `%ProgramFiles%\SysLense`, so that only administrators can replace what LocalSystem runs.

**D-105 — Uninstall deletes the data, after a question.** Phase R. SPEC §9 says it removes data. It asks for "yes"
first; `--yes` skips the question and `--keep-data` keeps the data. From a `DataDirectory` the user chose, only
SysLense's own files are deleted. It cannot drop the SQL Server login (SysLense never writes to SQL Server), so it
prints the statement.

**D-106 — Signed releases through GitHub build attestations.** Phase R. SPEC §9 asks for signed releases. An
attestation is free and proves which commit and workflow built the zip. The executables have no Windows
code-signing certificate, because that costs money and needs a legal identity; Windows may therefore warn about an
unknown publisher.

**D-107 — The installer is tested in CI only.** Phase R. `packaging/test-install.ps1` changes the machine, so it
refuses to run outside GitHub Actions without `-ThrowawayMachine`.

**D-108 — A Setup program instead of the zip.** Phase R; the user's decision. Replaces D-104 and the question in D-105.
- A zip and scripts are not how people install a tool on a server. `SysLense-Setup.exe` is built with Inno Setup: wizard,
  Start menu shortcut, entry in the list of installed apps, unattended options. There is no second way to install.
- **Licence:** the Inno Setup License is permissive (any use, keep the notices), but it is not literally MIT, Apache-2.0 or
  BSD. It applies to the installer's own code, not to SysLense; noted in THIRD-PARTY-NOTICES, as for SQLite (D-029).
- The compiler comes from a NuGet package pinned by version and hash, so nothing is installed on build machines.
- Setup copies files; `syslense-agent.exe` does the rest (`stop-all`, `install-all`, `uninstall-all`). Both programs stay
  self-contained in `%ProgramFiles%\SysLense`; the folder cannot be changed, for the reason in D-104.
- **Data on uninstall:** asked in the wizard, with "No" as the default button. An unattended uninstall deletes it, as SPEC §9
  says, unless `/KEEPDATA` is given.
- Setup does not create the SQL Server login, although it could: scripts are only shown, never run. The Settings page
  shows the script.
- `measure.ps1` is gone: Task Manager shows the same CPU time and peak memory.
