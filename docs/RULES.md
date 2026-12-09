# Rule catalogue

Deterministic rules (SPEC §8). Each rule is explainable without AI, backed by evidence, has configurable
thresholds and fixture-based unit tests. This file is kept in sync with the code in `SysLense.Core` from Phase 7.

| Id | Category | Summary | Status |
|---|---|---|---|
| SQL-MEM-001 | SQL memory | `max server memory` unset on a shared server; recommend a value + script | planned (Phase 7) |
| SQL-MEM-002 | SQL memory | Page life expectancy collapse, correlated with what ran | planned (Phase 7) |
| SQL-MEM-003 | SQL memory | Committed > physical RAM / paging while SQL holds near-total memory | planned (Phase 7) |
| APP-REQ-001 | Requests | Request storm / N+1 pattern from one client on one URL | planned (Phase 7) |
| APP-REQ-002 | Requests | URL whose total time-taken dominates a CPU episode | planned (Phase 7) |
| APP-REQ-003 | Requests | Two endpoints doing the same job, one much slower | planned (Phase 7) |
| APP-REQ-004 | Requests | Server calling itself over its public IP | planned (Phase 7) |
| SEC-BOT-001 | Security | Scanner pattern: many 404s for backup/dotfile paths from one IP | planned (Phase 7) |
| SQL-IDX-001 | SQL indexes | Heap/index scans where a sibling DB has a used covering index | planned (Phase 7) |
| SQL-IDX-002 | SQL indexes | Temp/test/delete-named indexes that are heavily used → rename | planned (Phase 7) |
| SQL-IDX-003 | SQL indexes | Unused nonclustered indexes → drop candidate (+ recreate script) | planned (Phase 7) |
| SQL-IDX-004 | SQL indexes | Over-eager index maintenance; recommend thresholds | planned (Phase 7) |
| SQL-IDX-005 | SQL indexes | Heap with > 5% forwarded records | planned (Phase 7) |
| SQL-JOB-001 | SQL Agent | Jobs failing (incl. silently) | planned (Phase 7) |
| SQL-JOB-002 | SQL Agent | Overlapping heavy windows (maintenance / backups / CHECKDB / business hours) | planned (Phase 7) |
| SQL-JOB-003 | SQL Agent | Job history retention < 7 days | planned (Phase 7) |
| BKP-001 | Backups | Full backup before/during index maintenance → inflated differentials | planned (Phase 7) |
| BKP-002 | Backups | Backup/upload work in business hours; throughput and duration | planned (Phase 7) |
| BKP-003 | Backups | System memory pressure during backups (file cache) | planned (Phase 7) |
| SYS-CPU-001 | System | Sustained business-hours CPU bursts with attribution | planned (Phase 7) |
| SYS-DSK-001 | System | Disk latency spikes with attribution | planned (Phase 7) |
| SYS-DSK-002 | System | Volume free-space trend and days-to-full | planned (Phase 7) |
| SYS-OS-001 | System | OS / SQL Server end of support approaching | planned (Phase 7) |
| IIS-CFG-001 | IIS | Useful IIS log fields missing | detection and fix shown since Phase 3; finding in Phase 7 |
| SQL-CFG-001 | SQL config | Query Store off on user databases | detection and fix shown since Phase 4; finding in Phase 7 |
| NET-001 | Network | Monthly transfer, peak Mbps, web vs non-web split | planned (Phase 7) |
