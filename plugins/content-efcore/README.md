# Qodalis.Server.Plugin.Content.EfCore

EF Core store for [`Qodalis.Server.Plugin.Content`](../content).

```csharp
qd.AddContent().AddContentEfCore(o => o.UseSqlite("Data Source=content.db"));
```

- Own context (`ContentDbContext`, tables `QdContent*`, created on first use), or map the tables into your own context with `modelBuilder.ApplyQdContent()` and `cli.AddContentEfCore<AppDbContext>(...)` (your migrations create them).
- `AddContentSchema("db")` on the databases plugin adds the `qd-content` schema source so the plugin's migrations create the tables.
