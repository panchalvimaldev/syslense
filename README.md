# SysLense

SysLense shows why a Windows server with IIS or SQL Server is slow, and what to do about it. Install it on the
server, let it collect for a few days, and run a health check. You get one report: resource usage, the worst
moments and what was running, findings with fixes, and the server size you need.

- **Read-only.** It never changes the server, IIS or a database. Fixes are scripts you review and run yourself.
- **Private.** Everything stays on the server. There are no outbound connections, no telemetry and no built-in AI.
- **Light.** The collector is built to use under 1% CPU and 150 MB of memory.

![The summary of a health check report](docs/images/report-summary.png)

![A finding with its evidence and a suggested script](docs/images/report-findings.png)

*The screenshots show made-up data.*

## Install

You need Windows Server 2016 or later, 64-bit. Nothing else has to be installed, and no restart is needed.

1. Download `SysLense-Setup-<version>.exe` from the Releases page and run it on the server.
2. Follow the wizard. At the end it opens SysLense in the browser; sign in as a local administrator. The browser warns
   about the certificate, because SysLense made it itself.
3. If the server runs SQL Server, open **Settings > SQL Server** in SysLense and follow the three steps there. A database
   administrator reviews and runs a script that creates a read-only login.

Run a health check after a day or more of collecting. Seven days show a full week.

- **Open it later:** Start menu, **SysLense**.
- **Update:** run the newer Setup. Data and settings are kept.
- **Uninstall:** Windows **Installed apps** (or **Programs and Features**), **SysLense**. It asks whether to delete the collected
  data too.
- **Unattended:** `SysLense-Setup-<version>.exe /VERYSILENT /NORESTART`. The uninstaller takes the same options and then
  also deletes the data, unless you add `/KEEPDATA`.

Testing it on a real server before the first release: [docs/REAL-WORLD-TEST.md](docs/REAL-WORLD-TEST.md).

## What it collects

| Source | What |
|---|---|
| Windows | CPU, memory, disk, network, the busiest processes, event log entries, scheduled tasks |
| IIS | Requests per minute, URL and client from the IIS logs; sites and their settings |
| SQL Server | Memory, waits, running and heaviest queries, jobs, backups, index use, configuration |
| Application logs | Only the log files you add in Settings |

SQL literals and URL query strings are removed before anything is stored.

| Where | What |
|---|---|
| `C:\Program Files\SysLense` | The program |
| `C:\ProgramData\SysLense` | Settings and data, readable by Administrators and SYSTEM only. Kept for 45 days, at most 2 GB for the main database. |

## Check that nothing leaves the server

Run this in an elevated PowerShell prompt while SysLense is running. Every remote address should be the server
itself, or a SQL Server instance you added:

```powershell
Get-NetTCPConnection -OwningProcess (Get-Process syslense-agent, syslense-server).Id |
    Select-Object LocalAddress, LocalPort, RemoteAddress, RemotePort
```

## More

- [The App: pages, settings, data, security](docs/SERVER.md)
- [The Agent: collectors, commands, settings](docs/AGENT.md)
- [The rules and how the server size is calculated](docs/RULES.md)
- [Security and reporting a vulnerability](SECURITY.md)
- [Contributing](CONTRIBUTING.md), [changes](CHANGELOG.md), [specification](docs/SPEC.md)

Licensed under [Apache-2.0](LICENSE). Third-party components: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
