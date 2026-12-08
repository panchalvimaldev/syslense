# SysLense Agent — reference

The Agent runs on each monitored Windows server. It collects data, buffers it locally in SQLite and serves it,
read-only, to the SysLense Server over HTTPS. It never runs an LLM and never writes to monitored systems.

## Install

From an elevated prompt, with the exe in a stable folder (e.g. `C:\Program Files\SysLense\Agent\`):

```powershell
syslense-agent install --server-subnet 10.0.0.0/24 [--port 7444] [--bind 0.0.0.0] [--new-api-key]
```

This command:
1. Creates `%ProgramData%\SysLense` with an ACL for Administrators and SYSTEM only.
2. Creates a self-signed ECDSA P-256 TLS certificate in `LocalMachine\My`, with a non-exportable key. The Server
   pins its thumbprint.
3. Generates an API key and prints it **once**. Only its SHA-256 is stored, in `%ProgramData%\SysLense\agent.json`.
4. Creates the `SysLenseAgent` service: LocalSystem, delayed auto-start, restart on failure.
5. Adds the firewall rule `SysLense-Agent-API`: inbound TCP on the port, from the given subnet only, for this exe
   only.
6. Starts the service.

Running it again is safe. It reuses the existing certificate and key (unless you pass `--new-api-key`) and updates
the service path, port and firewall rule.

Other commands:

| Command | Purpose |
|---|---|
| `syslense-agent status` | Show the service state, config and buffer statistics (elevation is needed to read the buffer) |
| `syslense-agent api-key` | Rotate the API key. The running service picks it up without a restart |
| `syslense-agent uninstall [--purge]` | Remove the service and firewall rule; `--purge` also deletes the certificate and data |
| `syslense-agent run` | Run in the console (this is also how the service starts it) |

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
| `Api:BindAddress` / `Api:Port` | 0.0.0.0 / 7444 | The firewall rule limits callers to the server subnet |
| `Api:CertificateThumbprint` | — | Set by `install` |
| `Api:ApiKeySha256` | — | Set by `install` / `api-key`. If empty, every request is refused |
| `Api:ClientCertificateThumbprints` | [] | If not empty, mTLS is required: clients must present one of these certificates |
| `Api:RequestsPerMinute` | 120 | Per remote IP |
| `Api:DefaultPageSize` / `Api:MaxPageSize` | 500 / 5000 | |
| `Collectors:Counters` | 5 s | Windows performance counters through PDH, using English counter names on any OS language |
| `Collectors:Network` | 5 s | Cumulative adapter byte counters, excluding loopback and tunnel adapters |
| `Collectors:Processes` | 60 s, `Top` = 10 | Top processes by CPU and by private bytes, w3wp → app pool, and the Agent's own footprint |
| `Collectors:DiskSpace` | 900 s | Fixed volumes |
| `Collectors:HostSnapshot` | 3600 s | Hardware, OS, uptime and time zone |

Each collector also has an `Enabled` flag. If a collector fails, it is retried with back-off (capped at 5 minutes,
or at its interval if that is longer). Its failure never affects the other collectors, and its state appears in
`/v1/health`.

## Pull API (contract v1)

Every request must carry the `X-Api-Key: <key>` header. The API is HTTPS only (TLS 1.2/1.3) and supports gzip.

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

Every request after rate limiting is logged to the `pull_audit` table, including rejected ones. The table follows
the same retention as the data.

## Development

Run with `DOTNET_ENVIRONMENT=Development` (the launch profile does this). It uses an ephemeral certificate, binds
to 127.0.0.1:7444 only, stores data in `bin/.../data-dev`, and accepts the API key `dev-key`:

```bash
curl -k --compressed -H "X-Api-Key: dev-key" "https://127.0.0.1:7444/v1/batches?since=0"
```

Publish a single self-contained exe with:
`dotnet publish src/SysLense.Agent -c Release -p:PublishProfile=win-x64` (output: `artifacts/agent/win-x64/`).
