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
- The key is 256 random bits, base64url-encoded. It is printed once at install and by `api-key`.
- Optional mTLS uses a thumbprint allow-list. Kestrel requires the client certificate during the handshake, and
  the middleware checks it again.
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

**D-023 — Firewall rule.** Phase 1.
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
