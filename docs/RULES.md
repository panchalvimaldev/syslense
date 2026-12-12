# Rule catalogue

The fixed rules of the health check (SPEC §6.2), in report order. The code is in
`src/SysLense.Core/HealthCheck/HealthRules*.cs`. Each rule reads the output of the Toolbox checks and produces
findings with evidence, why it matters, what to do and, where useful, a script. Scripts are only shown; SysLense
never runs them. There is no AI in any rule.

A rule whose checks have no data (no IIS, no SQL Server) finds nothing. A rule that fails is skipped and named
under "Notes and coverage" in the report.

Names in *italics* are settings under `SysLense:Health`, editable on the Settings page; the default is in brackets.

| Rule | Reports when | Severity |
|---|---|---|
| `sql-max-memory` | Max server memory is not set. Recommends a value, with a script. | High if SQL Server holds at least *SqlMemorySharePct* (75%) of RAM, otherwise medium |
| `memory-pressure` | Committed memory peaks at *MemoryCommitPct* (100%) of RAM or more, or busy-time RAM use is 95% or more. Says so when SQL Server holds at least *SqlMemorySharePct* (75%). | High |
| `sql-page-life-drop` | Page life expectancy falls by at least *PageLifeDropPct* (75%) against the highest value of the 30 minutes before. Names what was running. | High in business hours, otherwise medium |
| `cpu-burst` | CPU stays at *CpuBurstPct* (60%) or more for at least *CpuBurstMinutes* (5) and touches business hours. Names the top URLs, queries and jobs of that time. | High if the worst burst averages 85% or lasts 30 minutes, otherwise medium |
| `iis-request-storm` | One client calls one URL at least `Toolbox:StormMinCalls` (300) times within `Toolbox:StormWindowMinutes` (10), at 5 or more times its usual rate. | High if response times at least double and the slowest takes 10 s or more, otherwise medium |
| `iis-called-together` | Two URLs are called in the same minutes, in at least `Toolbox:TogetherMinMinutes` (30) minutes, and one takes at least *SlowerRatio* (3) times as long. | Medium if the slower one averages 1 s or more, otherwise low |
| `iis-scanner` | A client meets the scanner rule of `iis_scanners` (at least 50 not-found errors in 10 minutes, and at least 80% of its requests; `Toolbox:Scanner*`). | High if it looks for backup files and a site does not refuse such extensions, otherwise medium |
| `sql-job-failing` | A SQL Agent job failed in the period. | High |
| `sql-job-history-short` | SQL Agent job history reaches back less than *JobHistoryMinDays* (14). | Low |
| `job-overlap` | Two heavy SQL Agent jobs (*HeavyJobMinutes*, 15, or longer) overlap by 5 minutes or more. | Medium |
| `job-business-hours` | A heavy job (SQL Agent, or found in a custom log) runs at least 5 minutes into business hours, at least twice if the period is longer than 2 days. | Medium |
| `sql-full-backup-with-maintenance` | Index maintenance runs during a full backup or within 6 hours after it, **and** that database's differentials are large: 3 times the other databases' median, or 10% of a full backup if there are no others. | Medium |
| `sql-maintenance-too-much` | At least 20 rebuilds, half or more of them on indexes under 30% fragmented; or 20 minutes or more a night reorganising indexes of 1 GB or more that are under 20% fragmented on average. | Medium |
| `sql-sibling-index` | A table is scanned at least *TableScansPerDay* (500) times a day, and another database has an index on the same table that is read at least *IndexReadsPerDay* (1,000) times a day. Gives the create script. | Medium |
| `sql-temp-named-index` | An index with a temporary-looking name is read at least *IndexReadsPerDay* (1,000) times a day. Says rename, not drop. | Low |
| `sql-unused-index` | A nonclustered index of 10 MB or more has no reads in at least 7 days of statistics and at least 100 writes a day. Gives drop and recreate scripts. | Low |
| `sql-heap-forwarded` | A heap of 10,000 rows or more has at least *ForwardedRecordsPct* (10%) forwarded records. | Medium |
| `disk-filling` | At its current growth a disk is full within *DiskFullWarnDays* (90), or it is 95% full. | High within *DiskFullUrgentDays* (30), otherwise medium |
| `sql-slow-query` | A query that ran at least twice averages *SlowQueryMs* (1,000 ms) or more. At most 3, by total duration. | Medium |
| `iis-log-fields` | A site that logs does not record a useful field (`time-taken`, `sc-bytes`, `cs-bytes`, `cs-host`). | Low |
| `sql-query-store-off` | Query Store is off on a user database (SQL Server 2016 or later). | Low |
| `end-of-support` | Extended support for Windows Server or SQL Server has ended, or ends within 365 days. | High if ended, otherwise medium |

**Overall state:** "Needs attention" with at least one high finding, "Worth a look" with medium findings only,
"Healthy" otherwise. Low findings do not change it.

**Business hours** are *BusinessDays* (Mon-Fri), *BusinessStart* (08:00) and *BusinessEnd* (18:00), in the server's
local time.

**Expected findings.** A finding marked "Expected — ignore" is recognised by its rule and the object it is about
(instance, database, job, URL …), so it stays hidden when the numbers change. It is listed under "Notes".

## Server size

| Part | Formula |
|---|---|
| vCPU | Lower value: busy-time CPU (95th percentile) stays under 65%, and the worst period of 5 minutes or more under 95%. Upper value: the peak minute stays under 90%. |
| RAM | (Peak use of everything but SQL Server + what SQL Server needs) + 25%. What it needs is its user data files + 20% + 1 GB, at most what it held. |
| Disk | (Used + one year of growth) + 25%. |
| Bandwidth | Monthly transfer × 1.5. |

Each result is rounded up to the next common size.
