# AGENTS.md — instructions for the coding agent

You are building **SysLense**: a local-first tool that collects Windows, IIS, SQL Server, event-log and custom
application-log data from a server, correlates it on one timeline, detects problems with deterministic rules,
and uses a **local LLM** to explain findings and recommend fixes. Nothing leaves the customer's network.

**The full specification is in `docs/SPEC.md`. Read it completely before writing code.**

## How to work
- Build strictly **phase by phase** (SPEC §14). Do not start the next phase until the current one builds,
  all tests pass, and you have summarised what was done.
- At the end of each phase: update `CHANGELOG.md`, list deviations from the spec and why, then STOP and wait
  for the user to say "continue".
- If something is unclear or impossible, ask. Small sensible decisions are fine — record them in
  `docs/DECISIONS.md`.

## Hard rules
- **Read-only towards monitored systems.** Never write to monitored databases, never change server config.
  Recommendations may include scripts, but the tool never executes them.
- **No outbound network calls** except to configured agents and the configured LLM endpoint. No telemetry,
  no update checks, no CDNs in UI or reports.
- **Redact before storing and before sending anything to an LLM** (SPEC §12).
- The production-server **Agent must stay tiny** (< 1% CPU avg, < 100 MB RAM). No LLM, no heavy analytics in
  the Agent.
- All analysis logic lives in `SysLense.Core` / `SysLense.AI` as pure, unit-tested code. Hosts stay thin.
- Rules must be explainable without AI and backed by evidence; AI output is advisory and validated.
- Missing collectors/permissions/fields (no IIS, no SQL, no Query Store, non-English Windows, locked log files)
  must never crash anything — degrade gracefully and raise a finding instead.
- Licences: MIT / Apache-2.0 / BSD only; list them in `THIRD-PARTY-NOTICES.md`.
- Nullable enabled, warnings as errors, async I/O, `CancellationToken` everywhere in services.
- Verify with `dotnet build -c Release` and `dotnet test` from the repo root.

## Environment
- Developer machine: Windows, VS Code, .NET 10 SDK.
- Targets: Windows Server 2016+ (Agent), Windows 10/11 or Server (analysis host), SQL Server 2016+,
  IIS 8.5+. Local LLM via Ollama or any OpenAI-compatible local server.
- Acceptance scenario and fixtures: SPEC §15 — keep fixtures anonymised.
