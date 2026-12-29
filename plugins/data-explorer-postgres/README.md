# Qodalis.Cli.Plugin.DataExplorer.Postgres

PostgreSQL data explorer provider for [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet). Enables querying PostgreSQL databases through the Data Explorer UI with full SQL support and automatic schema introspection.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.DataExplorer.Postgres
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.DataExplorer.Postgres;

builder.Services.AddControllers().AddCli(cli =>
{
    cli.AddDataExplorerPostgres(
        "Host=localhost;Database=mydb;Username=postgres;Password=...",
        o =>
        {
            o.Name = "my-postgres";
            o.Description = "Production PostgreSQL";
        });
});
```

## Workbench

Besides queries, the provider gives the data explorer's workbench what it asks of a source (the Console's Data explorer page, `GET /objects` and its siblings, the `data_*` MCP tools). The integration tests in `tests/Qodalis.Cli.Tests.RealDatabases` run it against a real PostgreSQL (`DX_IT_POSTGRES`).

| Capability | Value |
|---|---|
| kind, terms | relational, table / column, namespace `schema` |
| objects | tables, views, materialized views, foreign tables and partitioned tables of every schema the account can use (`pg_catalog`, `information_schema`, `pg_toast*` and `pg_temp*` left out), from one catalog query |
| describe | columns (the database's type text such as `numeric(10,2)`, identity and generated marked), primary, unique and foreign keys, indexes with their access method, the planner's row estimate, table, index and total size, comment, view definition |
| browse | by page (`LIMIT $1 OFFSET $2`), one sort field |
| count | exact, or the planner's estimate (`estimated: true`) when the count does not finish in half the timeout |
| explain | yes, a tree from `EXPLAIN (FORMAT JSON)` (never ANALYZE: the statement is not run) |
| several statements | yes, one connection and one transaction |
| parameters | yes (`@name`, sent as `$1`...) |
| cancel | `database` |

### Namespaces

A table of the `public` schema keeps its bare name (`orders`); a table of another schema is named `schema.table` (`sales.orders`). Every object carries `namespace`. The provider quotes the schema and the table separately (`"sales"."orders"`, a quote inside a name doubled) and binds both as parameters in every catalog query; a name a client sends is only used after the server resolved it against this listing.

### Cancel and timeouts

Cancel is `database`. A running statement is stopped by Npgsql when the request's token fires: it sends a cancel request for the connection's backend process on a second short-lived connection. The source's timeout is also set as the database's own `statement_timeout` (through `set_config`, inside the transaction), so PostgreSQL stops the work even if the server process does not; the error that ends the statement (SQLSTATE `57014`) is answered as `errorCode: "timeout"`.

### Batches and transactions

`ExecuteBatchAsync` runs the statements in order on one connection: in `BEGIN READ ONLY` that is rolled back for a read-only source, in one `BEGIN` ... `COMMIT` for a writable one (a failing statement rolls everything back; a statement that cannot run in a transaction, such as `VACUUM`, cannot be part of a script). The first failure throws a `DataExplorerBatchException` naming the statement's number and carrying the sets that completed.

"Read-only" is the database's own `BEGIN READ ONLY` transaction plus the policy's checks of the text, and neither is a promise: functions outside the transaction (`pg_sleep`, advisory locks, `dblink`, `lo_*`, `set_config` on a pooled connection, sequence steps with `nextval`) are refused by name from a list, and a list misses what extensions add. The checks are a best effort over text. **When the data matters, connect with a role that has `SELECT` only on what the source is for.**

### Row cap and export

A query is read through a server-side cursor (`DECLARE ... NO SCROLL CURSOR FOR <statement>`, then `FETCH FORWARD <maxRows + 1>`) so at most `maxRows + 1` rows leave the database; an export fetches 500 rows at a time and asks for the next chunk only after the receiver finished the last. Statements a cursor cannot wrap (writes, `EXPLAIN`, `SHOW`, and on a writable source `WITH` and `SELECT ... INTO`) run as plain queries: the reader stops after `maxRows + 1` rows and Npgsql discards the rest, so the cap bounds what is read and the effects of a data-modifying statement (an `INSERT ... RETURNING` of 5000 rows) are complete. Rows are arrays with `columns` (two columns may share a name) and `columnTypes` (`int4`, `int8`, `numeric`, `text`, `timestamptz`, `jsonb`, ...; the type's own name for any other).

### Numeric precision

`int8` and `numeric` values reach the server as numbers and decimals and are sent as strings beyond 2^53 or always (decimals), named by `columnTypes`. `numeric` is read from its binary form as PostgreSQL's own text (any precision exact, `NaN`, `Infinity` and `-Infinity` as text), `interval` as PostgreSQL's own text (`1 day 02:00:00`), `timetz` as `03:04:05+02`, `infinity` and `-infinity` of a date or timestamp as that text (read from the binary form, so a real `9999-12-31` stays a date). `date` is the text `yyyy-MM-dd`, `json` and `jsonb` are parsed, `bytea` is sent as `{ "$binary": "...", "size": n }`.

### Needs

The catalog queries use `pg_index.indnkeyatts` and `pg_attribute.attgenerated`, so PostgreSQL 12 or later.

## Schema Introspection

The provider retrieves all tables and views in the `public` schema along with their column metadata (name, type, nullability).

## Dependencies

- `Npgsql`

## Terminal commands

None of its own: the provider is queried through the [data explorer](../../README.md#data-explorer-sources)
(`data-explorer` in the web CLI).

## Install from the Console or in code

The package declares an entry point (`PostgresPluginEntry`, plugin id `data-explorer-postgres`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddPlugin<PostgresPluginEntry>();
```

It registers the source type `postgres` and a connection tester for `postgres` connections, and has no settings of its own: a source is made in the Console (Data explorer, Sources) or with
`data sources add <name> --connection <connection>` and names a **connection** (Connections page, `connections add`), which holds the address and the credential; the source holds neither
(read-only unless `--read-write`, `--max-rows`, `--timeout`). `data sources types|list|set|rm` manage them and `POST /api/qcli/data-explorer/admin/sources` is the same API (permission
`data:admin`). Order Source (70), after the data explorer entry; see [Server plugins](../../README.md#server-plugins-from-code-or-the-console).

The one source the older settings of this plugin described (PostgreSQL) is converted once, at the first start, into a connection and a stored source of the same name. Options given in code
(`cli.AddPlugin<PostgresPluginEntry>(new { ... })`) still work: they become a connection of origin `code` and a read-only source of origin `code`, with a deprecation warning; declare a connection with
`cli.AddConnection(...)` instead.

Reports its `dialect` (`postgres`) in the data explorer's source list (`DataExplorerProviderOptions.Dialect`).

Named parameters: `@name` in a query is bound from the request's `parameters` (sent as `$1, $2, ...`; text goes untyped so PostgreSQL reads it as the column needs, a date as text for a `timestamptz`). An array expands to a list for `IN (@ids)`, an empty one to `NULL`; a missing name fails with `ErrorCode = "missing_parameter"`; `@@` stays. Without parameters the query runs as written.

Relations and access (PostgreSQL): `ListRelationsAsync` runs three catalog queries (columns of the tables the account may read, primary and unique keys, foreign keys with `confdeltype` and `confupdtype`), each with the schema bound as a parameter (`NULL` for all) and each in its own read-only transaction; a composite foreign key keeps its constraint order. `DescribeAccessAsync` reads the role (`pg_roles` of `current_user`), its memberships (recursively), the effective privileges of every table with `has_table_privilege` (through ownership, grants and roles, also on the objects the account cannot use) and the grants (`aclexplode`). The summary: `read` is `all` when `select` holds on every listed object, `some` on part, `none` on none (`all` for a superuser with no objects, `unknown` otherwise); `write` is `all` when every object has insert, update and delete, `some` when any has one of them; `ddl` is `yes` for a superuser or with `CREATE` on the database or on a non-system schema; `admin` is `yes` for a superuser or a role with `CREATEROLE`, `REPLICATION` or `BYPASSRLS`.

## License

MIT
