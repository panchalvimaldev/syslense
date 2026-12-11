# AGENTS.md — instructions for the coding agent

You are building **SysLense**: a free, open-source tool installed on a Windows server (IIS and/or SQL Server).
A **Collector** records counters in the background, a **Toolbox** of read-only checks inspects the server, and a
**Health check** runs all checks with fixed rules and produces a clear report with fixes and sizing.
There is **no built-in AI**; an optional "Copy for AI" button only produces redacted text for the user.

**The full specification is in `docs/SPEC.md`. Read it completely before writing code.**
The design changed after Phase 5. Start with **Phase M1 (inventory, no code changes)** — SPEC §10.

## How to work
- Phase by phase (SPEC §10). Finish one phase, make build + tests green, update `CHANGELOG.md`, list
  deviations, then STOP and wait for the user to say "continue".
- Reuse existing code wherever it fits; reshape rather than rewrite. Don't re-architect working parts.
- Prefer the simplest design. Do not add features that are not in the spec. Ask if unclear; record small
  decisions in `docs/DECISIONS.md`.

## Hard rules
- **General-purpose product.** Never hard-code or special-case any customer, application, database, table,
  index, URL, job name, IP address or in-house tool — in code, rules, prompts or UI. Fixture names are made up
  and must never appear in `src/`. Keep the "no customer names" guard test passing.
- **Read-only.** Checks and rules never modify the server, IIS or databases. Scripts are suggestions shown to
  the user, never executed.
- **Out of scope** (SPEC §1.2): chat, built-in AI, multi-server, alerting, roles, MCP, long-term history,
  Linux, timeline or correlation engines, plug-in systems.
- **No outbound network connections at all.** No telemetry, update checks, AI calls or CDNs. Keep the
  "no outbound connections" test passing.
- Collector stays light (< 1% CPU average, < 150 MB RAM). Missing sources never crash anything.
- Logic (checks, rules) lives in testable libraries; services/UI stay thin.
- Licences: MIT / Apache-2.0 / BSD only; list them in `THIRD-PARTY-NOTICES.md`.
- Verify with `dotnet build -c Release` and `dotnet test` from the repo root.

## Environment
- Developer machine: Windows, VS Code, .NET 10 SDK.
- Target: Windows Server 2016+, IIS 8.5+, SQL Server 2016+ (any edition incl. Web/Express).
- Fixtures: synthetic or fully anonymised; documentation IP ranges only (SPEC §11).
