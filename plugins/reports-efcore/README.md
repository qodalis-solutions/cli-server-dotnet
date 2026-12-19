# Qodalis.Cli.Plugin.Reports.EfCore

EF Core store for [`Qodalis.Cli.Plugin.Reports`](../reports): report definitions, stored runs, schedules and favorites.

```csharp
cli.AddReports().AddReportsEfCore(o => o.UseSqlite("Data Source=reports.db"));
```

- Own context (`ReportsDbContext`, tables `QcliReports`, `QcliReportRuns`, `QcliReportSchedules`, `QcliReportFavorites`, created on first use), or map the tables into your own context with `modelBuilder.ApplyQcliReports()` and `cli.AddReportsEfCore<AppDbContext>(...)` (your migrations create them).
- `AddReportsSchema("db")` on the databases plugin adds the `qcli-reports` schema source so the plugin's migrations create the tables.
- Call it before or after `AddReports`; it replaces the in-memory `IReportsStore`.
- Dates are ISO 8601 UTC text (`2026-12-19T10:30:00.000Z`); JSON columns are text. A definition is saved with an optimistic version check (`UPDATE ... WHERE Version = @expected`).
