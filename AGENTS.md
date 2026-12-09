# AGENTS.md — instructions for the coding agent

You are building **SysLense**: a simple tool installed on a Windows server (IIS and/or SQL Server) that collects
data in the background and, when the user clicks **Analyse**, produces one clear report: resource usage, the
bad moments and what caused them, findings with fixes and scripts, and the server size needed.
An optional local AI only improves the wording. Nothing leaves the server.

**The full specification is in `docs/SPEC.md`. Read it completely before writing code.**
The spec was simplified after Phase 5. Start with **Phase 5.1** (SPEC §11).

## How to work
- Build strictly phase by phase (SPEC §11). Finish one phase, make build + tests green, update
  `CHANGELOG.md`, list deviations from the spec, then STOP and wait for the user to say "continue".
- If something is unclear, ask. Small decisions are fine — record them in `docs/DECISIONS.md`.
- Prefer the simplest design that meets the spec. Do not add features that are not in the spec.

## Hard rules
- **General-purpose product.** Never hard-code or special-case any customer, application, database, table,
  index, URL, job name, IP address or in-house tool — in code, checks, presets, prompts or UI. Everything
  comes from discovery on the server or from user settings. Fixture names are made up and must never appear
  in `src/`. Keep the "no customer names" guard test passing.
- **Out of scope for v1** (SPEC §1.2): multi-server management, chat, MCP, alerting, user roles, long-term
  history, change tracking, Linux. Do not build them.
- **Read-only.** Never change the server, IIS or databases. Scripts are shown to the user, never executed.
- **No outbound network calls** except to the optional AI endpoint. No telemetry, no update checks, no CDNs.
- **The AI model never runs on the monitored server**, and the report must be complete without AI.
- Collectors must stay light (both services together < 1–2% CPU average, < 200 MB RAM while collecting).
- Missing sources/permissions/fields must never crash anything — skip them and mention it in the report.
- Analysis logic lives in Core as pure, unit-tested code. Services and UI stay thin.
- Licences: MIT / Apache-2.0 / BSD only; list them in `THIRD-PARTY-NOTICES.md`.
- Verify with `dotnet build -c Release` and `dotnet test` from the repo root.

## Environment
- Developer machine: Windows, VS Code, .NET 10 SDK.
- Target: Windows Server 2016+, IIS 8.5+, SQL Server 2016+ (any edition incl. Web/Express).
- Fixtures: synthetic or fully anonymised; documentation IP ranges only (SPEC §12).
