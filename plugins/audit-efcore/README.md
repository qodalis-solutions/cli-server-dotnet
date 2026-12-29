# Qodalis.Cli.Plugin.Audit.EfCore

Entity Framework Core store for the [Qodalis CLI Server audit log](../audit/README.md). Keeps the audit log (sign-ins, user and group changes, shells, tokens, and the host's own events) in a database, so it survives restarts and is shared by every instance of the server.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.Audit.EfCore
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.Audit.EfCore;

builder.Services
    .AddControllers()
    .AddCli(cli =>
    {
        cli.AddUsers();

        // Keep the audit log in PostgreSQL (any EF Core provider works); adds the audit plugin too
        cli.AddEfCoreAuditStore(o => o.UseNpgsql(connectionString));
    });
```

The `QcliAuditEntries` table is created on first use, also inside a database that already has other tables.

## Table names (1.0.0-beta.30)

The table is `QcliAuditEntries` (cli-server-dotnet#99: `Qcli` + PascalCase, the same on the three servers). On the first start
after an upgrade the store renames the `audit_entries` of 1.0.0-beta.29 and older to the new name, with its keys and indexes, keeping the rows.
The store's options (`AddEfCoreAuditStore(..., o => ...)`) set the names: `TablePrefix` (default `Qcli`), `Tables["…"]` for one table, `Schema`, and
`LegacyTableNames = true` to keep the old names.

A host that maps the table in its own model (`modelBuilder.ApplyAuditStorageModel()`) gets the new name there too: its next
`dotnet ef migrations add` generates the `RenameTable`, or it keeps the old name with `ApplyAuditStorageModel("audit_entries")` and `LegacyTableNames = true`.

With the [databases plugin](../databases-efcore), the schema is a source of a database, so the Console shows it and startup applies it.

```csharp
cli.AddDatabases(d => d.AddAuditStoreSchema("cli", db => db.ApplyMigrationsOnStartup()));
```

## Host migrations

A host that manages its database with EF Core migrations can create the table in its own migrations instead (and fill it from its own audit table there):

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ApplyAuditStorageModel();
}
```

## Retention

Entries are kept until cleared (`DELETE /api/v1/qcli/audit`) or pruned. Unlike the in-memory store, which keeps
at most 200 failed sign-ins, the database keeps every entry, including one per failed sign-in from anyone on the
internet: **prune on a schedule**, for example with a daily job (jobs plugin):

```csharp
public sealed class PruneAuditJob : ICliJob
{
    public async Task ExecuteAsync(ICliJobExecutionContext context, CancellationToken cancellationToken) =>
        context.Properties["deleted"] = await context.Services.GetRequiredService<IAuditStore>()
            .PruneAsync(DateTimeOffset.UtcNow.AddDays(-365), cancellationToken);
}

cli.AddJob(new PruneAuditJob(), o => { o.Id = "prune-audit"; o.Interval = TimeSpan.FromDays(1); o.RunOnStart = true; });
```

`GET /api/v1/qcli/audit` returns 100 entries when the request names no `limit`, and at most 1000. Its `from`/`to` time
range is filtered in the database query.

## Terminal commands

None of its own: it stores the log of the [audit plugin](../audit/README.md#terminal-commands), managed with that
plugin's commands (`audit`, `last`, `audit clear`). Its migrations show in `databases runs` when the
[databases plugin](../databases/README.md#terminal-commands) runs them (`AddAuditStoreSchema`).

## Install from the Console or in code

The package declares an entry point (`AuditEfCorePluginEntry`, plugin id `audit-efcore`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddConnection("audit", "sqlite", settings: new JsonObject { ["file"] = "audit.db" });
cli.AddPlugin<AuditEfCorePluginEntry>(new { connection = "audit" });
```

The entry provides the store only: the audit log's routes and Console page come from the
[audit plugin](../audit/README.md) (`cli.AddAudit()`, the users plugin, or `audit` from the plugin store), which keeps this
store whether it is added before or after. `AddEfCoreAuditStore` in code adds the audit plugin too.

Its settings (config provider `audit-efcore` unless noted; code options are their defaults, saved settings override them):
`connection` (a SQL connection of the server: SQLite, PostgreSQL or SQL Server, with the Console's connection picker; empty: this plugin's own SQLite file in its data folder when it already exists, else the default SQL connection, else that file; `none`: the file), `tablePrefix`; kept in `plugin-settings.json` and read at start. The old `dialect` and `connectionString` still work: the first start after the update runs on them, then the upgrade step turns them into a connection named after the plugin (a SQLite file becomes a `sqlite` connection; an empty string of the postgres or mssql dialect, the connection of the database-postgres or database-mssql plugin, which also bring the providers when installed from the plugin store) and removes the old keys; as code options they become a code connection with a deprecation warning. A connection of a type without an EF Core dialect (MySQL, ...) or one that does not exist lists the plugin as `needs-configuration` with `missing: settings.connection (...)`; see 
[Server plugins](../../README.md#server-plugins-from-code-or-the-console).

## License

MIT
