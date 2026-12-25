# Qodalis.Cli.Plugin.Jobs.EfCore

Entity Framework Core persistence provider for [Qodalis CLI Server Jobs](../jobs/README.md). Persists job execution history, logs, and state to any EF Core-supported database.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.Jobs.EfCore
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.Jobs.EfCore;

builder.Services
    .AddControllers()
    .AddCli(cli =>
    {
        cli.AddJob<HealthCheckJob>(o =>
        {
            o.Name = "health-check";
            o.Interval = TimeSpan.FromSeconds(30);
        });

        // Persist job history to SQLite
        cli.AddEfCoreJobStorage(o => o.UseSqlite("Data Source=jobs.db"));
    });
```

Any EF Core database provider works — SQLite, SQL Server, PostgreSQL, MySQL, etc. Just configure the `DbContextOptionsBuilder` accordingly:

```csharp
// PostgreSQL
cli.AddEfCoreJobStorage(o => o.UseNpgsql(connectionString));

// SQL Server
cli.AddEfCoreJobStorage(o => o.UseSqlServer(connectionString));
```

## Database Schema

Three tables are created automatically on first use, also inside a database that already has other tables (your
application's own):

| Table | Purpose |
|-------|---------|
| `QcliJobExecutions` | Execution records (status, timestamps, duration, error, retry attempt) |
| `QcliJobLogEntries` | Structured log entries per execution (timestamp, level, message) |
| `QcliJobStates` | Persistent job state (active/paused/stopped, last run time) |
| `QcliJobDefinitions` | The jobs defined at runtime: the definition as JSON, its `Revision` (optimistic lock) and `Version`, who created and changed it |
| `QcliJobDefinitionVersions` | Every saved version of a definition (`Name` + `Version`, the JSON, when, by whom, a note) |

`AddEfCoreJobStorage` also registers the `ICliJobDefinitionStore` (`EfCoreJobDefinitionStore`) over these two tables: a save is one transaction, the revision
check of an update is one conditional `UPDATE`, so of two saves of one revision exactly one wins. A database of an earlier release gets the two tables on the store's first start,
or through migration `3` of the `qcli-jobs` schema source with the databases plugin.

Executions keep their `properties` (the job's own values) as JSON.

Executions are indexed on `StartedAt`, `(JobId, StartedAt)` and `(Status, StartedAt)`, which history lists and
summaries filter and sort on (cli-server-dotnet#96). Tables created by an earlier version get these indexes on the
store's first start (each one checked by name, so later starts create nothing), or through migration `2` of the
`qcli-jobs` schema source with the databases plugin. A host that maps the tables in its own model (below) gets them
in its next `dotnet ef migrations add`; apply that migration before the store is first used (as startup migrations
do), since the store would otherwise create the indexes first and the migration's `CreateIndex` would fail.

Lists (`GetExecutionsAsync`, `QueryExecutionsAsync`) do not load the log entries: each run carries `LogCount`
instead. `GetExecutionAsync` (one run, the API's run detail) loads them, and `JobExecutionQuery.IncludeLogs = true`
loads them for a list. `SummarizeExecutionsAsync(since, jobIds)` counts the runs per job and status with one
`GROUP BY`, with the start of the newest one, without loading the runs:

```csharp
var summary = await storage.SummarizeExecutionsAsync(DateTime.UtcNow.AddHours(-24));
var lastSuccess = summary.Where(s => s.Status == JobExecutionStatus.Completed)
    .ToDictionary(s => s.JobId, s => s.LastStartedAt);
```

## Table names (1.0.0-beta.30)

The tables are `QcliJobExecutions`, `QcliJobLogEntries` and `QcliJobStates` (cli-server-dotnet#99: `Qcli` + PascalCase, the same on the three servers). On the first start
after an upgrade the store renames the `job_executions`, `job_log_entries` and `job_states` of 1.0.0-beta.29 and older to the new names, with their keys and indexes, keeping the rows.
The store's options (`AddEfCoreJobStorage(..., o => ...)`) set the names: `TablePrefix` (default `Qcli`), `Tables["…"]` for one table, `Schema`, and
`LegacyTableNames = true` to keep the old names.

A host that maps the tables in its own model (`modelBuilder.ApplyJobStorageModel()`) gets the new names there too: its next
`dotnet ef migrations add` generates the `RenameTable`s, or it keeps the old names with `ApplyJobStorageModel("job_executions", "job_log_entries", "job_states")` and `LegacyTableNames = true`.

With the [databases plugin](../databases-efcore), the schema is a source of a database, so the Console shows it and startup applies it.

```csharp
cli.AddDatabases(d => d.AddJobStorageSchema("cli", db => db.ApplyMigrationsOnStartup()));
```

## Host migrations

An application that manages its database with EF Core migrations can create the tables in its own migrations
instead (and fill them from its own tables there):

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ApplyJobStorageModel();
}
```

## Retention

The history is kept until pruned. Set the jobs plugin's [history retention](../jobs/README.md#history-retention)
(`cli.ConfigureJobs(o => o.History.MaxAge = TimeSpan.FromDays(30))` or `Jobs:History` in configuration); this store
prunes with set-based deletes (the runs and their log entries), without loading the runs.

## Terminal commands

None of its own: it stores the history of the [jobs plugin](../jobs/README.md#terminal-commands), managed with that
plugin's `server jobs` commands (`server jobs history`, `server jobs runs`, ...). Its migrations show in `databases runs`
when the [databases plugin](../databases/README.md#terminal-commands) runs them (`AddJobStorageSchema`).

## Install from the Console or in code

The package declares an entry point (`JobsEfCorePluginEntry`, plugin id `jobs-efcore`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddPlugin<JobsEfCorePluginEntry>(new { dialect = "postgres", connectionString = "Host=db;Database=app;Username=app;Password=..." });
```

Its settings (config provider `jobs-efcore` unless noted; code options are their defaults, saved settings override them):
`dialect`, `connectionString` (secret; empty: the connection of the dialect's driver plugin, database-postgres or database-mssql, which also brings the postgres and mssql providers when installed from the plugin store), `tablePrefix`; kept in `plugin-settings.json` and read at start. A required setting without a value lists the plugin as `needs-configuration` with `missing`; see
[Server plugins](../../README.md#server-plugins-from-code-or-the-console).

## License

MIT
