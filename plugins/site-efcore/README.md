# Qodalis.Server.Plugin.Site.EfCore

EF Core store for [`Qodalis.Server.Plugin.Site`](../site).

```csharp
qd.AddSite().AddSiteEfCore(o => o.UseSqlite("Data Source=site.db"));
```

- Own context (`SiteDbContext`, tables `QdSite*`: `QdSiteSites`, `QdSitePages`, `QdSiteRevisions`, `QdSiteMenus`, `QdSiteForms`, `QdSiteSubmissions`, `QdSiteMedia`, `QdSiteVersions`, `QdSiteVersionFiles`, `QdSiteRedirects`; created on first use), or map the tables into your own context with `modelBuilder.ApplyQdSite()` and `cli.AddSiteEfCore<AppDbContext>(...)` (your migrations create them).
- `AddSiteSchema("db")` on the databases plugin adds the `qd-site` schema source so the plugin's migrations create the tables.
- The same tables and columns as the Node store (`@qodalis/server-plugin-site`); dates are ISO 8601 text, documents and snapshots JSON text. Uploaded bytes are not in the database: the plugin keeps them in its media folder.

## Testing against real databases

`tests/Qodalis.Server.Tests.RealDatabases/SiteRealDatabaseTests.cs` runs the store on a real PostgreSQL, MySQL (the Oracle `MySql.EntityFrameworkCore` provider; not one of the dialects of the plugin entries) and SQL Server when the variables are set, and is skipped otherwise: migrations from nothing and step by step (each run twice, down and up), step 3 on SQL Server from the old narrow widths (catalog compared before and after), case sensitivity of redirect sources, version file paths and slugs, index key lengths, the longest values in emoji, kanji and accented text through the store and the HTTP path, and a publish end to end. Each test makes its own database (the user must be allowed to create databases).

```bash
export QD_TEST_POSTGRES='postgres://postgres:pw@127.0.0.1:5432/site'
export QD_TEST_MYSQL='mysql://root:pw@127.0.0.1:3306/site'
export QD_TEST_MSSQL='Server=127.0.0.1,1433;Database=master;User Id=sa;Password=Verify_Pass1;TrustServerCertificate=true;Encrypt=false'
dotnet test tests/Qodalis.Server.Tests.RealDatabases --filter "FullyQualifiedName~SiteRealDatabaseTests"   # QD_TEST_REPORT=<file> writes the SQL Server step 3 before/after list
```

The classes run one after the other (an emulated SQL Server container is easily overloaded).
