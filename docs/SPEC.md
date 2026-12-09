# SysLense — Product Specification (v1, simplified)

## 1. What SysLense is

SysLense is a small tool you install on a **Windows server running IIS and/or SQL Server**. It quietly
collects data in the background for as long as you like (a day, a week, a month). When you click
**Analyse**, it produces **one clear report** that tells you:

- how much CPU, RAM, disk and bandwidth the server really uses (average / busy time / peak),
- **when** the server had bad moments (CPU spikes, memory pressure, SQL Server cache drops, slow disk, slow requests),
- **what caused each bad moment** (which web requests, SQL queries, jobs, backups or processes were running),
- **what to change**, with evidence and ready-to-review scripts,
- what size of server it needs (for buying or moving hosting).

It does automatically what an experienced engineer does by hand: collect for a while, find the bad moments,
look at what was running at that time, and work out the cause and the fix.

**Everything stays on the server.** No cloud, no telemetry. An optional local AI (e.g. Ollama on another PC
on the same network) can be used to write the explanations in plainer language.

### 1.1 Scope: a general-purpose product
SysLense must work on **any** Windows/IIS/SQL Server installation. It must contain **no knowledge of any
particular customer, application, database, table, URL, job name or in-house tool**. Everything comes from
what it discovers on the server, plus the user's own settings.

### 1.2 Keep it simple
v1 deliberately does **not** include: monitoring many servers from one place, a chat interface, an MCP
server, alerting, user roles, long-term (multi-month) history, change tracking, or Linux. Don't build them.

## 2. How it works

```
 Windows server
 ┌──────────────────────────────────────────────────────────────┐
 │ SysLense Agent  (Windows service, tiny)                      │
 │   collects every few seconds → local SQLite buffer           │
 │                                                              │
 │ SysLense App    (Windows service, local web page)            │
 │   imports from the Agent → analysis store (DuckDB)           │
 │   "Analyse" button → findings + report                       │
 │   https://localhost:7443  (or from another PC on the LAN)    │
 └──────────────────────────────────────────────────────────────┘
           │ optional: http://<other-pc>:11434  (local AI, Ollama)
```

- **One installer** installs both services on the **same server** and opens the web page. That is the default
  and only supported setup in v1.
- The Agent and App are separate processes so the collector stays tiny and never stops because of analysis
  work. (They already exist from Phases 1–5; the App's import uses the Agent's API over localhost.)
- Analysis runs **only when the user clicks Analyse** (or on an optional daily schedule), never continuously.
- **The AI model never runs on the monitored server.** If AI is enabled, it points to an Ollama/OpenAI-compatible
  endpoint on another machine. Without AI, everything still works.

## 3. Tech stack (unchanged from Phases 0–5)

.NET 10, C#, Worker Services, SQLite (Agent buffer), DuckDB (App store), ASP.NET Core + Blazor (UI),
`Microsoft.Data.SqlClient`, xUnit. Licences MIT / Apache-2.0 / BSD only.

## 4. What it collects (built in Phases 1–5)

All collectors are optional, read-only and fail-safe (a missing source never stops the others).

| Source | What | How often |
|---|---|---|
| Windows | CPU, memory (available, committed), page file, disk IOPS/throughput/latency, disk free space, network bytes in/out (exact totals), top processes, IIS app pool per w3wp | every 5 s → stored per minute as avg/min/max |
| IIS logs | per-minute counts and response times per site + URL pattern, slow requests, errors, 404 bursts per IP; detects missing log fields | tails log files continuously |
| SQL Server | memory (max/total/target, page life expectancy), waits, running queries (sampled), top queries (Query Store or plan cache), Agent jobs + history, backups, configuration, error log | 15–60 s; heavier checks once a day |
| SQL indexes | index usage (incl. heaps), missing indexes, compare indexes on same-named tables across databases, fragmentation (weekly, off-peak), forwarded records for heaps | daily / weekly, off-peak |
| Windows events | errors/warnings, crashes, app pool recycles, unexpected shutdowns | continuous |
| Custom app logs | any text/JSON log the user configures (regex or JSON mapping); optional "job" detection (start/end lines) so in-house batch jobs appear like SQL Agent jobs | continuous |
| Scheduled tasks | non-Microsoft tasks, last result, next run | hourly |

**Custom log presets:** only generic formats (Serilog, NLog, log4net, `[timestamp] [LEVEL] message`, JSON lines).
Anything else is user configuration (a config file plus a "Test parse" button on the Settings page).
No presets for specific in-house tools.

**Retention:** 45 days by default (configurable), size-capped. Older data is deleted.

## 5. The analysis (Phases 6–7)

When the user clicks **Analyse** for a chosen period (last 24 h / 7 days / 14 days / custom):

### 5.1 Step 1 — Find the bad moments
Detect windows where something was clearly wrong, compared with the server's own normal level during the
period (median) and fixed sensible limits:
- CPU high for ≥ 3 minutes (e.g. > 60% or > 3× normal)
- memory pressure (available memory very low, committed > physical, heavy paging)
- SQL Server cache drop (page life expectancy falls sharply)
- disk response time spikes
- slow web responses or error bursts

### 5.2 Step 2 — Find what was running at that moment
For each bad moment, rank the likely causes by how much they overlapped and how big they were:
- web requests (which site/URL/client used most request time),
- SQL queries and blocking (which queries used most CPU/reads; long waits),
- SQL Agent jobs, backups, scheduled tasks, custom-log jobs that ran during or just before,
- processes (which app pool, SQL Server, other programs).

### 5.3 Step 3 — Run the checks (rules)
Fixed, explainable checks. Each produces a **finding**: what was found, the evidence (numbers and times),
why it matters, what to do, and a script where useful. Thresholds are configurable. All checks are generic.

| Id | Check |
|---|---|
| SQL-MEM-001 | SQL Server max memory not set while the server runs other things → recommend a value + script |
| SQL-MEM-002 | SQL Server cache drops (page life expectancy collapses) → what caused it |
| SQL-MEM-003 | Memory overcommitted / paging while SQL Server holds almost all RAM |
| APP-REQ-001 | Request storm: one client calls one URL hundreds of times in minutes with rising response times (likely one call per row) |
| APP-REQ-002 | One URL dominates request time during a CPU spike |
| APP-REQ-003 | Two endpoints always called together where one is much slower (e.g. old and new API versions) |
| SEC-BOT-001 | Scanner: many 404s for backup/archive/hidden-file paths from one IP → how to block |
| SQL-IDX-001 | Table scanned constantly in one database while the same table in a sibling database has a heavily used index → create-index script |
| SQL-IDX-002 | Index named like temp/test/delete but heavily used → rename, don't drop |
| SQL-IDX-003 | Unused index (no reads, many writes, enough uptime) → drop candidate + recreate script |
| SQL-IDX-004 | Index maintenance doing too much (rebuild everything nightly, or long reorganise of lightly fragmented big indexes) → better thresholds |
| SQL-IDX-005 | Heap table with many forwarded records → consider a clustered index |
| SQL-JOB-001 | SQL Agent job failing (or reporting success with errors in the step output) |
| SQL-JOB-002 | Heavy jobs overlapping each other or business hours (index maintenance vs full backups vs integrity checks) |
| SQL-JOB-003 | Job history kept too short to investigate problems |
| BKP-001 | Full backup taken during/before index maintenance → large differential backups all day |
| BKP-002 | Backup work (backup, compress, upload) running into business hours |
| BKP-003 | Memory pressure during backup/compress/upload work → write-through and SQL memory cap advice |
| SYS-CPU-001 | CPU bursts during business hours, with the cause |
| SYS-DSK-001 | Disk slow-downs, with the cause |
| SYS-DSK-002 | Disk filling up → days until full |
| SYS-OS-001 | Windows / SQL Server version near or past end of support (date table shipped with the tool) |
| IIS-CFG-001 | IIS logs missing useful fields (bytes sent/received, time taken, host) → how to enable |
| SQL-CFG-001 | Query Store switched off → script to enable |

### 5.4 Findings the user knows about
Each finding can be marked **"Expected — ignore"** with an optional note (e.g. "disk usage is known and fine").
Ignored findings are hidden from future reports (but listed at the end as "ignored by you").

## 6. The report (Phase 8)

One self-contained HTML page (prints to PDF), generated by **Analyse**:

1. **Summary** — 5–10 lines: overall state, the top 3 things to do.
2. **Resource usage** — table of average / busy time (95th percentile) / peak for CPU, RAM, disk activity,
   disk latency, network; monthly data transfer (web vs other); disk space and growth. Simple charts.
3. **Bad moments** — each with time, what happened, what caused it (ranked), and a small chart.
4. **Findings** — ordered by importance: what, evidence, why it matters, what to do, script.
5. **Server size needed** — recommended vCPU / RAM / disk / bandwidth with a one-line reason each
   (sizing rules: RAM = peak use + 25–30% headroom, taking SQL Server's real need into account; vCPU so
   busy-time CPU stays under ~65%; disk = used + growth + headroom; bandwidth = monthly transfer × 1.5).
6. **Ignored findings** and **data coverage** (period, gaps, which sources were available).

Options: **Anonymise** (replace server, site, database, IP and user names with generic labels) so the report
can be sent to a hosting provider or a client.

## 7. Web page (keep it small)

Four pages only:
- **Home** — collection status (running since, sources OK/missing), **Analyse** button with period picker,
  list of past reports.
- **Report** — the report above, with "Mark as expected" on each finding.
- **Timeline** — one zoomable chart (CPU, RAM, SQL cache, disk latency, requests/s) with markers for bad
  moments, jobs and backups. Clicking a bad moment shows its causes.
- **Settings** — SQL Server connection (read-only login), which sources to collect, custom log sources
  (+ Test parse), business hours, thresholds, retention, AI endpoint (optional).

Login: Windows authentication (local Administrators) — nothing else.

## 8. Optional local AI (Phase 9)

- Off by default. When on, it uses an **Ollama or OpenAI-compatible endpoint on another machine**.
- Used for exactly two things:
  1. **Plain-English summary** at the top of the report.
  2. **"Explain more"** on a finding: a longer explanation and, for slow queries, rewrite/index ideas.
- It receives only a short, structured summary of the evidence (never raw logs), with names/IPs/SQL literals
  redacted. Numbers in its answer that are not in the evidence are flagged as unverified.
- If the AI is off or unavailable, the report is still complete (findings come from the checks, not the AI).

## 9. Security & privacy

- **Read-only.** SysLense never changes the server, IIS or databases. Scripts are shown, never run.
- SQL Server: a dedicated **read-only login** (VIEW SERVER STATE, VIEW ANY DEFINITION, VIEW DATABASE STATE,
  read on msdb job/backup tables). Setup script provided. No sysadmin needed.
- No outbound connections except to the optional AI endpoint.
- Secrets encrypted with Windows DPAPI. Data folder readable by Administrators/SYSTEM only.
- SQL text literals and URL query strings are redacted before storage; client IPs can be hashed (setting).

## 10. Installation

- One installer (or zip + `syslense install`): installs both services, creates the data folder, shows the
  SQL read-only login script, opens the web page.
- `syslense status` / `syslense uninstall`.
- Footprint target for both services together while collecting: **< 1–2% CPU average, < 200 MB RAM**.
  Analysis may use more for a short time when the user clicks Analyse.

## 11. Phases

Phases 0–5 are done (scaffold, agent, storage/import, IIS, SQL, event log/custom logs/scheduled tasks).

**Phase 5.1 – Simplify and make generic**
- Remove anything specific to one customer or application (names, URLs, presets, fixtures).
  Remove any in-house tool presets; keep only the generic log presets (§4).
- Set the default deployment to "both services on the same server" (§2); the App imports from the local Agent.
- Hide or remove anything outside v1 scope (§1.2): multi-server management UI, MCP, chat, roles, mTLS/client
  certificates, long-term Parquet archiving. Don't delete working code that v1 still needs; remove what only
  adds complexity.
- Add a "no customer names" guard test that scans `src/` for the forbidden names list.
- Build + tests green, list every change, stop.

**Phase 6 – Bad moments and causes** (§5.1, §5.2) + the Timeline page.

**Phase 7 – Checks and findings** (§5.3, §5.4) + "Mark as expected".

**Phase 8 – Report, sizing and Home page** (§6, §7): Analyse button, period picker, HTML/PDF report, anonymise.

**Phase 9 – Optional local AI** (§8).

**Phase 10 – Installer and real-world test**: one installer, 7-day test on a real IIS + SQL Server machine
(check footprint, data size, no outbound connections, report quality), README with screenshots.

Each phase: build + tests green, CHANGELOG entry, then stop for review.

## 12. Acceptance tests

### 12.1 Reference scenario (synthetic data, made-up names)
Fixtures in `tests/fixtures/reference-scenario/`: generated or fully anonymised; made-up names only
(`TenantA`, `TenantB`, `TenantC`, `/reports/detail`, `/api/sync/v1` …); IPs only from documentation ranges
(`192.0.2.0/24`, `198.51.100.0/24`, `203.0.113.0/24`). Product code must never reference fixture names.

Server: 8 logical CPUs, 32 GB RAM, Windows Server 2016, three IIS sites, three SQL databases with the same
schema. Clicking Analyse on 14 days of data must produce, without human help:

1. SQL Server max memory not set; SQL holding ~26 of 32 GB; memory overcommitted → SQL-MEM-001/003.
2. A SQL cache drop, with what ran just before it → SQL-MEM-002.
3. A 13-minute business-hours CPU spike (~70%) caused by one client calling one report URL ~1,000 times
   with rising response times (max ~200 s) → APP-REQ-001 + SYS-CPU-001.
4. Old and new API versions always called together on mobile sync, old one ~5× slower → APP-REQ-003.
5. A scanner IP: ~2,000 requests in 25 minutes, all 404, backup-file paths → SEC-BOT-001.
6. One database's full backup starting with nightly index maintenance; its differentials ~1 GB all day vs tens
   of MB for the others → BKP-001 + SQL-JOB-002.
7. Index maintenance rebuilding everything nightly (variant 1) / ~40 minutes reorganising ~10%-fragmented
   multi-GB indexes (variant 2) → SQL-IDX-004 with better thresholds.
8. A heap table scanned ~2,000 times/day in TenantC while TenantA/B have heavily used covering indexes named
   like temp indexes → SQL-IDX-001 (script for TenantC) + SQL-IDX-002 (rename in TenantA/B).
9. Forwarded records ≈ 0% → SQL-IDX-005 not raised.
10. A nightly Agent job failing every night → SQL-JOB-001; job history too short → SQL-JOB-003.
11. An in-house backup tool (configured as a custom log source) compressing/uploading during memory pressure
    and running into business hours → BKP-003 + BKP-002.
12. Windows Server 2016 end of support → SYS-OS-001. Missing IIS byte fields → IIS-CFG-001.
13. Sizing: ~7% / 20% / 90% CPU (avg / busy / peak), RAM peak ~31 of 32 GB, ~196 GB/month transfer (~31 GB web),
    disk ~1.15 TB growing ~300 GB/year → recommends 6–8 vCPU, 32 GB RAM, ~2 TB SSD/NVMe, 300 GB+/month.

### 12.2 Generalisation check
A second, different synthetic scenario (single database, 16 cores, no SQL Agent jobs, Serilog JSON app logs,
no problems except one slow query) must produce a short, correct report: no false alarms from the reference
scenario's checks, and the slow query found.
