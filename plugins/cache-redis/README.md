# Qodalis.Cli.Plugin.Cache.Redis

The server's cache in Redis, so every copy of the server shares one cache: the entries, the tags, the single-flight lock of `GetOrCreateAsync`. Two modes:

- **`hybrid`** (default): Redis with a small memory in front (at most 2,000 entries, each at most 30 seconds there). Reads try memory, then Redis. A delete drops this copy's memory first, then
  Redis, then publishes the broadcast event `cache:invalidated` `{ origin, keys?, tags?, prefixes? }`; every other copy drops those from its memory. Announced are deletes and writes that replaced
  an entry, never a new key, and never a delete that answers an event (`InvalidateOn`: every copy received it). The event is internal (no socket), never starts automation and is not kept in
  the events history. When Redis refuses a delete, the keys, tags or prefixes stay pending (reads of them miss) and the delete is retried with backoff (1 s up to 30 s) until it succeeds; the
  announcement goes out all the same. **Use a shared event transport** (`events-efcore` or `events-rabbitmq`) with several copies: on the memory transport the other copies learn nothing and
  their memory is stale for up to 30 seconds.
- **`redis`**: Redis only; every read goes to Redis.

Without a Redis connection the plugin reports `needs-configuration` and the cache stays in memory.

```csharp
cli.AddCacheRedis(o => o.Url = "redis://localhost:6379");
// or from the Console: the plugin "cache-redis" and its setting `connection` (a Redis connection of the Connections page)
// QCLI_CACHE_BACKEND=redis|hybrid makes the server fail the start without the plugin and sets the mode
```

| Setting | Default | |
|---|---|---|
| `connection` | the environment variable `QCLI_CACHE_REDIS_URL`, else the default Redis connection | a connection of kind `redis`; `none`: no connection (the variable still applies). Replaces `url` |
| `keyPrefix` | `qcli:cache:<id>:` (the id is `default` without the option) | prepended to every key |
| `mode` | `hybrid` | `hybrid` or `redis` (`QCLI_CACHE_BACKEND` overrides it) |

The Redis is, in this order: the connection the setting names; the old setting `url` (stored, or the code option `url`) while it has not been turned into a connection (the first start after updating the package uses it as before, then the upgrade step stores it as the connection `cache-redis`, the password in the vault); `QCLI_CACHE_REDIS_URL`; the default Redis connection. A connection is opened from its fields (host, port, user name, password, database, TLS), so a password or user name may hold any character, a comma included; a connection's override string (`redis://` or a StackExchange string) is parsed as the old url was. The connection's StackExchange string is not composed for a user name or password with a comma (the library splits it on commas): such a connection has no connection string. The Connections page tests a Redis connection with `PING` and shows `redis_version`. With a shared settings store (a database) the connection is read when the cache first connects.

A connection registered by the host (`IConnectionMultiplexer`) is used when no url is set in code; the plugin never disposes a connection it did not create.

## Layout in Redis

- An entry is `<keyPrefix><key>` holding the stored entry as JSON, with `PX` = its life (stale-while-revalidate included).
- A tag is the sorted set `<keyPrefix>~tag:<tag>` of keys scored by the time their entry ends, given the longest expiry of its members. Writes and deletes go through Lua scripts that keep entry
  and sets in step (a rewrite with other tags removes the key from the old ones; every write removes the members whose time passed). A delete by tag removes members in batches of 500, never one
  script over a whole set, and counts only the entries that existed.
- A lock is `SET <keyPrefix>~lock:<key> <token> NX PX`, released by a compare-and-delete script (a late release never frees another holder).
- Delete by prefix, the key list and the sizes use `SCAN` (the Console's Cache page and `cache keys` are for people, not for hot paths). Keys starting with `~` are refused by every operation.

Tests need a Redis: `docker run --rm -d -p 56380:6379 redis:7` and `QCLI_TEST_REDIS=localhost:56380 dotnet test --filter RedisCache`.

## Redis: what happens when it is down or slow

- **Every command gets 2 seconds** (the settings store's option `CommandTimeoutMs`; the cache store's connection uses 2,000 ms for connecting and for each command unless the connection string sets its own) and one connection attempt per call. A Redis that hangs (a paused container, a dropped network) or refuses connections fails the call; nothing waits for ever. StackExchange.Redis multiplexes every call over one connection and queues what waits, so there is no pool to run out of: 500 or 5,000 concurrent calls simply wait their turn (a test on a real Redis).
- **Fail fast.** After a command was not answered or the connection was refused, the store answers "unavailable" (`RedisStoreUnavailableException`) **at once for 1 second** (nothing reaches Redis), then the next call asks Redis again. A `GetOrCreateAsync` on an unavailable store runs the factory and returns its value without storing it: one timeout at most, never one per step (read, lock, write). Reads miss, writes and deletes do nothing, and no request fails because of the cache.
- **A timeout or a cancelled command of the client library is a failed store**, never the caller's cancellation: the request is answered (a miss, the factory's value), not failed.
- **Health.** `cache` (and `config`) is `failing` while Redis does not answer and turns `ok` only when Redis answered a ping: a hit answered from the hybrid's memory does not count. While failing, the server **pings every 5 seconds** until Redis answers, so an idle server recovers by itself. The timer stops with the server.
- **Settings while the store cannot be reached**: the config routes (`GET`/`PATCH /api/v1/qcli/config/...`) answer **503** `{ "error": "the settings store (Redis) cannot be reached: ...", "code": "store_unavailable" }`, not 500; reads the copy answers from its own state keep working, and other copies catch up when Redis is back (the 5-minute version comparison or the next `config:changed`).
- **One call per cached flow step.** A flow step with the `cache` option takes the cache's lock for its entry key: concurrent first runs of one key (on one copy or on several copies of one Redis) make **one** call and the others answer its stored result (`cached: true`). A call that fails is not stored: the next waiter calls. The wait is bounded by the step's own timeout; with the store unavailable the step calls without the lock.
- **Limits to know**:
  - An evicted tag set (`maxmemory` with `allkeys-lru`) leaves its entries until they expire, so a delete by tag finds nothing more. Use `noeviction`, or `volatile-*` (every cache key has a TTL), and size `maxmemory` for the entries plus the tag sets. A step result is never hit again after its key is evicted (a new key is made).
  - The Lua scripts need a **standalone Redis** (they touch keys beyond their arguments): no Redis Cluster; a primary with replicas works.
  - The Console's Cache tab, `cache keys` and the stats **scan the whole keyspace** and read every value: they are for people, not hot paths (O(keys) per page). A delete by a tag of thousands of members is heavy for Redis' single thread.
  - The hybrid mode **announces every replacement and delete** on the event transport, so its write throughput is bounded by that transport (about 8 times slower than the Redis mode in a write-heavy mix on a SQLite transport; use a real database transport); with the memory transport other copies learn nothing and their memory is stale for 30 seconds at most.

## Security and sharing a Redis

- **Every deployment that shares a Redis with another needs its own deployment id** (`QCLI_DEPLOYMENT_ID` or `SetDeploymentId`: letters, digits, `-` and `_`, at most 32), which becomes part of the
  default key prefix (`default` without it, so the prefix is always `qcli:cache:<id>:`): staging and production on one Redis would otherwise read each other's entries (answers, schemas, Plugin store lists).
- **Whoever can write to the Redis can change what the server answers from it** (public answers, schemas, store lists). Give the Redis a password, keep it on a private network, and do not share it
  with a less trusted deployment.
- Who a caller is is never kept in Redis: the users plugin's principals live in each server's own memory (`cache.Local`), so Redis cannot sign anyone in or decide a permission.
- Redis Cluster is not supported (the scripts touch keys beyond their arguments); use one Redis, or a primary with replicas.
