# Qodalis.Cli.Plugin.Content.EfCore

EF Core store for [`Qodalis.Cli.Plugin.Content`](../content).

```csharp
cli.AddContent().AddContentEfCore(o => o.UseSqlite("Data Source=content.db"));
```

- Own context (`ContentDbContext`, tables `QcliContent*`, created on first use), or map the tables into your own context with `modelBuilder.ApplyQcliContent()` and `cli.AddContentEfCore<AppDbContext>(...)` (your migrations create them).
- `AddContentSchema("db")` on the databases plugin adds the `qcli-content` schema source so the plugin's migrations create the tables.
