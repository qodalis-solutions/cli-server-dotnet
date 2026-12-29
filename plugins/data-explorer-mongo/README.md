# Qodalis.Cli.Plugin.DataExplorer.Mongo

MongoDB data explorer provider for [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet). Enables querying MongoDB databases through the Data Explorer UI using shell-style commands such as `db.collection.find({})`, aggregation pipelines, and CRUD operations.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.DataExplorer.Mongo
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.DataExplorer.Mongo;

builder.Services.AddControllers().AddCli(cli =>
{
    cli.AddDataExplorerMongo(
        "mongodb://localhost:27017",
        "myDatabase",
        o =>
        {
            o.Name = "my-mongo";
            o.Description = "Production MongoDB";
        });
});
```

## Query Format

```
show collections | show dbs
db.<name>.<op>(<args>)[.sort(<doc>)][.skip(<n>)][.limit(<n>)]     only after find
db.getCollection('<name>').<op>(...)
```

`<name>` allows letters, digits, `_`, `-` and `.`. Arguments are **data, never code**: a relaxed JSON reader accepts
unquoted keys, single-quoted strings, trailing commas and these constructors as values:

| Constructor | Example |
|---|---|
| `ObjectId("...")` | `db.users.find({_id: ObjectId("507f1f77bcf86cd799439011")})` |
| `ISODate("...")` | `db.logs.find({at: {$gte: ISODate("2024-01-01T00:00:00Z")}})` |
| `NumberLong(...)` | `db.stats.find({hits: NumberLong("9007199254740993")})` |
| `NumberDecimal("...")` | `db.prices.find({amount: NumberDecimal("19.99")})` |

Anything else is a parse error. The constructors become extended JSON and are turned into driver values (`ObjectId`,
`Date`, `Long`, `Decimal128`) by the driver's extended JSON reader; an invalid ObjectId or date is an error result.
Operations:

| Operation | Example |
|---|---|
| `find` | `db.users.find({active: true}, {name: 1}).sort({age: -1}).skip(10).limit(5)` |
| `findOne` | `db.users.findOne({_id: 1})` |
| `aggregate` | `db.orders.aggregate([{$group: {_id: "$status", count: {$sum: 1}}}])` |
| `countDocuments` | `db.users.countDocuments({active: true})` |
| `estimatedDocumentCount` | `db.users.estimatedDocumentCount()` |
| `distinct` | `db.users.distinct("status", {active: true})` |
| `insertOne` | `db.users.insertOne({name: "Alice"})` |
| `insertMany` | `db.users.insertMany([{name: "Bob"}, {name: "Carol"}])` |
| `updateOne` | `db.users.updateOne({name: "Alice"}, {$set: {active: true}})` |
| `updateMany` | `db.users.updateMany({}, {$set: {active: true}})` |
| `deleteOne` | `db.users.deleteOne({name: "Alice"})` |
| `deleteMany` | `db.users.deleteMany({active: false})` |

`.sort()`, `.skip()` and `.limit()` are allowed only after `find` (sort directions are `1` or `-1`). A collection whose
name has other characters is written `db.getCollection('order-items.v2').find({})`. `show collections` lists the
collections, `show dbs` the databases. The writes answer no rows, `affectedRows` and a message.

Reads stop at the source's row limit: `find` and `aggregate` pull at most `maxRows + 1` documents through the cursor
(never all of them), `distinct` is cut the same way.

### Changed

Arguments used to be read with the driver's own JSON reader (`BsonDocument.Parse`), which also took other shell forms. They are now read by the same relaxed reader as on the other servers: unquoted keys, single-quoted strings, trailing commas and the four constructors are accepted. `NumberInt(...)`, `BinData(...)`, `Timestamp(...)`, `UUID(...)`, `new Date(...)`, `/regex/` literals, identifiers, function calls and expressions return a parse error that names the supported forms: write `ISODate("...")`, `ObjectId("...")`, `NumberLong(...)`, `NumberDecimal("...")`, `{"$regex": "..."}` or extended JSON.

## Schema Introspection

The provider automatically infers the schema by listing all collections and sampling one document from each to determine field structure.

## Workbench

The source declares `kind: document`, `terms: collection / field` and these capabilities. The integration tests in `tests/Qodalis.Cli.Tests.RealDatabases` run it against a real MongoDB (`DX_IT_MONGO`).

| Capability | Value |
|---|---|
| objects | yes: `listCollections` (collections, views, time series; `system.` collections left out), filtered, sorted and paged; `rows` from `estimatedDocumentCount` for the collections of the returned page |
| describe | yes: fields, indexes (`listIndexes`), storage properties (`$collStats`) |
| browse | by page, sortable: `find({}).sort(...).skip().limit()`, default order `_id` |
| count | yes: `estimatedDocumentCount` (estimated); `countDocuments` (exact) for a view |
| explain | yes, `find` and `aggregate`: the `explain` command with `queryPlanner` verbosity, shown as a tree; the query is not run |
| cancel | `database` |
| several results | no (one operation per request) |
| parameters | no |
| export | yes: `find` and `aggregate` through the cursor in chunks of 500 documents |

### Describe

Fields are inferred from up to **20 sampled documents** (`$sample`, or `find().limit(20)` where the server refuses `$sample`, such as on a view). The result is the union of the top-level keys in first-seen order; keys of an embedded object are listed one level down with dots (`address.city`). A field's type is the sorted, `|`-joined set of BSON type names seen (`string`, `int`, `long`, `double`, `decimal`, `bool`, `date`, `objectId`, `object`, `array`, `binData`, `null`, ...), so `int|string` means both occurred. A field is nullable when it was missing or null in any sampled document; `_id` is the primary key. Indexes carry their fields in key order, `unique`, `primary` (`_id_`) and a `type` of `text`, `2dsphere`, `hashed`, `ttl` or `partial` when it applies.

### Cancel and time limits

Every driver call carries `maxTimeMS` (the source's timeout, default 30000) and a `comment` that is unique to the call (a write is sent as the `insert`, `update` or `delete` command itself, so that it carries `maxTimeMS` too: the driver's write options have none). When the request is cancelled the operation is killed with `killOp`: a second connection finds it through `$currentOp` by its comment (best effort; an account without the `killop` privilege cannot, and then `maxTimeMS` still bounds the work). A command the server ended at its time limit is answered as `errorCode: "timeout"`. One `MongoClient` serves all calls of the provider. A call without a row limit (a trusted call of another plugin, with no `MaxRows` on the source or the call) is still read up to 1000 documents: MongoDB keeps its default of 1000 for every caller, while the other sources do not cap those calls. A browse or an export never lists a path together with one of its parents in the projection (`a` and `a.b`), which MongoDB refuses.

### Values

Documents are rows of objects (`columns: null`). `Int64` beyond 2^53 and `Decimal128` reach the client as strings, `ObjectId` as its 24 hex digits, dates as ISO text, binary as `{ "$binary": "...", "size": n }` (a standard UUID as its text), timestamps, regular expressions, `MinKey` and `MaxKey` as `{ $timestamp }`, `{ $regex, $options }`, `{ $minKey }`, `{ $maxKey }`.

## Dependencies

- `MongoDB.Driver`

## Terminal commands

None of its own: the provider is queried through the [data explorer](../../README.md#data-explorer-sources)
(`data-explorer` in the web CLI).

## Install from the Console or in code

The package declares an entry point (`MongoPluginEntry`, plugin id `data-explorer-mongo`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddPlugin<MongoPluginEntry>();
```

It registers the source type `mongodb` and a connection tester for `mongodb` connections, and has no settings of its own: a source is made in the Console (Data explorer, Sources) or with
`data sources add <name> --connection <connection>` and names a **connection** (Connections page, `connections add`), which holds the address and the credential; the source holds neither
(read-only unless `--read-write`, `--max-rows`, `--timeout`). `data sources types|list|set|rm` manage them and `POST /api/qcli/data-explorer/admin/sources` is the same API (permission
`data:admin`). Order Source (70), after the data explorer entry; see [Server plugins](../../README.md#server-plugins-from-code-or-the-console).

The one source the older settings of this plugin described (MongoDB) is converted once, at the first start, into a connection and a stored source of the same name. Options given in code
(`cli.AddPlugin<MongoPluginEntry>(new { ... })`) still work: they become a connection of origin `code` and a read-only source of origin `code`, with a deprecation warning; declare a connection with
`cli.AddConnection(...)` instead.

Access (MongoDB, no diagram: a database declares no relations): `DescribeAccessAsync` runs `connectionStatus` with `showPrivileges` and `buildInfo`. A connection with no authenticated user is named `(no authentication)` and may do everything. Otherwise the privileges are matched against each collection (a database-wide one counts for all): `read` is `all` when every collection allows `find`, `some` on part; `write` needs `insert`, `update` and `remove`; `ddl` is `yes` with `createCollection`, `createIndex`, `dropCollection` and the like; `admin` is `yes` with cluster actions such as `createUser` or `shutdown`; `anyAction` or the `root` role is a superuser.

## License

MIT
