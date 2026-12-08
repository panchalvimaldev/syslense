# Third-party notices

SysLense uses only components under MIT, Apache-2.0 or BSD licences. Versions are pinned in
`Directory.Packages.props`. Update this file whenever a package is added or upgraded.

## Shipped with SysLense (runtime)

| Package | Version | Licence | Used by | Source |
|---|---|---|---|---|
| Microsoft.Extensions.Hosting | 10.0.15 | MIT | Agent | https://github.com/dotnet/runtime |
| Microsoft.Extensions.Hosting.WindowsServices | 10.0.15 | MIT | Agent | https://github.com/dotnet/runtime |
| Microsoft.Data.Sqlite (+ .Core) | 10.0.15 | MIT | Agent | https://github.com/dotnet/efcore |
| SQLitePCLRaw.bundle_e_sqlite3, .core, .provider.e_sqlite3, .lib.e_sqlite3 | 2.1.13 | Apache-2.0 | Agent (transitive) | https://github.com/ericsink/SQLitePCL.raw |
| SQLite (native e_sqlite3, bundled by SQLitePCLRaw.lib.e_sqlite3) | 3.x | Public domain (see D-029) | Agent (transitive) | https://sqlite.org/copyright.html |
| System.ServiceProcess.ServiceController | 10.0.15 | MIT | Agent (transitive) | https://github.com/dotnet/runtime |
| ASP.NET Core shared framework | .NET 10 | MIT | Agent, Server | https://github.com/dotnet/aspnetcore |
| .NET runtime | .NET 10 | MIT | all | https://github.com/dotnet/runtime |

## Development and test only (not shipped)

| Package | Version | Licence | Source |
|---|---|---|---|
| xunit.v3 | 4.0.4 | Apache-2.0 | https://github.com/xunit/xunit |
| xunit.runner.visualstudio | 4.0.2 | Apache-2.0 | https://github.com/xunit/visualstudio.xunit |
| Microsoft.AspNetCore.TestHost | 10.0.15 | MIT | https://github.com/dotnet/aspnetcore |
| Microsoft.NET.Test.Sdk | 18.12.0 | MIT | https://github.com/microsoft/vstest |
| Microsoft.Testing.Extensions.TrxReport | 2.5.3 | MIT | https://github.com/microsoft/testfx |
| FluentAssertions | 7.2.2 (pinned; 8.x is commercial) | Apache-2.0 | https://github.com/fluentassertions/fluentassertions |
