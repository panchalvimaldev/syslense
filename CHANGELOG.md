# Changelog

All notable changes to SysLense. Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/);
versions follow SemVer once releases start.

## [Unreleased]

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
