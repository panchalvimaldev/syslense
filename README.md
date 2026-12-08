# SysLense

Local-first diagnostics for Windows / IIS / SQL Server: collects counters, logs and DMVs, correlates them on one
timeline, detects problems with deterministic rules, and uses a **local** LLM to explain findings. Nothing leaves
the customer's network. Full specification: [docs/SPEC.md](docs/SPEC.md).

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
| `src/SysLense.Server` | Analysis host: ingest, storage, UI, reports, MCP (`syslense-server`) |
| `tests/` | Unit tests and shared anonymised fixtures |

Status: Phase 1 (Agent: perf counters, local buffer, pull API — see [docs/AGENT.md](docs/AGENT.md)). See [CHANGELOG.md](CHANGELOG.md) and [docs/DECISIONS.md](docs/DECISIONS.md).
