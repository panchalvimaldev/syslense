# Security

## Reporting a vulnerability

Please report it privately: on GitHub, open the repository's **Security** tab and choose **Report a
vulnerability**. Do not open a public issue. Include the version, what you did and what happened. Remove server
names, IP addresses and other private data from logs and reports first.

Only the latest release gets security fixes.

## What SysLense can and cannot do

- **Read-only.** It never changes the server, IIS or a database. Scripts in a report are text for you to review;
  SysLense never runs them.
- **No outbound connections.** No telemetry, update checks, AI calls or CDNs. An automated test enforces it.
  SQL Server connections go to the instances on this server, or to ones you add yourself.
- **Local only.** The Agent (port 7444) and the web page (port 7443) listen on 127.0.0.1. The web page can listen
  on the network only if you set `Ui:AllowRemote`, and then only with the Windows sign-in on.
- **Sign-in.** The web page needs a Windows sign-in by a local administrator, or by a group you choose.
- **Services.** Both run as LocalSystem, because they read IIS logs, the event log and Task Scheduler, and the App
  saves settings that only administrators and SYSTEM may change. They are installed in `%ProgramFiles%`, where
  only administrators can replace them.
- **SQL Server.** A read-only login that you create yourself from a script you can review. Not sysadmin.
- **Stored data.** In `%ProgramData%\SysLense`, readable by Administrators and SYSTEM only. SQL literals and URL
  query strings are redacted before storage. The API key and any SQL password are encrypted with DPAPI.

## Checking it yourself

While SysLense runs, list its connections from an elevated PowerShell prompt. Every remote address should be this
server (or a SQL Server instance you added):

```powershell
Get-NetTCPConnection -OwningProcess (Get-Process syslense-agent, syslense-server).Id |
    Select-Object LocalAddress, LocalPort, RemoteAddress, RemotePort
```

## Checking a download

Releases are built by GitHub Actions from the tagged source and carry a signed build attestation:

```powershell
gh attestation verify SysLense-Setup-<version>.exe --repo panchalvimaldev/syslense
```

Without the GitHub CLI, compare the SHA-256 with the `.sha256` file of the release:

```powershell
Get-FileHash SysLense-Setup-<version>.exe
```

Setup and the programs are not signed with a Windows code-signing certificate, so Windows may warn about an unknown
publisher.
