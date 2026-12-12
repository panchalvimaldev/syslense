# Third-party notices

SysLense uses only components under MIT, Apache-2.0 or BSD licences. Versions are pinned in
`Directory.Packages.props`. Update this file whenever a package is added or upgraded.

## Shipped with SysLense (runtime)

| Package | Version | Licence | Used by | Source |
|---|---|---|---|---|
| Microsoft.Extensions.Hosting | 10.0.15 | MIT | Agent | https://github.com/dotnet/runtime |
| Microsoft.Extensions.Hosting.WindowsServices | 10.0.15 | MIT | Agent, Server | https://github.com/dotnet/runtime |
| Microsoft.AspNetCore.Authentication.Negotiate | 10.0.15 | MIT | Server (Windows sign-in to the web page) | https://github.com/dotnet/aspnetcore |
| System.DirectoryServices.Protocols (via Negotiate) | 10.0.15 | MIT | Server | https://github.com/dotnet/runtime |
| Microsoft.Data.Sqlite (+ .Core) | 10.0.15 | MIT | Agent | https://github.com/dotnet/efcore |
| SQLitePCLRaw.bundle_e_sqlite3, .core, .provider.e_sqlite3, .lib.e_sqlite3 | 2.1.13 | Apache-2.0 | Agent (transitive) | https://github.com/ericsink/SQLitePCL.raw |
| SQLite (native e_sqlite3, bundled by SQLitePCLRaw.lib.e_sqlite3) | 3.x | Public domain (see D-029) | Agent (transitive) | https://sqlite.org/copyright.html |
| System.ServiceProcess.ServiceController | 10.0.15 | MIT | Agent (transitive) | https://github.com/dotnet/runtime |
| DuckDB.NET.Data.Full, DuckDB.NET.Bindings.Full | 1.5.6.1 | MIT | Server | https://github.com/Giorgi/DuckDB.NET |
| DuckDB (native engine, bundled by DuckDB.NET.Bindings.Full) | 1.x | MIT | Server (transitive) | https://github.com/duckdb/duckdb |
| System.Security.Cryptography.ProtectedData | 10.0.15 | MIT | Agent, Server | https://github.com/dotnet/runtime |
| Microsoft.Data.SqlClient | 8.0.0 | MIT | Agent | https://github.com/dotnet/SqlClient |
| Microsoft.Data.SqlClient.Extensions.Abstractions, Microsoft.Data.SqlClient.Internal.Logging | 8.0.0 | MIT | Agent (transitive) | https://github.com/dotnet/SqlClient |
| Microsoft.SqlServer.Server | 1.0.0 | MIT | Agent (transitive) | https://github.com/dotnet/SqlClient |
| Microsoft.Bcl.Cryptography | 10.0.16 (pinned, GHSA-jhxf-6qff-p2jg) | MIT | Agent (transitive) | https://github.com/dotnet/runtime |
| System.Configuration.ConfigurationManager, System.Security.Cryptography.Pkcs | 10.0.15 | MIT | Agent (transitive) | https://github.com/dotnet/runtime |
| ASP.NET Core shared framework | .NET 10 | MIT | Agent, Server | https://github.com/dotnet/aspnetcore |
| .NET runtime | .NET 10 | MIT | all | https://github.com/dotnet/runtime |

**The installer** (`SysLense-Setup.exe`) is built with Inno Setup 6.7.3, © Jordan Russell and Martijn Laan, under the permissive
Inno Setup License (https://jrsoftware.org/files/is/license.txt, see D-108). Its setup and uninstall programs are part of
the installer; SysLense itself contains none of its code.

**Not shipped:** `Microsoft.Data.SqlClient.SNI.runtime`, SqlClient's native Windows networking DLL, is under a
proprietary Microsoft licence. It is referenced only to exclude its assets (`ExcludeAssets="all"`), and the Agent
runs SqlClient with managed networking: TCP and named pipes (D-052).

The event log reader (`System.Diagnostics.EventLog`) comes with the ASP.NET Core shared framework, and Task
Scheduler is read through its built-in COM API: Phase 5 adds no package.

## Development and test only (not shipped)

| Package | Version | Licence | Source |
|---|---|---|---|
| xunit.v3 | 4.0.4 | Apache-2.0 | https://github.com/xunit/xunit |
| xunit.runner.visualstudio | 4.0.2 | Apache-2.0 | https://github.com/xunit/visualstudio.xunit |
| Microsoft.AspNetCore.TestHost | 10.0.15 | MIT | https://github.com/dotnet/aspnetcore |
| Microsoft.NET.Test.Sdk | 18.12.0 | MIT | https://github.com/microsoft/vstest |
| Microsoft.Testing.Extensions.TrxReport | 2.5.3 | MIT | https://github.com/microsoft/testfx |
| FluentAssertions | 7.2.2 (pinned; 8.x is commercial) | Apache-2.0 | https://github.com/fluentassertions/fluentassertions |
