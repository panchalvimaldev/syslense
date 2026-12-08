# SysLense — Project Specification

> Product name: SysLense.
> Supersedes the earlier "ServerSizer" spec — server sizing is now one module of this tool.

## 1. Purpose

One tool that does, automatically and **entirely on the customer's own infrastructure**, what a senior
engineer does by hand when a Windows / IIS / SQL Server system is slow or needs resizing:

1. **Collect** everything relevant from the server: Windows performance counters, IIS logs, SQL Server
   (queries, waits, memory, indexes, Agent jobs, backups), Windows event logs and custom application logs.
2. **Correlate** it on one timeline ("what happened at 10:29 on 25 Nov?").
3. **Detect** problems with deterministic rules (fast, explainable, no AI needed).
4. **Explain and recommend** using a **local LLM** (Ollama or any OpenAI-compatible local endpoint),
   producing prioritised, evidence-backed suggestions and ready-to-review scripts.
5. **Report**: health report, incident report for a time window, and a hosting **sizing report**.

**Nothing leaves the customer's network.** No telemetry, no cloud AI unless the user explicitly configures one.

### Target users
Small/mid software studios and in-house teams running .NET + IIS + SQL Server on Windows, often with
data-residency obligations (e.g. NHS, finance), who cannot send logs or SQL text to SaaS APM tools.

### Non-goals (v1)
- No automatic changes to servers or databases. The tool **recommends and generates scripts; humans run them.**
- No Linux/MySQL/PostgreSQL in v1 (keep collectors pluggable so they can be added).
- Not a replacement for full distributed tracing; v1 works from logs, counters and SQL DMVs, with optional
  lightweight app instrumentation later (§16 roadmap).

## 2. Architecture

Two deployables, so the production server never runs an LLM:

```
 ┌──────────────────────── Monitored server (Windows) ───────────────────────┐
 │  SysLense.Agent  (Windows service, tiny footprint)                         │
 │   ├─ Collectors: PerfCounters │ IIS W3C logs │ SQL Server │ EventLog │      │
 │   │              Custom logs │ Scheduled tasks │ Disk/volumes               │
 │   ├─ Local buffer: SQLite (rolling 14 days, size-capped)                   │
 │   └─ Read-only HTTPS pull API (API key + optional client cert), LAN only   │
 └───────────────────────────────────────────────────────────────────────────┘
                     ▲ pulls every N minutes (HTTPS, LAN)
 ┌──────────────── Analysis host (admin PC / small VM, same network) ─────────┐
 │  SysLense.Server (ASP.NET Core)                                            │
 │   ├─ Ingest + long-term store: DuckDB (Parquet archives)                   │
 │   ├─ Correlation engine (timeline, events, baselines)                      │
 │   ├─ Rule engine (deterministic findings, §8)                              │
 │   ├─ AI layer → local LLM via Ollama/OpenAI-compatible API (§9)            │
 │   ├─ Web UI (Blazor) + report generator (HTML/PDF)                         │
 │   └─ MCP server (localhost, read-only) for external AI clients (optional)  │
 └───────────────────────────────────────────────────────────────────────────┘
```

- One analysis host can monitor **multiple agents** (several servers).
- **Single-box mode**: for small setups the Server can run on the monitored machine with AI disabled or
  pointed at another machine's Ollama. Default install guidance: keep the LLM off the production server.

## 3. Tech stack

- **.NET 10 (LTS)**, C#, nullable enabled, warnings as errors. Single `TargetFramework` in `Directory.Build.props`.
- Agent: Worker Service (`Microsoft.Extensions.Hosting.WindowsServices`), `Microsoft.Data.Sqlite`,
  `System.Diagnostics.PerformanceCounter`, `System.Diagnostics.Eventing.Reader`, `Microsoft.Data.SqlClient`.
- Server: ASP.NET Core, **Blazor** (server-side) UI, **DuckDB.NET** for analytics storage, charts with a
  permissive-licence library (e.g. ApexCharts.Blazor / Blazor-ApexCharts, MIT) or custom SVG.
- AI: HTTP client for **Ollama** native API and **OpenAI-compatible** endpoints (LM Studio, llama.cpp server,
  Foundry Local, vLLM). Cloud providers allowed **only** via explicit opt-in config.
- MCP: official C# MCP SDK (`ModelContextProtocol` package) if licence-compatible; else minimal JSON-RPC.
- Tests: xUnit + FluentAssertions; Testcontainers is NOT available for Windows SQL — use a test SQL Server
  instance via connection string in CI secrets, plus recorded fixtures (DMV snapshots, IIS logs) for unit tests.
- Licences: MIT / Apache-2.0 / BSD only. List in `THIRD-PARTY-NOTICES.md`.

## 4. Solution layout

```
SysLense.sln
Directory.Build.props
src/
  SysLense.Contracts/     # DTOs shared by Agent and Server (versioned)
  SysLense.Agent/         # Windows service: collectors, local buffer, pull API, CLI (install/status)
  SysLense.Core/          # correlation, baselines, rule engine, sizing engine, report models (pure, testable)
  SysLense.AI/            # evidence packs, prompts, LLM clients, response validation
  SysLense.Server/        # ASP.NET Core host: ingest, DuckDB store, Blazor UI, reports, MCP server
tests/
  SysLense.Core.Tests/    # rules + correlation with fixtures
  SysLense.Agent.Tests/   # parsers (W3C, custom logs), counter aggregation
  SysLense.AI.Tests/      # evidence pack building, redaction, output validation (fake LLM)
  fixtures/               # sample IIS logs, DMV snapshots, perf CSVs, job history, backup logs
docs/
  SPEC.md
  RULES.md                # catalogue of rules (generated/kept in sync with code)
```

## 5. Agent — collectors

General rules: every collector is optional, independently enabled, failure-isolated (one failing collector
never stops others), and reports its own health. Timestamps stored in **UTC**; server time zone recorded.

### 5.1 Windows performance (from ServerSizer spec)
- Read every **5 s**, store **per-minute avg/min/max**.
- CPU total + per-core summary, processor queue length; memory available / committed / commit limit;
  paging file %; physical disk reads/writes/sec, bytes/sec, latency, queue length (total + per disk);
  logical disk free space (every 15 min); network bytes in/out per adapter via cumulative counters (exact
  totals; handle resets; exclude loopback/tunnel adapters).
- Top 10 processes by CPU and private memory every minute; map `w3wp.exe` → IIS app pool name.
- Hardware/OS snapshot hourly (CPU model, cores, RAM, OS version, uptime, last boot).

### 5.2 IIS logs
- Discover sites + log folders from `applicationHost.config` (site id → name → log dir → enabled fields).
- **Tail** W3C logs incrementally (track file + byte offset; open with `FileShare.ReadWrite`; handle
  rollover, `#Fields` changes mid-file, UTC timestamps).
- Store **per-minute aggregates** per site + normalised URL (`/Job/GetAutoDetailPDF`, ids → `{id}`):
  count, status buckets (2xx/3xx/4xx/5xx), time-taken avg/p95/max, bytes in/out.
- Store **raw samples** only for: slowest N requests per minute, all 5xx, and requests > threshold
  (default 5 s). Keep client IP (optionally hashed, §12), method, status, time-taken, bytes, user agent.
- Detect missing useful fields (`sc-bytes`, `cs-bytes`, `time-taken`, `cs-host`) and raise a finding with the
  exact fix.

### 5.3 SQL Server (read-only login; §12)
Every 15–60 s (configurable) unless stated:
- **Memory**: max/min server memory config, total/target server memory, page life expectancy, memory clerks
  (top), memory grants pending.
- **Waits**: delta of `sys.dm_os_wait_stats` (filter benign waits).
- **Running requests snapshot** (sp_WhoIsActive-style): session, database, wait type, duration, CPU, reads,
  blocking session, statement text (hashed + redacted), host/app name. Sample every 15 s.
- **Query performance**: if **Query Store** is on → hourly pull of top queries by CPU/duration/reads/executions
  with plan ids; else plan cache (`sys.dm_exec_query_stats`) deltas. Keep query hash, normalised text, stats.
  Offer a finding to enable Query Store (with script) when off.
- **Indexes (daily, off-peak)**: `dm_db_index_usage_stats` (seeks/scans/lookups/updates, heap row = index_id 0),
  missing index DMVs, index sizes; **weekly** fragmentation in `LIMITED` mode for indexes > 1000 pages;
  forwarded records for heaps (DETAILED, only for heaps under a size cap, off-peak).
- **Schema compare across databases** on the same server with matching table names (multi-tenant clones):
  which indexes exist in one database but not another.
- **Agent jobs**: definitions, schedules, history (incl. step messages), notification settings, owners;
  detect jobs that run concurrently.
- **Backups**: `msdb.dbo.backupset` (type, start/end, size, database) + config (recovery model).
- **Configuration snapshot (daily)**: edition, version, max server memory, MAXDOP, cost threshold,
  tempdb files, Query Store state per DB, database file sizes and growth settings, auto-shrink/close flags.
- **Error log**: new entries since last read (severity ≥ 16, I/O warnings, deadlock graphs if trace flag/XE).
- Optional: lightweight **Extended Events** session for deadlocks and queries > N seconds (create only with
  explicit consent — this is the only object the tool may create, and only via a documented script the user
  runs).

### 5.4 Windows Event Log
- System + Application: errors/warnings, unexpected shutdowns, disk/NTFS errors, .NET runtime errors,
  application crashes (WER), IIS/WAS events (app pool recycles, rapid-fail protection), Service Control
  Manager failures, SQL Server/Agent events.

### 5.5 Custom application logs (pluggable)
- Config-driven sources: folder + file pattern + format (`regex` with named groups, or JSON lines) + timestamp
  format + time zone + mapping to fields (`level`, `message`, `duration`, `entity`, `sizeBytes`…).
- Ship with built-in parsers/presets for:
  - **SqlBackupService** log format (job queued/started/completed, sizes, durations, upload speed, resources).
  - Generic `[yyyy-MM-dd HH:mm:ss] [LEVEL] message` logs.
- Multi-line support (stack traces).

### 5.6 Scheduled tasks
- Windows Task Scheduler tasks outside `\Microsoft\*`: action, triggers, last run result, next run.

### 5.7 Agent storage & API
- SQLite buffer at `%ProgramData%\SysLense\agent.db`, ACL Administrators + SYSTEM; rolling retention
  (default 14 days) and hard size cap (default 2 GB) with oldest-first pruning.
- Read-only HTTPS API (Kestrel, self-signed cert generated at install, thumbprint pinned by Server):
  `GET /v1/health`, `GET /v1/batches?since=<cursor>&kinds=...` (paged, gzip). API key required; optional
  client-certificate auth; bind address configurable (default: all LAN interfaces, firewall rule created by
  installer for a named remote subnet only).
- Footprint targets: **< 1% CPU average, < 100 MB RAM**, disk I/O negligible.

## 6. Server — ingest & storage

- Pull scheduler per agent (default every 2 min), resumable cursors, back-pressure, gap detection.
- **DuckDB** database per installation; hot data in tables, older data compacted to Parquet monthly.
- Retention defaults: per-minute metrics 13 months, raw samples 30 days, query stats 90 days (configurable).
- Baselines: per metric, per hour-of-week (e.g. "Mondays 10:00") rolling median + MAD for anomaly detection.

## 7. Correlation engine

- **Unified timeline**: every datum becomes either a metric point or an **event** (`timestamp`, `source`,
  `kind`, `severity`, `entity`, `attributes`).
- **Episode detection**: contiguous windows where a metric breaches baseline/thresholds (CPU > 60% for ≥ 3 min,
  PLE drops > 80%, disk latency p95 > 50 ms, 5xx burst, request time p95 > 3× baseline…).
- **Attribution** for each episode, ranked by overlap and magnitude:
  - IIS: which site/URL/client contributed most request time in the window (sum of time-taken).
  - SQL: which queries/sessions consumed CPU/reads in the window; blocking chains; waits that dominated.
  - Jobs/tasks/backups/custom-log jobs running in or just before the window.
  - Processes (w3wp per app pool, sqlservr, backup service…).
- Output: `Episode { window, symptoms[], suspects[] with evidence and confidence }` — the core input for both
  rules and AI.

## 8. Rule engine (deterministic findings)

Rules are small classes: `id`, `title`, `category`, `severity`, `Evaluate(context) → Finding[]`, each finding
with **evidence** (numbers, times, links to timeline) and a **recommended action** + optional **script**.
Rules must be explainable without AI. Thresholds configurable. Maintain `docs/RULES.md`.

Minimum rule set for v1 (each one was a real finding in the investigation that motivated this tool —
see §15 acceptance tests):

| Id | Rule |
|---|---|
| SQL-MEM-001 | `max server memory` unset (2147483647) on a server running other workloads; recommend a value (RAM − OS/apps p99 − headroom), script included |
| SQL-MEM-002 | Page life expectancy collapse (e.g. to < 300 s from a high baseline) → correlate with what ran |
| SQL-MEM-003 | Committed memory > physical RAM / paging activity while SQL holds near-total memory |
| APP-REQ-001 | **Request storm / N+1 pattern**: one client + one URL with ≥ X calls in Y minutes, small responses, rising time-taken (e.g. 978 × `GetComplianceReportDetail` in 15 min) |
| APP-REQ-002 | URL whose total time-taken dominates a CPU episode |
| APP-REQ-003 | Two endpoints doing the same job where one is much slower (e.g. `roomauditlog` vs `roomauditlogv3` called together on every sync) |
| APP-REQ-004 | Server calling itself over the public IP (loopback through public interface) — informational, note for binding/Cloudflare changes |
| SEC-BOT-001 | Scanner pattern: many 404s for backup/archive/dotfile paths from one IP; suggest blocking, request filtering, host-header bindings, CDN/WAF |
| SQL-IDX-001 | Heap (or index) with high full-scan counts in one database where a sibling database has a covering index that is heavily used (cross-DB comparison) → script to create missing indexes |
| SQL-IDX-002 | Indexes named like temp/test/delete that are actually heavily used → recommend rename (script), not drop |
| SQL-IDX-003 | Unused nonclustered indexes (no reads over ≥ 14 days of uptime, many writes) → drop candidate (script + recreate script) |
| SQL-IDX-004 | Maintenance rebuilding everything nightly / reorganising large low-fragmentation indexes; recommend thresholds (e.g. Ola IndexOptimize parameters) |
| SQL-IDX-005 | Heap with significant forwarded records (> 5%) → consider clustered key |
| SQL-JOB-001 | Agent jobs that fail silently (job success but error text in step message) or have failed recently (e.g. nightly TopUp failures) |
| SQL-JOB-002 | Overlapping heavy windows: index maintenance vs full backups vs integrity checks vs business hours |
| SQL-JOB-003 | Job history retention too small to investigate (history gone after < 7 days) |
| BKP-001 | Full backup taken before/during index maintenance → inflated differentials all day (diff size ≈ constant large value) |
| BKP-002 | Backup/compress/upload work during business hours; upload throughput; total duration vs start of business day |
| BKP-003 | Backup process memory healthy but system memory pressure during backups → file cache pressure; recommend write-through / SQL cap |
| SYS-CPU-001 | Sustained CPU bursts during business hours, with attribution |
| SYS-DSK-001 | Disk latency spikes with attribution (jobs, backups, queries) |
| SYS-DSK-002 | Volume free space trend and days-to-full |
| SYS-OS-001 | OS / SQL Server version end of support approaching (table of dates shipped with the tool, updatable) |
| IIS-CFG-001 | IIS log fields missing (`sc-bytes`, `cs-bytes`, `time-taken`, `cs-host`) |
| SQL-CFG-001 | Query Store off on user databases |
| NET-001 | Monthly transfer, peak Mbps, split web (IIS) vs non-web traffic |

Rules must be data-driven where possible (thresholds in config) and unit-tested with fixtures.

## 9. AI layer (local-first)

### 9.1 Providers
- Default: **Ollama** at `http://<analysis-host>:11434` (model configurable, e.g. Qwen, Llama, Gemma, Mistral
  families — no model weights shipped). Also any **OpenAI-compatible** local server.
- Cloud providers (OpenAI, Anthropic, Azure OpenAI) only via explicit opt-in with a visible "data leaves the
  network" banner and per-feature consent.
- AI is **optional**: the product is fully useful with rules + correlation alone.

### 9.2 Evidence packs (never raw dumps)
For each request to the LLM, build a compact, structured **evidence pack** (JSON/Markdown, token-budgeted):
episode/finding summary, key metrics with baselines, top attributed URLs/queries/jobs with numbers, relevant
config snapshot, relevant table/index definitions, and the rule findings already produced. Redaction (§12)
applied before the pack is built.

### 9.3 Uses
1. **Explain a finding / episode** in plain language for an engineer, and separately for a non-technical client.
2. **Prioritised action plan** across all findings: order by impact × effort × risk, with dependencies
   ("cap SQL memory before resizing RAM").
3. **Script drafting**: T-SQL / PowerShell / config snippets for a recommendation — always shown as a draft,
   with a "what this does / how to undo" note, never executed by the tool.
4. **Ask SysLense** chat: natural-language questions answered via **tool calling** against the analysis store
   ("What happened at 10:29 on 25 Nov?", "Which job overlaps the OCS full backup?", "Why are OCS
   differentials 1 GB?"). Tools are read-only query functions (same set as the MCP server, §10).
5. **Query review**: given a top query's text + plan summary + table/index definitions, suggest rewrites/indexes.
6. **Code-pattern hints** (optional): if the user points SysLense at a source folder, map hot URLs to controller
   actions and summarise likely causes (e.g. per-row AJAX calls). Read-only, local.

### 9.4 Guardrails
- Every AI statement that cites a number must reference evidence ids; responses are validated — numbers not
  present in the evidence are flagged "unverified".
- Model output is advisory; findings from rules remain the source of truth.
- Prompt templates versioned in `src/SysLense.AI/Prompts/`, with golden tests using a fake LLM.
- Timeouts, token budgets, and graceful degradation when the model is slow/unavailable.

## 10. MCP server (optional)

Read-only MCP server on the analysis host (binds to localhost by default) exposing the same tools used by the
in-app chat: `list_servers`, `get_timeline(window, sources)`, `get_episodes(window)`, `get_findings(filter)`,
`top_urls(window)`, `top_queries(window)`, `job_runs(window)`, `backup_runs(window)`, `index_usage(db, table)`,
`compare_indexes(table, dbs)`, `config_snapshot(server)`, `sizing(server, window)`. Lets users plug in any AI
client they trust (local or otherwise) under their own policy.

## 11. Web UI (Blazor) & reports

Pages:
- **Overview**: servers, health score, open findings by severity, last 24 h sparkline per resource.
- **Timeline**: zoomable multi-lane chart (CPU, RAM, PLE, disk latency, network, requests/sec, p95 time-taken)
  with event markers (jobs, backups, deploys, restarts, episodes). Click a window → "What happened here?"
  (correlation + AI explanation).
- **Findings**: list with severity, evidence, recommendation, script, status (open / accepted / done /
  dismissed with reason), and **verification** ("after you applied this, PLE stayed > X").
- **Requests**: top URLs by total time, storms, slowest samples, 4xx/5xx, bots.
- **SQL**: top queries, waits, memory, index usage/missing/unused/cross-DB compare, jobs, backups.
- **Sizing**: ServerSizer module — avg/p95/peak, growth, monthly transfer, recommended vCPU/RAM/disk/bandwidth
  with method lines and confidence; provider-neutral quote sheet.
- **Ask SysLense** (chat), **Settings** (agents, collectors, thresholds, AI provider, redaction, retention).

Reports (self-contained HTML, printable to PDF, `--anonymize` option):
1. **Health report** (all open findings, prioritised plan).
2. **Incident report** for a time window (timeline + attribution + explanation).
3. **Sizing report** for hosting providers (client-friendly).
4. **Before/after report** for a change (compare two windows).

## 12. Security & privacy

- **Read-only by design**:
  - SQL login needs only `VIEW SERVER STATE`, `VIEW ANY DEFINITION`, `VIEW DATABASE STATE` per DB, and read
    on `msdb` job/backup tables (ship a setup script that creates exactly this login/role). No `sysadmin`.
  - Agent never writes to monitored databases; the only optional object is the documented XE session (§5.3).
- **Redaction before storage and before AI**: literals in SQL text replaced with placeholders; URL query strings
  stripped or allow-listed; client IPs optionally hashed with a per-install salt; usernames removed from IIS
  logs by default; custom log fields redaction rules (regex).
- Secrets (SQL credentials, API keys) encrypted with DPAPI (LocalMachine) on Windows.
- Agent API: TLS, API key, optional mTLS, LAN-only firewall rule, rate limiting, audit log of pulls.
- Server UI: local accounts (or Windows auth), roles (viewer / admin), audit log of AI requests (what evidence
  was sent to which model).
- **No outbound network calls** except to configured agents and the configured LLM endpoint. Verify in tests.

## 13. Packaging & install

- Agent: single self-contained exe, `syslense-agent install --server-subnet 10.0.0.0/24` (creates service,
  cert, firewall rule, config), `status`, `uninstall`. Includes `syslense-agent sql-setup` that prints/runs the
  read-only login script.
- Server: self-contained exe or Windows service; `syslense-server` serves UI on https://host:7443.
  Installer checks for Ollama and offers model recommendations by available RAM/GPU.
- Zip releases per component; code signing later.

## 14. Phases (build in order; each ends with build + tests green, CHANGELOG entry, then STOP for review)

**Phase 0 – Scaffold**: solution, projects, Directory.Build.props, editorconfig, CI (windows-latest), fixtures folder.

**Phase 1 – Agent: perf counters + storage + pull API**: collectors §5.1, SQLite buffer, health, API (§5.7),
service install. Port proven logic from ServerSizer spec. Tests: aggregation, network deltas/resets.

**Phase 2 – Server: ingest + DuckDB + basic UI**: pull scheduler, cursors, storage, Overview + Timeline (metrics only).

**Phase 3 – IIS collector**: W3C tailing, normalisation, aggregates, samples, field detection. Tests with
fixture logs (field changes, locked files, rollover, missing sc-bytes).

**Phase 4 – SQL collector**: memory, waits, running requests, Query Store/plan cache, config, jobs, backups,
error log; read-only login script. Index collectors (usage, missing, fragmentation, heaps, cross-DB compare).

**Phase 5 – Event log, custom logs (with SqlBackupService preset), scheduled tasks.**

**Phase 6 – Correlation engine + baselines + episodes**; Timeline event markers; "What happened here?" without AI.

**Phase 7 – Rule engine + v1 rules (§8) + Findings UI + status/verification.** Acceptance tests §15 must pass.

**Phase 8 – Sizing module + reports** (health, incident, sizing, before/after; anonymize).

**Phase 9 – AI layer**: providers, evidence packs, redaction, explain/plan/script/chat with tool calling,
guardrails and validation, AI audit log. Fake-LLM tests.

**Phase 10 – MCP server** (read-only tools).

**Phase 11 – Hardening & release**: 7-day soak on a real IIS + SQL server (footprint, DB size, no outbound
calls), security review, installers, docs with screenshots.

## 15. Acceptance tests (the "Audim investigation" scenario)

Build a fixture set (anonymised) reproducing the investigation that motivated SysLense, and require the tool
to produce these findings **without human help** (rules + correlation; AI only for wording):

1. Recommends capping SQL Server max memory (unset; SQL total memory ≈ 26 GB of 32 GB; committed > physical).
2. Attributes the 25-Nov 10:29–10:41 CPU episode (~70% on 8 threads) to `GET /ComplianceReport/GetComplianceReportDetail`
   from one client: ~978 calls, ~5,450 s total time-taken, max ~206 s, ~6 KB responses → APP-REQ-001.
3. Flags `roomauditlog` (avg ~2.8 s) called alongside `roomauditlogv3` (avg ~0.6 s) on each sync → APP-REQ-003.
4. Identifies scanner 45.148.10.14 (~2,000 requests in 25 min, all 404, backup-file paths) → SEC-BOT-001.
5. Detects AudimConsoleOCS full backup at 04:00 overlapping index maintenance at 04:00, and constant ~1.1 GB
   OCS differentials vs tens of MB on sibling DBs → BKP-001 + SQL-JOB-002, recommends moving the full after maintenance.
6. Detects the nightly index job rebuilding everything (large post-04:00 log backups) and, after switching to
   threshold-based maintenance, the ~40 min spent reorganising ~10%-fragmented 2.7–4 GB indexes → SQL-IDX-004
   with a recommended `FragmentationLevel1` of ~20.
7. Detects `tblIN_Audit` heap with ~2,100 full scans/day in OCS while AudimConsole/NHS have heavily used
   covering indexes (`Temp_ToDelete1/2`) → SQL-IDX-001 (create script) + SQL-IDX-002 (rename, not drop).
8. Reports forwarded records ≈ 0% → no clustered-index change needed (SQL-IDX-005 not raised).
9. Flags failing nightly "Schedule TopUp" jobs → SQL-JOB-001; and short job history retention → SQL-JOB-003.
10. Flags Windows Server 2016 end of support (Jan 2027) → SYS-OS-001.
11. Flags missing IIS `sc-bytes`/`cs-bytes` before they were enabled → IIS-CFG-001.
12. Sizing report: ~7%/20%/90% CPU (avg/p95/peak), RAM peak ~31 GB of 32, ~196 GB/month transfer (~31 GB web),
    disk ~1.15 TB growing ~300 GB/yr → recommends 6–8 vCPU, 32 GB RAM, ~2 TB NVMe, 300 GB+/month.

## 16. Roadmap (post-v1)
- Optional lightweight .NET instrumentation (OpenTelemetry) for per-request SQL attribution.
- Linux agents (nginx/Apache logs, PostgreSQL/MySQL collectors).
- Change tracking (deployments, config changes) as timeline events.
- Scheduled report emails; Teams/Slack/email alerts.
- Multi-tenant "studio" mode for agencies managing many client servers.
