# SysLense

A simple tool installed on a Windows server (IIS and/or SQL Server). Two services run on the same server: the
**Agent** collects counters, logs and DMVs in the background, and the **App** imports them and shows one clear
report: resource usage, the bad moments and what caused them, findings with fixes, and the server size needed.
There is no built-in AI and no outbound network connection: nothing leaves the server. Full specification:
[docs/SPEC.md](docs/SPEC.md).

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
| `src/SysLense.Core` | Shared logic (formats, rules, advice) — pure and unit-tested |
| `src/SysLense.Server` | The App: imports from the local Agent, storage, UI, reports (`syslense-server`) |
| `tests/` | Unit tests and shared anonymised fixtures |

Status: Phase H — Agent (perf counters, IIS logs, SQL Server, event log, application logs, scheduled tasks, local
buffer, loopback pull API — see [docs/AGENT.md](docs/AGENT.md)) and App, which imports from the Agent on the same
server (DuckDB; Overview, Health check and Settings pages — see [docs/SERVER.md](docs/SERVER.md); the health check's
rules are in [docs/RULES.md](docs/RULES.md)). Current state:
[docs/STATUS.md](docs/STATUS.md).
See [CHANGELOG.md](CHANGELOG.md) and [docs/DECISIONS.md](docs/DECISIONS.md).
