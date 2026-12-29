# Qodalis.Cli.Plugin.DataExplorer.Mysql

MySQL data explorer provider for [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet). Enables querying MySQL databases through the Data Explorer UI with full SQL support and automatic schema introspection.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.DataExplorer.Mysql
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.DataExplorer.Mysql;

builder.Services.AddControllers().AddCli(cli =>
{
    cli.AddDataExplorerMysql(
        "Server=localhost;Database=mydb;User=root;Password=...",
        o =>
        {
            o.Name = "my-mysql";
            o.Description = "Production MySQL";
        });
});
```

## Workbench

Besides queries, the provider gives the data explorer's workbench what it asks of a source. The integration tests in `tests/Qodalis.Cli.Tests.RealDatabases` run it against a real MySQL (`DX_IT_MYSQL`).

| Capability | Value |
|---|---|
| kind, terms | relational, table / column (no namespace: a MySQL database has no schemas inside it, the connection's database is the one listed) |
| objects | tables and views of the current database |
| describe | columns (full type text, auto increment and generated marked), primary, unique and foreign keys (a reference to another database is named `database.table`), indexes, the engine, collation, estimated rows, data and index size, comment, view definition |
| browse | by page (`LIMIT`/`OFFSET`), one sort field |
| count | exact, or the engine's estimate (`estimated: true`) when the count does not finish in half the timeout |
| explain | yes, a tree from `EXPLAIN FORMAT=JSON` (MariaDB answers another shape: it is shown as text) |
| several statements | yes, one connection and one transaction |
| parameters | yes (`@name`, sent as `?`, values repeated per occurrence) |
| cancel | `database` |

### Cancel and timeouts

Cancel is `database`. When the request's token fires, MySqlConnector sends `KILL QUERY` for the connection's thread on a second connection. The source's timeout is also set as the database's own limit (`SET SESSION MAX_EXECUTION_TIME`, on MariaDB `max_statement_time`); the error that ends a statement that way (3024, MariaDB 1969) is answered as `errorCode: "timeout"`. Connections are not pooled (a pooled connection would keep this provider's session settings, and a late `KILL QUERY` must not reach another request's statement), and the driver's own 30 s command timeout is turned off so the data explorer's timeout governs.

### Batches and transactions

`ExecuteBatchAsync` runs the statements in order on one connection: in `START TRANSACTION READ ONLY` that is rolled back for a read-only source (the session is first set `READ ONLY` with `SET SESSION TRANSACTION READ ONLY`: a DDL statement or `COMMIT` ends a transaction by an implicit commit, and against a real MySQL 8 the statements after it ran as writes; the statement check refuses them first, this is the second layer), in one transaction committed at the end for a writable one (a failing statement rolls everything back). A DDL statement in a writable script commits what came before it, as MySQL always does. The first failure throws a `DataExplorerBatchException` naming the statement's number and carrying the sets that completed.

"Read-only" is the database's own `READ ONLY` transaction plus the policy's checks of the text, and neither is a promise: statements that end a transaction by an implicit commit (DDL), `SLEEP`, `GET_LOCK`, `SELECT ... INTO OUTFILE` and `LOAD_FILE` act outside it, and the checks are a best effort over text. **When the data matters, connect with an account that has `SELECT` only on what the source is for.**

### Row cap and export

A query is a prepared statement (so only one statement can run, whatever the text holds) whose rows are read as a stream; after `maxRows + 1` rows the statement is cancelled (`KILL QUERY`) and the rest is drained. An export reads the same stream in chunks of 500 rows, waiting for the receiver. Rows are arrays with `columns` (two columns may share a name) and `columnTypes` (`int`, `bigint unsigned`, `decimal`, `varchar`, `json`, ...; an unsigned integer keeps its flag). `TIME` is the text `HH:MM:SS` with hours beyond 24 when it has them (`838:59:59`). A write answers no rows and `affectedRows`. Browse uses the text protocol with the page size and offset passed as values, because a prepared statement refuses a number as `LIMIT` on newer servers. The session time zone is set to `+00:00` so a `timestamp` reads the same whatever the server's zone.

### Numeric precision

`BIGINT` beyond 2^53 and every `DECIMAL` reach the client as strings (a `DECIMAL` beyond a .NET decimal's range as exact text), `TINYINT(1)` stays a number, `DATE` is the text `yyyy-MM-dd`, `JSON` is parsed.

## Schema Introspection

The provider retrieves all tables and views in the current database along with their column metadata (name, type, nullability, primary key status).

## Dependencies

- `MySqlConnector`

## Terminal commands

None of its own: the provider is queried through the [data explorer](../../README.md#data-explorer-sources)
(`data-explorer` in the web CLI).

## Install from the Console or in code

The package declares an entry point (`MysqlPluginEntry`, plugin id `data-explorer-mysql`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddPlugin<MysqlPluginEntry>();
```

It registers the source type `mysql` and a connection tester for `mysql` connections, and has no settings of its own: a source is made in the Console (Data explorer, Sources) or with
`data sources add <name> --connection <connection>` and names a **connection** (Connections page, `connections add`), which holds the address and the credential; the source holds neither
(read-only unless `--read-write`, `--max-rows`, `--timeout`). `data sources types|list|set|rm` manage them and `POST /api/qcli/data-explorer/admin/sources` is the same API (permission
`data:admin`). Order Source (70), after the data explorer entry; see [Server plugins](../../README.md#server-plugins-from-code-or-the-console).

The one source the older settings of this plugin described (MySQL) is converted once, at the first start, into a connection and a stored source of the same name. Options given in code
(`cli.AddPlugin<MysqlPluginEntry>(new { ... })`) still work: they become a connection of origin `code` and a read-only source of origin `code`, with a deprecation warning; declare a connection with
`cli.AddConnection(...)` instead.

Reports its `dialect` (`mysql`) in the data explorer's source list (`DataExplorerProviderOptions.Dialect`).

Named parameters: `@name` in a query is bound from the request's `parameters` (sent as `?`, values repeated per occurrence). An array expands to a list for `IN (@ids)`, an empty one to `NULL`; a missing name fails with `ErrorCode = "missing_parameter"`; `@@` stays. Without parameters the query runs as written.

Relations and access (MySQL and MariaDB): `ListRelationsAsync` runs three `information_schema` queries of the current database (columns, `STATISTICS` for keys, `KEY_COLUMN_USAGE` with `REFERENTIAL_CONSTRAINTS` for foreign keys); a foreign key into another database names its target `database.table`. `DescribeAccessAsync` reads `CURRENT_USER()` and `SHOW GRANTS` (and, for roles, `SHOW GRANTS ... USING <roles>`). Grants are expanded per table as the union of the global (`*.*`), database (wildcards included) and table grants; column grants count for nothing. `read` is `all` with `select` on `*.*` or the whole database and `some` with it on tables only (MySQL shows an account only the tables it may use, so a table grant cannot be called all); `write` is `all` when insert, update and delete are granted broadly and `some` when any write privilege is granted anywhere; `ddl` is `yes` with create, alter or drop that applies; `admin` is `yes` for `ALL PRIVILEGES`, `SUPER`, `GRANT OPTION`, `PROCESS`, `FILE`, `RELOAD`, `SHUTDOWN`, `CREATE USER`, `REPLICATION` privileges or any `*_ADMIN`. `ALL PRIVILEGES` on `*.*`, or MySQL 8's spelled-out equivalent with the grant option, makes the account a superuser.

## License

MIT
