# Qodalis.Cli.Plugin.DataExplorer.Mssql

Microsoft SQL Server data explorer provider for [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet). Enables querying SQL Server databases through the Data Explorer UI with full SQL support and automatic schema introspection.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.DataExplorer.Mssql
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.DataExplorer.Mssql;

builder.Services.AddControllers().AddCli(cli =>
{
    cli.AddDataExplorerMssql(
        "Server=localhost;Database=MyDb;User Id=sa;Password=...;TrustServerCertificate=True",
        o =>
        {
            o.Name = "my-sqlserver";
            o.Description = "Production SQL Server";
        });
});
```

## Workbench

Besides queries, the provider gives the data explorer's workbench what it asks of a source.

> **Tested against a real SQL Server.** The integration tests (`DataExplorerRealMssqlTests`) run it against Azure SQL Edge (SQL Server 2019 engine), beside the unit tests of its catalog shaping, plan reader, type names and query text. Run it against your own server before relying on it for an edition or feature Azure SQL Edge lacks.

| Capability | Value |
|---|---|
| kind, terms | relational, table / column, namespace `schema` |
| objects | tables and views of every schema the account can see (`sys`, `INFORMATION_SCHEMA`, `guest` and the fixed database-role schemas left out) |
| describe | columns (type with length, precision and scale; identity and computed marked), primary, unique and foreign keys, indexes with their type, estimated rows, data and index size from the partition statistics (left out when the account lacks `VIEW DATABASE STATE`), description (`MS_Description`), view definition |
| browse | by page (`OFFSET @p1 ROWS FETCH NEXT @p2 ROWS ONLY`), one sort field, then the primary key |
| count | exact (`COUNT_BIG`), or the catalog's estimate (`estimated: true`) when the count does not finish in half the timeout |
| explain | yes, a tree from `SET SHOWPLAN_XML ON` (the statement is not run) |
| several statements | yes, one connection and one transaction |
| parameters | yes (`@name`, passed by name) |
| cancel | `database` |

### Namespaces

A table of the `dbo` schema keeps its bare name (`Orders`); a table of another schema is named `schema.table` (`sales.Orders`). Every object carries `namespace`. The provider quotes the schema and the table separately (`[sales].[Orders]`, a closing bracket inside a name doubled) and binds both as parameters in every catalog query.

### Cancel and timeouts

Cancel is `database`: when the request's token fires, or the provider stops a read, `SqlCommand.Cancel` sends the attention signal and the server stops the statement. The source's timeout is the command timeout (in whole seconds, rounded up), so the driver stops a statement at the source's timeout and the error (`-2`) is answered as `errorCode: "timeout"`.

### Batches and transactions

SQL Server has no read-only transaction, so a read-only source runs in a transaction that is always rolled back; a writable script runs in one transaction committed at the end (a failing statement rolls everything back). Each statement of a script is sent as its own batch; every recordset of the batch becomes a result set (with `statement` set to the batch text), and a batch with no recordset gives one set with `affectedRows`. For a single statement the first recordset is the result and all of them are in `results`. The first failure throws a `DataExplorerBatchException` naming the statement's number and carrying the sets that completed.

"Read-only" is a transaction that is rolled back, and that does not undo everything: `SHUTDOWN`, `KILL`, `DBCC`, `RECONFIGURE`, `BACKUP` and `RESTORE` are not transactional, sequence steps and identity values survive, effects outside the database survive, and a `COMMIT` that slips through the text checks ends the transaction, so everything after it is committed (SQL Server runs a statement after another with no `;`: `SELECT 1 x COMMIT` and `SELECT 1 SHUTDOWN` both run; verified on a live server). The policy refuses these with T-SQL's own rules (every reserved statement word after the first word makes a text a write, no name exceptions; see the root README, "How the SQL checks read a text"), but it is a best effort over text. **Give a read-only source a login that is only in `db_datareader`, and `DENY` on what must stay hidden:** that, not the transaction and not the checks, is what keeps the data safe.

### Explain

`SET SHOWPLAN_XML ON`, the statement and `SET SHOWPLAN_XML OFF` are three batches on one connection (the server answers the plan instead of running the statement). A small reader turns the `RelOp` elements into nodes: label from `PhysicalOp` (and `LogicalOp` when different), cost from `EstimatedTotalSubtreeCost`, rows from `EstimateRows`, detail the table and index of the operator's `Object`. The XML is in `raw`; a plan with no `RelOp` is answered as text.

### Row cap and export

A query is read row by row: after `maxRows + 1` rows of a recordset the command is cancelled and the rest dropped. An export reads the first recordset in chunks of 500 rows, waiting for the receiver. Rows are arrays with `columns` (two columns may share a name) and `columnTypes` (`int`, `nvarchar(50)`, `varchar(max)`, `decimal(10,2)`, ...).

### Values

`bigint` beyond 2^53 and `decimal`, `numeric`, `money` and `smallmoney` reach the client as exact strings (the provider reads `System.Decimal`, and the exact text of `SqlDecimal` beyond a decimal's range; this was read from the code and not run against a SQL Server), `uniqueidentifier` as lower case text with dashes, `date` as `yyyy-MM-dd`, binary as `{ "$binary": "...", "size": n }`. `time` is the text `HH:mm:ss` with the fraction up to 100 ns and its trailing zeros trimmed (`03:04:05.1234567`, `03:04:05.5`, `03:04:05`); the Node and Python servers write the same.

## Schema Introspection

The provider retrieves all tables and views in the `dbo` schema along with their column metadata (name, type, nullability, primary key status).

## Dependencies

- `Microsoft.Data.SqlClient`

## Terminal commands

None of its own: the provider is queried through the [data explorer](../../README.md#data-explorer-sources)
(`data-explorer` in the web CLI).

## Install from the Console or in code

The package declares an entry point (`MssqlPluginEntry`, plugin id `data-explorer-mssql`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddPlugin<MssqlPluginEntry>();
```

It registers the source type `mssql` and a connection tester for `mssql` connections, and has no settings of its own: a source is made in the Console (Data explorer, Sources) or with
`data sources add <name> --connection <connection>` and names a **connection** (Connections page, `connections add`), which holds the address and the credential; the source holds neither
(read-only unless `--read-write`, `--max-rows`, `--timeout`). `data sources types|list|set|rm` manage them and `POST /api/qcli/data-explorer/admin/sources` is the same API (permission
`data:admin`). Order Source (70), after the data explorer entry; see [Server plugins](../../README.md#server-plugins-from-code-or-the-console).

The one source the older settings of this plugin described (SQL Server) is converted once, at the first start, into a connection and a stored source of the same name. Options given in code
(`cli.AddPlugin<MssqlPluginEntry>(new { ... })`) still work: they become a connection of origin `code` and a read-only source of origin `code`, with a deprecation warning; declare a connection with
`cli.AddConnection(...)` instead.

Reports its `dialect` (`mssql`) in the data explorer's source list (`DataExplorerProviderOptions.Dialect`).

Named parameters: `@name` in a query is bound from the request's `parameters` (kept as `@name` and passed by name; an array becomes `@ids_0, @ids_1, ...`). An array expands to a list for `IN (@ids)`, an empty one to `NULL`; a missing name fails with `ErrorCode = "missing_parameter"`; `@@` stays. Without parameters the query runs as written.

Relations and access (SQL Server): `ListRelationsAsync` runs three catalog queries (`sys.objects` and `sys.columns`, `sys.indexes`, `sys.foreign_keys`) with the schema bound as `@p1` (`NULL` for all), inside a transaction that is rolled back; objects of the `dbo` schema are named bare. `DescribeAccessAsync` reads the login and user, `IS_SRVROLEMEMBER('sysadmin')`, the database permissions of the user (`fn_my_permissions`), its database roles, `HAS_PERMS_BY_NAME` per table and the `sys.database_permissions` grants and denies. `read` and `write` follow the per-table permissions as for PostgreSQL; `ddl` is `yes` with a database permission to create or alter objects (`CREATE TABLE`, `CREATE VIEW`, `ALTER ANY SCHEMA`, `ALTER`, `CONTROL`, ...) or `ALTER`/`CONTROL` on a listed table; `admin` is `yes` with `CONTROL`, `ALTER ANY USER`, `ALTER ANY ROLE` or `TAKE OWNERSHIP` on the database; a sysadmin or database owner is `all`, `all`, `yes`, `yes`.

## License

MIT
