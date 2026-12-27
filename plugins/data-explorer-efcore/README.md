# Qodalis.Cli.Plugin.DataExplorer.EfCore

EF Core store for the saved queries of the data explorer (the `/api/qcli/data-explorer/saved-queries` routes and the Console's Data explorer page).

```csharp
cli.AddDataExplorerEfCore(o => o.UseSqlite("Data Source=explorer.db"));
```

- Own context (`DataExplorerDbContext`, table `QcliDataExplorerSavedQueries`, created on first use), or map the table into your own context with `modelBuilder.ApplyQcliDataExplorer()` and `cli.AddDataExplorerEfCore<AppDbContext>(...)` (your migrations create it).
- `AddDataExplorerSchema("db")` on the databases plugin adds the `qcli-data-explorer` schema source so the plugin's migrations create the table.
- The store replaces the data explorer plugin's JSON file (setting `savedQueries`: `auto`); set that setting to `off` to turn saved queries off.
- Dates are ISO 8601 UTC text (`2026-12-26T10:30:00.000Z`); the parameters are JSON text. An update is `UPDATE ... WHERE Id = @id AND Version = @expected`: of several updates with the same version exactly one wins.
- The list is ordered by `LOWER(Name)`, then the last change first, in the database's collation, so names with accents or punctuation can order differently than in the JSON file.
