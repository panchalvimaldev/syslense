# SysLense Agent — reference

The Agent runs on the monitored Windows server. It collects data, buffers it locally in SQLite and serves it,
read-only, to the SysLense App on the **same server** over HTTPS on 127.0.0.1 (SPEC §2). It never runs an LLM and
never writes to monitored systems.

## Install

`syslense install` from the release zip installs the Agent and the App (see the [README](../README.md)). To install or
repair only the Agent, run this from an elevated prompt, with the program in a stable folder that only administrators
can write to:

```powershell
syslense-agent install [--port 7444] [--new-api-key]
```

This command:
1. Creates `%ProgramData%\SysLense` with an ACL for Administrators and SYSTEM only.
2. Creates a self-signed ECDSA P-256 TLS certificate in `LocalMachine\My`, with a non-exportable key. The App
   pins its thumbprint.
3. Generates an API key. It is never shown: `%ProgramData%\SysLense\agent.json` stores its SHA-256 (which the Agent
   checks) and a copy protected with DPAPI (LocalMachine) that the App on this server reads. The file can only be
   read by Administrators and SYSTEM.
4. Creates the `SysLenseAgent` service: LocalSystem, delayed auto-start, restart on failure. It also gives the
   service its own SID (`sc sidtype SysLenseAgent unrestricted`), so SQL Server can grant a login to
   `NT SERVICE\SysLenseAgent` rather than to the machine account.
5. Starts the service. The API listens on 127.0.0.1 only, so no firewall rule is needed.

Running it again is safe. It reuses the existing certificate, port and key (unless you pass `--port` or
`--new-api-key`) and updates the service path. The App finds the Agent by itself; there is nothing to register.

Other commands:

| Command | Purpose |
|---|---|
| `syslense-agent status` | Show the service state, config and buffer statistics (elevation is needed to read the buffer) |
| `syslense-agent api-key` | Replace the API key (the App on this server picks up the new one by itself). The running service needs no restart |
| `syslense-agent uninstall [--purge]` | Remove the service; `--purge` also deletes the certificate and data |
| `syslense-agent install-all`, `uninstall-all` | What `syslense install` and `syslense uninstall` run: both services, the program folder, and on uninstall the data |
| `syslense-agent run` | Run in the console (this is also how the service starts it) |
| `syslense-agent sql-setup [--login <name>] [--sql-login]` | Print the T-SQL that creates the read-only monitoring login. SysLense never runs it |
| `syslense-agent sql-add --name <n> --server <addr> [...]` | Monitor a SQL Server instance (see [SQL Server collector](#sql-server-collector)). Needs elevation |
| `syslense-agent sql-remove --name <n>` | Stop monitoring a configured instance. Needs elevation |
| `syslense-agent sql-list` | List configured and discovered instances, with problems such as "only shared memory is enabled" |
| `syslense-agent sql-test [--name <n>]` | Connect as the current user and report login, version, permissions and readable databases |
| `syslense-agent applog-add [--file <source.json>]` | Add or replace a custom log source, e.g. the JSON shown by the App's log source editor (Settings), which can also save it directly (see [Application logs](#application-logs)). Needs elevation |
| `syslense-agent applog-remove --name <n>` | Remove a custom log source. Needs elevation |
| `syslense-agent applog-test --source <n> [--file <path>] [--show <n>]` | Show how a source reads a file: entries, events, job runs. Changes nothing |

## Configuration

Settings are read in this order, later sources winning: `appsettings.json` (next to the exe), then
`%ProgramData%\SysLense\agent.json`, then environment variables (`SysLense__Api__Port=7450`), then command-line
arguments (`run --SysLense:Api:Port=7450`). All keys live under `SysLense`.

| Key | Default | Notes |
|---|---|---|
| `DataDirectory` | `%ProgramData%\SysLense` | Holds `agent.db` |
| `Storage:RetentionDays` | 14 | Rolling retention |
| `Storage:MaxSizeMb` | 2048 | Hard cap; the oldest batches are deleted first |
| `Storage:MaintenanceIntervalMinutes` | 10 | How often pruning runs |
| `Api:Enabled` | true | When false, the collectors still run |
| `Api:BindAddress` / `Api:Port` | 127.0.0.1 / 7444 | Must be a loopback address: only the App on this server reads the Agent |
| `Api:CertificateThumbprint` | — | Set by `install` |
| `Api:ApiKeySha256` | — | Set by `install` / `api-key`. If empty, every request is refused |
| `Api:LocalApiKeyProtected` | — | Set by `install` / `api-key`: the key, DPAPI-protected (LocalMachine), for the App on this server |
| `Api:RequestsPerMinute` | 120 | Per caller address |
| `Api:DefaultPageSize` / `Api:MaxPageSize` | 500 / 5000 | |
| `Collectors:Counters` | 5 s | Windows performance counters through PDH, using English counter names on any OS language |
| `Collectors:Network` | 5 s | Cumulative adapter byte counters, excluding loopback and tunnel adapters |
| `Collectors:Processes` | 60 s, `Top` = 10 | Top processes by CPU and by private bytes, w3wp → app pool, and the Agent's own footprint |
| `Collectors:DiskSpace` | 900 s | Fixed volumes |
| `Collectors:HostSnapshot` | 3600 s | Hardware, OS, uptime and time zone |
| `Collectors:Iis` | 30 s | IIS W3C logs: see [IIS collector](#iis-collector) |
| `Collectors:Sql` | 15 s | SQL Server, read-only: see [SQL Server collector](#sql-server-collector) |
| `Collectors:EventLog` | 30 s | System and Application event logs: see [Event log collector](#event-log-collector) |
| `Collectors:AppLogs` | 30 s | Custom application logs; off until a source is configured: see [Application logs](#application-logs) |
| `Collectors:ScheduledTasks` | 60 s | Task Scheduler, read-only: see [Scheduled tasks](#scheduled-tasks) |

Each collector also has an `Enabled` flag. If a collector fails, it is retried with back-off (capped at 5 minutes,
or at its interval if that is longer). Its failure never affects the other collectors, and its state appears in
`/v1/health`.

### IIS collector

The collector reads sites from `applicationHost.config` and tails each site's W3C log folder. The agent service
account (LocalSystem) can read both. No IIS installed is normal: nothing is collected and nothing is reported as
failing.

| Key (`Collectors:Iis:…`) | Default | Notes |
|---|---|---|
| `ConfigPath` | `%windir%\System32\inetsrv\config\applicationHost.config` | |
| `BackfillHours` | 24 | On a site's first run, older lines are skipped (0–336) |
| `FlushDelaySeconds` | 120 | A minute is sent this long after it ends, or as soon as a later minute is logged |
| `MaxLinesPerRun` | 200000 | Shared by all sites; the backlog continues on the next run |
| `SlowRequestMs` | 5000 | Requests at least this slow are kept as samples |
| `SlowestPerMinute` | 5 | Slowest requests kept per site per minute |
| `MaxErrorSamplesPerMinute` / `MaxSlowSamplesPerMinute` | 100 / 200 | Caps per site per minute (aggregates still count everything) |
| `MaxUrlsPerMinute` | 200 | The rest are folded into `{other}` |
| `MaxClientsPerMinute` | 50 | Plus the 10 clients that used the most time |
| `QueryStringAllowList` | [] | Query-string keys kept in samples; everything else is dropped |
| `IncludeUserNames` | false | Keep `cs-username` in samples |
| `HashClientIps` | false | Replace client IPs with a salted HMAC (`h:…`). The salt is per install |
| `SitesIntervalMinutes` | 60 | Re-send the sites snapshot at least this often |

Recommended IIS fields: `time-taken`, `sc-bytes`, `cs-bytes`, `cs-host`. Missing ones are shown on the Server
(IIS-CFG-001) with the exact `appcmd` command to enable them. If IIS is behind a proxy, also log `X-Forwarded-For`
as a custom field: the first address in it is then used as the client.

The collector cannot read server-wide central logging, non-W3C formats or ETW-only logging. Each such site
appears in the sites snapshot with the reason.

The sites snapshot also carries each site's bindings (protocol and `ip:port:host`) and its request filtering
for file extensions: the server-wide `requestFiltering/fileExtensions` merged with the site's `<location>`
section. A site's own `web.config` is not read.

### SQL Server collector

The collector only reads. Every query runs with `LOCK_TIMEOUT 5000`, READ UNCOMMITTED, `DEADLOCK_PRIORITY LOW`
and `ApplicationIntent=ReadOnly`. It works with SQL Server 2016 and later. Statement text is redacted before it is
stored: literals become `?` / `'?'` and comments are removed.

**Which instances.** Instances installed on the machine are found in the registry (`AutoDiscover`, on by
default). Instances in `Collectors:Sql:Instances`, added with `sql-add`, take precedence and can be remote.

The agent uses SqlClient's managed networking: TCP and named pipes only (D-052). Shared memory and `(localdb)`
names are not supported. If a local instance has only shared memory enabled, the Server shows "Only shared memory
is enabled. Enable TCP/IP or Named Pipes…". Accepted addresses:
- `tcp:host,port`
- `host\instance` (needs SQL Browser)
- `np:\\host\pipe\…` or `\\host\pipe\…`

**Login.** Create the read-only login with the script from `syslense-agent sql-setup`. Review it, then run it
yourself as sysadmin; re-run it after creating new databases. It grants:
- VIEW SERVER STATE and VIEW ANY DEFINITION;
- SELECT on the msdb job and backup tables;
- in each user database, a user with VIEW DATABASE STATE;
- SELECT on `dbo.CommandLog` (Ola Hallengren's maintenance log) in master, msdb and each user database where
  the table exists. Re-run the script after upgrading to allow it.

The default login is the service SID `NT SERVICE\SysLenseAgent` (Windows authentication). For a SQL login, use
`sql-setup --sql-login`, then:

```powershell
"<password>" | syslense-agent sql-add --name sql01 --server tcp:sql01,1433 --auth sql --user syslense_reader --password-stdin --encrypt mandatory
```

The password is stored DPAPI-protected (LocalMachine) in `agent.json`. Missing permissions, and databases without
a user, are reported in the instance status; the data they cover is skipped.

**What it collects:**

| Data | Cadence | Kind |
|---|---|---|
| Counters: PLE, batch requests/s, compilations, recompilations, total/target memory, grants pending, user connections, blocked processes, lazy writes, page reads/writes, deadlocks | 15 s samples, per-minute metrics | `sql.counters` |
| Wait-stat deltas (benign waits filtered; restarts and clears handled) | Every minute | `sql.waits` |
| Running requests that are long-running (≥ `LongRunningMs`), blocked or blocking, plus idle sessions that block others | 15 s samples, sent per minute | `sql.requests` |
| Memory: max/min server memory, total/target, process and OS memory, top 10 clerks | `MemoryMinutes` (5) | `sql.memory` |
| Top queries: plan cache deltas (whole instance, 5,000 busiest entries) and Query Store (each database where it is on), by CPU, duration, reads and executions | `QueryStatsMinutes` (60) | `sql.queries` |
| Configuration: version, edition, settings, databases (recovery, compat level, auto-shrink/close, Query Store state, files and growth), tempdb files | At start, then every `ConfigHours` (24) | `sql.config` |
| SQL Agent jobs, steps (passwords masked), schedules, notification, history coverage | Checked every `JobsMinutes` (5); sent when changed, at least daily | `sql.jobs` |
| New job history rows (first run: last 7 days) | `JobsMinutes` | `sql.jobhistory` |
| New backups from msdb (first run: last 30 days) | `BackupsMinutes` (5) | `sql.backups` |
| New rows of `dbo.CommandLog` (index and statistics maintenance: object, index, operation, start/end, error, page count, fragmentation), in each database of `CommandLogDatabases` where the table exists (first run: last 30 days). A table the login cannot read is reported once as degraded | `BackupsMinutes` | `sql.commandlog` |
| Error log: severity ≥ 16, I/O problems, deadlocks, restarts, memory paging, failed logins (reason only). Local instances only; read from the ERRORLOG file | `ErrorLogMinutes` (1) | `sql.errorlog` |
| Index usage, sizes, definitions and missing-index suggestions per database | Daily, in the off-peak window | `sql.indexes` |
| Fragmentation (LIMITED, indexes ≥ `FragmentationMinPages`) and heap forwarded records (DETAILED up to `HeapDetailedMaxPages`, else SAMPLED) | Weekly on `FragmentationDay`, off-peak | `sql.fragmentation` |
| Status of every instance: connected, login, version, error, missing permissions, databases without access | On change, at least hourly | `sql.status` |

| Key (`Collectors:Sql:…`) | Default | Notes |
|---|---|---|
| `AutoDiscover` | true | Monitor local instances without configuration |
| `Instances` | [] | `Name`, `Server`, `Enabled`, `Authentication` (Windows/Sql), `UserName`, `PasswordProtected`, `Encrypt` (Optional/Mandatory/Strict), `TrustServerCertificate`, `IncludeDatabases`, `ExcludeDatabases` |
| `LongRunningMs` | 500 | Shorter requests are only sampled when blocked or blocking (D-085) |
| `TopQueries` | 50 | Per ranking per interval |
| `OffPeakStartHour` / `OffPeakEndHour` | 1 / 5 | Agent machine local time; the window may wrap past midnight |
| `FragmentationDay` | Sunday | |
| `IncludeSystemDatabases` | false | For index collection |
| `CommandLogDatabases` | [] = `master`, `msdb` | Databases where `dbo.CommandLog` is looked for |
| `CommandTimeoutSeconds` / `MaintenanceCommandTimeoutSeconds` | 30 / 1800 | |

LocalDB, and servers whose performance counters are disabled, have no `sys.dm_os_performance_counters` rows.
The collector then reports itself degraded and takes memory totals from `sys.dm_os_sys_info`. Extended Events are
not used yet (D-059).

### Event log collector

The collector reads the System and Application logs through the event log API (`events.windows`). It reads only:
- Critical, Error and Warning events;
- a short list of notable informational events: startup and shutdown (6005/6006/6008, User32 1074/1076,
  Kernel-General 12/13, Kernel-Power 41/109), service installs, application pool recycles, MSI installs and
  Windows Update installs.

Each event gets a category from its provider and event id, never from its message text, so classification also
works on non-English Windows (D-069):
- `unexpected_shutdown`, `shutdown`, `startup`;
- `disk` (disk, NTFS, volume and storage drivers);
- `resource` (memory exhaustion, Resource-Exhaustion-Detector);
- `dotnet` (.NET Runtime);
- `app_crash` (Application Error, Application Hang, WER);
- `iis` (WAS, W3SVC, IIS-*);
- `service` (Service Control Manager failures);
- `sql` (MSSQL$…, SQLSERVERAGENT, SQLAgent$…);
- `change` (installs and updates);
- `other`.

It also extracts a subject: the application pool, service, faulting application or SQL instance the event is
about.

The position is the last `EventRecordID` read per channel, committed with the events. The first run reads back
`BackfillHours` (24). A cleared log is detected (the newest record id goes backwards) and read again from the
backfill window. A missing channel, or one the agent may not read, is reported as degraded.

Messages are rendered in the OS language. Credentials (`password=…`, bearer tokens, credentials in URLs,
`-P`/`--password` arguments) and, by default, e-mail addresses are masked before storing. Add your own patterns
in `Redact`.

| Key (`Collectors:EventLog:…`) | Default | Notes |
|---|---|---|
| `Channels` | [] → System, Application | Other channels (e.g. `Microsoft-Windows-TaskScheduler/Operational`) can be added |
| `BackfillHours` | 24 | First run, or after the log was cleared |
| `MaxEventsPerRun` | 2000 | Per channel; the rest is read on the next run |
| `MaxMessageLength` | 2000 | |
| `MaskEmails` / `Redact` | true / [] | Redaction regexes (250 ms timeout; on timeout the whole text is replaced) |

### Application logs

Each source in `Collectors:AppLogs:Sources` is a folder plus a file pattern. Every recently written file that
matches is followed from its own position:
- date-named files (`app-20251125.log`) and size-rolled files work;
- rename-rolling (`app.log` → `app.log.1`) works, because a file is identified by its first line (D-064);
- UTF-8 and UTF-16 files are read; files are opened shared, never locked, and a file the writer has locked is
  retried later with its position kept.

Lines that do not start an entry are part of the previous one (stack traces). The last entry of a file is held back
until the file has been quiet for one pass (D-065). Only these entries are sent (`applog.entries`):
- entries at `MinLevel` (Warning) and above;
- entries matched by a job or event rule.

Everything else is counted per source and minute (`applog.minutes`: total, warnings, errors, and entries dropped
by the `MaxEntriesPerMinute` cap). A status per source is sent on change and hourly (`applog.sources`): files
matched, bytes behind, lines rejected, problems.

**Presets.** Only generic, widely used layouts are built in (D-066). Anything else is a `Pattern` of your own.
The easiest way to write one is the App's **log source editor** (Settings → Custom log sources), which saves it into `agent.json` for you (D-086).

| Preset | Lines |
|---|---|
| `Generic` | `[yyyy-MM-dd HH:mm:ss(.fff)] [LEVEL] message` |
| `Serilog` | Serilog file/console default: `yyyy-MM-dd HH:mm:ss.fff zzz [INF] message` |
| `NLog` | NLog default layout: `longdate\|LEVEL\|logger\|message` |
| `Log4Net` | log4net's usual pattern: `date [thread] LEVEL logger (context) - message` |
| `Clef` | Serilog compact JSON (`@t`, `@l`, `@mt`/`@m`, `@x`) |
| `JsonLines` | Any JSON-lines log; common property names are recognised, others are mapped with `Fields` |

No preset has event or job rules: what counts as an event is specific to each application, so it is configuration.

**Jobs.** A source can describe the batch jobs its application logs (exports, backups, imports, syncs), so they
show as runs with a duration and an outcome, next to SQL Agent jobs and scheduled tasks. Each job has up to three
patterns, tried on the entry's message:
- `Start`, `End`, `Failed`: at least one is needed. A `Failed` match raises the entry to Error;
- the named group `job` identifies one instance (e.g. the database or file the run is about), so overlapping
  runs pair correctly. Without it, runs of a job are paired one at a time;
- `duration`, `size` and `speed` groups are read as values (`5s`, `2m 14s`, `3h 14m 23s`, `00:47:11`, `1532 ms`;
  `41.3 GB`; `0.86 MB/s`, `12 Mbit/s`); any other named group becomes an attribute.

Job entries are sent as events named `<job>:start`, `<job>:end` and `<job>:failed`; the Server pairs them into
runs (D-074). An end without a start becomes a run that started at end − logged duration; a start that is followed
by another start of the same instance is shown as "no end logged".

**Events.** `Events` rules tag single entries (e.g. `cache_cleared`, `import_completed`) with the same value
extraction. Event names may not contain `:` (reserved for jobs).

**A source of your own:**

```json
{
  "SysLense": { "Collectors": { "AppLogs": { "Sources": [
    {
      "Name": "OrderService",
      "Folder": "D:\Apps\OrderService\logs",
      "Preset": "Serilog"
    },
    {
      "Name": "Exporter",
      "Folder": "C:\ProgramData\Exporter\Logs",
      "FilePattern": "export-*.log",
      "Preset": "Generic",
      "TimeZone": "W. Europe Standard Time",
      "Jobs": [
        {
          "Name": "export",
          "Start": "^Export started for (?<job>\w+)",
          "End": "^Export finished for (?<job>\w+) in (?<duration>\S+), (?<size>\d+ [KMG]B)",
          "Failed": "^Export failed for (?<job>\w+)"
        }
      ]
    },
    {
      "Name": "Importer",
      "Folder": "D:\Apps\Importer\logs",
      "Pattern": "^(?<timestamp>\d{2}/\d{2}/\d{4} \d{2}:\d{2}:\d{2}) (?<level>\w+) (?<message>.*)$",
      "TimestampFormats": [ "dd/MM/yyyy HH:mm:ss" ],
      "Events": [ { "Name": "import_completed", "Pattern": "Imported (?<size>\d+) rows in (?<duration>\S+)" } ]
    }
  ] } } }
}
```

A longer, illustrative example for a made-up tool is in [`docs/examples/`](examples/README.md). Examples are never
loaded by default.

| Key (per source) | Default | Notes |
|---|---|---|
| `Name`, `Folder` | — | Required. `Folder` may use environment variables |
| `FilePattern` / `Recursive` | `*.log` / false | File name pattern only, no path |
| `Preset` | — | `Generic`, `Serilog`, `NLog`, `Log4Net`, `Clef` or `JsonLines` |
| `Format` | `regex` | `regex` or `jsonl` |
| `Pattern` | from preset | Regex with named groups: `timestamp` (required), `level`, `message`, `thread`, `logger`; any others become attributes |
| `Fields` | — | For JSON lines: role → property (`timestamp`, `level`, `message`, `exception`, `entity`, `duration`, `size`, `speed`, `event`) |
| `TimestampFormats` | ISO-like | .NET formats; times without an offset are in `TimeZone` |
| `TimeZone` | agent machine | Windows or IANA id, e.g. `UTC` |
| `Multiline` | true for regex | |
| `MinLevel` | Warning | Entries below are only counted |
| `DurationUnit` | ms | For bare numbers in `duration` |
| `Jobs` | [] | `Name` (letters, digits, `_ - .`), `Start`, `End`, `Failed`; tried before `Events` |
| `Events` | [] | `Name`, `Pattern`, optional `Level` (raises severity only) |
| `Redact` | [] | Added to the collector-wide `Redact` |

Collector-wide (`Collectors:AppLogs:…`):

| Key | Default |
|---|---|
| `BackfillHours` | 24 |
| `MaxLinesPerRun` | 100,000, shared by the sources |
| `MaxFilesPerSource` | 20 |
| `MaxEntriesPerMinute` | 300 |
| `MaxLinesPerEntry` | 200 |
| `MaxMessageLength` | 4000 |
| `MaskEmails` / `Redact` | true / [] |
| `StatusIntervalMinutes` | 60 |

**Add, check and remove sources** (elevated prompt for add/remove):

```powershell
syslense-agent applog-add --file source.json      # e.g. the JSON the App's log source editor shows; stdin without --file
syslense-agent applog-test --source Exporter      # newest file of the source
syslense-agent applog-test --source Exporter --file C:\temp\sample.log --show 30
syslense-agent applog-remove --name Exporter
```

`applog-add` checks the definition exactly as the service does and adds it to `agent.json`, replacing a source
with the same name. Other settings are kept. The App's Settings page does the same (D-086). The service
picks the change up while running. If the new file is invalid, it keeps its previous settings, logs the errors and
reports the `applogs` collector as degraded until the file is fixed. The agent API stays read-only.

`applog-test` shows:
- how many lines parse and which match nothing;
- what would be sent, the event counts and the job runs found;
- the last entries with their extracted values.

It reads only the last 512 KB and changes nothing.

### Scheduled tasks

The collector reads Task Scheduler through its COM API. The agent's interface definitions declare only getters,
so it does not run, change or delete tasks (D-067).

Tasks under `\Microsoft\` are skipped unless `IncludeMicrosoft` is true; more folders can be excluded with
`ExcludeFolders` (e.g. `\Vendor`). The list (`tasks.scheduled`) carries, for each task:
- state;
- author and run-as account (SIDs resolved);
- actions, with passwords masked;
- triggers in words ("Weekly on Mon, Wed at 02:30, repeating every 15 min for 2 h");
- last run and last result ("Exit code 1", "Failed: access denied");
- next run, missed runs and the time limit.

The list is sent when it changes, and every `SnapshotIntervalMinutes` (60).

Runs (`tasks.runs`) are inferred from successive checks (D-068):
- a run starts at Task Scheduler's last run time;
- it ends at the first check at which the task is no longer running, so the end is accurate to the interval (60 s);
- a run that starts and ends between two checks has a start and a result, but no end.

## Pull API (contract v1)

Every request must carry the `X-Api-Key: <key>` header. The API is HTTPS only (TLS 1.2/1.3), listens on 127.0.0.1
only, and supports gzip.

- `GET /v1/health` returns `AgentHealth`: version, time zone, clock, per-collector status, storage, and the Agent's
  own CPU/RAM.
- `GET /v1/batches?since=<cursor>&kinds=a,b&limit=<n>` returns a `BatchPage` with `items[{cursor, kind,
  createdUtc, payload}]`, `nextCursor`, `hasMore`, `oldestAvailableCursor` and `latestCursor`.
  - Cursors are monotonic and never reused.
  - **Gap detection:** if `since + 1 < oldestAvailableCursor`, data was pruned before it was pulled.
  - Payload shapes are in `SysLense.Contracts.Payloads`. Deserialize them with `ContractsJsonContext`.

| Kind | Payload | Cadence |
|---|---|---|
| `perf.counters` | `MetricsPayload`: per-minute avg/min/max of CPU, queue, memory, paging and disks | 1 per minute |
| `perf.network` | `MetricsPayload`: bytes/s avg/min/max, with `sum` holding the exact bytes in that minute | 1 per minute |
| `perf.processes` | `ProcessesPayload` | 1 per minute |
| `perf.diskspace` | `DiskSpacePayload` | Every 15 minutes |
| `host.snapshot` | `HostSnapshotPayload` | At start, then hourly |
| `iis.requests` | `IisRequestsPayload`: per site and per method + URL, per minute (site total has `url` null) | When minutes complete |
| `iis.clients` | `IisClientsPayload`: busiest clients per minute | When minutes complete |
| `iis.samples` | `IisSamplesPayload`: slowest, 5xx and slow requests | When minutes complete |
| `iis.sites` | `IisSitesPayload`: sites, fields, tail status, problems | On change, at least hourly |
| `sql.counters` | `MetricsPayload`: SQL Server counters per minute (instance = SQL instance name) | 1 per minute |
| `sql.waits`, `sql.requests`, `sql.memory`, `sql.queries`, `sql.config`, `sql.jobs`, `sql.jobhistory`, `sql.backups`, `sql.errorlog`, `sql.indexes`, `sql.fragmentation`, `sql.status` | `Sql*Payload` in `SqlPayloads.cs` | See [SQL Server collector](#sql-server-collector) |
| `events.windows` | `WindowsEventsPayload` in `EventPayloads.cs` | See [Event log collector](#event-log-collector) |
| `applog.entries`, `applog.minutes`, `applog.sources` | `AppLog*Payload` in `EventPayloads.cs` | See [Application logs](#application-logs) |
| `tasks.scheduled`, `tasks.runs` | `ScheduledTask*Payload` in `EventPayloads.cs` | See [Scheduled tasks](#scheduled-tasks) |

Every request after rate limiting is logged to the `pull_audit` table, including rejected ones. The table follows
the same retention as the data.

## Development

Run with `DOTNET_ENVIRONMENT=Development` (the launch profile does this). It uses an ephemeral certificate, binds
to 127.0.0.1:7444 only, stores data in `bin/.../data-dev`, and accepts the API key `dev-key`:

```bash
curl -k --compressed -H "X-Api-Key: dev-key" "https://127.0.0.1:7444/v1/batches?since=0"
```

The SQL integration tests (`Category=Integration`) use the developer's LocalDB (`MSSQLLocalDB`, through its named
pipe), or any instance named in the `SYSLENSE_TEST_SQL` environment variable. They create a scratch database
`SysLenseTest_<id>`, read it and drop it. Nothing else on the instance is changed. They skip when no instance is
available.

Build the release zip (both programs, self-contained) with `packaging/package.ps1 -Version 0.1.0` (output:
`artifacts/`).
