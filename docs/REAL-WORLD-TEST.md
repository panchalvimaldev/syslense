# Real-world test (Phase R)

Before the first release, SysLense runs for 7 days on at least two real servers with IIS and SQL Server (SPEC §10).
This page says what to do and what to write down.

## On each server

1. **Pick the server.** Have a backup or snapshot, and the owner's permission. Pick two that differ: for example one
   with many sites, and one with a busy database.
2. **Install** as in the [README](../README.md), including the SQL Server login.
3. **Check** that `syslense status` shows both services running and the Agent's collectors without errors.
4. **Start the measurement** in an elevated PowerShell prompt. It takes one sample a minute for 7 days. Disconnect the
   session; do not sign out.

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\measure.ps1 -Csv C:\Temp\syslense-footprint.csv
   ```

   The script is `packaging/measure.ps1` in the repository; it is not in the zip. To see the results so far, run it
   with `-SummaryOnly` and the same `-Csv`.
5. **Run the health check** after day 1 and after day 7 (period: last 7 days). Export the report both times.
6. **Uninstall** at the end, and check that nothing is left:

   ```powershell
   Get-Service SysLense*
   Test-Path "$env:ProgramFiles\SysLense", "$env:ProgramData\SysLense"
   ```

## What must hold

| Check | Target |
|---|---|
| `syslense-agent` CPU, average | Under 1% |
| `syslense-agent` memory, highest | Under 150 MB |
| Samples with a connection to another machine (`OutboundSamples`) | 0, unless you added a remote SQL Server |
| Services restarted or failed (event log, System) | None |
| Data folder | Within its size limits |
| Every finding in the report | True, and useful to the server's owner |
| Known problems of the server | Found, or noted as missing |
| After uninstall | No services and no folders left |

The App has no memory target in the specification. Write its numbers down too.

## Results

Do not write down server, customer or database names. Send reports only as anonymised exports, and read them first:
job names, custom log names, URLs and file paths are not anonymised.

| | Server 1 | Server 2 |
|---|---|---|
| Windows / SQL Server version | | |
| CPUs / RAM / sites / databases | | |
| Agent CPU average / memory highest | | |
| App CPU average / memory highest | | |
| Outbound samples | | |
| Findings: true / false / missing | | |
| Clean uninstall | | |
