# Reference scenario (SPEC §11.1)

The data of this scenario is generated, not stored: 14 days of per-minute counters and IIS rows are too large
to keep as files. The generator is `tests/SysLense.Server.Tests/HealthCheck/ReferenceScenario.cs`; the tests in
`ReferenceScenarioTests.cs` (one per item of SPEC §11.1) load it into an App store and run the real health check.

All of it is made up. IP addresses are from the documentation ranges only.

| Part | Content |
|---|---|
| Server | 8 logical CPUs, 32 GB RAM, Windows Server 2016, UTC; 2026-11-16 06:00 to 2026-11-30 06:00 |
| CPU | About 7% average and 20% busy; one burst of 13 minutes at about 70% (peak 90%), Wednesday 10:05 |
| Request storm | During the burst, one client calls `/reports/detail` about 1,000 times, with rising response times |
| Called together | `/api/sync/v1` and `/api/sync/v2`; v1 is about 5 times slower |
| Scanner | Saturday 03:00, about 2,000 requests in 25 minutes, all 404, backup-file paths |
| SQL Server | Three databases with the same schema; max memory not set; one page-life drop |
| Maintenance | Two variants: rebuild everything every night, or long reorganises of large indexes |
| Backups and jobs | The full backup of one database runs with maintenance; one job fails every night; a backup tool (custom log source) runs into business hours |

The second scenario (SPEC §11.2, a healthy server with one slow query) is in `HealthyScenarioTests.cs`.
