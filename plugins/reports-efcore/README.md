# Qodalis.Cli.Plugin.Reports.EfCore

EF Core store for [`Qodalis.Cli.Plugin.Reports`](../reports): report definitions, stored runs, schedules and favorites.

```csharp
cli.AddReports().AddReportsEfCore(o => o.UseSqlite("Data Source=reports.db"));
```

- Own context (`ReportsDbContext`, tables `QcliReports`, `QcliReportRuns`, `QcliReportSchedules`, `QcliReportFavorites`, `QcliReportWorkers`, `QcliReportSettings`, created on first use), or map the tables into your own context with `modelBuilder.ApplyQcliReports()` and `cli.AddReportsEfCore<AppDbContext>(...)` (your migrations create them).
- `AddReportsSchema("db")` on the databases plugin adds the `qcli-reports` schema source so the plugin's migrations create the tables.
- Call it before or after `AddReports`; it replaces the in-memory `IReportsStore`.
- Dates are ISO 8601 UTC text (`2026-12-19T10:30:00.000Z`); JSON columns are text. A definition is saved with an optimistic version check (`UPDATE ... WHERE Version = @expected`).
- Work handed to a worker (API and worker on one database, [reports README](../reports#api-and-worker)): `QcliReportRuns.Worker` and the `QcliReportWorkers` heartbeat table (migration `2` of `qcli-reports`; a store of an earlier release gets both on first use). A host that maps the tables into its own context (`ApplyQcliReports`) needs a migration for them. A queued run is claimed with one `ExecuteUpdate ... WHERE Status = 'queued'`.
- The signed links' secret (`reports.linkSecret`) is a row of `QcliReportSettings` (`Name`, `Value`), so an API and a worker agree on it. A store of an earlier release gets the table on first use; a host that maps the tables into its own context (`ApplyQcliReports`) needs a new migration for it.
