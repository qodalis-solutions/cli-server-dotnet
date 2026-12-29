# Qodalis.Cli.Plugin.DataExplorer.Redis

Redis data explorer provider for [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet). Enables interacting with Redis through the Data Explorer UI using a curated set of safe Redis commands, with results normalized into tabular format.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.DataExplorer.Redis
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.DataExplorer.Redis;

builder.Services.AddControllers().AddCli(cli =>
{
    // a StackExchange.Redis configuration string ("localhost:6379,password=...") or a URL ("redis://user:password@host:6379/2", "rediss://" for TLS)
    cli.AddDataExplorerRedis("localhost:6379", o =>
    {
        o.Name = "my-redis";
        o.Description = "Production Redis";
    });
});
```

## Allowed Commands

Only a safe subset is permitted, the same 81 commands on the Node, Python and .NET servers: every command the data explorer policy treats as a read runs on every source (48 commands); the 33 writes (`SET`, `SETEX`, `PSETEX`, `SETNX`, `MSET`, `INCR`, `DECR`, `INCRBY`, `DECRBY`, `INCRBYFLOAT`, `APPEND`, `HSET`, `HMSET`, `HDEL`, `LPUSH`, `RPUSH`, `LPOP`, `RPOP`, `LSET`, `LREM`, `SADD`, `SREM`, `SMOVE`, `ZADD`, `ZREM`, `ZINCRBY`, `DEL`, `UNLINK`, `RENAME`, `EXPIRE`, `PEXPIRE`, `EXPIREAT`, `PERSIST`) are refused on a read-only source and, on a writable one, need the confirmation token like any write. The "not allowed" message lists the commands in the order of the shared list (`redisCommands.allowed` of the vectors file), not in the order of this table.

| Category | Commands |
|---|---|
| Strings | `GET`, `SET`, `SETEX`, `PSETEX`, `SETNX`, `MGET`, `MSET`, `INCR`, `DECR`, `INCRBY`, `DECRBY`, `INCRBYFLOAT`, `APPEND`, `STRLEN`, `GETRANGE` |
| Hashes | `HGET`, `HSET`, `HMSET`, `HGETALL`, `HDEL`, `HKEYS`, `HVALS`, `HMGET`, `HLEN`, `HEXISTS`, `HSCAN` |
| Lists | `LPUSH`, `RPUSH`, `LPOP`, `RPOP`, `LSET`, `LREM`, `LRANGE`, `LLEN`, `LINDEX` |
| Sets | `SADD`, `SREM`, `SMOVE`, `SMEMBERS`, `SCARD`, `SISMEMBER`, `SRANDMEMBER`, `SSCAN` |
| Sorted Sets | `ZADD`, `ZREM`, `ZINCRBY`, `ZRANGE`, `ZRANGEBYSCORE`, `ZRANGEBYLEX`, `ZREVRANGE`, `ZREVRANGEBYSCORE`, `ZRANK`, `ZREVRANK`, `ZCOUNT`, `ZCARD`, `ZSCORE`, `ZSCAN` |
| Streams | `XRANGE`, `XREVRANGE`, `XREAD`, `XLEN` |
| Keys | `DEL`, `UNLINK`, `RENAME`, `EXPIRE`, `PEXPIRE`, `EXPIREAT`, `PERSIST`, `EXISTS`, `TTL`, `PTTL`, `TYPE`, `KEYS <pattern>`, `SCAN`, `OBJECT ENCODING\|IDLETIME\|REFCOUNT\|FREQ`, `MEMORY USAGE` |
| Server | `INFO`, `DBSIZE`, `TIME`, `PING`, `CLIENT ID\|GETNAME\|INFO\|LIST` |

Commands that act on the whole server or run code (`FLUSHDB`, `FLUSHALL`, `CONFIG`, `DEBUG`, `SHUTDOWN`, `EVAL`, `EVALSHA`, `SCRIPT`, `MODULE`, `REPLICAOF`, `SLAVEOF`, `MIGRATE`), `KEYS` without a pattern and `SELECT` (a source is one database; it used to be allowed) are refused on every source. A source that is read-only refuses the commands that write.

## Workbench

The workbench operations of the data explorer (the Console's Data explorer page, `GET /objects` and its siblings) work on keys. The integration tests in `tests/Qodalis.Cli.Tests.RealDatabases` run them against a real Redis (`DX_IT_REDIS`).

| Capability | Value |
|---|---|
| Objects | keys (`type: key`, the Redis type as `subtype`) |
| Browse | by cursor, no sort |
| Count | yes, exact |
| Explain | no |
| Cancel | `request` |

- **Objects.** `SCAN <cursor> MATCH <pattern> COUNT 200` is repeated until `size` keys are collected, the cursor returns to 0 or 20 round trips were made, then one `TYPE` pipeline. No text matches `*`; plain text becomes `*text*` (glob characters escaped); text with `*`, `?` or `[` is the pattern as written. The answer is `{ items, nextCursor }` with no total: `nextCursor` is the scan cursor while it is not `0` (`<scan cursor>:<keys already shown>` when one `SCAN` returned more keys than a page holds), and a key `SCAN` returns twice appears once. The listing never uses `KEYS`.
- **Describe.** One pipeline of `TYPE`, `TTL`, `PTTL`, `OBJECT ENCODING`, `MEMORY USAGE` and the length by type. Properties: type, ttl (`no expiry` or seconds), encoding, memory (bytes), length. A command that fails (for example `MEMORY` disabled on a managed service) leaves its property out. Fields are the shape of the value.
- **Browse.** By the key's type, `size` items per call: a string is one row (`value`, cut at 1 MB with `GETRANGE 0 1048575` and `truncated: true`); a hash is `HSCAN` (`field`, `value`); a set `SSCAN` (`member`); a sorted set `ZSCAN` (`member`, `score`); a list `LRANGE` with the next offset as the cursor (`index`, `value`); a stream `XRANGE` with the last id as the cursor, one row per field (`id`, `field`, `value`). The stream cursor is the exclusive id `(<id>` (Redis 6.2 and later); on an older server the page is read again from the incremented id. An unknown module type is one row `(unsupported type <t>)`. `nextCursor` is absent at the end.
- **Count.** A string is one row (its length is in describe's properties); `HLEN`, `LLEN`, `SCARD`, `ZCARD` or `XLEN` by type.
- **Cancel.** A running command cannot be stopped on the server. On cancel the provider sends no further round trip of a multi-step operation (a scan loop, a pipeline not yet sent), closes the connection and ends the call.
- **Values.** A reply that is valid UTF-8 is text; any other (a serialised object, an image) is sent as `{ "$binary": "...", "size": n }`. A 64-bit integer reply beyond 2^53 reaches the client as its decimal text.
- **Commands.** Every command is sent as an argument array, never as one text. `FLUSHDB`, `FLUSHALL`, `CONFIG`, `DEBUG`, `SHUTDOWN`, `EVAL`, `EVALSHA`, `SCRIPT`, `MODULE`, `REPLICAOF`, `SLAVEOF`, `MIGRATE` and `KEYS` without a pattern are refused by the provider on every source. A result is cut at the source's row cap and flagged `truncated`.
- **Schema.** `GET /schema` still answers the Redis types as tables from a bounded `SCAN` sample (never `KEYS`). It is deprecated: use the objects listing.

## Dependencies

- `StackExchange.Redis`

## Terminal commands

None of its own: the provider is queried through the [data explorer](../../README.md#data-explorer-sources)
(`data-explorer` in the web CLI).

## Install from the Console or in code

The package declares an entry point (`RedisPluginEntry`, plugin id `data-explorer-redis`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddPlugin<RedisPluginEntry>();
```

It registers the source type `redis` and a connection tester for `redis` connections, and has no settings of its own: a source is made in the Console (Data explorer, Sources) or with
`data sources add <name> --connection <connection>` and names a **connection** (Connections page, `connections add`), which holds the address and the credential; the source holds neither
(read-only unless `--read-write`, `--max-rows`, `--timeout`). `data sources types|list|set|rm` manage them and `POST /api/qcli/data-explorer/admin/sources` is the same API (permission
`data:admin`). Order Source (70), after the data explorer entry; see [Server plugins](../../README.md#server-plugins-from-code-or-the-console).

The one source the older settings of this plugin described (Redis) is converted once, at the first start, into a connection and a stored source of the same name. Options given in code
(`cli.AddPlugin<RedisPluginEntry>(new { ... })`) still work: they become a connection of origin `code` and a read-only source of origin `code`, with a deprecation warning; declare a connection with
`cli.AddConnection(...)` instead.

Access (Redis and Valkey, no diagram): `DescribeAccessAsync` runs `ACL WHOAMI`, `ACL GETUSER <name>` and `INFO server` (the account needs `+acl|whoami +acl|getuser`; without them the words are `unknown` and a note says why, and a server without ACL support says so). The command rules are evaluated in order (`+@all -@dangerous` is not admin, `-@all +@dangerous` is): `read` and `write` are `all` when the read or write commands may run on every key, `some` on key patterns (`%R~` for reads, `%W~` for writes) or single commands switched on one by one, `none` otherwise; `ddl` is `no`; `admin` is `yes` with the `admin` or `dangerous` categories. Redis has no per-object list, so `objects` is empty and the key patterns are in the `grants`.

## License

MIT


## Bounded replies and quoting

Every reply is bounded by the row cap plus one: `HGETALL`, `HKEYS` and `HVALS` run as `HSCAN` loops, `SMEMBERS` as `SSCAN`, `KEYS` as `SCAN MATCH`, `LRANGE`, `ZRANGE`, `XRANGE` and the by-score ranges are clamped, `SCAN` counts are lowered to 10,000, a string is read through `GETRANGE` up to 1 MiB (the answer is `truncated` with a message), a hash field over 1 MiB is refused, and `XREAD BLOCK` is refused. The command line follows redis-cli: double quotes take `\"`, `\\`, `\n`, `\r`, `\t`, `\b`, `\a` and `\xHH`, single quotes are literal except `\'` and `\\`. `SELECT` is refused (a source is one database). A connection that is cancelled while it connects is closed.
