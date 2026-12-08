# Test fixtures

Shared, **anonymised** sample data used by unit and acceptance tests (SPEC §15). Copied to
`<test output>/fixtures/` for every test project (see `tests/Directory.Build.props`).

| Folder        | Contents                                                              | Used from |
|---------------|-----------------------------------------------------------------------|-----------|
| `iis/`        | W3C log files (field changes mid-file, rollover, missing `sc-bytes`…) | Phase 3   |
| `sql/`        | DMV snapshots (memory, waits, index usage, Query Store, config)       | Phase 4   |
| `perf/`       | Performance-counter CSVs / per-minute aggregates                      | Phase 1   |
| `jobs/`       | SQL Agent job definitions + history (incl. step messages)             | Phase 4   |
| `backups/`    | `msdb.dbo.backupset` extracts                                         | Phase 4   |
| `eventlog/`   | Exported Windows events (XML)                                         | Phase 5   |
| `customlogs/` | SqlBackupService and generic `[ts] [LEVEL] msg` logs                  | Phase 5   |

## Anonymisation rules (mandatory before committing a fixture)
- No real customer, server, database, user or host names — use the neutral names from SPEC §15
  scenarios or generic ones (`AppDb`, `web01`).
- Client IPs: use documentation ranges (`192.0.2.0/24`, `198.51.100.0/24`, `203.0.113.0/24`) or
  RFC 1918 addresses. The one public scanner IP named in SPEC §15 is already public in the spec.
- SQL text: literals replaced by placeholders; no personal data in URLs or query strings.
- No credentials, connection strings, API keys or certificate material.
- Fixture files are byte-exact (`.gitattributes` marks them `-text`): do not let editors re-encode them.
