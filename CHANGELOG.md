# Changelog

All notable changes to SysLense. Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/);
versions follow SemVer once releases start.

## [Unreleased]

### Phase R — Installer and release (2026-12-12, in progress)

#### Added
- **`SysLense-Setup.exe`:** a normal Windows installer with a wizard, a Start menu shortcut and an entry in the list of
  installed apps. No .NET installation is needed. Running a newer one updates and keeps data, settings and ports. If a
  default port is taken, it uses the next free one.
- **Uninstall** from Windows removes the services, program, certificate and event sources, and asks whether to delete the
  data.
- **The App is now a Windows service** set up by the installer.
- **Settings > SQL Server** shows the script for the read-only login, with a Copy button.
- **Setup test** on a throwaway machine in CI: install, update, uninstall, nothing left (SPEC §11.3).
- **Release workflow:** a version tag builds, tests and signs the installer (build attestation) and drafts a GitHub release.
- `LICENSE` (Apache-2.0), `SECURITY.md`, `CONTRIBUTING.md`, a new README with screenshots,
  and `docs/REAL-WORLD-TEST.md` for the 7-day test.

#### Fixed
- **`syslense-agent install` kept resetting a changed port** to 7444 when run again. It now keeps the port.
- `syslense-agent install` waits for the old service to stop before it starts the new one.
- **CI** had failed since Phase 2: a test relied on the Query Store default of SQL Server 2017 and earlier.

#### Removed
- The Agent's single-file publish profile, replaced by the installer.

### Phase H — Health check (2026-12-12)

Run all checks, apply fixed rules, and get a report with fixes and sizing (SPEC §6). Details: D-095 to D-103;
rules: `docs/RULES.md`.

#### Added
- **22 rules** in `SysLense.Core/HealthCheck`, each with evidence, the reason, what to do and, where useful, a
  script that is only shown. Thresholds and business hours are configurable.
- **Report:** summary with the top 3 actions, resource usage with charts, worst moments with what was running,
  findings, server size needed, notes and coverage. The last 50 are kept.
- **HTML export** as one self-contained file, with an **Anonymise** option.
- **Copy for AI:** a redacted plain-text summary in a box to read and copy. Nothing is sent.
- **Server notes:** mark a finding as "Expected — ignore"; edit the notes in Settings.
- **Daily health check,** off by default.
- **Settings page:** business hours, rule thresholds, daily run and notes, saved to `server.json`.
- **Overview:** a card with the latest health check.
- **Windows sign-in** for the web UI (`Ui:Authentication`, `Ui:AllowedGroups`), on by default for local
  Administrators. New package: `Microsoft.AspNetCore.Authentication.Negotiate` (MIT).
- **Tests:** the reference scenario (SPEC §11.1, one test per item), a healthy server with one slow query
  (§11.2), and a health check with AI text and export in the "no outbound connections" test.

#### Changed
- **The web UI now asks for a Windows sign-in.** Set `Ui:Authentication` = `None` to go back (loopback only).
- **Checks extended for the rules:** request storms and URLs called together (`iis_requests_window`), a threshold
  for `find_spikes`, job run times (`sql_jobs`), maintenance sessions and profile (`sql_index_maintenance`), and
  index differences between databases (`sql_index_usage`).

### Before Phase H — review fixes (2026-12-11)

#### Changed
- **`/dev/toolbox` is off by default.** It is on only in the Development environment or with `Ui:DevToolbox` = true.
  Otherwise every path under it returns 404.
- **Scanner rule (`iis_scanners`, D-093).** A client is flagged only with ≥ 50 not-found errors within a sliding
  10-minute window AND ≥ 80% of its requests in that window being 404s. Each flagged client shows its worst
  period. The numbers are configurable: `Toolbox:ScannerMinNotFound`, `Toolbox:ScannerMinNotFoundPct` and
  `Toolbox:ScannerWindowMinutes`.
- Store: the per-client top-URL lookup is now its own method (`GetIisClientTopUrlsAsync`), shared by
  `iis_requests_window` and `iis_scanners`.

#### Added
- **Tests:**
  - the developer page returns 404 in a default Production setup;
  - the scanner rule's thresholds are configurable;
  - the default bind address is loopback.
- **Large-data performance test** (trait `Category=Performance`): 45 days, about 5 million IIS rows plus
  60-second counters. Every check tested runs in under 2 s; the limit is 30 s. Times are in STATUS §0.3.

### Phase T — Toolbox (2026-12-11)

The 20 read-only checks of SPEC §5, with tests on synthetic data, and a hidden developer page to run them.
Details: D-092 to D-094.

#### Added
- **Toolbox contract** (`SysLense.Core/Toolbox`): `ICheck` (name, description, typed parameters), `CheckRequest`,
  and `CheckResult` (summary, data, notes, or `available: false` with a reason). Limits: window 24 h by default
  and 45 days at most; lists of 10 by default and 100 at most.
- **Pure helpers in Core, unit-tested:** avg / p95 / peak statistics; worst minutes, worst periods and
  page-life drops; gaps in collected data; scanner path classes (backup/archive, hidden files, admin pages);
  risky file extensions not filtered; temporary-looking index names; overlapping runs; the support-date table
  for Windows Server and SQL Server; the SQL Server settings review.
- **The 20 checks** (`SysLense.Server/Toolbox`): `server_overview`, `resource_summary`, `find_spikes`,
  `iis_traffic`, `iis_requests_window`, `iis_scanners`, `iis_config`, `sql_memory`, `sql_top_queries`,
  `sql_running_samples`, `sql_jobs`, `sql_backups`, `sql_index_usage`, `sql_index_maintenance`, `sql_heaps`,
  `sql_config`, `windows_events`, `scheduled_tasks`, `custom_log`, `end_of_support`. Each reads the App's store
  only. A check that fails or runs over 30 s reports "not available" with the reason; it never throws.
- **Developer page `/dev/toolbox`** (not in the menu): pick a check, set its parameters, run it, and see the
  summary, notes and JSON output. Parameters are in the URL, so a run can be repeated by its link.
- **Agent: IIS bindings and request filtering.** The sites snapshot now carries each site's bindings and the
  file extensions that request filtering denies or allows (from `applicationHost.config`, the server-wide
  section merged with the site's `<location>`).
- **Agent: index maintenance log.** Where Ola Hallengren's `dbo.CommandLog` exists (default: `master` and
  `msdb`; setting `Collectors:Sql:CommandLogDatabases`), new rows are read on the backups cadence from a
  cursor (new batch kind `sql.commandlog`). A table the login cannot read is reported once; the check then
  falls back to SQL Agent job history.
- **`sql-setup` script:** grants SELECT on `dbo.CommandLog` where it exists (master, msdb, each user database).
  Re-run the script on existing installations to allow it.
- **App store:** table `sql_commandlog` (metrics retention) and a SELECT-only read helper for the checks.

#### Changed
- The `SqlCommand` payload record is named `SqlMaintenanceCommand` (it clashed with SqlClient's `SqlCommand`).
- Stale "MCP server / Core/AI" comment in `SysLense.Server.csproj` corrected.

#### Deviations from the plan
- Bindings, request filtering and CommandLog are **collected continuously** by the Agent rather than read on
  demand (STATUS §5 said "on demand"). This follows decision Q2 (continuous reading, on demand only for gaps)
  and needs no new Agent API (D-094).
- `custom_log`: `source` is optional; without it the check lists the sources with their counts.
- `find_spikes` with `metric=ple` reports the sharpest drops per instance (a high page life is good).
  `network` has no fixed threshold: busy periods are those at or above the window's own p95.
- `scheduled_tasks` takes no window (SPEC §5); it adds run counts for the last 7 days.
- `iis_config` reads `applicationHost.config` only; a site's own `web.config` filtering is not included
  (said in the check's notes).
- `sql_heaps` never scans: it uses the collector's weekly, size-limited scan.

### Phase M2 — Reshape (2026-12-11)

Applies the approved M1 inventory and the decisions on its open questions (Q1–Q4). Details: D-083 to D-091.

#### Fixed
- **The build:** `Microsoft.Bcl.Cryptography` is pinned to 10.0.16 (advisory GHSA-jhxf-6qff-p2jg, D-083).
  Warnings are still errors and there is no `NoWarn`. `dotnet list package --vulnerable --include-transitive`:
  before, Agent, Agent.Tests and Server.Tests listed `Microsoft.Bcl.Cryptography` 10.0.15 (High); now, no project
  has a vulnerable package.
- **The flaky `PlanCache_AndStatementTexts_AreRedacted` test** (D-084). Root cause: SQL Server evicts unused plans
  under memory pressure, and the test read the cache after its query had finished. The test now holds the plan
  in use (the query runs in a batch that waits) while it reads. The LocalDB fixture also turns `AUTO_CLOSE` off.
  There is no retry and no skip. The whole Agent test assembly passed 20 runs in a row.
- **Agent: custom log sources now really reload while running.** The log collector read its settings only once
  at start. An invalid `agent.json` change would also have made the options monitor throw. The collector also
  started only if a source existed at start.
- **Test runs no longer send telemetry** (D-091). Under `dotnet test`, the test platform's telemetry extension
  sent usage data to Azure from the test process. The new no-outbound test caught it. `tests/Directory.Build.targets`
  unregisters the extension.
- **`ParsesAHundredThousandLines_Quickly` measures CPU time, not wall-clock time** (D-091). It failed at 14 s
  (2 s alone) while other test processes loaded the CPU. Its limit is unchanged.

#### Added
- **Settings saves custom log sources into the Agent's `agent.json`** (Q4, D-086): **Save** and **Remove**,
  validated with the Agent's own rules (`AppLogSourceRules`, new in `SysLense.Core`). Only the sources change;
  the file is replaced in one step with an Administrators + SYSTEM-only ACL.
- **The Agent validates `agent.json` on reload** (`LiveAgentOptions`). An invalid change is rejected: the
  previous settings stay in effect, the errors are logged, and the `applogs` collector shows as degraded until
  the file is fixed.
- **Size cap for the App's store:** `Retention:MaxSizeMb` = 2048 (D-088). The oldest whole days are deleted
  until the data fits; the most recent day is always kept.
- **Overview:** the last 24 hours as charts (CPU, memory, SQL Server memory, page life expectancy, disk latency,
  IIS requests/s), and a "latest health check" placeholder.
- **Health check page** (placeholder until Phase H) and **Settings page**: log sources, SQL Server setup
  pointers, data kept, and a placeholder for business hours, thresholds and notes.
- **Guard tests:**
  - `NoCustomerNamesTests` also forbids `BackupTool` and `/api/sync/v2`;
  - `NoOutboundConnectionsTests` (SPEC §11.3, D-090) runs the real Agent (every collector, pull API on
    loopback HTTPS) and the real App (puller, store, the three pages), records every socket connect, DNS lookup
    and HTTP request, and fails on any target outside this machine.
- Tests for `AgentConfigWriter`, `LiveAgentOptions`, the size cap, `Retention:MaxSizeMb`, the three pages, and
  the data of the kept Requests / SQL / Events / Timeline queries (now tested on the queries themselves).
- `docs/STATUS.md`: the decisions, the advisory, the flaky-test root cause and the measured footprint.

#### Changed
- **The UI has three pages:** Overview, Health check and Settings (D-089). The log source wizard is now the log
  source editor in Settings. Overview hints are plain text: the pages they linked to are gone.
- `Collectors:Sql:LongRunningMs` defaults to 500 ms instead of 1000 (Q3, D-085).
- The timeline chart has hover only (no drag-to-zoom).
- Docs: README, SERVER.md, AGENT.md, DECISIONS (D-073 is marked as changed by D-086; D-079's deferred size cap
  is done).

#### Removed
- `SysLense.AI` and `SysLense.AI.Tests` (no built-in AI).
- The Timeline, Requests, SQL Server and Events & logs pages; `RequestTable`, `SampleTable`, `Sparkline`,
  `TimeRangeQuery`; the sparkline queries (`MergeMax`, `MergeSum`, `DefaultRangeAsync`); and their UI tests.
  The queries behind the removed pages stay for the Toolbox checks (Phase T).

#### Deviations
- **Windows sign-in is not in M2.** It comes in Phase H, as decided. The UI binds to 127.0.0.1 by default, as
  before.
- **The "no outbound connections" test covers collection and pull only.** The health check does not exist yet;
  it joins the test in Phase H.
- **Footprint was measured for the Agent only,** on the development machine (IIS and SQL Express present, little
  load), for 20 minutes rather than an hour: 0.15% CPU, 98 MB average / 112 MB peak working set, so both targets
  are met. See STATUS.md §0.1. Measuring on real IIS +
  SQL Server machines for 7 days is part of Phase R (SPEC §10).
- **The .NET runtime on this machine (10.0.12) is itself covered by the same advisory.** That is fixed by
  installing runtime/SDK 10.0.16 or later, which is a machine action, not a code change.

### Phase M1 — Inventory (2026-12-11)

The design changed after Phase 5 (SPEC v3, §10). This phase changes no code.

#### Added
- `docs/STATUS.md`:
  - everything that exists after Phases 0–5.1, how complete and tested each part is, and a proposed
    Keep / Adapt / Park / Delete verdict for each;
  - how the existing collectors map to the Collector (SPEC §4) and to the Toolbox checks (SPEC §5);
  - risks, four open questions, and the proposed Phase M2 work list.

#### Known issues (recorded, not fixed: no code changes in M1)
- **The Release build fails on restore.** NuGet reports a new high-severity advisory (GHSA-jhxf-6qff-p2jg) for
  `Microsoft.Bcl.Cryptography` 10.0.15, which comes in through `Microsoft.Data.SqlClient` 8.0.0. Warnings are
  errors. The fix is the first step of M2.
- `SqlReaderIntegrationTests.PlanCache_AndStatementTexts_AreRedacted` fails intermittently: the LocalDB plan
  cache is sometimes empty.

### Phase 5.1 — Simplification (2026-12-09)

The spec was simplified after Phase 5 (SPEC §11, Phase 5.1). Both services now run on the same server, and
everything outside v1 scope that only added complexity is removed.

#### Changed
- **Same-server deployment (SPEC §2, D-076):**
  - The App finds the Agent installed on the same server by itself. There is nothing to register and no key to
    copy.
  - `syslense-agent install` stores the API key's hash and a DPAPI (LocalMachine) copy for the App in the
    admin-only `agent.json`. The key is never printed, by `install` or by `api-key`.
  - New `LocalAgentLink` (Contracts) with the shared port, file path and DPAPI entropy, and `LocalAgent` (App),
    which reads `agent.json`, notices changes and reports setup problems.
  - Optional overrides under `SysLense:Agent` (`Enabled`, `ConfigFile`, `Url`, `CertificateThumbprint`,
    `ApiKeyProtected`, `PullIntervalSeconds`).
  - The pull scheduler imports from the one local Agent (id `local`) and logs one warning while it is not ready.
- **Agent API is loopback-only (D-077):** `Api:BindAddress` defaults to 127.0.0.1, and other addresses are refused
  by validation. `install` accepts only `--port` and `--new-api-key`. `status` shows whether the key is stored
  for the App.
- **Retention (D-079):** one `Retention:Days` setting, default 45 days (was 396 / 30 / 90 / 90 days per kind).
- **App CLI (D-080):** `syslense-server status [--data-dir]` replaces the `agent` commands. It shows where the
  Agent's settings come from and checks the connection.
- **UI:**
  - The Overview shows this server, or "Not collecting yet" with the reason and how to install the Agent.
  - The server pickers on Timeline, Requests, SQL Server and Events & logs are removed, and links no longer carry
    an agent id.
  - The footer says "Local only · no data leaves this server".
- **Docs:** README, AGENT.md and SERVER.md describe the same-server setup. Superseded decisions are marked
  (D-019 mTLS, D-023, D-031, D-032, D-038).

#### Removed
- mTLS / client certificates: `Api:ClientCertificateThumbprints`, the handshake check and the
  `pull_audit.client_cert` column for new buffers (D-078).
- The firewall rule, `--server-subnet`, `--bind` and the CIDR parser (`Cidr.cs` and its tests).
- Multi-server management: `syslense-server agent add/list/test/set-key/enable/disable/remove`, the
  `server.json` writer (`ServerConfigFile.cs`), the `Agents` list in settings and the per-page server pickers.
- Per-kind retention settings (`MetricsDays`, `RawSamplesDays`, `QueryStatsDays`, `UnknownBatchesDays`).
- A documentation-range IP in a code comment (`W3CLogParser`).
- Not present, so nothing to remove: MCP, chat, user roles, Parquet archiving, in-house log presets. The log
  presets are Generic, Serilog, NLog, Log4Net, Clef and JsonLines.

#### Added
- **"No customer names" guard test (D-082):** scans `src/` for the fixture names and documentation-range IPs,
  plus the real names listed in the git-ignored `tests/forbidden-names.local.txt`, if that file exists.
- Tests:
  - `LocalAgentTests`: not installed, installed, half set up or disabled, overrides, and the key the Agent stores
    is the key the App sends.
  - The Agent API binds to loopback only.
  - `syslense-server status`.
  - The scheduler imports only while the Agent is set up and enabled.
  - The UI says how to start, and finds an Agent installed while the App runs.

#### Deviations from the spec
- The project, executable and service keep the name `SysLense.Server` / `syslense-server`, although the spec
  calls it "the App" (D-081).
- The App store's size cap (SPEC §4 "size-capped") is deferred; retention is by age only for now (D-079).
- The Agent's local buffer keeps its own 14-day retention and size cap (it is a buffer, not the analysis store).
- The pages are not yet restructured to the spec's four pages, and there is no single `syslense` CLI. These belong
  to later phases.

### Phase 5 — Event log, application logs, scheduled tasks (2026-12-09)

#### Added
- **Agent event log collector (SPEC §5.4, `events.windows`, every 30 s):**
  - Reads System and Application (configurable): Critical, Error and Warning events, plus notable informational
    events (startup, shutdown, app pool recycles, service and software installs).
  - Classifies each event by provider and id, not message text, so it works on non-English Windows (D-069):
    unexpected shutdown, disk, resource exhaustion, .NET, application crash, IIS/WAS, services, SQL Server,
    changes. Also extracts the app pool, service, application or SQL instance an event is about.
  - Resumes from the last record id per channel; 24 h backfill on the first run and after a log is cleared.
    Messages are redacted.
- **Agent application log collector (SPEC §5.5, `applog.entries`, `applog.minutes`, `applog.sources`):**
  - Config-driven sources: folder, file pattern, regex with named groups or JSON lines, timestamp formats, time
    zone, field mapping, multi-line entries, minimum level, jobs, event rules and redaction.
  - Generic presets only (D-066): `Generic` (`[yyyy-MM-dd HH:mm:ss] [LEVEL] message`), `Serilog`, `NLog` and
    `Log4Net` default layouts, `Clef` and `JsonLines` (D-071). No preset is tied to any application or tool.
  - **Job extraction:** per source, `Jobs` with `Start`/`End`/`Failed` patterns and a `job` group for the
    instance. They are sent as `<job>:start|end|failed` events and paired into runs with duration, size and
    outcome (D-074), so in-house batch jobs show like SQL Agent jobs.
  - Robust tailing:
    - date-named, size-rolled and rename-rolled files (D-064);
    - UTF-8 and UTF-16;
    - locked files are retried with their position kept;
    - truncated files are read again from the start;
    - the last entry waits for a quiet pass (D-065).
  - Sends warnings and above plus job and event matches, and counts everything per minute, with a per-minute cap
    (D-070).
  - Each source's status (files, bytes behind, rejected lines, problems) is sent on change and hourly.
  - CLI:
    - `syslense-agent applog-test --source <name> [--file <path>] [--show <n>]` shows how a source reads a file,
      including job runs;
    - `applog-add [--file <source.json>]` (stdin without `--file`) validates a definition and adds or replaces it
      in `agent.json`;
    - `applog-remove --name <n>` removes one.
- **Log source wizard (Server, `/logs/wizard`, SPEC §5.5):**
  - paste sample lines and **Detect** the best preset;
  - pick fields or write a pattern;
  - add jobs and events;
  - see the parse result live, redacted, with the job runs found;
  - copy the generated JSON for `applog-add`.
  The Server never pushes configuration (D-073). The parser is shared with the agent through Core (D-072).
- **Agent scheduled tasks collector (SPEC §5.6, `tasks.scheduled`, `tasks.runs`, every 60 s):**
  - Read-only COM access (D-067) to tasks outside `\Microsoft\` (configurable), each with actions (passwords
    masked), triggers in words, run-as account, last run and result in words, next run, missed runs and time
    limit.
  - Runs are inferred from successive checks (D-068).
- **Shared redaction for free text** (`TextRedactor`), always applied before storing:
  - credentials in URLs, bearer/basic tokens, `password=`/`secret=`/`api_key=`/`AccountKey=`… assignments and
    `-P`/`--password` arguments;
  - e-mail addresses (default on);
  - configured regexes, with a timeout that fails closed.
- **Server:**
  - ingest and DuckDB tables for events, log entries, minute counts and task runs, plus the latest task list and
    source status;
  - retention per D-070;
  - new **Events & logs** page: event categories and filters, scheduled tasks and runs, application log sources,
    a **Jobs** table (runs paired from job events), log events, warnings and errors;
  - Overview hints: unexpected shutdowns, error events, failing tasks, unreadable log sources;
  - an "Errors (Windows event log, application logs)" timeline lane, in errors per hour.
- **Core:**
  - `CountSeries.PerHour`, which turns event counts into zero-filled timeline series;
  - the shared log parser (`AppLogFormat`, `AppLogValues`), job pairing (`AppLogJobs`), the wizard logic
    (`LogSourceWizard`) and `TextRedactor` (D-072).
- **Docs:** `docs/examples/` with an illustrative source definition for a made-up tool (`example-archiver.json`).
  It is never loaded by default, and a test checks it against its fixture.
- **Fixtures** (anonymised, made-up names, documentation IPs only):
  - one log per preset (generic, Serilog, NLog, log4net, CLEF) and the made-up ExampleArchiver log;
  - 14 event log records;
  - three task definitions.
- **Tests** (665 in total):
  - parsing, values, every preset, preset detection, jobs and run pairing, rule order and validation;
  - the wizard (live test, sample limits, JSON output that binds back to the same definition);
  - tailing (incremental, hold-back, caps, partial lines, rename, truncation, UTF-16, backfill, per-minute cap,
    locked files);
  - the collectors, the event classifier, task XML and run tracking, redaction, validation, and the CLI
    (`applog-test`, `applog-add`, `applog-remove`);
  - the server store (job entries), the Events page's Jobs table and the wizard page;
  - read-only integration tests against the local event log and Task Scheduler.

#### Changed
- `SqlReaderIntegrationTests.PlanCache_AndStatementTexts_AreRedacted` re-seeds LocalDB's plan cache before reading.
  Other fixtures create and drop databases in parallel, which can flush it, so the test failed intermittently.
- All test data was anonymised again under the new AGENTS.md rule. Fixtures and tests now use only made-up tenant,
  app, job, index and tool names and documentation IP ranges.

#### Deviations from the spec
- Additions: JSON-lines presets (D-071); notable informational events (startups, shutdowns, installs) alongside
  errors and warnings; e-mail masking by default.
- Application log entries below `MinLevel` (Warning) are counted per minute, not stored one by one (D-070), to keep
  the agent's buffer and the server small.
- Task run end times are accurate to the check interval (60 s), because they are inferred from polling (D-068).
- The wizard generates configuration for `applog-add` and does not push it to agents (D-073), so the agent API
  stays read-only.
- The SPEC §15 `tests/fixtures/reference-scenario/` folder will be assembled in Phase 7 with the rule engine. The
  Phase 5 fixtures already follow its naming and IP rules (D-075).

### Phase 4 — SQL Server collector (2026-12-09)

#### Added
- **Agent SQL Server collectors (SPEC §5.3), read-only:**
  - **Instances:** local instances are found in the registry; configured instances (local or remote) take
    precedence. SqlClient runs with managed networking (TCP and named pipes); the proprietary native SNI DLL is
    not shipped (D-052). An instance with only shared memory enabled is reported with the fix.
  - **Query safety:** every batch runs with `LOCK_TIMEOUT 5000`, READ UNCOMMITTED and `DEADLOCK_PRIORITY LOW`, with
    `ApplicationIntent=ReadOnly`. Queries are SQL Server 2016-compatible.
  - **Permissions:** a probe (cached for 10 minutes, retried every minute after a failure) reports the login,
    version, missing permissions (VIEW SERVER STATE, VIEW ANY DEFINITION, msdb tables) and databases without
    access. Data that needs a missing permission is skipped, and the collector reports itself degraded.
  - **`sql.activity`, every 15 s:**
    - SQL performance counters as per-minute metrics (`sql.counters`);
    - wait deltas per minute, with benign waits filtered and restarts handled (`sql.waits`);
    - long-running, blocked and blocking requests, including idle head blockers, with head-blocker detection and
      redacted, hashed text (`sql.requests`);
    - memory every 5 minutes (`sql.memory`);
    - hourly plan cache deltas plus Query Store per database (`sql.queries`, D-055);
    - new error log entries every minute (`sql.errorlog`, D-058);
    - instance status on change or hourly (`sql.status`).
  - **`sql.inventory`, every minute, each part on its own cadence:**
    - configuration snapshot at start and daily (`sql.config`);
    - job definitions with schedules in words and masked step secrets, sent when changed (`sql.jobs`);
    - new job history (`sql.jobhistory`) and backups (`sql.backups`). Their cursors are committed atomically with
      the data; the first run backfills 7 and 30 days.
  - **`sql.indexes`, off-peak:**
    - daily per-database index usage, sizes, definitions and missing indexes (`sql.indexes`);
    - weekly fragmentation (LIMITED) and heap forwarded records (DETAILED/SAMPLED) (`sql.fragmentation`).
    - Progress is persisted per database.
  - **Redaction:** a T-SQL tokenizer replaces string, number, hex and money literals and removes comments, keeping
    identifiers, variables and temp tables. The text hash groups variants of one statement. Failed logins lose
    user names and addresses.
  - **CLI:**
    - `sql-setup` prints the read-only login script; SysLense never runs it (D-054).
    - `sql-add` (SQL password from standard input, DPAPI-protected), `sql-remove`, `sql-list` and `sql-test`.
    - `install` now gives the service its own SID, so the login can be `NT SERVICE\SysLenseAgent` (D-053).
- **Contracts:** 13 `sql.*` batch kinds, their payloads (`SqlPayloads.cs`) and 13 SQL metric names. The contract
  version stays 1 (the change is additive).
- **Core:**
  - `QueryStoreAdvice` (SQL-CFG-001 text and `ALTER DATABASE` script);
  - `IndexComparison`: indexes present in some databases but missing in others with the same table, matched by
    definition.
- **Server:**
  - DuckDB tables `sql_waits`, `sql_requests`, `sql_queries`, `sql_job_runs`, `sql_backups`, `sql_errorlog` and
    `sql_snapshots`. SQL counters go into `metrics`.
  - Retention, including the new `Retention:QueryStatsDays` (90).
  - Queries for waits, top queries (4 orderings), blocking and long-running requests, job runs, backup summary,
    error log, and the latest snapshots (per database for indexes and fragmentation).
  - **SQL Server page:**
    - instances and their status;
    - SQL-CFG-001 with its script;
    - version, edition and memory tiles;
    - top waits and top queries;
    - blocking and long-running requests;
    - SQL Agent jobs and backups;
    - index overview, cross-database index differences and fragmentation;
    - the error log.
  - **Timeline:** page life expectancy, batch requests and SQL memory (total vs target) lanes.
  - **Overview:** SQL-CFG-001 and unreadable instances or missing permissions.
- **Tests:**
  - Unit tests: redaction, error log parsing and tailing (UTF-16, cycling), wait, counter and plan cache deltas,
    schedules, secret masking, discovery, the CLI config round trip, collectors with a fake reader (cursors,
    degraded paths, off-peak progress), Core advice and comparison, Server ingest, queries and retention, and UI
    rendering.
  - LocalDB integration tests run every query and collector against a scratch database, which is then dropped
    (D-061).
  - 460 tests pass.

#### Changed
- `DuckDbStore.ApplyRetentionAsync` takes `queryStatsDays`.
- `AgentCard` carries SQL hints.
- The Agent and the test projects exclude the SNI runtime and enable managed networking.

#### Deviations from the spec
- The plan cache is collected even where Query Store is on, and both are shown (D-055).
- The error log is read only for instances on the agent's machine, from the file (D-058).
- Extended Events are deferred (D-059).
- The SQL-CFG-001 advice and the index comparison are shown on pages; findings come in Phase 7 (D-063).
- Remote instances' old timestamps can be one hour off across DST changes (D-056).
### Phase 3 — IIS collector (2026-12-09)

#### Added
- **Agent IIS collector (`iis.logs`, SPEC §5.2), every 30 s:**
  - **Site discovery** from `applicationHost.config`. For each site it resolves the log folder, format, target and
    enabled fields, including custom fields. Site settings override `siteDefaults`.
  - Sites that cannot be collected say why: logging disabled, a non-W3C format, ETW-only logging, or server-wide
    central logging. No IIS installed is normal, not an error. An unreadable configuration marks the collector as
    degraded.
  - **Tailing:**
    - Logs are read incrementally from a persisted file and byte offset, opened with `FileShare.ReadWrite | Delete`.
    - Only complete lines are read; a line still being written waits for the next run.
    - Handles rollover to the next file (by name), files deleted by log cleanup, files truncated or replaced in
      place, `#Fields` changes mid-file and a UTF-8 BOM.
    - A locked file degrades the collector without losing the position.
    - The first run backfills 24 h (`BackfillHours`).
  - **Exactly-once:** each run commits the batches and every site's new position in one SQLite transaction
    (`IBatchStore.CommitAsync` and a new `collector_state` table). A minute is emitted only once it is complete:
    when a later minute has been seen, or 2 minutes after it ended. The saved position is the first line of the
    earliest open minute, so a restart neither loses nor repeats requests. On shutdown, open minutes are flushed.
  - **Normalisation:** ids in URLs become `{id}`, `{guid}`, `{hex}`, `{date}`, `{token}` or `{email}`
    (`/files/12345.pdf` → `/files/{id}.pdf`).
  - **Per-minute aggregates** (`iis.requests`): a site-total row plus per method + URL rows. Each row has the
    count, 2xx/3xx/4xx/5xx, time-taken avg/p95/max/sum, and bytes sent/received. Missing fields stay null, not
    zero. URLs past the top 200 per minute (ranked by total time) are folded into `{other}`.
  - **Per-client aggregates** (`iis.clients`): the top 50 clients by requests per minute, plus the 10 that took the
    most total time. Each has 4xx/404/5xx, total and max time, bytes, distinct URLs, top 5 URLs and the most common
    user agent. These are the evidence for request storms (APP-REQ-001) and scanners (SEC-BOT-001) in Phase 7.
    The client is the first `X-Forwarded-For` / `CF-Connecting-IP` address when that field is logged, otherwise
    `c-ip`.
  - **Raw samples** (`iis.samples`): the 5 slowest requests per minute, every 5xx (capped at 100 per minute) and
    every request over 5 s (capped at 200). Each sample says why it was kept.
  - **Sites snapshot** (`iis.sites`): for each site, configured and observed fields, missing useful fields,
    current file, bytes behind, lines parsed and rejected, and any problem. Sent when it changes, or hourly.
  - **Redaction in the agent (SPEC §12):**
    - Query strings keep only allow-listed keys (none by default).
    - User names are dropped unless `IncludeUserNames` is set.
    - E-mail addresses in sample URLs are masked.
    - User agents are truncated.
    - With `HashClientIps`, client IPs are replaced by an HMAC with a per-install salt.
- **Contracts:** four batch kinds and their payloads, plus `IisLogFields`, the W3C field ↔ `logExtFileFlags`
  table. The contract version stays 1, because the change is additive.
- **Core (pure, tested):**
  - `IisLoggingAdvice`: the IIS-CFG-001 text, the impact of each missing field, and the exact `appcmd` command.
    The command keeps every field the site already logs.
  - `IisTraffic`: buckets IIS per-minute totals into timeline series, aligned with the metric buckets.
  - `Units.Count`, `Units.Rate` and `Units.Milliseconds`.
- **Server:**
  - DuckDB tables `iis_requests`, `iis_clients`, `iis_samples` and `iis_sites`. Retention: aggregates follow
    metrics (396 days); samples and client rows, which contain addresses, follow raw samples (30 days).
  - Queries: per-minute totals (partial minutes merged), top URLs by total time, top clients by requests, time or
    404s (with their merged top URLs), slowest and 5xx samples, and the latest sites snapshot.
  - **Requests page:**
    - IIS-CFG-001 advice with the script, and summary tiles.
    - Top URLs by total time-taken, busiest clients, clients with the most 404s, slowest requests, and recent 5xx.
    - The IIS logging status of every site.
  - **Timeline:** "IIS requests" (req/s and 5xx) and "IIS time-taken" (p95 and average) lanes, shown when the
    agent has IIS.
  - **Overview:** each card warns about sites that miss useful fields.
- **Fixtures** (`tests/fixtures/iis`, anonymised):
  - an `applicationHost.config` with five site setups;
  - W3SVC2 logs with a `#Fields` change mid-file (no `sc-bytes` before 11:00), a malformed line, a 500, a scanner,
    an `X-Forwarded-For` proxy and a day rollover;
  - W3SVC1 logs with the default fields.
- **Tests:** 100 new, 372 in total. They cover:
  - parser, normaliser, redactor and config reader;
  - aggregation: p95, flush rules, URL folding, client caps, sample reasons and caps;
  - the file reader: partial lines, BOM, truncation, a file IIS holds open, an exclusively locked file;
  - the tail: rollover, resume, open-minute restart, partial line, truncation, deleted file, backfill window,
    field changes, a locked file, and 100,000 lines parsed in well under the 10 s limit;
  - the collector: one commit, redaction, restart without duplicates, shutdown flush, hashed IPs with a persisted
    salt, no IIS, a broken config, and the sites snapshot cadence;
  - the SQLite commit and state;
  - Core advice and traffic bucketing;
  - end to end: the real agent collector reads the fixtures, the server ingests them into DuckDB, and the queries
    and retention run on that data;
  - UI rendering of the Requests page, the IIS lanes and the Overview warning.

#### Fixed
- **Server CLI:** `agent add` and `agent set-key` stored a byte-order mark as part of the API key when Windows
  PowerShell 5.1 piped the key in (`'key' | syslense-server agent add …`). Every pull then failed with "Request
  headers must contain only ASCII characters". The mark is now stripped, and keys that are not printable ASCII are
  refused.

### Phase 2 — Server: ingest, DuckDB, basic UI (2026-12-09)

#### Added
- **Agent registry:** agents live in `<data>\server.json` (default data folder `%ProgramData%\SysLense\Server`).
  - Each agent has a stable id, a name, an https URL, a pinned certificate thumbprint (SHA-1 or SHA-256), a
    DPAPI-protected API key, an optional pull interval, and an enabled flag.
  - The file reloads on change, so CLI edits apply to a running server within seconds.
- **Pull scheduler (SPEC §6):**
  - One loop per enabled agent, every 2 minutes by default; agents are re-checked against configuration every 5 s.
  - Exponential back-off on failure (capped at 15 min) and an immediate catch-up while more data is pending.
  - Resumable cursors, with every page ingested in one DuckDB transaction.
  - Back-pressure: 1,000 batches per page and at most 20 pages per cycle.
  - Records gaps (data pruned on the agent before it was pulled), agent buffer resets (a reinstalled agent starts
    again from cursor 1), the initial backfill, and unreadable payloads as ingest events.
  - Readable errors for certificate pin mismatch, timeouts, unreachable agents, 401/403/429 responses and DPAPI
    failures.
- **DuckDB store** (`<data>\syslense.duckdb`):
  - Per-minute metrics, top processes, agent footprint, disk space, host snapshots, agent pull and health state,
    and ingest events.
  - Batch kinds it does not recognise are kept raw for later reprocessing.
  - Series queries merge split minutes, weighting each part by its sample count, sum across instances, and
    bucket to round times (average, min and max).
  - Retention runs every 6 hours: metrics 396 days, raw samples 30 days, unknown batches 90 days.
- **Web UI** (Blazor Server, https://127.0.0.1:7443, loopback only):
  - **Overview:** one card per agent with:
    - connection state (online / stale / offline / unreachable / pending / disabled), with reasons;
    - warnings for clock skew, failing collectors and a full agent buffer;
    - host details, 24 h sparklines (CPU, memory, disk latency, network), the fullest volume, and recent ingest
      events.
  - **Timeline:**
    - Lanes for CPU (total and busiest core), memory (used and committed, as % of RAM), disk latency (read and
      write) and network (in and out, in Mbps).
    - Each lane shows the average line over a min–max band, and breaks the line where data is missing.
    - Range presets (1 h–30 d), drag-to-zoom, zoom out, pan, hover readouts, and a server time / UTC toggle.
    - Up to 480 buckets per chart, chosen automatically.
  - Charts are server-rendered SVG plus one small local script (`wwwroot/js/timeline.js`). There are no
    third-party assets.
  - A strict CSP (`default-src 'self'`), plus nosniff, `X-Frame-Options: DENY`, no-referrer and
    `AllowedHosts=localhost`.
  - A self-signed UI certificate, generated on first start and stored DPAPI-protected. A store certificate can be
    configured instead.
- **CLI** (`syslense-server`):
  - `run` (the default)
  - `agent add | list | set-key | enable | disable | remove | test`
  - `help`
  - API keys are read from standard input or a no-echo prompt, never from arguments.
  - `agent test` shows the agent's health over the pinned connection.
- **Core:** these are pure and tested:
  - `TimeRange` (zoom, pan, zoom out), `BucketPolicy`, `AxisScale`, `TimeTicks` (time-zone aware),
    `SeriesPoint` / `Derived`, `DisplayTimeZone`.
  - `AgentStateEvaluator`, `RetryPolicy`, `Units`.
- `docs/SERVER.md` (run, register agents, configuration, data, security).
- **Tests:** 141 new, 272 in total.
  - Core timeline maths, health and formatting.
  - The DuckDB store: ingest of every kind, cursor skip, weighted merge, instance sums, bucketing, retention,
    reopen, and a check that appender rows roll back with the transaction.
  - End-to-end pulls against the real Agent API in memory: gzip, paging and back-pressure, gap, agent reset,
    wrong key, unreachable agent, and scheduler reconcile.
  - Options validation, URL and thumbprint rules, thumbprint pinning, a DPAPI round trip and tamper check, and the
    UI certificate.
  - The CLI parser and commands.
  - Chart geometry.
  - Full-host UI smoke tests: empty state, data rendering, security headers, no external assets, 404, invalid
    configuration, and agents picked up while running.

#### Fixed
- **Agent:** network totals were several times too high, because NDIS filter layers (QoS Packet Scheduler, WFP,
  Wi-Fi filter drivers) were counted as adapters of their own. They are now excluded using the `FilterInterface`
  flag from `GetIfTable2`. Integration tests check the native struct layout against .NET's interface ids.

#### Changed
- `Units.Duration` shows "1 min" from 60 s, instead of "60 s"–"89 s".

### Phase 1 — Agent: performance counters, storage, pull API (2026-12-08)

#### Added
- **Contracts (v1):** `BatchKinds`, `MetricNames`, payloads (`MetricsPayload`, `ProcessesPayload`, `DiskSpacePayload`,
  `HostSnapshotPayload`), API documents (`BatchPage`, `AgentHealth`) and the source-generated `ContractsJsonContext`.
- **Collectors (SPEC §5.1):** Each runs in its own failure-isolated loop with back-off and reports health.
  - Performance counters through PDH, with English names on any OS language: CPU total and busiest core, processor
    queue, available/committed memory and commit limit, pages/sec, page file %, and per-disk + total reads/writes,
    bytes, latency and queue.
  - Network bytes per adapter from cumulative counters, with exact per-minute totals and reset/wrap handling.
  - Top 10 processes by CPU and by private memory, w3wp → app pool, and the Agent's own footprint.
  - Fixed-volume free space every 15 minutes.
  - Hourly hardware/OS snapshot: CPU model, logical processors, RAM, OS build, uptime, last boot, time zone.
- **Local buffer:** SQLite at `%ProgramData%\SysLense\agent.db`.
  - WAL mode; cursors are monotonic and never reused.
  - 14-day retention and a 2 GB hard cap, pruning oldest first with incremental vacuum.
  - Pull audit table.
- **Pull API** (`GET /v1/health`, `GET /v1/batches`):
  - HTTPS only, with a pinned self-signed certificate.
  - API key stored as a SHA-256 hash; fails closed when no key is configured.
  - Optional mTLS with a thumbprint allow-list.
  - Per-IP rate limit, gzip, paging with gap detection, and an audit log of every pull.
- **CLI:** `install --server-subnet <cidr>` (service, certificate, API key, ACL'd data folder, LAN-only firewall
  rule), `status`, `api-key`, `uninstall [--purge]`, `run` and `help`.
- Single-file `win-x64` publish profile, and `docs/AGENT.md` (install, configuration, API reference).
- **Tests:** 124 new, 131 in total.
  - Aggregation, network deltas/resets/wraps, process CPU, app-pool parsing, counter mapping.
  - CIDR validation and CLI parsing, sc/netsh command building, config file editing, options validation, API keys.
  - The SQLite store: paging, kinds, age and size pruning, no cursor reuse.
  - Collectors with fakes, and runner isolation and health.
  - The API through TestServer: auth, paging, contract round-trip, 400s, gzip, 429, mTLS 403, audit.
  - Windows integration smoke tests against real PDH, processes, registry and volumes.

#### Changed
- The service name is now `SysLenseAgent` (display name "SysLense Agent"). The Phase 0 heartbeat placeholder was
  removed.

#### Verified manually
- The Agent ran in Development mode for 75 s: 0.34% average CPU, 70 MB working set and 23 MB private bytes.
- All five collectors reported OK, and the API returned 401 without a key.
- `/v1/batches` returned gzipped pages with consistent cursors.
- The single-file publish runs.
- `install` / `uninstall` were **not** run: they change the machine (service, firewall, certificate store).
  They need a test on a disposable Windows Server VM.

#### Deviations from the spec
- PDH instead of `System.Diagnostics.PerformanceCounter`, for non-English Windows (D-014).
- The ServerSizer logic was not available to port and was implemented from SPEC §5.1 (D-027).
- The Agent API port defaults to 7444, which the spec does not set (D-021).

### Phase 0 — Scaffold (2026-12-08)

#### Added
- `SysLense.sln` with the layout from SPEC §4:
  - `src/`: `SysLense.Contracts`, `SysLense.Core`, `SysLense.AI` (with `Prompts/`), `SysLense.Agent`
    (Worker Service + Windows Service host, exe `syslense-agent`), `SysLense.Server` (ASP.NET Core, exe
    `syslense-server`).
  - `tests/`: `SysLense.Core.Tests`, `SysLense.Agent.Tests`, `SysLense.AI.Tests` (xUnit v3 + FluentAssertions 7).
- Build configuration: `Directory.Build.props` (single TFM `net10.0`, nullable, warnings as errors, analyzers),
  `Directory.Packages.props` (central package versions), `tests/Directory.Build.props` (shared test packages and
  fixture copying), `global.json`, `nuget.config`.
- `.editorconfig`, `.gitignore`, `.gitattributes`.
- CI: `.github/workflows/ci.yml` (windows-latest; restore, Release build, test, TRX upload).
- `tests/fixtures/` with folders for IIS, SQL, perf, jobs, backups, event log and custom-log fixtures, plus
  anonymisation rules.
- Placeholders: `ContractVersion` (v1, `/v1` prefix), a no-op Agent heartbeat service, Server `GET /healthz`.
- Tests (7): layering/architecture guards, contract version, fixtures copied to test output, Agent host
  start/stop, stable service name.
- Docs: `docs/DECISIONS.md`, `docs/RULES.md` (catalogue stub), `THIRD-PARTY-NOTICES.md`, `README.md`.

#### Deviations from the spec
- FluentAssertions pinned to 7.2.2 because 8.x is not under a permitted licence (D-003).
- `global.json` opts `dotnet test` into Microsoft.Testing.Platform, which xUnit v3 needs on the .NET 10 SDK (D-004).
- Agent marked Windows-only by assembly attribute rather than a `-windows` TFM, to keep one TFM (D-006).
