# Qodalis.Server.Plugin.Site.EfCore

EF Core store for [`Qodalis.Server.Plugin.Site`](../site).

```csharp
qd.AddSite().AddSiteEfCore(o => o.UseSqlite("Data Source=site.db"));
```

- Own context (`SiteDbContext`, tables `QdSite*`: `QdSiteSites`, `QdSitePages`, `QdSiteRevisions`, `QdSiteMenus`, `QdSiteForms`, `QdSiteSubmissions`, `QdSiteMedia`, `QdSiteVersions`, `QdSiteVersionFiles`, `QdSiteRedirects`; created on first use), or map the tables into your own context with `modelBuilder.ApplyQdSite()` and `cli.AddSiteEfCore<AppDbContext>(...)` (your migrations create them).
- `AddSiteSchema("db")` on the databases plugin adds the `qd-site` schema source so the plugin's migrations create the tables.
- The same tables and columns as the Node store (`@qodalis/server-plugin-site`); dates are ISO 8601 text, documents and snapshots JSON text. Uploaded bytes are not in the database: the plugin keeps them in its media folder.
