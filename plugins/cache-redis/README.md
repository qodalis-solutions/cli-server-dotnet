# Qodalis.Cli.Plugin.Cache.Redis

The server's cache in Redis, so every copy of the server shares one cache: the entries, the tags, the single-flight lock of `GetOrCreateAsync`. Two modes:

- **`hybrid`** (default): Redis with a small memory in front (at most 2,000 entries, each at most 30 seconds there). Reads try memory, then Redis. A delete drops this copy's memory first, then
  Redis, then publishes the broadcast event `cache:invalidated` `{ origin, keys?, tags?, prefixes? }`; every other copy drops those from its memory. Announced are deletes and writes that replaced
  an entry, never a new key, and never a delete that answers an event (`InvalidateOn`: every copy received it). The event is internal (no socket), never starts automation and is not kept in
  the events history. When Redis refuses a delete, the keys, tags or prefixes stay pending (reads of them miss) and the delete is retried with backoff (1 s up to 30 s) until it succeeds; the
  announcement goes out all the same. **Use a shared event transport** (`events-efcore` or `events-rabbitmq`) with several copies: on the memory transport the other copies learn nothing and
  their memory is stale for up to 30 seconds.
- **`redis`**: Redis only; every read goes to Redis.

Without a Redis url the plugin reports `needs-configuration` and the cache stays in memory.

```csharp
cli.AddCacheRedis(o => o.Url = "redis://localhost:6379");
// or from the Console: the plugin "cache-redis"; QCLI_CACHE_REDIS_URL is the default url
// QCLI_CACHE_BACKEND=redis|hybrid makes the server fail the start without the plugin and sets the mode
```

| Setting | Default | |
|---|---|---|
| `url` (secret) | `QCLI_CACHE_REDIS_URL`, else the app's `IConnectionMultiplexer` | `redis://[:password@]host:6379/0`, `rediss://` for TLS |
| `keyPrefix` | `qcli:cache:<id>:` (the id is `default` without the option) | prepended to every key |
| `mode` | `hybrid` | `hybrid` or `redis` (`QCLI_CACHE_BACKEND` overrides it) |

A connection registered by the host (`IConnectionMultiplexer`) is used when no url is set; the plugin never disposes a connection it did not create.

## Layout in Redis

- An entry is `<keyPrefix><key>` holding the stored entry as JSON, with `PX` = its life (stale-while-revalidate included).
- A tag is the sorted set `<keyPrefix>~tag:<tag>` of keys scored by the time their entry ends, given the longest expiry of its members. Writes and deletes go through Lua scripts that keep entry
  and sets in step (a rewrite with other tags removes the key from the old ones; every write removes the members whose time passed). A delete by tag removes members in batches of 500, never one
  script over a whole set, and counts only the entries that existed.
- A lock is `SET <keyPrefix>~lock:<key> <token> NX PX`, released by a compare-and-delete script (a late release never frees another holder).
- Delete by prefix, the key list and the sizes use `SCAN` (the Console's Cache page and `cache keys` are for people, not for hot paths). Keys starting with `~` are refused by every operation.

Tests need a Redis: `docker run --rm -d -p 56380:6379 redis:7` and `QCLI_TEST_REDIS=localhost:56380 dotnet test --filter RedisCache`.

## Security and sharing a Redis

- **Every deployment that shares a Redis with another needs its own deployment id** (`QCLI_DEPLOYMENT_ID` or `SetDeploymentId`: letters, digits, `-` and `_`, at most 32), which becomes part of the
  default key prefix (`default` without it, so the prefix is always `qcli:cache:<id>:`): staging and production on one Redis would otherwise read each other's entries (answers, schemas, Plugin store lists).
- **Whoever can write to the Redis can change what the server answers from it** (public answers, schemas, store lists). Give the Redis a password, keep it on a private network, and do not share it
  with a less trusted deployment.
- Who a caller is is never kept in Redis: the users plugin's principals live in each server's own memory (`cache.Local`), so Redis cannot sign anyone in or decide a permission.
- Redis Cluster is not supported (the scripts touch keys beyond their arguments); use one Redis, or a primary with replicas.
