# SysLense Server (the App)

The App imports data from the SysLense Agent **on the same server** (SPEC §2), stores it in DuckDB, and serves the
web page. It connects only to that Agent, on 127.0.0.1. The project and executable are named `SysLense.Server` /
`syslense-server`.

## Run

SysLense-Setup.exe (see the [README](../README.md)) installs the App as the Windows service `SysLenseServer`:
LocalSystem, delayed auto-start, restart on failure. To run it in a console instead:

```powershell
syslense-server            # or: syslense-server run
```

Then open **https://127.0.0.1:7443/** and sign in with a Windows account that may open it (see [Security](#security)).

- **Certificate.** On first start the server creates a self-signed certificate for `localhost`, so the browser
  warns until you trust it or configure your own (see [Configuration](#configuration)).
- **Loopback only.** The UI listens on 127.0.0.1 unless you allow otherwise.
- **Port.** If another program has port 7443 at the first install, Setup takes the next free one and saves it in
  `server.json`. The Start menu shortcut opens the right address.
- **Updates.** Setup replaces the program folder, including `appsettings.json`. Put your own settings in
  `<data>\server.json`.

## Connecting to the Agent

There is nothing to register. Setup installs both (the Agent alone: `syslense-agent install`, see
[AGENT.md](AGENT.md)). The App reads `%ProgramData%\SysLense\agent.json` (readable by Administrators
and SYSTEM only), which gives it:
- the URL, `https://127.0.0.1:<Api:Port>`;
- the Agent's certificate thumbprint, which it pins;
- the API key, stored there DPAPI-protected (LocalMachine) by the installer. The key is never shown.

The App checks the file about every 5 seconds, so an Agent installed, reconfigured or given a new key
(`syslense-agent api-key`) is picked up without a restart. Until the Agent is installed, the Overview page says
"Not collecting yet" and how to install it.

To check the connection, from an elevated prompt:

```powershell
syslense-server status [--data-dir <path>]
```

It shows the data folder, where the Agent's settings were read from, and the Agent's version, clock difference,
buffer and collector health, or why it cannot connect (exit code 1).

## What you see

Three pages (SPEC §7, D-089), after a Windows sign-in (see Security). The UI listens on 127.0.0.1 only unless you allow otherwise (see Configuration).

- **Overview** (refreshes every 30 s):
  - **State:** Online (pulled within 2.5 intervals), Stale (within 10), Offline, Unreachable (the last pull failed,
    with the reason), Waiting for first pull, or Disabled; or "Not collecting yet" with the reason, when the Agent
    is not installed or not set up.
  - **Warnings:** agent clock more than 1 minute off, failing or degraded collectors, agent buffer over 80%.
  - **Hints:**
    - IIS-CFG-001 (sites that do not log `time-taken`, `sc-bytes`, `cs-bytes` or `cs-host`);
    - SQL-CFG-001 (Query Store off), and SQL instances that cannot be read or lack permissions;
    - unexpected shutdowns in the last 7 days and error events in the last 24 h;
    - scheduled tasks whose last run failed, and log sources that cannot be read.
  - **Host details,** the fullest volume, and recent ingest events (gaps, agent resets, unreadable batches).
  - **Latest health check:** its overall state, when it ran and its top actions, with a link to the report.
  - **Last 24 hours** as charts: CPU, memory, SQL Server memory (total vs target), SQL page life expectancy, disk
    latency and IIS requests/s. Charts without data (no IIS, no SQL Server) are left out.
    - Each line is the average per bucket; the shaded band is the min–max range; a break in the line means no data.
    - Hover to read the values at a point in time. Times are in the agent's own time zone.
- **Health check:** runs every check and the fixed rules ([RULES.md](RULES.md)), and shows the report.
  - **Run** it for the last 24 hours, 7 days, 14 days or a custom period (45 days at most). One run at a time.
  - **Report:** summary with the top 3 actions, resource usage with charts, worst moments and what was running,
    findings with scripts, the server size needed, notes and coverage. The last 50 reports are kept.
  - **Export** one self-contained HTML file (it prints to PDF). With **Anonymise**, server, instance, site,
    database, table, index and user names and IP addresses become labels such as `database-2`.
  - **Copy for AI** shows a redacted plain-text summary in a box for you to read and copy. SysLense sends it
    nowhere.
  - **Not anonymised, in either text:** job names, custom log source names, URL paths, column names and file
    paths. Read the text before you share it.
  - **Expected — ignore:** mark a finding as expected, with a note. It is hidden from the next report on and
    listed under "Notes".
- **Settings:**
  - **Custom log sources** (SPEC §5.5): the configured sources, each with **Remove**, and the log source editor:
    1. Paste sample lines (up to 2,000 lines / 512 KB; they are never stored or sent anywhere). **Detect** ranks
       the built-in presets (Generic, Serilog, NLog, Log4Net, Clef, JsonLines) by how many lines each reads.
    2. Pick a preset, or write a regex `Pattern` with named groups. Set timestamp formats, time zone, minimum
       level, and JSON field names.
    3. Optionally add jobs (start/end/failed patterns, with a `job` group for the instance) and event rules.
    4. The result updates as you type. It shows the parsed entries, redacted as the agent would redact them, the
       lines that match nothing, what would be sent, and the job runs found.
    5. **Save source** checks the source with the Agent's own rules and writes it into the Agent's `agent.json`,
       replacing a source with the same name (D-086). Other settings in the file are kept. The Agent picks the
       change up while running; if it finds the file invalid, it keeps its previous settings and reports it. The
       generated JSON is also shown, for `syslense-agent applog-add --file source.json`.
    Saving needs write access to `agent.json` (Administrators and SYSTEM only): run the App as its service or
    from an elevated prompt.
  - **SQL Server:** the script that creates the read-only login, with a **Copy script** button. SysLense never runs it.
    Other commands: `syslense-agent sql-add`, `sql-test`.
  - **Data kept:** `Retention:Days` and `Retention:MaxSizeMb`.
  - **Health check:** business hours, rule thresholds and the optional daily run (off by default). **Save** writes
    them to `<data>\server.json`; the next run uses them.
  - **Server notes:** the findings marked as expected; edit or remove them here.

The data behind the former Timeline, Requests, SQL Server and Events & logs pages is still collected and stored;
the Toolbox checks and the health check present it.

### Toolbox (developer page)

The 20 read-only checks of SPEC §5 (`server_overview`, `resource_summary`, `find_spikes`, `iis_traffic`,
`iis_requests_window`, `iis_scanners`, `iis_config`, `sql_memory`, `sql_top_queries`, `sql_running_samples`,
`sql_jobs`, `sql_backups`, `sql_index_usage`, `sql_index_maintenance`, `sql_heaps`, `sql_config`,
`windows_events`, `scheduled_tasks`, `custom_log`, `end_of_support`) read the App's store only. Each returns a
short summary, structured data and notes, or "not available" with the reason (for example no IIS, or SQL Server
not set up). The health check runs them all.

`/dev/toolbox` runs one check and shows its summary, notes and JSON output. It is not in the menu, and it exists
only in the Development environment or when `SysLense:Ui:DevToolbox` is `true` (default `false`; otherwise it
answers 404). Parameters:
- window: `from` / `to` in UTC (`yyyy-MM-dd HH:mm`). The default is the last 24 hours; the longest is 45 days.
- `top`: 10 rows per list by default, 100 at most.
- per check: `metric`, `by`, `site`, `database`, `table`, `source`.

The parameters are in the URL, so a run can be repeated by its link, for example
`/dev/toolbox?check=find_spikes&metric=cpu&top=5&run=true`.

## Configuration

Settings are read from these sources, each overriding the ones before it:
1. `appsettings.json` next to the executable.
2. `<data>\server.json`, optional, for your own settings.
3. Environment variables (`SysLense__Ui__Port=8443`).
4. Command-line arguments (`--SysLense:Ui:Port=8443`).

| Setting (`SysLense:` …) | Default | Notes |
|---|---|---|
| `DataDirectory` | `%ProgramData%\SysLense\Server` | Holds the database, the optional `server.json` and the UI certificate. Relative paths resolve against the executable's folder. |
| `Ui:BindAddress` / `Ui:Port` | `127.0.0.1` / `7443` | A non-loopback address is refused unless `Ui:AllowRemote=true`. |
| `Ui:AllowRemote` | `false` | Use only behind your own access control. Also add the host name to `AllowedHosts`. |
| `Ui:CertificateThumbprint` | – | A certificate with a private key in LocalMachine\My or CurrentUser\My. Otherwise a self-signed one is used. |
| `Ui:Authentication` | `Windows` | `Windows`: every page needs a Windows sign-in. `None`: no sign-in; refused on a non-loopback address. |
| `Ui:AllowedGroups` | – (local Administrators) | Windows groups or users who may open the UI, as `DOMAIN\Name` or SID. |
| `Agent:Enabled` | `true` | Set to `false` to stop importing; collected data is kept. |
| `Agent:ConfigFile` | `%ProgramData%\SysLense\agent.json` | Where the Agent's settings are read from. |
| `Agent:Url` / `Agent:CertificateThumbprint` / `Agent:ApiKeyProtected` | from `agent.json` | Overrides; rarely needed. The URL must use https. |
| `Agent:PullIntervalSeconds` / `Ingest:DefaultPullIntervalSeconds` | – / `120` | How often the App imports (10–86400 s). |
| `Ingest:PageSize` / `Ingest:MaxPagesPerCycle` | `1000` / `20` | Back-pressure: the remainder is pulled about 1 s later. |
| `Ingest:RequestTimeoutSeconds` | `60` | |
| `Retention:Days` | `45` | Everything older is deleted (SPEC §4). Applied every `Retention:IntervalHours` (6). |
| `Retention:MaxSizeMb` | `2048` | Size cap of the database (64–1048576). While the data uses more, the oldest whole days are deleted; the most recent day is always kept (D-088). |
| `Storage:MemoryLimitMb` / `Storage:Threads` | `1024` / `0` (DuckDB default) | |
| `Ui:DevToolbox` | `false` | Serve the developer page `/dev/toolbox` (always on in Development). Read at start. |
| `Toolbox:ScannerMinNotFound` / `Toolbox:ScannerMinNotFoundPct` / `Toolbox:ScannerWindowMinutes` | `50` / `80` / `10` | `iis_scanners`: a client is a scanner when, within that many minutes, it got at least that many 404s and at least that percentage of its requests were 404s (D-093). |
| `Toolbox:StormMinCalls` / `Toolbox:StormWindowMinutes` | `300` / `10` | `iis_requests_window`: a request storm is one client calling one URL at least that many times within that many minutes. |
| `Toolbox:TogetherMinMinutes` | `30` | `iis_requests_window`: two URLs count as called together when they share at least that many minutes. |
| `Health:BusinessDays` / `Health:BusinessStart` / `Health:BusinessEnd` | `Mon-Fri` / `08:00` / `18:00` | Business hours, in the server's local time. |
| `Health:DailyRun` / `Health:DailyAt` / `Health:DailyPeriodDays` | `false` / `06:00` / `1` | The optional daily health check and how many days it looks back. |
| `Health:` (rule thresholds) | see [RULES.md](RULES.md) | Editable on the Settings page. |

Restart the server after changing UI or storage settings. Agent and ingest settings apply while it runs.

## Data

| File | Content |
|---|---|
| `syslense.duckdb` | Per-minute metrics (including SQL Server counters); Windows events, application log entries and per-minute counts, scheduled task runs, and the latest task list and log source status. SQL waits, request samples, top queries, job runs, backups and error log entries; SQL snapshots (status, memory, configuration, jobs, indexes, fragmentation) kept as JSON. Also IIS request and client aggregates, IIS samples and sites snapshots, top processes, disk space, host snapshots, agent state and health, ingest events, and raw batches of kinds this version does not understand (kept for reprocessing). All of this is kept for `Retention:Days`, within `Retention:MaxSizeMb`. The last 50 health check reports and the server notes are kept regardless of age. |
| `server.json` | Optional: your own settings (see above). The App writes only its `Health` section, when you save on the Settings page. |
| `ui-certificate.pfx.dpapi` | The self-signed UI certificate, DPAPI-protected. Delete it to generate a new one. |

Only one server process can use the database at a time. The CLI never opens it, so `syslense-server status` works while
the App runs.

**Ingest guarantees:**
- Each page of batches is stored in one transaction, together with the new cursor.
- Retries never duplicate rows.
- Gaps (data the agent pruned before it was pulled) and agent reinstalls (the cursor starts again) are detected and
  shown as events.

## Security

- **Outbound:** HTTPS to the Agent on 127.0.0.1 only. Its certificate is pinned by thumbprint, and the proxy is
  disabled. No telemetry, update checks or CDNs; every UI asset is served locally.
- **UI:**
  - Loopback-only by default.
  - Every page and the report export need a Windows sign-in (Negotiate: Kerberos or NTLM) by a member of
    `Ui:AllowedGroups`; by default the local Administrators group, also from a browser that is not elevated.
    Only `/healthz` answers without a sign-in.
  - `AllowedHosts` is restricted to `localhost`, `127.0.0.1` and `[::1]`.
  - A strict Content-Security-Policy (`default-src 'self'`), `X-Frame-Options: DENY`, `nosniff`, `no-referrer`,
    and HSTS.
- **Secrets:** the Agent's API key is read DPAPI-protected (LocalMachine) from the Agent's admin-only
  `agent.json`. It is never shown, printed or accepted as an argument.
- **Data folder:** the default folder is created with an Administrators + SYSTEM-only ACL when the server first
  runs elevated.
- **Read-only:** the App never writes to monitored systems. It only issues `GET` requests to the Agent.

## Development

The development Agent uses an ephemeral certificate and does not write `agent.json`, so point the App at it with
the overrides (Windows PowerShell 5.1):

```powershell
$env:DOTNET_ENVIRONMENT = "Development"
dotnet run --project src/SysLense.Agent     # dev agent: 127.0.0.1:7444, API key "dev-key", prints its thumbprint

# In a second window:
$env:DOTNET_ENVIRONMENT = "Development"
Add-Type -AssemblyName System.Security
$env:SysLense__Agent__Url = "https://127.0.0.1:7444"
$env:SysLense__Agent__CertificateThumbprint = "<printed>"
$env:SysLense__Agent__ApiKeyProtected = [Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Protect(
    [Text.Encoding]::UTF8.GetBytes("dev-key"), [Text.Encoding]::UTF8.GetBytes("SysLense.Server.Secrets.v1"), "LocalMachine"))
dotnet run --project src/SysLense.Server    # dev App: data in bin\...\data-dev
```

After restarting the dev Agent, set the new thumbprint and restart the App.
