# Contributing

Bug reports, fixes and new rules are welcome. For anything bigger, open an issue first.

## Build and test

You need Windows and the .NET 10 SDK.

```powershell
dotnet build -c Release
dotnet test
```

Warnings are errors. Some tests use SQL Server LocalDB and are skipped when it is not installed.

`packaging/package.ps1 -Version 0.1.0` builds the installer into `artifacts/`.

Do not run `packaging/test-setup.ps1` on your own machine: it installs and removes services. CI runs it on a
throwaway one.

## Rules for every change

- **Read-only.** SysLense never changes a server, IIS or a database. Scripts are only shown.
- **No outbound connections.** No telemetry, update checks or CDNs.
- **Generic.** No real customer, server, application, database or URL name, anywhere. Use the made-up names of the
  existing fixtures, and IP addresses from the documentation ranges (`192.0.2.0/24`, `198.51.100.0/24`,
  `203.0.113.0/24`).
- **Logic in `SysLense.Core`,** with tests. Services and pages stay thin.
- **Licences:** MIT, Apache-2.0 or BSD only. Add new packages to `THIRD-PARTY-NOTICES.md`.

A new rule needs an entry in [docs/RULES.md](docs/RULES.md), a test that it finds the problem, and no finding on
the healthy server of `HealthyScenarioTests`.

The scope is in [docs/SPEC.md](docs/SPEC.md) §1. Chat, built-in AI, alerting, multi-server views and Linux are out
of scope.

By contributing you agree that your work is licensed under [Apache-2.0](LICENSE).
