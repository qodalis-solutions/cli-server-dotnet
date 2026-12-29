# Qodalis.Server.Plugin.Database.SqlServer

The SQL Server driver of [Qodalis Server (.NET)](https://github.com/qodalis-solutions/server-dotnet): `Microsoft.Data.SqlClient` (ADO.NET, for the databases plugin) and `Microsoft.EntityFrameworkCore.SqlServer` (EF Core, for the EF Core stores), in one package, so the
[databases plugin](../databases/README.md) and the EF Core stores (audit-efcore, config-efcore, filesystem-efcore,
jobs-efcore, public-api-efcore, users-efcore) installed from the plugin store can keep their data in SQL Server.

A plugin installed from the plugin store runs in a load context of its own with the assemblies of its own dependencies:
the stores ship their SQLite provider, not a SQL Server driver. Install this plugin next to them: it shares its
folder's assemblies with the other plugins, each of which loads the driver in its own context (bound to its own copy of
EF Core), and registers the `mssql` dialect with one connection they all can use.

## Install from the Console

Install **database-mssql** from the Console's plugin store (Plugins > Server), set its connection, then restart:

| Setting | Type | Default | |
|---|---|---|---|
| `connection` | connection (mssql) | | a SQL Server connection (Connections page); empty: the default SQL connection when it is a SQL Server one |

Without a connection the plugin is `needs-configuration` (`missing: settings.connection`); its driver still works
for the plugins that set a connection of their own. The old `connectionString` setting still works for the first start after the update, then the upgrade step moves it into a connection named `database-mssql` (the default SQL connection when it is the first one) and removes it; as a code option it becomes a code connection with a deprecation warning.

Then pick a SQL Server connection on the databases plugin or a store (its `connection` setting; the old `dialect` setting is converted into a connection):

- leave its `connection` empty to use this plugin's connection (an install whose store had this dialect and no connection string of its own is pointed at the connection `database-mssql` by the upgrade step) (every store keeps its tables apart with its own
  `tablePrefix`), or
- set a connection of its own (another database, other credentials).

A store whose dialect is `mssql` without a connection of its own, while this plugin has none, is
`needs-configuration` (`settings.connectionString or the database-mssql plugin's connection`, for the old `dialect` setting while it is not converted yet). Without this plugin the store
fails at start with `the mssql provider is not installed (...: install the database-mssql plugin, or add the package to the host)`.

## In code

A host that references this package has the driver already; the entry only adds the shared connection:

```bash
dotnet add package Qodalis.Server.Plugin.Database.SqlServer
```

```csharp
using Qodalis.Server.Plugin.Database.SqlServer;

builder.Services.AddControllers().AddQd(cli =>
{
    qd.AddConnection("db", "mssql", settings: new JsonObject { ["host"] = "localhost", ["database"] = "app", ["username"] = "app", ["password"] = "..." });
    qd.AddPlugin<SqlServerDatabasePluginEntry>(new { connection = "db" });
    qd.AddPlugin<Qodalis.Server.Plugin.Audit.EfCore.AuditEfCorePluginEntry>(new { connection = "db" });
});
```

The entry (plugin id `database-mssql`, order Driver (1), before every other plugin) is `QdDatabaseDriverPluginEntry` of
`Qodalis.Server`: the drivers it registers are on `QdBuilder.DatabaseDrivers`. See
[Server plugins](../../README.md#server-plugins-from-code-or-the-console).

## Dependencies

- `Microsoft.EntityFrameworkCore.SqlServer` 10.0.13
- `Microsoft.Data.SqlClient` 6.1.7

## License

MIT
