# SysLense — status inventory (Phase M1, updated after M2)

Written for Phase M1 (SPEC §10), 2026-12-11. It lists everything that exists after Phases 0–5.1, at commit
`205d0d2` on `main`. For each part it says how complete and tested it is, and proposes **Keep / Adapt /
Park / Delete**. It also maps the existing collectors and data to the Collector (SPEC §4) and to the
Toolbox checks (SPEC §5).

Nothing in `src/` or `tests/` was changed in this phase. **Phase M2 applies this file once you approve
it**, including any changes you make to the verdicts or the open questions in §8.

| Verdict | Meaning |
|---|---|
| **Keep** | Used as it is. |
| **Adapt** | Reused, but reshaped: renamed, moved, extended or cut down. |
| **Park** | Kept in the repo but not wired into the product (no page, no service). No new work. Phase H decides whether to use it or delete it. |
| **Delete** | Removed in M2. It stays in git history. |

---

## 0. After Phase M2 (2026-12-11)

M2 applied this inventory. Sections 1–9 below are the M1 snapshot, kept as written; this section says what
changed. Details: CHANGELOG "Phase M2", DECISIONS D-083 to D-091.

**Decisions on the open questions (§8):**

| Question | Decision | Done in M2 |
|---|---|---|
| Q1 — one process or two | Two services, Agent + App (D-087) | Kept as is |
| Q2 — ingest or on demand | Continuous for IIS / SQL jobs / events / logs / tasks; on demand only for gaps (D-087) | Kept; App store also size-capped (D-088) |
| Q3 — running requests | Current filter, threshold 500 ms (D-085) | `LongRunningMs` = 500 |
| Q4 — saving log sources | App writes `agent.json`; Agent validates on reload, keeps the old config if invalid; file writable by Administrators and the Agent's account (SYSTEM) only (D-086) | Settings Save/Remove, `AgentConfigWriter`, `LiveAgentOptions` |
| Windows sign-in | Phase H; UI on 127.0.0.1 by default | Default unchanged (127.0.0.1; other addresses need `Ui:AllowRemote`) |

**Risks of §7, now:**
1. **Advisory — fixed.** `Microsoft.Bcl.Cryptography` pinned to 10.0.16 (D-083); `dotnet list package
   --vulnerable --include-transitive` is clean for every project. Still to do on each machine: install .NET
   runtime/SDK 10.0.16 or later (the runtime up to 10.0.15 has the same advisory; this machine has 10.0.12).
2. **Flaky test — fixed at the root** (D-084). SQL Server evicted the test's plan under memory pressure before
   the test read it; the test now keeps the plan in use while reading. 20 of 20 full runs of the Agent test
   assembly passed.
3. **Footprint — measured,** see §0.1.
4. **App store size cap — done** (`Retention:MaxSizeMb` = 2048, D-088).
5. **UI authentication** — Phase H, as decided.

**Verdicts applied:**
- **Deleted:** `SysLense.AI` (+ tests); the Timeline, Requests, SQL Server and Events & logs pages,
  `RequestTable`, `SampleTable`, `Sparkline`, `TimeRangeQuery`, zoom in `timeline.js`, and their UI tests.
- **Adapted:** Overview (24 h charts, health check placeholder); the log wizard became the Settings log source
  editor with Save; new Health check placeholder page. The queries behind the deleted pages stay for Phase T;
  their data is now tested on the queries.
- **Guard tests:** `NoCustomerNamesTests` now also forbids `BackupTool` and `/api/sync/v2`. The new
  `NoOutboundConnectionsTests` runs the real Agent and App through a collection and pull cycle and fails on
  any connect, DNS lookup or HTTP request outside this machine (D-090).

### 0.2 After Phase T — Toolbox (2026-12-11)

All 20 checks of §5 exist (`SysLense.Server/Toolbox`, logic in `SysLense.Core/Toolbox`), with the developer page
`/dev/toolbox`. The gaps listed in §5 are closed:
- p95 statistics, transfer per month and disk growth;
- worst minutes and periods;
- scanner path classes;
- IIS bindings and request filtering (collected with the sites snapshot);
- other RAM users;
- job overlaps and "succeeded with error text";
- the backup list and differential trend;
- temporary-looking index names;
- `CommandLog` (collected; job history as the fallback);
- size per heap;
- the support-date table.

Details: CHANGELOG "Phase T", D-092 to D-094. Tests: 738 in total (Core 225, Agent 370, Server 143), all
passing; the Server toolbox tests run every check on an empty store and on synthetic data for every source.

### 0.3 Before Phase H — checks requested after Phase T (2026-12-11)

**Large-data performance (`ToolboxPerformanceTests`, trait `Category=Performance`).**

- **Data:** 45 days of synthetic data in one DuckDB store (default `Storage:MemoryLimitMb` = 1024):
  - 4,989,600 IIS request rows (77 a minute) and 1,296,000 client rows;
  - 907,200 counter samples (14 counters every 60 s);
  - hourly disk space.
- **Load:** 15.2 s. Every check runs over the full 45 days and must finish in under 30 s.
- **Machine:** the development machine (8 logical CPUs), Release build.

| Check | Time | Limit |
|---|---|---|
| `iis_traffic` | 0.22 s | 30 s |
| `iis_requests_window` | 0.28 s | 30 s |
| `find_spikes` (cpu) | 0.14 s | 30 s |
| `find_spikes` (network) | 0.32 s | 30 s |
| `resource_summary` | 1.83 s | 30 s |
| `iis_scanners` (new rule, below) | 1.03 s | 30 s |

**Confirmation of the Phase M2 items.**

| Item | Result | Evidence |
|---|---|---|
| Redaction test passes 20 runs in a row | **20 / 20 passed** (LocalDB present each time, so never skipped) | `PlanCache_AndStatementTexts_AreRedacted`, run 20 times one after another on 2026-12-11 |
| Agent CPU and memory | **0.15% CPU average; 98 MB average and 112 MB peak working set** (targets < 1% and < 150 MB) | §0.1, measured 2026-12-11 over 20 minutes; the Agent code has not changed since |
| Web UI localhost-only by default | **Yes.** `Ui:BindAddress` defaults to `127.0.0.1`. The App refuses to start on any other address unless `Ui:AllowRemote` = true. | `ConfigurationTests.Defaults_AreValid_AndKeep45Days` and `NonLoopbackBind_IsRefused_UnlessExplicitlyAllowed` |

**Other changes.**
- **`/dev/toolbox`:** now off by default. It is on only in the Development environment or with `Ui:DevToolbox` = true. A default Production setup returns 404 for it; the test `DevToolbox_Is404_InADefaultProductionSetup` checks this.
- **Scanner rule (D-093):** a client counts as a scanner only with **≥ 50** not-found errors within **10 minutes** AND **≥ 80%** of its requests in that period being 404s. Both numbers and the window are configurable: `Toolbox:ScannerMinNotFound`, `Toolbox:ScannerMinNotFoundPct` and `Toolbox:ScannerWindowMinutes`.
- **Separate commits for M2 and T:** not done. Both phases are already in the pushed commit `04ec4a9`. They touch the same files, and no M2-only state was saved, so a split would need a force-push of `main`.

### 0.4 After Phase H — Health check (2026-12-12)

SPEC §6 is built: 22 rules ([RULES.md](RULES.md)), the report with HTML export and Anonymise, Copy for AI,
server notes, the optional daily run, the Overview card and the Windows sign-in. Decisions: D-095 to D-103.

**Verified.**

| What | Result |
|---|---|
| `dotnet build -c Release` / `dotnet test` | 0 warnings, 0 errors / **786 of 786 passed**, none skipped |
| Reference scenario (SPEC §11.1, items 1–13) | Every item found |
| Healthy server with one slow query (§11.2) | That finding and no other |
| No outbound connections (§11.3) | Passes, now including a health check, AI text and export |
| In a browser (scenario data) | Run, report, Copy for AI text, mark as expected, saving settings |
| Windows sign-in (loopback, this machine) | 401 without credentials, 200 for the current account, 403 outside `Ui:AllowedGroups` |

**Known limits.**
- **Synthetic data only.** Report quality on a real server is for Phase R.
- **Windows sign-in** was not tested over a network or in a domain. The copy button's clipboard step was not
  tested either.
- **Sizing near a boundary:** a burst average of about 71% instead of 70% gives "8 vCPU" instead of "6–8 vCPU".
- **Not anonymised:** job names, custom log source names, URL paths, column names and file paths (D-103).
- **Worst moments** can list up to three similar nights of the same kind.
- **Reference scenario:** the report also shows two findings that §11.1 does not list, both correct: SQL Server
  2016 out of support, and two heavy jobs that overlap.

### 0.5 Phase R — Installer and release (2026-12-12, in progress)

| Part of SPEC §9–§11 | State |
|---|---|
| Release zip, `syslense install` / `status` / `uninstall` | Built. File handling and the launcher tested here; the packaged App ran and served a report |
| Real install, update and uninstall (§11.3) | **Passed** in CI on a throwaway Windows Server 2025 (commit `e62beee`): services, sign-in, 127.0.0.1 only, no outbound connection, port kept on update, nothing left after uninstall. SQL Server was not read there (no service on the runner) |
| `dotnet build` / `dotnet test` | 0 warnings / 803 of 803 passed on the development machine |
| CI on GitHub | Green since `e62beee`. It had failed since Phase 2 because of one test's setup (Query Store capture mode) |
| Release workflow (attestation, draft release) | Written, not run yet |
| README, LICENSE, SECURITY, CONTRIBUTING | Done |
| 7 days on two real servers | **To do.** Steps and targets: [REAL-WORLD-TEST.md](REAL-WORLD-TEST.md) |
| First GitHub release | To do, after the real-world test |

### 0.1 Agent footprint (SPEC §4: < 1% CPU average, < 150 MB RAM)

Measured 2026-12-11 on the development machine: 8 logical CPUs, 15.8 GB RAM, IIS (W3SVC) and SQL Server
Express running. `syslense-agent run`, Release build, every collector on with default intervals, data in a temp
folder. Its pull API was called every 2 minutes as the App does (`/v1/health` and `/v1/batches`). Sampled every
15 s for 20 minutes; CPU is averaged after the first 2 minutes of start-up.

| Measure | Result | Target | |
|---|---|---|---|
| CPU, average, share of the whole machine | **0.15%** (12.8 CPU-seconds in 1,081 s) | < 1% | Met |
| CPU, same, as a share of one core | 1.18% | – | For reference |
| CPU at start-up (first 2 minutes) | 6.7 CPU-seconds | – | One-off (PDH, process list, first SQL/IIS reads) |
| Working set, average / peak | **98 MB / 112 MB** | < 150 MB | Met |
| Private bytes, average / peak | 34 MB / 49 MB | – | |

- No collector failed during the run; the buffer grew to 2.6 MB.
- **Limits:** 20 minutes, not an hour; little IIS traffic and a near-idle SQL Express; the Agent alone. The App
  (Blazor + DuckDB with `Storage:MemoryLimitMb` = 1024) was not measured: SPEC §4's targets apply to the
  Collector. A 7-day measurement on real IIS + SQL Server machines is part of Phase R.
- Script and raw samples: not kept in the repo (developer scratch); the method is above.

---

## 1. Summary

- **Size:** 20,300 lines in `src/` (152 files), 7,700 lines of tests, 648 test cases.
- **What works today:** two Windows services on one server.
  - **Agent:** collects counters, IIS logs, SQL Server, Windows events, custom logs and scheduled tasks
    into a local SQLite buffer, and serves them on 127.0.0.1.
  - **App:** imports that data into DuckDB and shows a Blazor UI.
- **What fits the new design:** almost all of the collection and storage code is directly useful. Most
  Toolbox checks (SPEC §5) can be built on data and queries that already exist.
- **What does not exist yet:** checks as classes, rules, findings, the report, Copy for AI, server notes,
  Windows authentication, the three-page UI, and the installer.
- **Out of scope:** the empty AI project, the Timeline page and the three detail pages
  (Requests / SQL Server / Events & logs). Their queries move into checks. There is no chat, MCP,
  multi-server management or correlation engine left to remove; Phase 5.1 already removed multi-server
  management and mTLS.

**Build and test state today (no changes made):**
- **The build fails (blocker for M2).** Since about 2026-12-10, NuGet reports a high-severity advisory
  (GHSA-jhxf-6qff-p2jg) for `Microsoft.Bcl.Cryptography` 10.0.15, a transitive dependency of
  `Microsoft.Data.SqlClient` 8.0.0. Warnings are errors, so restore fails for SysLense.Agent and both
  Agent and Server test projects.
  - **Fix in M2:** pin a patched version in `Directory.Packages.props` (transitive pinning is on), or
    update SqlClient.
- **Tests:** against the existing binaries, 648 tests; 647–648 pass.
  - `SqlReaderIntegrationTests.PlanCache_AndStatementTexts_AreRedacted` fails intermittently: the plan
    cache on LocalDB is sometimes empty when it is read. It failed in 2 of 4 runs today.
  - **In M2:** make the test seed its own plan cache entry and retry, or skip when the cache is empty.
- **Footprint:** last measured in Phase 1 only: 0.34% CPU, 70 MB working set, Agent alone, counters only.
  - The new targets are stricter: **< 1% CPU and < 150 MB RAM** (was 1–2% / 200 MB).
  - Both services with all collectors running have never been measured. **This is a risk** (§7).

---

## 2. Architecture today vs SPEC §2

| SPEC §2 part | What exists | Verdict |
|---|---|---|
| Collector (background) | `SysLense.Agent` service: 11 collectors → SQLite buffer (`agent.db`, 14 days, 2 GB cap) → loopback HTTPS pull API | **Keep**, see open question Q1 |
| Storage for analysis | `SysLense.Server` (the App) pulls every 120 s into DuckDB (`syslense.duckdb`, 45 days) | **Keep** (retention needs the size cap, §7) |
| Toolbox (~20 checks) | No check classes. Many of the queries exist in `DashboardQueries*` and `DuckDbStore*` | **Adapt**: queries become checks (Phase T) |
| Health check | Nothing (two "advice" helpers exist in Core) | new (Phase H) |
| Web UI (3 pages) | 6 pages + log wizard; no login (loopback only) | **Adapt** (§3.4) |

SPEC §2 says to read on demand whatever already lives on the server, "if existing code already ingests some
of these, keep whichever is simpler". All the sources (IIS logs, msdb, DMVs, event logs, Task Scheduler,
custom logs) are **already ingested incrementally and tested**. The simpler path is to keep that ingest and
add on-demand reads only for the few facts that are missing (§5, "gap" column). Q2 asks you to confirm this.

---

## 3. Inventory

Columns:
- **Lines:** source lines.
- **Tests:** test methods (theories count once).
- **Completeness:** **Done** = works and is tested end to end; **Partial** = works but parts are missing;
  **Stub** = a placeholder only.

### 3.1 `SysLense.Agent` (10,180 lines; tests: 245 methods in `SysLense.Agent.Tests`)

| Component | Files | Lines | Tests | Completeness | Verdict | Notes |
|---|---|---|---|---|---|---|
| Host, collector runner, health registry, backoff | `AgentHost`, `Collectors/Collector*`, `Collection/Backoff` | 330 | 14 | Done | **Keep** | Each collector is isolated, so a failing source never stops the others. |
| Perf counters (PDH, English names, 5 s → per minute) | `PerfCountersCollector`, `CounterCatalog`, `MinuteAggregator`, `PdhCounterSource` | 380 | 11 + integration | Done | **Keep** | Covers every Windows counter in §4. |
| Network (adapter totals, 5 s) | `NetworkCollector`, `CumulativeDeltaTracker`, `WindowsNetworkSource` | 230 | 8 + integration | Done | **Keep** | Exact byte totals from cumulative counters. |
| Top processes (60 s, w3wp → app pool, own footprint) | `ProcessesCollector`, `ProcessCpuTracker`, `AppPoolName`, `WindowsProcessSource` | 290 | 7 + integration | Done | **Keep** | Also measures the Agent's own CPU and RAM, which is useful for the footprint check. |
| Disk space (15 min) | `DiskSpaceCollector`, `WindowsVolumeSource` | 60 | 1 + integration | Done | **Keep** | Data for "disk filling up" and for disk growth. |
| Host snapshot (hourly) | `HostSnapshotCollector`, `WindowsHostInfoSource` | 70 | 1 + integration | Done | **Keep** | OS, CPU, RAM, uptime, time zone. The SQL version comes from `sql.status`. |
| IIS logs (30 s tail) | `IisCollector`, `Iis/*` (parser, tail, aggregator, URL normaliser, redactor, config reader) | 1,400 | 54 | Done | **Keep**, plus a small **Adapt** | Per-minute aggregates per site and URL pattern, per-client aggregates (top 50 a minute, with top URLs and 404s), slow and error samples, and the logged fields per site. The **gap** for `iis_config`: bindings and request-filtering extensions are not read yet. |
| SQL activity (15 s) | `SqlActivityCollector`, `SqlReader`, `SqlProcessing`, `SqlTextRedactor`, `SqlErrorLog` | 2,030 | 41 + 8 integration | Done | **Keep**, plus a small **Adapt** | Counters (page life expectancy, total/target memory, memory grants pending, …), waits, running requests, memory clerks (5 min), plan cache / Query Store top queries (hourly) and the error log. Requests are only kept when long-running (≥ 1 s), blocked or blocking. §4 says "running requests sampled every 15 s": **decide in M2** whether to also keep short requests (Q3). |
| SQL inventory (1 min loop) | `SqlInventoryCollector` | 160 | 6 (shared) | Done | **Keep** | Configuration (daily), jobs and steps (5 min), incremental job history and backup history from msdb. Kept history can be longer than msdb's own, which helps "job history too short". |
| SQL indexes (off-peak) | `SqlIndexCollector` | 130 | shared | Done | **Keep** | Index usage including heaps, missing indexes, fragmentation and forwarded records, bounded to an off-peak window. |
| SQL setup and instance management CLI | `SqlCli`, `SqlMapping` (setup script), `SqlInstanceRegistry`, `SqlTarget` | 800 | in CLI and processing tests | Done | **Adapt** | The setup script already grants exactly §8 (VIEW SERVER STATE, VIEW ANY DEFINITION, VIEW DATABASE STATE, SELECT on the msdb job and backup tables). Moves into the Settings page in Phase H; the CLI can stay. |
| Windows event log (30 s) | `EventLogCollector`, `EventClassifier`, `WindowsEventLogSource` | 390 | 11 | Done | **Keep** | Crashes, app pool recycles, unexpected shutdowns, disk errors, classified by provider and id (works on any OS language). |
| Custom app logs (30 s) | `AppLogCollector`, `AppLogs/*`, `AppLogCli` | 840 | 26 | Done | **Keep**, plus an **Adapt** | Regex or JSON mapping, generic presets only, job start/end detection. Sources are added today with `applog-add` from a JSON file; this moves to Settings plus a "Test" button (§3.4). |
| Scheduled tasks (60 s) | `ScheduledTasksCollector`, `TaskXml`, `TaskRunTracker`, `TaskSchedulerSource` | 690 | 21 | Done | **Keep** | Non-Microsoft tasks, triggers in words, last result, next run, and observed runs. |
| Local buffer | `SqliteBatchStore`, `StorageMaintenanceService` | 540 | 9 | Done | **Keep** | 14 days, 2 GB cap, oldest deleted first. |
| Pull API on 127.0.0.1 (Kestrel, pinned certificate, API key, rate limit, audit) | `Api/*` | 500 | 13 | Done | **Keep**, unless Q1 says merge | The only network listener the Agent has. |
| Agent CLI: install / uninstall / status / api-key / run | `AgentCli`, `CommandLine`, `SystemCommands`, `AgentConfigFile` | 590 | 9 | Partial | **Adapt** | Becomes `syslense install / status / uninstall` in Phase R (§9). It already sets up the service SID, certificate, key and data folder ACL. `uninstall` must also delete data by default (§9). |
| Data folder ACL | `DataDirectorySecurity` | 40 | — | Done | **Keep** | Administrators and SYSTEM only (§8). |

### 3.2 `SysLense.Contracts` (1,310 lines)

| Component | Lines | Completeness | Verdict | Notes |
|---|---|---|---|---|
| Batch kinds (28), payload records, metric names (31), JSON source generation context | 1,200 | Done | **Keep** | The data model the checks will read. |
| `LocalAgentLink`, `AgentHealth`, `BatchPage`, contract version | 140 | Done | **Keep** (Q1) | Only needed while there are two processes. |

### 3.3 `SysLense.Core` (2,235 lines; tests: 89 methods in `SysLense.Core.Tests`)

| Component | Lines | Tests | Completeness | Verdict | Notes |
|---|---|---|---|---|---|
| `Formatting/Units` | 100 | used widely | Done | **Keep** | Bytes, rates, durations. |
| `Text/TextRedactor` | 110 | 5 | Done | **Keep** | The base for Copy for AI and Anonymise redaction (§6.3, §6.4). |
| `Logs/*` (format, presets, values, jobs, wizard) | 1,250 | 27 | Done | **Keep** | Custom log parsing, job pairing and the "Test parse" logic. Presets are generic only. |
| `Sql/SqlAnalysis` | 140 | 4 | Done | **Adapt** | Query Store off (becomes a rule) and "same table, different indexes across databases" (becomes part of `sql_index_usage` and the sibling-index rule). |
| `Iis/IisLoggingAdvice` | 60 | 4 | Done | **Adapt** | Becomes the "IIS log byte fields missing" rule, with the `appcmd` script. |
| `Iis/IisTraffic` | 90 | 6 | Done | **Adapt** | Per-minute request series; reuse for `iis_traffic` and the Overview requests/s chart. |
| `Health/AgentState`, `RetryPolicy` | 140 | 17 | Done | **Adapt** | Online / stale / unreachable states. Simplify to the Overview's "collection status" (running since, sources OK or missing). |
| `Timeline/*` (time range, buckets, axis scale, display time zone, count series) | 330 | 20 | Done | **Adapt** | Not a timeline engine: it is chart math and time-range handling. Needed by the Overview 24 h charts, the report charts and the `from,to` parameters of checks. |
| Architecture tests, fixtures test, **"no customer names" guard test** | — | 6 | Done | **Keep** | Add the new fixture names (`BackupTool`, `/api/sync/v2`) to the guard list in M2. |

### 3.4 `SysLense.Server` — the App (6,230 lines; tests: 81 methods in `SysLense.Server.Tests`)

| Component | Lines | Tests | Completeness | Verdict | Notes |
|---|---|---|---|---|---|
| Local Agent discovery, client, pull, scheduler | `Agents/*`, `Ingest/*`: 610 | 12 | Done | **Keep** (Q1) | Cursor-based, idempotent; detects gaps and resets (used for "data collected: gaps"). |
| DuckDB store and ingest mapping | `Storage/*`: 1,900 | 30 | Done | **Keep**, plus an **Adapt** | 25 tables. Retention is 45 days by age only; **add the size cap** (§4). |
| Dashboard queries | `Dashboard/*`: 620 | via UI tests | Done | **Adapt** | Top URLs, busiest clients, 404 clients, slowest requests, top waits and queries, blocking, jobs, backups, indexes, events, tasks, log jobs, the 24 h series. These become the data access behind the Toolbox checks (§5). |
| Hosting (Kestrel, CSP, loopback-only UI, self-signed UI certificate) | `Hosting/*`: 340 | in UI tests | Partial | **Adapt** | §7 asks for **Windows authentication** (Negotiate) on localhost, with LAN as an option. Today there is no login and the UI is loopback-only. |
| Secrets (DPAPI) | 50 | in LocalAgent tests | Done | **Keep** | §8. |
| Configuration and validator | 240 | 11 | Done | **Adapt** | Add business hours, thresholds and server notes (§7 Settings) when they are built. |
| `syslense-server status` | `Cli/*`: 225 | 6 | Done | **Adapt** | Merges into `syslense status` (Phase R). |
| UI: Overview (`/`) | 210 | in UI tests | Partial | **Adapt** | Keep collection status, host details and 24 h sparklines. Add SQL memory / page life and requests/s charts and the latest health check summary (Phase H). |
| UI: Timeline (`/timeline`) and `timeline.js` (drag to zoom) | 180 | in UI tests | Done | **Delete** | Out of scope (AGENTS: no timeline). Keep the chart components and Core chart math. |
| UI: Requests (`/requests`), SQL Server (`/sql`), Events & logs (`/events`), plus `RequestTable` and `SampleTable` | 1,140 | in UI tests | Done | **Delete** (as pages) | Not among the three pages. Their content returns as check output (Phase T developer page) and in the report (Phase H). The queries are kept (see Dashboard queries). |
| UI: Log source wizard (`/logs/wizard`) | 300 | in UI tests | Done | **Adapt** | Becomes the custom log part of Settings, with "Test". Today it generates JSON for `syslense-agent applog-add`; Settings will need a way to save the source (Q4). |
| Chart components (`TimelineChart`, `Sparkline`, `ChartGeometry`), `MainLayout`, `app.css` | 520 | in UI tests | Done | **Keep** / **Adapt** | Charts kept. The navigation is cut down to Overview, Health check and Settings. |

### 3.5 `SysLense.AI` and `SysLense.AI.Tests`

| Component | Lines | Completeness | Verdict | Notes |
|---|---|---|---|---|
| `SysLense.AI` (an assembly marker only) and its architecture test | 6 + 13 | Stub | **Delete** | No built-in AI (§1.2). Copy for AI is plain text built in Core (Phase H). |

### 3.6 Docs, fixtures, repository

| Item | Verdict | Notes |
|---|---|---|
| `docs/SPEC.md`, `AGENTS.md` | **Keep** | The source of truth (v3). |
| `docs/DECISIONS.md`, `CHANGELOG.md` | **Keep** | Append new entries. Decisions that refer to the old phase numbers stay as history. |
| `docs/AGENT.md`, `docs/SERVER.md` | **Adapt** | Merge into the README sections §9 asks for: what it collects, where data lives, how to verify. |
| `docs/RULES.md` (33 lines, all "planned") | **Adapt** | Rewrite to the §6.2 rule list in Phase H. |
| `docs/examples/example-archiver.json` | **Adapt** | Rename to the spec's fixture name `BackupTool` when the reference scenario is built. |
| `tests/fixtures/*` (IIS, event log, tasks, custom logs) | **Keep** | Synthetic, with documentation IPs. The empty `backups/`, `jobs/`, `perf/` and `sql/` folders are filled when the reference scenario is built (§11). |
| `THIRD-PARTY-NOTICES.md` | **Keep** | All dependencies are MIT / Apache-2.0 / BSD / public domain. |
| Licence, `SECURITY.md`, `CONTRIBUTING.md` | missing | Phase R (§1.1, §9). The product licence must be Apache-2.0. |

---

## 4. Collector mapping (SPEC §4)

| §4 item | Existing source | Status |
|---|---|---|
| CPU | `cpu.total.pct`, `cpu.core.max.pct` (counters, 5 s → per minute avg/min/max) | ✅ |
| Processor queue | `cpu.queue.length` | ✅ |
| Memory available, committed | `mem.available.bytes`, `mem.committed.bytes`, `mem.commit_limit.bytes`, `mem.pages.per_sec` | ✅ |
| Page file | `paging.usage.pct` | ✅ |
| Disk IOPS / throughput / latency / queue | `disk.reads\|writes.per_sec`, `disk.read\|write_bytes.per_sec`, `disk.read\|write_latency.ms`, `disk.queue.length` (per disk) | ✅ |
| Free space (15 min) | `perf.diskspace` (fixed volumes, 900 s) | ✅ |
| Network bytes in/out per adapter, exact totals | `perf.network` (cumulative counters → deltas, per adapter) | ✅ |
| Top processes, incl. IIS app pool per w3wp | `perf.processes` (60 s, top 10 by CPU and private bytes) | ✅ |
| SQL total/target memory, page life, memory grants pending (15–60 s) | `sql.counters` (15 s) | ✅ |
| SQL max server memory setting | `sql.config` (daily and on restart) plus `sql.memory` (5 min) | ✅ The setting is read daily, not every 60 s. That is enough, because the setting rarely changes, and a restart triggers a re-read. |
| SQL running requests sampled every 15 s (session, DB, wait, duration, CPU, reads, blocking, redacted text) | `sql.requests` (15 s) | ⚠️ Only long-running (≥ 1 s), blocked or blocking requests are kept (Q3). |
| Hardware / OS / SQL version snapshot hourly | `host.snapshot` (hourly), `sql.status` (hourly and on change) | ✅ |
| Retention 45 days, size-capped, oldest first | App: 45 days by age. Agent buffer: 14 days plus 2 GB cap | ⚠️ App size cap missing (D-079). |
| < 1% CPU, < 150 MB RAM | Measured once in Phase 1, Agent only | ⚠️ Re-measure both services with every collector on (§7). |

**Collected today beyond §4.** Kept because each one feeds a §5 check from stored history:
- IIS log aggregates (`iis_*`);
- SQL waits, top queries, jobs, job history, backups, error log, indexes and fragmentation;
- Windows events, custom logs and scheduled tasks.

§2 would allow reading these on demand instead (Q2).

---

## 5. Toolbox mapping (SPEC §5)

**Effort:** S = wrap an existing query; M = new query on existing data, or a small new read;
L = new source or new logic.

| Check | Data it can use today | What already exists | Gap | Effort |
|---|---|---|---|---|
| `server_overview` | `host_snapshots`, `sql_snapshots` (status), `iis_sites`, `agent_state`, `ingest_events` | Overview card queries; gap and reset events | Collection period, gaps and sources as one result | S |
| `resource_summary(from,to)` | `metrics`, `disk_space`, `sql.counters`, network totals | 24 h series and sparklines; `Units` | p95 per metric; transfer per month (web vs other: IIS bytes vs adapter totals); disk growth | M |
| `find_spikes(from,to,metric,top)` | `metrics` | Bucketed series in `Core/Timeline` | Worst-minute and worst-period ranking (simple top N, not a correlation engine) | M |
| `iis_traffic(from,to)` | `iis_requests`, `iis_sites` | Requests totals; `IisTraffic`; IIS-CFG-001 field check | GB per day and busiest hours | S |
| `iis_requests_window(from,to,site?)` | `iis_requests`, `iis_clients`, `iis_samples` | Top URLs by total time, busiest clients, slowest requests, recent 5xx | — | S |
| `iis_scanners(from,to)` | `iis_clients` (404s per client, top URLs), `iis_samples` | "Clients with the most 404s" | Classify backup, archive and hidden-file paths | S |
| `iis_config` | `iis_sites` (log format, fields, folder) | `IisConfigReader` (applicationHost.config) | **Bindings** (bare IP, all unassigned) and **request filtering** (risky extensions): read on demand from applicationHost.config | M |
| `sql_memory` | `sql.memory`, `sql.config`, `sql.counters`, `host_snapshots`, `process_samples` | SQL page tiles (max memory "not set", total vs target) | "Other RAM users" from top processes | S |
| `sql_top_queries(from,to,by)` | `sql_queries` (Query Store and plan cache, hourly) | Top queries by CPU / duration / reads / executions | — | S |
| `sql_running_samples(from,to)` | `sql_requests` | Blocking and longest-running lists | Depends on Q3 | S |
| `sql_jobs(from,to)` | `sql_snapshots` (jobs), `sql_job_runs` | Job outcomes, failed steps with messages, history depth | Overlaps; "success with error text" | M |
| `sql_backups(from,to)` | `sql_backups` | Last full / diff / log per database | Per-backup list and differential size trend | S |
| `sql_index_usage(db?,table?)` | `sql_snapshots` (indexes) | Heaps, unused, missing; cross-database differences (`SqlAnalysis`) | "Temp-looking names" heuristic (generic name patterns only) | M |
| `sql_index_maintenance(from,to)` | `sql_job_runs` (step messages), `sql_snapshots` (fragmentation) | — | **Ola Hallengren `CommandLog`**, read on demand when it exists, with job history as the fallback | L |
| `sql_heaps(db?)` | `sql_snapshots` (fragmentation: heaps, forwarded records) | Heaps with forwarded records on the SQL page | Size per heap | S |
| `sql_config` | `sql_snapshots` (config: MAXDOP, cost threshold, Query Store, recovery, files and growth, risky settings) | Configuration tiles; SQL-CFG-001 | — | S |
| `windows_events(from,to)` | `win_events` | Counts per category, filtered lists | — | S |
| `scheduled_tasks` | `snapshots` (task list), `task_runs` | Task list with triggers, last result, next run | — | S |
| `custom_log(source,from,to)` | `applog_entries`, `applog_minutes`, `snapshots` (source status) | Source status, job runs, warnings and errors | — | S |
| `end_of_support` | `host_snapshots` (OS), `sql_snapshots` (version) | — | **Support-date table shipped with the tool** (Windows and SQL Server) | M |

**Totals:** 13 small, 6 medium, 1 large. The general Toolbox contract is new: a check class with name,
description, typed parameters, a result with a summary, top-N caps, and `available: false` plus a reason.
So is the hidden developer page (Phase T).

---

## 6. Health check, UI and release (SPEC §6–§9): what exists

| Area | Exists | Missing (phase) |
|---|---|---|
| Rules → findings (§6.2) | Two advice helpers (Query Store off, IIS fields missing); `RULES.md` list | All rules, thresholds, business hours (H) |
| Report, HTML export, Anonymise (§6.3) | `TextRedactor` and IIS IP hashing as building blocks | Everything else (H) |
| Sizing (§6.3.5) | — | All of it (H) |
| Copy for AI (§6.4) | Redaction building blocks | Text builder and UI (H) |
| Server notes (§6.5) | — | All of it (H) |
| Scheduled daily health check (§6.1) | — | (H) |
| Three-page UI, Windows authentication (§7) | Overview (partial), log wizard, chart components | Health check and Settings pages; Negotiate authentication (M2 / H) |
| "No outbound connections" test (§1.1, §11.3) | Not present. Code review: the only connection the product makes is App → Agent on 127.0.0.1 | Test in M2. Loopback must be allowed, or Q1 removes it. |
| Installer, `syslense install/status/uninstall`, signed release (§9) | Separate Agent install/uninstall/status; App `status`; no App service installer | (R) |

---

## 7. Risks and known issues

1. **The build fails on the NuGet advisory** for `Microsoft.Bcl.Cryptography` 10.0.15 (via SqlClient
   8.0.0). The first step of M2 is to pin a patched version.
2. **A test is flaky:** `PlanCache_AndStatementTexts_AreRedacted` (LocalDB plan cache empty). Fix in M2.
3. **The footprint is not re-measured.** The targets are tighter (< 1% CPU, < 150 MB) and two processes
   run: a Kestrel Agent and a Blazor App holding DuckDB with a 1 GB memory limit. **In M2:** measure both
   over an hour with every collector on. If they are over:
   - lower the DuckDB memory limit;
   - lengthen the SQL and IIS intervals;
   - or answer Q1 with "merge".
4. **The App store has no size cap.** Retention is by age only (D-079); §4 requires a size cap.
5. **The UI has no authentication.** It is loopback-only today; §7 asks for Windows authentication.

---

## 8. Open questions (please decide before M2)

- **Q1 — One process or two?**
  - **Two (recommended for now):** keep the Agent and App as two services linked over 127.0.0.1. This is
    working, tested code, and §3 says "Worker Service(s)" and "don't re-architect working parts".
    "One install" (§9) is a packaging matter for Phase R.
  - **One:** merge them into a single service (collectors writing straight to the store). This removes
    the pull API, certificates and API key (about 1,300 lines). It is simpler long-term, but it is a large
    change.
- **Q2 — Ingest or on demand?** Keep the existing incremental ingest for IIS logs, msdb, the event log,
  tasks and custom logs, and read on demand only for the gaps in §5. This is recommended, as the simpler
  path under §2's "keep whichever is simpler".
- **Q3 — Which running requests to keep?** Today: only those ≥ 1 s, blocked or blocking.
  - **Recommended:** keep this filter, but lower the threshold to 500 ms, so storage stays small and
    `sql_running_samples` still shows what mattered.
  - **Alternative:** store every running request each 15 s.
- **Q4 — How does Settings save a custom log source?** The App writing to the Agent's `agent.json`
  (admin-only) breaks the Agent's read-only API rule (D-073), but not §1.1, because it is SysLense's own
  configuration. **Recommended:** the App writes the Agent's configuration file, and the Agent reloads it.

---

## 9. Proposed Phase M2 work list (from the verdicts above)

1. Pin the patched `Microsoft.Bcl.Cryptography`; fix the flaky plan-cache test.
2. **Delete:**
   - `SysLense.AI` and `SysLense.AI.Tests`;
   - the Timeline, Requests, SQL Server and Events & logs pages, `RequestTable`, `SampleTable` and the
     zoom code in `timeline.js`;
   - their UI tests.
3. **Reduce the UI to three pages:**
   - Overview (current content plus the 24 h SQL memory / page life and requests/s charts);
   - Health check (placeholder until Phase H);
   - Settings (the log source wizard moved here; other sections are placeholders).
4. **Guard test:** add `BackupTool` and `/api/sync/v2` to the forbidden fixture names.
5. **Add the "no outbound connections" test.** Run the Agent and App against fake sources, record every
   socket connect attempt, and allow loopback only.
6. Add the size cap to the App's DuckDB retention.
7. Measure the footprint of both services; record it in DECISIONS.
8. **Docs:** CHANGELOG, DECISIONS (the answers to Q1–Q4), and an update to this file.

Windows authentication can go in M2 (with the UI change) or in Phase H; it is your choice.
