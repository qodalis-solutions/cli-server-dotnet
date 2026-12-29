# Qodalis.Cli.Plugin.DataExplorer.Sql

SQLite data explorer provider for [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet). Enables querying SQLite databases through the Data Explorer UI with full SQL support and automatic schema introspection.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.DataExplorer.Sql
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.DataExplorer.Sql;

builder.Services.AddControllers().AddCli(cli =>
{
    cli.AddDataExplorerSql("Data Source=./data/app.db", o =>
    {
        o.Name = "my-sqlite";
        o.Description = "Application SQLite database";
    });
});
```

## Workbench

SQLite is a relational source with browse, count, explain (`EXPLAIN QUERY PLAN`), several statements, parameters, relations and access. Cancel is `database`: the statement is stopped with `sqlite3_interrupt` (on the Node server SQLite cannot be interrupted and the capability is `request`). A query is read by a reader that stops at `MaxRows + 1`, and a read-only source runs with `query_only` (plus the policy's checks of the text: `ATTACH`, `load_extension`, `readfile` and `writefile` are refused by name from a list, and the checks are a best effort over text; **when the data matters, open the file with a read-only connection (`Mode=ReadOnly`) or give the process no write permission on it**). A failure of a script reports every statement that did not run, and every error message is scrubbed of credentials.

## Schema Introspection

The provider retrieves all tables and views from `sqlite_master` (excluding internal `sqlite_*` tables) along with their column metadata.

## Dependencies

- `Microsoft.Data.Sqlite`

## Terminal commands

None of its own: the provider is queried through the [data explorer](../../README.md#data-explorer-sources)
(`data-explorer` in the web CLI).

## Install from the Console or in code

The package declares an entry point (`SqlPluginEntry`, plugin id `data-explorer-sql`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddPlugin<SqlPluginEntry>();
```

It registers the source type `sqlite` and a connection tester for `sqlite` connections, and has no settings of its own: a source is made in the Console (Data explorer, Sources) or with
`data sources add <name> --connection <connection>` and names a **connection** (Connections page, `connections add`), which holds the address and the credential; the source holds neither
(read-only unless `--read-write`, `--max-rows`, `--timeout`). `data sources types|list|set|rm` manage them and `POST /api/qcli/data-explorer/admin/sources` is the same API (permission
`data:admin`). Order Source (70), after the data explorer entry; see [Server plugins](../../README.md#server-plugins-from-code-or-the-console).

The one source the older settings of this plugin described (SQLite) is converted once, at the first start, into a connection and a stored source of the same name. Options given in code
(`cli.AddPlugin<SqlPluginEntry>(new { ... })`) still work: they become a connection of origin `code` and a read-only source of origin `code`, with a deprecation warning; declare a connection with
`cli.AddConnection(...)` instead.

Reports its `dialect` (`sqlite`) in the data explorer's source list (`DataExplorerProviderOptions.Dialect`).

Named parameters: `@name` in a query is bound from the request's `parameters` (an array expands to `@ids_0, @ids_1, ...`, an empty one to `NULL`; a missing name fails with `ErrorCode = "missing_parameter"`). `:name` and `$name` work too; without parameters the query runs as written.

Relations and access (SQLite): `ListRelationsAsync` reads tables, views, columns, primary and unique keys and foreign keys (composite ones in key order, with their `ON DELETE` and `ON UPDATE` rules, a table that references itself, a foreign key written without a target column points at the parent's primary key) with the `pragma_*` table-valued functions, in one catalog query per kind of thing. `DescribeAccessAsync` has no account to describe: the file is the account (`name` is the file name, `:memory:` for a memory database). `read` is `all`; `write` is `all` when the file can be written (a memory database always can) and `none` for a read-only file; `ddl` is `yes` exactly when `write` is; `admin` is `no`. Tables get `select`, `insert`, `update`, `delete` when writable, views only `select`. There are no roles or grants.

## License

MIT
