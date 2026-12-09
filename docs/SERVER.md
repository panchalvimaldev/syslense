# SysLense Server (the App)

The App imports data from the SysLense Agent **on the same server** (SPEC §2), stores it in DuckDB, and serves the
web page. Its only outbound connection is to that Agent on 127.0.0.1 (and, from Phase 9, to the optional AI
endpoint you configure). The project and executable keep the name `SysLense.Server` / `syslense-server` for now.

## Run

```powershell
syslense-server            # or: syslense-server run
```

Then open **https://127.0.0.1:7443/**.

- **Certificate.** On first start the server creates a self-signed certificate for `localhost`, so the browser
  warns until you trust it or configure your own (see [Configuration](#configuration)).
- **Loopback only.** The UI listens on loopback only, because it has no login yet (see
  [Security](#security)).
- **Windows service.** The executable can also run as a Windows service named `SysLenseServer`. There is no
  installer yet (DECISIONS D-039). To register the service manually from an elevated prompt:

  ```powershell
  sc.exe create SysLenseServer binPath= "C:\Program Files\SysLense\syslense-server.exe" start= delayed-auto
  sc.exe start SysLenseServer
  ```

## Connecting to the Agent

There is nothing to register. Install the Agent on the server (`syslense-agent install`, see [AGENT.md](AGENT.md)),
then run the App on the same server. The App reads `%ProgramData%\SysLense\agent.json` (readable by Administrators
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

- **Overview** (refreshes every 30 s): the server, showing:
  - **State:** Online (pulled within 2.5 intervals), Stale (within 10), Offline, Unreachable (the last pull failed,
    with the reason), Waiting for first pull, or Disabled; or "Not collecting yet" with the reason, when the Agent
    is not installed or not set up.
  - **Warnings:** agent clock more than 1 minute off, failing or degraded collectors, agent buffer over 80%.
  - **Host details**, and 24 h sparklines for CPU, memory, disk latency and network.
  - **The fullest volume**, and recent ingest events (gaps, agent resets, unreadable batches).
  - **IIS-CFG-001:** IIS sites that do not log `time-taken`, `sc-bytes`, `cs-bytes` or `cs-host`. Each warning
    links to the Requests page.
- **Timeline:** lanes for CPU, memory, disk latency and network, plus "IIS requests" (req/s and 5xx) and "IIS
  time-taken" (p95 and average) when the agent has IIS.
  - Each line is the average per bucket; the shaded band is the min–max range; a break in the line means no data.
  - **Navigation:** range presets from 1 h to 30 d, drag across a chart to zoom in, Zoom out, ◀ ▶ to pan.
  - **Values:** hover to read the values at a point in time.
  - **Time zone:** the agent's own time zone by default, or UTC.
  - **Bucket size** is chosen automatically, up to 480 points per chart: 1 minute for 6 h, 30 minutes for 7 days.
- **Requests** (IIS; the last 24 h by default):
  - **IIS-CFG-001 advice** with the exact `appcmd` command. SysLense never runs it.
  - **Totals:** requests, rate, 5xx, average time-taken and the worst minute p95.
  - **Top URLs by total time-taken.** Ids are normalised, so `/Order/Details/{id}` is one row.
  - **Busiest clients**, with the URLs each called most, and **clients with the most 404s** (scanners).
  - **The slowest requests** and **recent 5xx**, with time, client and user agent.
  - **IIS logging status** for every site: whether it is being collected (or why not), current file, lines parsed
    and rejected, how far behind the agent is, and missing fields.
- **SQL Server** (the last 24 h by default; one instance at a time):
  - **Instances:** connected or the reason not (for example "Only shared memory is enabled"), login, version,
    missing permissions and databases without access.
  - **SQL-CFG-001 advice:** user databases with Query Store off, with the exact `ALTER DATABASE` script. SysLense
    never runs it.
  - **Tiles:** version, edition, max server memory ("not set" is highlighted), total vs target memory, start time.
  - **Top waits:** with share, signal time and average per wait.
  - **Top queries** by CPU, duration, reads or executions. Query Store and plan cache rows are listed separately;
    text is redacted.
  - **Blocking** (blocked sessions and head blockers) and the **longest-running requests**.
  - **SQL Agent jobs:** job outcomes and failed steps, with messages, and how far back job history reaches.
  - **Backups:** last full, differential and log per database, with the recovery model.
  - **Indexes:**
    - per-database counts, heaps, unused nonclustered indexes and missing-index suggestions;
    - indexes that differ between databases with the same tables (matched by definition, not by name);
    - fragmented indexes and heaps with forwarded records.
  - **Error log:** errors, I/O warnings, deadlocks, restarts and failed logins.
- **Overview** additions: SQL-CFG-001, and SQL instances that cannot be read or lack permissions, linking to the
  SQL Server page.
- **Timeline** additions: "SQL page life expectancy", "SQL batch requests" and "SQL Server memory (total vs
  target)" lanes for instances that report performance counters.
- **Events & logs** (the last 24 h by default):
  - **Windows event log:** counts per category (unexpected shutdown, service, application crash, IIS, disk, SQL, …)
    as filter buttons, an "errors only" toggle, and the events with their source, subject and message. An event
    re-read after an agent restart is shown once.
  - **Scheduled tasks:** every task outside `\Microsoft\` with state, triggers in words, action, run-as account,
    last run, last result (failures highlighted) and next run, plus the runs observed in the window and their
    durations.
  - **Application logs:**
    - each source's status: files, last write, entries, warnings and errors, and problems such as "Folder not
      found";
    - **Jobs:** runs of the jobs configured on log sources (start, source, job, instance, duration, size,
      outcome). Runs that started up to a day before the window are included. A run without a logged end shows
      as "running" or "no end logged";
    - log events from job and event rules, with duration, size and speed;
    - warnings and errors with their stack trace line count.
    Click a source to see only its entries.
- **Log source wizard** (`/logs/wizard`, SPEC §5.5) builds a custom log source without editing JSON by hand:
  1. Paste sample lines (up to 2,000 lines / 512 KB; they are never stored or sent anywhere). **Detect** ranks the
     built-in presets (Generic, Serilog, NLog, Log4Net, Clef, JsonLines) by how many lines each reads.
  2. Pick a preset, or write a regex `Pattern` with named groups. Set timestamp formats, time zone, minimum level,
     and JSON field names.
  3. Optionally add jobs (start/end/failed patterns, with a `job` group for the instance) and event rules.
  4. The result updates as you type. It shows the parsed entries, redacted as the agent would redact them, the
     lines that match nothing, what would be sent, and the job runs found.
  5. Copy the generated JSON and run `syslense-agent applog-add --file source.json` on the monitored server. The
     Server never pushes configuration: the agent API stays read-only (D-073).
- **Overview** additions: unexpected shutdowns in the last 7 days, error events in the last 24 h, tasks whose last
  run failed, and log sources that cannot be read. Each links to the Events & logs page.
- **Timeline** addition: an "Errors (Windows event log, application logs)" lane in errors per hour, when the agent
  sends either.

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
| `Agent:Enabled` | `true` | Set to `false` to stop importing; collected data is kept. |
| `Agent:ConfigFile` | `%ProgramData%\SysLense\agent.json` | Where the Agent's settings are read from. |
| `Agent:Url` / `Agent:CertificateThumbprint` / `Agent:ApiKeyProtected` | from `agent.json` | Overrides; rarely needed. The URL must use https. |
| `Agent:PullIntervalSeconds` / `Ingest:DefaultPullIntervalSeconds` | – / `120` | How often the App imports (10–86400 s). |
| `Ingest:PageSize` / `Ingest:MaxPagesPerCycle` | `1000` / `20` | Back-pressure: the remainder is pulled about 1 s later. |
| `Ingest:RequestTimeoutSeconds` | `60` | |
| `Retention:Days` | `45` | Everything older is deleted (SPEC §4). Applied every `Retention:IntervalHours` (6). |
| `Storage:MemoryLimitMb` / `Storage:Threads` | `1024` / `0` (DuckDB default) | |

Restart the server after changing UI or storage settings. Agent and ingest settings apply while it runs.

## Data

| File | Content |
|---|---|
| `syslense.duckdb` | Per-minute metrics (including SQL Server counters); Windows events, application log entries and per-minute counts, scheduled task runs, and the latest task list and log source status. SQL waits, request samples, top queries, job runs, backups and error log entries; SQL snapshots (status, memory, configuration, jobs, indexes, fragmentation) kept as JSON. Also IIS request and client aggregates, IIS samples and sites snapshots, top processes, disk space, host snapshots, agent state and health, ingest events, and raw batches of kinds this version does not understand (kept for reprocessing). Everything is kept for `Retention:Days`. |
| `server.json` | Optional: your own settings (see above). The App does not write it. |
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
  - Loopback-only by default, because there is no user authentication yet (DECISIONS D-034).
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
