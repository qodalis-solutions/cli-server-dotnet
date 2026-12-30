# Qodalis.Server.Plugin.Databases

The Qodalis CLI server's relational databases (PostgreSQL, MySQL/MariaDB, SQL Server, SQLite): their size,
connections, load and largest tables, and their migrations, which are versioned schema changes applied under a lock,
recorded with who ran them, when and how long they took, and shown, run and rolled back from the Qodalis Console, the
web terminal (`databases`), MCP and the API. The same plugin exists on the Node and Python servers, with the same API,
tables and commands.

```bash
dotnet add package Qodalis.Server.Plugin.Databases
```

## Use

```csharp
builder.Services.AddControllers().AddQd(cli => cli
    .AddDatabases(d => d
        .AddDatabase("main", db => db
            .UseConnection(_ => new NpgsqlConnection(connectionString))
            .ApplyMigrationsOnStartup())
        .AddSqlFolder("main", "./migrations")));
```

`UseConnection` returns a new, closed ADO.NET connection: Npgsql, MySqlConnector (or MySql.Data), Microsoft.Data.SqlClient
or Microsoft.Data.Sqlite. The plugin needs none of the drivers itself. A database without migrations is shown with its
stats only. `ApplyMigrationsOnStartup()` applies what is pending before the server takes requests; a failure stops
startup with the error.

A host on EF Core uses [`Qodalis.Server.Plugin.Databases.EfCore`](../databases-efcore): its `DbContext`'s migrations
in the same plugin, in place of `Database.MigrateAsync()`.

## Stats

`GET /api/v1/qd/databases/{db}/stats` (and `databases stats <db>`, MCP `databases_stats`) reads:

| | PostgreSQL | MySQL / MariaDB | SQL Server | SQLite |
|---|---|---|---|---|
| server | version, start, uptime | version, uptime | version, edition, start (VIEW SERVER STATE) | SQLite version |
| size | database, indexes | data, indexes | data, log, indexes | pages × page size |
| connections | active, open (this database), max | running, connected, max (server) | active, open (this database), max | |
| counters | transactions, commits, rollbacks, rows read/written (this database) | queries, transactions, rows read/written (server) | batch requests, transactions (VIEW SERVER STATE) | |
| cache hit ratio | blocks hit / read | buffer pool | buffer cache | |
| largest tables | 10 by size, live rows | 10 by size, estimated rows | 10 by reserved size, rows | 10 by size (dbstat) else rows |

Counters run since the server started; the Console samples them while the page is open and charts their rates.
Each group is read on its own: one the database user may not read (e.g. SQL Server without `VIEW SERVER STATE`) is
left out and listed in `unavailable` with the error. The list (`GET /api/v1/qd/databases`) carries each database's
size as `sizeBytes`.

## Migrations

- **A folder of SQL files**: `0001_create_users.up.sql`, with an optional `0001_create_users.down.sql` to roll it back.
  A file starting with `-- qd:no-transaction` runs outside a transaction (e.g. `CREATE INDEX CONCURRENTLY`). On SQL
  Server, `GO` lines separate batches.
- **Code**: `d.AddMigrations("main", "billing", [new QdMigration { Id = "1", Name = "create invoices", Up = "CREATE TABLE …", Down = QdMigrationStep.FromSql("DROP TABLE …") }])`.
  A step is SQL, SQL per dialect (`QdMigrationStep.FromSql(new Dictionary<string, string> { ["postgres"] = "…", ["sqlite"] = "…" })`)
  or code given the session (`QdMigrationStep.FromCode(db => db.ExecuteAsync("…", arg))`). This is how plugins ship
  their schema.

A database can have several sources; they apply in the order they were added, and `AddDatabases` can be called again
(plugins add their sources this way). Released migrations are never edited or reordered: add a new one instead. Each
migration runs in its own transaction together with its history row (MySQL commits DDL statements on its own, so a
failing MySQL migration may leave a table behind).

## Status, runs and safety

- `QdMigrations` holds the applied migrations (source, id, name, checksum, applied at/by, duration) and
  `QdMigrationRuns` every run (direction, target, trigger, who, start/end, status, error, what it applied). The
  names follow the plugin table names (`TablePrefix`, `Schema`, `Tables` on the database's options).
- A migration is `applied`, `pending`, `changed` (its SQL differs from what was applied), `missing` (applied, no longer
  in its source) or `failed` (the last run stopped at it). Runs are refused while one is `changed` or `missing`, unless
  `force`.
- One run at a time: a lock per database (`pg_advisory_lock`, `GET_LOCK`, `sp_getapplock`) across processes, so two
  services starting together apply once. The API and terminal answer busy (409); startup waits.
- Every run publishes `databases:migration-run` (audience `databases:read`) and, when an audit store is registered
  (users or audit plugin), writes `migrations.up` / `migrations.down` to the audit log.

## API, terminal and MCP

| | |
|---|---|
| `GET /api/v1/qd/databases` | databases: size, applied, pending, problems, last run |
| `GET /api/v1/qd/databases/{db}` | one database, as in the list |
| `GET /api/v1/qd/databases/{db}/stats` | size, connections, load counters, cache hit ratio, largest tables |
| `GET /api/v1/qd/databases/{db}/migrations` | its migrations and their status |
| `GET /api/v1/qd/databases/{db}/migrations/runs?page=&size=` | run history, newest first |
| `GET /api/v1/qd/databases/{db}/migrations/sql?direction=up\|down&to=` | the SQL a run would execute (dry run) |
| `POST /api/v1/qd/databases/{db}/migrations/up` `{ to?, force? }` | apply pending migrations |
| `POST /api/v1/qd/databases/{db}/migrations/down` `{ to }` | roll back to `to` (kept; `base` for everything) |

Permissions on a protected server: `databases:read` for reading, `databases:migrate` for up and down, and `databases:query` (new with the flows plugin: "Run read-only queries on a connection"), which no route or command here checks: it is the permission a flow lists to use the [flow step](#flow-step) `databases.query` (all three in the
permission catalog; the `admin` group holds them through `*`, other groups only when given them). Terminal: see [Terminal commands](#terminal-commands). With `cli.AddMcp()`: `databases_list`,
`databases_stats`, `migrations_status`, `migrations_runs`, `migrations_sql`, `migrations_up`, `migrations_down`.

## Terminal commands

`databases` (alias `db`), registered by `cli.AddDatabases(...)`. The database name may be left out when there is only
one.

| Command | Permission | Does |
|---|---|---|
| `databases`, `databases list` | `databases:read` | Databases: dialect, size, applied, pending, problems |
| `databases stats <db>` | `databases:read` | Size, connections, load counters, cache hits, largest tables |
| `databases migrations <db>` | `databases:read` | Every migration and its status |
| `databases runs <db> [-n 20] [--json]` | `databases:read` | Run history, newest first (1-100): start, direction, status, migrations run, trigger and who ran it, target, error (`GET /{db}/migrations/runs`) |
| `databases up <db> [--to <id>] [--dry-run] [--force]` | `databases:migrate` | Applies the pending migrations (`--dry-run` prints the SQL, `Nothing pending` when none) |
| `databases down <db> --to <id\|base> [--dry-run]` | `databases:migrate` | Rolls back what came after `--to` |

```text
$ databases runs main -n 3
main (sqlite): 3 of 5 run(s)
Started             Dir  Status    Count Trigger
2026-11-25 10:02:00 down succeeded     1 terminal (root)  to 0002
2026-11-25 10:01:00 up   failed        0 api  SQLite Error 1: 'no such table: Notes'.
2026-11-25 10:00:00 up   succeeded     2 startup
```

## Health

Every database is listed in the server's health list at start as `databases:<name>` (name `Database: <name>`, description the dialect): `unknown` until a session was opened on it, `ok` after one was (by anything that uses the connection, the other plugins' stores included), `failing` when opening one failed (a query that fails inside a session does not count). The entries leave the list when the server stops.

## Console page

The admin console shows a Databases page (group Data, `databases:read`): the databases with their size, and for each
one its stats (size, connections, load over time, largest tables), its migrations by status and the runs, and, with
`databases:migrate`, Apply pending / Migrate to here / Roll back to here with the SQL each run executes. It is
`@qodalis/console-module-databases`, embedded in the package at build (from the sibling `qodalis-console`
repo, else the npm package), served at `/qd/databases` and registered as a Console extension by `AddDatabases`,
with its cards on the Console's Overview (`Widgets = ["overview"]`); nothing else to call.
`cli.ConfigureConsoleModule("databases", files)` serves another build, `null` leaves the page out.

## Helpers for store authors

`QdSqlSchema`: `TableExistsAsync`, `ColumnExistsAsync`, `RenameTableAsync`, `RenameColumnAsync` and
`AdoptLegacyTableAsync(db, legacy, table, columns)` (renames a previous release's table and its columns to the new
names, keeping the data) work on every dialect. `QdMigrationRunner` runs a store's own source without the plugin
(`new QdMigrationDatabaseOptions { Connection = … }.WithSource(source)`), as filesystem-sqlite does.

## Tests

`MigrationsRunnerTests` (runner and stats) run on SQLite, and on PostgreSQL, MySQL and SQL Server when
`QD_TEST_POSTGRES_CS`, `QD_TEST_MYSQL_CS` and `QD_TEST_MSSQL_CS` hold ADO.NET connection strings to databases
the tests may write to.

## Install from the Console or in code

The package declares an entry point (`DatabasesPluginEntry`, plugin id `databases`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
qd.AddPlugin<DatabasesPluginEntry>(new { connection = "main", migrationsFolder = "migrations", applyOnStartup = true });
```

Every SQL connection of the server (postgres, mysql, mssql, sqlite: the Console's Connections page, `connections`, `builder.AddConnection`) is a database:
`QdDatabases.Database(name)` opens it on first use with the driver of its dialect and keeps it until the connection is changed or deleted;
`Database()` without a name is the default `sql` connection. The list (`GET /api/v1/qd/databases`, `databases`) shows every SQL connection by name; one nobody
opened yet carries `opened: false` and no counts. A database added in code (`cli.AddDatabases(d => d.AddDatabase(...))`) is listed as an opaque `sql` connection
of its dialect (origin `code`, no fields); one whose name is a stored connection's is not (a warning says so). It is declared to the builder when `AddDatabases` runs
(`QdBuilder.DeclareLiveConnection`), so the plugins that register before the connections service started (the EF Core stores installed from the Plugin store) see it exists,
and it gives them its live connection string (`QdConnections.LiveConnectionString`; `Resolve` still gives none, and no record or API ever shows it). The first database added in code
is the fallback default `sql` connection: the default while no other default is set (an administrator's choice or a stored default wins; code cannot fix it). The plugin tests the four types itself ("Test" on the
connection): a missing driver is reported first, then it opens the connection and reads the server's version; failures are described in a sentence and never carry
the password or the connection string.

Its settings (config provider `databases` unless noted; code options are their defaults, saved settings override them):
`connection` (the connection the migrations folder and "apply on startup" apply to; empty: the default `sql` connection; `none` is not valid), `migrationsFolder`,
`applyOnStartup`; order Core (30); the driver (Npgsql, MySqlConnector, Microsoft.Data.SqlClient, Microsoft.Data.Sqlite) comes from the host, from the driver plugin installed from the plugin store (database-postgres, database-mssql) or is installed with the plugin. A required setting without a value lists the plugin as `needs-configuration` with `missing`; see
A host that adds databases in code and sets no connection starts all the same.

Older versions had the settings `name`, `dialect` and `connectionString` (secret): they are converted into a connection and the `connection` setting once, at the
first start after the update. For that first run the plugin keeps working from them (also from code options of those names): one database named `name` (default
`main`), `dialect` (default postgres), `connectionString` (empty: the connection of the dialect's driver plugin, else the plugin is `needs-configuration` with
`settings.connectionString`), on the same storage as before; the next start opens the same storage through the connection `main`.

See [Server plugins](../../README.md#server-plugins-from-code-or-the-console).

## Flow step

With the flows plugin mounted, this plugin shares the step `databases.query` (`DatabasesFlowSteps`, an `IFlowStepProvider`): one SQL statement on a database of this plugin, `@name` parameters bound from `parameters`, `maxRows` (default 100, at most 1,000) -> `{ rows, rowCount, truncated }`. Reads need the permission `databases:query` ("Run read-only queries on a connection") in the flow's permissions, are one SELECT-like statement and run in a read-only transaction where the database has one (`BEGIN READ ONLY` on PostgreSQL, `START TRANSACTION READ ONLY` on MySQL, `PRAGMA query_only` on SQLite); 

What guards a read, by provider. Two layers, and which one holds depends on the database:

| Provider | Statement check (all providers) | Database-level guard |
|---|---|---|
| SQLite | one statement; starts with SELECT, WITH, SHOW, DESCRIBE, EXPLAIN or VALUES; no writing keyword (comments and quoted text are ignored) | `PRAGMA query_only = 1` for the step, restored afterwards: every write (also `WITH ... DELETE`, `... RETURNING`, DDL) fails with "attempt to write a readonly database". It does not stop `PRAGMA writable_schema` or `ATTACH`: the statement check does |
| PostgreSQL | same | `BEGIN READ ONLY` ... `ROLLBACK`: the server refuses every write in the transaction |
| MySQL / MariaDB | same | `START TRANSACTION READ ONLY` ... `ROLLBACK` |
| SQL Server | same | **none**: SQL Server has no read-only transaction, so the statement check is the only guard and it is a text check. What protects a SQL Server database is the permission `databases:query` (who may run the step) and a **read-only login** on the connection: give it one |

The statement check is a defence in depth, not a SQL parser; never rely on it alone for a database whose login can write. `write: true` runs one statement of any kind and needs `databases:migrate` as well.
