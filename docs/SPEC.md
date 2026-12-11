# SysLense — Product Specification (v3: free, trusted, simple)

## 1. What SysLense is

A **free, open-source** tool you install on a **Windows server running IIS and/or SQL Server**. It records
performance data quietly in the background. Whenever you want, you run a **Health check** and get a clear
report: how the server is really doing, when it struggled and why, what to change (with scripts), and what
size of server it needs.

It works the way an experienced engineer would: collect for a while, look at the data with a set of checks,
find the bad moments, see what was running at that time, and suggest fixes.

**For admins:** a free, trustworthy health check of their servers.
**For developers:** install on the servers that run your apps, see how they behave, find slow parts.

### 1.1 Trust principles (non-negotiable)
1. **Nothing leaves the server.** No cloud, no telemetry, no update checks, no AI calls. Verifiable: the
   product makes **no outbound network connections**.
2. **Read-only.** It never changes Windows, IIS or SQL Server. Scripts are shown as suggestions, never run.
3. **Least privilege.** SQL Server access through a dedicated read-only login (setup script provided).
4. **Light.** Background collection < 1% CPU and < 150 MB RAM. Clean uninstall removes everything.
5. **Open source** (Apache-2.0), signed releases, readable code, documented data stored.

### 1.2 Scope
- **General-purpose:** any Windows Server + IIS and/or SQL Server. No knowledge of any particular customer,
  application, database, table, URL, job or in-house tool is ever built in.
- **Simple:** one server, one install, three pages (Overview, Health check, Settings).
- **AI:** none built in. Optional **"Copy for AI"** produces a redacted text summary the user can read and
  choose to paste into any AI assistant they already trust (§6.4). SysLense itself never contacts an AI.
- **Not in v3:** chat, built-in AI, multi-server, alerting, user roles, long-term history, Linux, plug-ins.

## 2. Parts

```
 Windows server (one install)
 ┌──────────────────────────────────────────────────────────────┐
 │ Collector     background counters (every 5 s → per minute)   │
 │ Toolbox       ~20 read-only checks                           │
 │ Health check  runs the checks + fixed rules → report         │
 │ Web UI        Overview │ Health check │ Settings (localhost) │
 └──────────────────────────────────────────────────────────────┘
```

Only data that isn't already stored somewhere is collected continuously (performance counters, SQL memory /
page life expectancy, sampled running queries). Everything else is read **on demand** from where it already
lives: IIS log files, SQL Server DMVs and `msdb`, Windows event logs, Task Scheduler, user-configured log files.
If existing code already ingests some of these, keep whichever is simpler.

## 3. Tech stack
Keep what exists (.NET 10, Worker Service(s), SQLite and/or DuckDB, ASP.NET Core + Blazor,
`Microsoft.Data.SqlClient`, xUnit). Don't re-architect working parts. Licences MIT / Apache-2.0 / BSD only.

## 4. Collector
- Windows counters every 5 s, stored per minute (avg/min/max): CPU, processor queue, memory available and
  committed, page file, disk IOPS / throughput / latency / queue, free space (15 min), network bytes in/out
  per adapter (cumulative counters → exact totals), top processes (incl. IIS app pool per w3wp).
- SQL Server every 15–60 s: total/target memory, max server memory setting, page life expectancy, memory
  grants pending; running requests sampled every 15 s (session, DB, wait, duration, CPU, reads, blocking,
  redacted statement text).
- Hardware / OS / SQL version snapshot hourly.
- Retention 45 days (configurable), size-capped, oldest deleted first.

## 5. Toolbox (read-only checks)

Each check: a C# class with a name, description, typed parameters, read-only implementation, and output =
structured result + short text summary. Fast (< 10 s typical), output capped (top N), and graceful when a
source is missing (`available: false` + reason).

| Check | What it returns |
|---|---|
| `server_overview` | OS, CPU, RAM, uptime, SQL edition/version, IIS sites, data collected (period, gaps, sources) |
| `resource_summary(from,to)` | avg / p95 / peak: RAM used & committed, CPU, disk IOPS / throughput / latency, network Mbps; data transferred + per month; SQL memory held vs target; page life avg/min; disk size/used/growth |
| `find_spikes(from,to,metric,top)` | worst minutes / periods for CPU, memory, page-life drops, disk latency, network |
| `iis_traffic(from,to)` | GB per day, busiest hours, requests per site; warns if byte fields are missing |
| `iis_requests_window(from,to,site?)` | slowest requests, URLs using most total time, busiest client IPs in a window |
| `iis_scanners(from,to)` | IPs with many 404s, sample paths, backup/archive/hidden-file probing |
| `iis_config` | sites, bindings (incl. bare IP / all unassigned), log fields, risky extensions not filtered |
| `sql_memory` | max/min server memory, RAM, current total/target, page life now, other RAM users |
| `sql_top_queries(from,to,by)` | top queries by CPU / duration / reads / executions (Query Store or plan cache) |
| `sql_running_samples(from,to)` | what ran / blocked in a window (from collector samples) |
| `sql_jobs(from,to)` | schedules, history, durations, failures (incl. success with error text), overlaps, history depth |
| `sql_backups(from,to)` | backups per database (type, times, size), differential size trend |
| `sql_index_usage(db?,table?)` | seeks/scans/lookups/updates incl. heaps; unused indexes; temp-looking names; same table across databases with different indexes |
| `sql_index_maintenance(from,to)` | maintenance runs (Ola Hallengren CommandLog if present, else job history): time per DB/index, operation, fragmentation, size |
| `sql_heaps(db?)` | heap tables, size, forwarded-record % (bounded, off-peak friendly) |
| `sql_config` | MAXDOP, cost threshold, Query Store per DB, recovery models, file sizes/growth, risky settings |
| `windows_events(from,to)` | crashes, app pool recycles, unexpected shutdowns, disk errors |
| `scheduled_tasks` | non-Microsoft tasks: action, schedule, last result |
| `custom_log(source,from,to)` | summary of a user-configured log (e.g. an in-house backup tool): errors, detected jobs with start/end/duration/size |
| `end_of_support` | support end dates for installed Windows / SQL Server versions (date table shipped with the tool) |

**Custom log sources:** configured in Settings (folder, file pattern, timestamp format, optional regex/JSON
field mapping, optional job start/end patterns) with a "Test" button. Generic presets only (Serilog, NLog,
log4net, `[timestamp] [LEVEL] message`, JSON lines).

## 6. Health check

### 6.1 Running it
Button **Run health check** with a period (last 24 h / 7 days / 14 days / custom). Optional daily schedule.

### 6.2 Rules → findings
Every check runs, then **fixed rules** turn the results into **findings**: title, severity, evidence (numbers
and times), why it matters, what to do, and a script where useful. Generic rules, configurable thresholds:

- SQL max memory not set (recommend a value + script)
- SQL page life expectancy collapses — and what ran just before
- memory overcommitted / paging while SQL holds almost all RAM
- CPU bursts in business hours — with the top URLs / queries / jobs in that window
- request storm: one client, one URL, hundreds of calls in minutes, rising response times (likely one call per row)
- two endpoints always called together where one is much slower
- scanner IPs probing for backup files (how to block)
- failing Agent jobs; job history too short
- heavy jobs overlapping each other or business hours (index maintenance, full backups, integrity checks)
- full backup during/before index maintenance → large differentials all day
- index maintenance doing too much (rebuild everything, or long reorganise of lightly fragmented big indexes)
- table scanned constantly where a sibling database has a heavily used index (create script)
- temp-named but heavily used index (rename, don't drop); unused indexes (drop candidate + recreate script)
- heaps with many forwarded records
- disk filling up (days until full)
- IIS log byte fields missing; Query Store off
- Windows / SQL Server end of support near or past

### 6.3 Report
Shown in the UI and exportable as one self-contained HTML file (prints to PDF), with an **Anonymise** option
(server, site, database, table, IP and user names replaced by generic labels):

1. **Summary** — overall state and the top 3 things to do.
2. **Resource usage** — avg / busy time (95th percentile) / peak table + simple charts; monthly transfer
   (web vs other); disk space and growth.
3. **Worst moments** — when, what happened, what was running (ranked), small chart.
4. **Findings** — by importance, with evidence, what to do, and scripts.
5. **Server size needed** — vCPU / RAM / disk / bandwidth with a one-line reason each
   (RAM = peak use + 25–30% headroom using SQL Server's real need; vCPU so busy-time CPU stays under ~65%;
   disk = used + growth + headroom; bandwidth = monthly transfer × 1.5).
6. **Notes and coverage** — ignored findings, period, gaps, sources available.

### 6.4 "Copy for AI" (optional, user-controlled)
A button that builds a **redacted plain-text summary** of the report (findings, key numbers, worst moments,
top URLs/queries) with names, IPs and SQL literals replaced by placeholders, shown in a box for the user to
read, then copy. SysLense sends it nowhere; the user decides whether to paste it into an AI assistant they
trust. Include a short suggested question at the top ("You are a Windows/IIS/SQL Server performance expert.
Based on this health check, what should I fix first and how?").

### 6.5 Server notes
Any finding can be marked **"Expected — ignore"** with a note (e.g. "disk usage is known and fine").
Notes are editable in Settings, hide those findings in future reports, and are listed under "Notes".

## 7. Web UI (localhost, Windows authentication)
- **Overview** — collection status (running since, sources OK/missing), last-24-hours charts (CPU, RAM,
  SQL memory/page life, disk latency, requests/s), latest health check summary.
- **Health check** — run, view report, past reports, export, Copy for AI, mark findings as expected.
- **Settings** — SQL read-only login, sources, custom logs (+ Test), business hours, thresholds, retention,
  server notes.

## 8. Security
- Read-only SQL login: VIEW SERVER STATE, VIEW ANY DEFINITION, VIEW DATABASE STATE, read on msdb job/backup
  tables. Setup script shown during install. No sysadmin.
- No outbound network connections at all (test enforces it). UI on localhost by default; LAN optional.
- Secrets encrypted with DPAPI; data folder restricted to Administrators/SYSTEM.
- SQL literals and URL query strings redacted before storage; client IPs optionally hashed.

## 9. Install & release
- One installer (or zip + `syslense install`), `syslense status`, `syslense uninstall` (removes services,
  data and firewall rules).
- Open source on GitHub (Apache-2.0): README (what it collects, where data lives, how to verify no outbound
  connections), SECURITY.md, CONTRIBUTING.md, signed releases.

## 10. Phases

Phases 0–5 (built under an earlier, bigger design) produced collectors, storage and a web app. Reuse them.

**Phase M1 – Inventory (no code changes).** `docs/STATUS.md`: everything that exists, how complete/tested,
and for each **Keep / Adapt / Park / Delete**, mapping existing collectors to §4 and checks in §5. Stop.

**Phase M2 – Reshape.** Apply the approved STATUS.md: park/delete out-of-scope parts (incl. any AI, chat,
MCP, multi-server, timeline/correlation engines), remove anything customer-specific, add the "no customer
names" guard test and a "no outbound connections" test, reduce the UI to three pages. Stop.

**Phase T – Toolbox.** The checks in §5, with unit tests on synthetic fixtures, plus a hidden developer page to
run any check and view its output. Stop.

**Phase H – Health check.** Rules (§6.2), report (§6.3) + HTML export + anonymise, Copy for AI (§6.4), server
notes (§6.5), Overview page. Stop.

**Phase R – Installer, real-world test, open-source release.** Installer/uninstaller; 7 days on at least two
real IIS + SQL Server machines (footprint, no outbound connections, report quality); README with screenshots,
licence, security docs; first GitHub release.

Each phase: build + tests green, CHANGELOG entry, list deviations, then stop for review.

## 11. Acceptance tests

### 11.1 Synthetic reference scenario
Fixtures in `tests/fixtures/reference-scenario/`, generated or fully anonymised; made-up names only
(`TenantA/B/C`, `/reports/detail`, `/api/sync/v1`, `BackupTool`); IPs only from documentation ranges
(`192.0.2.0/24`, `198.51.100.0/24`, `203.0.113.0/24`). Product code never references fixture names.

Server: 8 logical CPUs, 32 GB RAM, Windows Server 2016, three IIS sites, three SQL databases with the same
schema, 14 days of data. The health check must find:
1. SQL max memory not set; SQL holding ~26 of 32 GB; memory overcommitted; one sharp page-life drop.
2. A 13-minute business-hours CPU burst (~70%) during which one client called `/reports/detail` ~1,000 times
   with rising response times (max ~200 s).
3. `/api/sync/v1` and `/api/sync/v2` always called together, v1 ~5× slower.
4. A scanner IP: ~2,000 requests in 25 min, all 404, backup-file paths.
5. TenantC's full backup starting with nightly index maintenance; TenantC differentials ~1 GB all day vs tens
   of MB for the others.
6. Index maintenance rebuilding everything nightly (variant 1) / ~40 min reorganising ~10%-fragmented
   multi-GB indexes (variant 2).
7. A heap scanned ~2,000 times/day in TenantC while TenantA/B have heavily used covering indexes with
   temporary-looking names → create script for TenantC, rename (not drop) in A/B.
8. Forwarded records ≈ 0% → no heap finding.
9. One nightly Agent job failing every night; job history too short.
10. `BackupTool` (custom log source) compressing/uploading while memory pressure rises and running into
    business hours.
11. Windows Server 2016 end of support; IIS byte fields missing.
12. Sizing: ~7% / 20% / 90% CPU (avg / busy / peak), RAM peak ~31 of 32 GB, ~196 GB/month (~31 GB web),
    disk ~1.15 TB growing ~300 GB/yr → 6–8 vCPU, 32 GB RAM, ~2 TB SSD/NVMe, 300 GB+/month.
13. "Copy for AI" text contains none of the fixture's server/database/table names or IPs.

### 11.2 Generalisation
A second synthetic scenario (single database, 16 cores, no Agent jobs, Serilog JSON logs, healthy except one
slow query): a short, correct report with no false alarms, and the slow query found.

### 11.3 Trust
Automated test: during a full collection + health check cycle, no outbound network connection is attempted.
Uninstall leaves no services, scheduled tasks, firewall rules or data folders behind.

## 12. Later (only if users ask)
Built-in chat with a local or cloud AI (opt-in), multi-server view, alerts, Linux.
