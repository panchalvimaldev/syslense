# SysLense

A simple tool installed on a Windows server (IIS and/or SQL Server). Two services run on the same server: the
**Agent** collects counters, logs and DMVs in the background, and the **App** imports them and shows one clear
report: resource usage, the bad moments and what caused them, findings with fixes, and the server size needed. An
optional AI only improves the wording. Nothing leaves the server. Full specification: [docs/SPEC.md](docs/SPEC.md).

## Build and test

Requires the .NET 10 SDK (see `global.json`).

```powershell
dotnet build -c Release
dotnet test
```

## Layout

| Path | Purpose |
|---|---|
| `src/SysLense.Contracts` | DTOs shared by Agent and Server (versioned) |
| `src/SysLense.Agent` | Windows service on the monitored server (`syslense-agent`) |
| `src/SysLense.Core` | Correlation, baselines, rules, sizing — pure and unit-tested |
| `src/SysLense.AI` | Evidence packs, prompts, local LLM clients, output validation |
| `src/SysLense.Server` | The App: imports from the local Agent, storage, UI, reports (`syslense-server`) |
| `tests/` | Unit tests and shared anonymised fixtures |

Status: Phase 5.1 — Agent (perf counters, IIS logs, SQL Server, event log, application logs, scheduled tasks, local
buffer, loopback pull API — see [docs/AGENT.md](docs/AGENT.md)) and App, which imports from the Agent on the same
server (DuckDB, Overview, Timeline, Requests, SQL Server, Events & logs — see [docs/SERVER.md](docs/SERVER.md)).
See [CHANGELOG.md](CHANGELOG.md) and [docs/DECISIONS.md](docs/DECISIONS.md).
