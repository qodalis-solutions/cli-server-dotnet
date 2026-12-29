using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Qodalis.Cli.Abstractions.Cache;
using StackExchange.Redis;

namespace Qodalis.Cli.Plugin.Cache.Redis;

/// <summary>Options of <see cref="RedisCacheStore"/>: a <see cref="Url"/>, ready <see cref="Configuration"/> (or one built when first needed) or a shared <see cref="Connection"/>.</summary>
public sealed class RedisCacheStoreOptions
{
    /// <summary><c>redis://[[user]:password@]host[:port][/db]</c> (<c>rediss://</c>: TLS), or a StackExchange.Redis configuration string; the store connects and disposes the connection.</summary>
    public string? Url { get; set; }

    /// <summary>
    /// The options to connect with (what a connection's fields make: <see cref="CacheRedisConnections.ConfigurationOf"/>); used instead of <see cref="Url"/>, so a user name or password
    /// with a comma or any other character of a connection string needs no escaping. The store connects and disposes the connection.
    /// </summary>
    public ConfigurationOptions? Configuration { get; set; }

    /// <summary>Builds the <see cref="Configuration"/> when the store first connects (and again after a failed attempt): a connection that cannot be read while the server registers its plugins is read then.</summary>
    public Func<ConfigurationOptions>? ConfigurationFactory { get; set; }

    /// <summary>A connection of the app, shared; the store never disposes it.</summary>
    public IConnectionMultiplexer? Connection { get; set; }

    /// <summary>Prepended to every key (default <c>qcli:cache:</c>).</summary>
    public string KeyPrefix { get; set; } = RedisCacheStore.DefaultKeyPrefix;

    public TimeProvider? Time { get; set; }
}

/// <summary>
/// The cache store of mode <c>redis</c> (contract 11.1): every copy sharing the Redis sees the same entries. An entry is <c>&lt;prefix&gt;&lt;key&gt;</c> holding the stored entry as JSON
/// with <c>PX</c>. A tag is the sorted set <c>&lt;prefix&gt;~tag:&lt;tag&gt;</c> of keys scored by the time their entry ends (given the longest expiry of its members). Every write removes
/// the members whose time passed; a delete by tag removes members in batches of 500 and never runs one script over a whole set. The scripts keep entry and sets in step. Everything the
/// store keeps itself (sets, locks) starts with <c>~</c> after the prefix, which no cache key may. Standalone Redis only: the scripts touch keys beyond their arguments (no Redis Cluster).
/// </summary>
public class RedisCacheStore : ICliCacheStore, IAsyncDisposable
{
    public const string DefaultKeyPrefix = "qcli:cache:";
    private const int TagBatch = 500;

    private const string SetScript = """
        local old = redis.call('GET', KEYS[1])
        local replaced = 0
        if old then
            replaced = 1
            local ok, decoded = pcall(cjson.decode, old)
            if ok and type(decoded) == 'table' and decoded.tags then
                local keep = {}
                for i = 2, #KEYS do keep[KEYS[i]] = true end
                for _, tag in ipairs(decoded.tags) do
                    local tagKey = ARGV[4] .. tag
                    if not keep[tagKey] then redis.call('ZREM', tagKey, ARGV[3]) end
                end
            end
        end
        redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[2])
        for i = 2, #KEYS do
            redis.call('ZREMRANGEBYSCORE', KEYS[i], '-inf', ARGV[5])
            redis.call('ZADD', KEYS[i], ARGV[6], ARGV[3])
            local ttl = redis.call('PTTL', KEYS[i])
            if ttl < tonumber(ARGV[2]) then redis.call('PEXPIRE', KEYS[i], ARGV[2]) end
        end
        return replaced
        """;

    private const string DeleteScript = """
        local old = redis.call('GET', KEYS[1])
        if not old then return 0 end
        local ok, decoded = pcall(cjson.decode, old)
        if ok and type(decoded) == 'table' and decoded.tags then
            for _, tag in ipairs(decoded.tags) do redis.call('ZREM', ARGV[2] .. tag, ARGV[1]) end
        end
        return redis.call('DEL', KEYS[1])
        """;

    /// <summary>One batch of a delete by tag: returns { deleted, remaining }.</summary>
    private const string DeleteByTagScript = """
        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', ARGV[4])
        local members = redis.call('ZRANGE', KEYS[1], 0, tonumber(ARGV[3]) - 1)
        local deleted = 0
        for _, member in ipairs(members) do
            local entryKey = ARGV[1] .. member
            local old = redis.call('GET', entryKey)
            if old then
                local ok, decoded = pcall(cjson.decode, old)
                if ok and type(decoded) == 'table' and decoded.tags then
                    for _, tag in ipairs(decoded.tags) do redis.call('ZREM', ARGV[2] .. tag, member) end
                end
                deleted = deleted + redis.call('DEL', entryKey)
            end
            redis.call('ZREM', KEYS[1], member)
        end
        return { deleted, redis.call('ZCARD', KEYS[1]) }
        """;

    private const string UnlockScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then return redis.call('DEL', KEYS[1]) end
        return 0
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly RedisCacheStoreOptions _options;
    private readonly TimeProvider _time;
    private readonly bool _ownsConnection;
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private readonly RedisFailFast _gate;
    private IConnectionMultiplexer? _connection;

    public RedisCacheStore(RedisCacheStoreOptions options)
    {
        if (options.Connection == null && options.Configuration == null && options.ConfigurationFactory == null && string.IsNullOrWhiteSpace(options.Url))
            throw new ArgumentException("RedisCacheStore needs a Url, a Configuration or a Connection");
        _options = options;
        _time = options.Time ?? TimeProvider.System;
        _gate = new RedisFailFast(_time);
        _connection = options.Connection;
        _ownsConnection = options.Connection == null;
        KeyPrefix = options.KeyPrefix;
    }

    public virtual string Name => "redis";
    public bool Shared => true;
    public bool Lists => true;
    public CliCacheLimits? Limits => null;
    public Action<string>? EvictionListener { get; set; }
    public bool CanLock => true;

    public string KeyPrefix { get; }

    /// <summary>What the store connects with (null for a shared connection of the app): the configuration, else the one the factory builds, else the url parsed.</summary>
    internal ConfigurationOptions? CurrentConfiguration() =>
        _options.Configuration ?? _options.ConfigurationFactory?.Invoke() ?? (string.IsNullOrWhiteSpace(_options.Url) ? null : ParseUrl(_options.Url));

    private string EntryKey(string key) => KeyPrefix + key;

    private string TagPrefix => $"{KeyPrefix}~tag:";

    private long Now => _time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Keys that start with <c>~</c> are the store's own (tag sets, locks): no operation touches them.</summary>
    private static bool Internal(string key) => key.StartsWith('~');

    private async Task<IDatabase> DbAsync()
    {
        if (_connection == null)
        {
            await _connecting.WaitAsync();
            try
            {
                _connection ??= await ConnectionMultiplexer.ConnectAsync(CurrentConfiguration()!);
            }
            finally
            {
                _connecting.Release();
            }
        }
        return _connection.GetDatabase();
    }

    /// <summary><c>redis://[[user]:password@]host[:port][/db]</c> (<c>rediss://</c>: TLS) as options; anything else is read as a configuration string. Connecting does not abort on failure.</summary>
    public static ConfigurationOptions ParseUrl(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ConfigurationOptions options;
        if (url.StartsWith("redis://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("rediss://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(url);
            options = new ConfigurationOptions { Ssl = uri.Scheme.Equals("rediss", StringComparison.OrdinalIgnoreCase) };
            options.EndPoints.Add(uri.Host, uri.Port > 0 ? uri.Port : 6379);
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                var parts = uri.UserInfo.Split(':', 2);
                var user = Uri.UnescapeDataString(parts[0]);
                if (parts.Length == 2)
                {
                    if (user.Length > 0) options.User = user;
                    options.Password = Uri.UnescapeDataString(parts[1]);
                }
                else if (user.Length > 0) options.Password = user;
            }
            var path = uri.AbsolutePath.Trim('/');
            if (path.Length > 0)
            {
                if (!int.TryParse(path, NumberStyles.None, CultureInfo.InvariantCulture, out var db)) throw new ArgumentException("invalid Redis URL: the path must be the database number");
                options.DefaultDatabase = db;
            }
        }
        else
        {
            options = ConfigurationOptions.Parse(url);
        }
        return WithShortTimeouts(options);
    }

    /// <summary>
    /// Connecting does not abort on failure, and the client timeouts are short (2 seconds unless the options set their own): a Redis that drops packets must not hold every cache call
    /// for the library's 5. Applied to every configuration the store connects with, whichever way it was made.
    /// </summary>
    public static ConfigurationOptions WithShortTimeouts(ConfigurationOptions options)
    {
        options.AbortOnConnectFail = false;
        if (options.ConnectTimeout == 5000) options.ConnectTimeout = 2000;
        if (options.ConnectRetry == 3) options.ConnectRetry = 1; // the library tries three times, each as long as the timeout
        if (options.SyncTimeout == 5000) options.SyncTimeout = 2000;
        if (options.AsyncTimeout == 5000) options.AsyncTimeout = 2000;
        return options;
    }

    public virtual async Task<CliCacheStored?> GetAsync(string key, CancellationToken ct = default)
    {
        if (Internal(key)) return null;
        var text = await _gate.RunAsync(async () => await (await DbAsync()).StringGetAsync(EntryKey(key)));
        if (text.IsNull) return null;
        var stored = JsonSerializer.Deserialize<CliCacheStored>((string)text!, Json);
        return stored == null || Now >= stored.StaleUntil ? null : stored;
    }

    public async Task SetAsync(string key, CliCacheStored entry, CancellationToken ct = default) => await WriteAsync(key, entry);

    /// <summary>Writes the entry; answers whether it replaced one (the two-level mode announces only those).</summary>
    public virtual async Task<bool> WriteAsync(string key, CliCacheStored entry)
    {
        if (Internal(key)) throw new ArgumentException("a cache key cannot start with ~ in the Redis store");
        var now = Now;
        var px = Math.Max(1, (long)Math.Ceiling((double)(entry.StaleUntil - now)));
        var tags = entry.Tags.Distinct().ToList();
        var keys = new RedisKey[1 + tags.Count];
        keys[0] = EntryKey(key);
        for (var i = 0; i < tags.Count; i++) keys[i + 1] = TagPrefix + tags[i];
        RedisValue[] args = [JsonSerializer.Serialize(entry, Json), px, key, TagPrefix, now, entry.StaleUntil];
        var replaced = await _gate.RunAsync(async () => await (await DbAsync()).ScriptEvaluateAsync(SetScript, keys, args));
        return (long)replaced == 1;
    }

    public virtual async Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        if (Internal(key)) return false;
        var n = await _gate.RunAsync(async () => await (await DbAsync()).ScriptEvaluateAsync(DeleteScript, [EntryKey(key)], [key, TagPrefix]));
        return (long)n > 0;
    }

    public virtual async Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default)
    {
        if (Internal(tag)) return 0;
        var deleted = 0;
        while (true)
        {
            var result = (RedisResult[])(await _gate.RunAsync(async () => await (await DbAsync()).ScriptEvaluateAsync(DeleteByTagScript, [TagPrefix + tag], [KeyPrefix, TagPrefix, TagBatch, Now])))!;
            deleted += (int)(long)result[0];
            if ((long)result[1] == 0) return deleted;
        }
    }

    /// <summary>The cache keys under <paramref name="prefix"/> (SCAN; internal keys left out), in pages as the server answers them.</summary>
    private async IAsyncEnumerable<List<string>> ScanKeysAsync(string prefix)
    {
        var cursor = "0";
        var match = GlobEscape(KeyPrefix + prefix) + "*";
        var internalPrefix = $"{KeyPrefix}~";
        do
        {
            var result = (RedisResult[])(await _gate.RunAsync(async () => await (await DbAsync()).ExecuteAsync("SCAN", cursor, "MATCH", match, "COUNT", 500)))!;
            cursor = (string)result[0]!;
            var keys = ((RedisResult[])result[1]!).Select(r => (string)r!).Distinct().Where(k => !k.StartsWith(internalPrefix, StringComparison.Ordinal)).Select(k => k[KeyPrefix.Length..]).ToList();
            if (keys.Count > 0) yield return keys;
        }
        while (cursor != "0");
    }

    private static string GlobEscape(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"[\\*?\[\]]", m => "\\" + m.Value);

    public virtual async Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default)
    {
        if (Internal(prefix)) return 0;
        var db = await _gate.RunAsync(DbAsync);
        var deleted = 0;
        await foreach (var keys in ScanKeysAsync(prefix))
        {
            var batch = db.CreateBatch();
            var tasks = keys.Select(key => batch.ScriptEvaluateAsync(DeleteScript, [EntryKey(key)], [key, TagPrefix])).ToList();
            batch.Execute();
            foreach (var task in tasks)
            {
                try { if ((long)await task > 0) deleted++; }
                catch (RedisException ex) { _gate.Note(ex); /* counted as not deleted */ }
            }
        }
        if (prefix.Length == 0)
        {
            // Everything: also the tag sets left behind
            var cursor = "0";
            do
            {
                var result = (RedisResult[])(await _gate.RunAsync(async () => await db.ExecuteAsync("SCAN", cursor, "MATCH", GlobEscape(TagPrefix) + "*", "COUNT", 500)))!;
                cursor = (string)result[0]!;
                var found = ((RedisResult[])result[1]!).Select(r => (RedisKey)(string)r!).ToArray();
                if (found.Length > 0) await _gate.RunAsync(async () => await db.KeyDeleteAsync(found));
            }
            while (cursor != "0");
        }
        return deleted;
    }

    /// <summary>Every entry under <paramref name="prefix"/> with its stored data (one GET each, in batches).</summary>
    private async Task<List<(string Key, CliCacheStored Stored)>> EntriesAsync(string prefix)
    {
        var db = await _gate.RunAsync(DbAsync);
        var output = new List<(string, CliCacheStored)>();
        var now = Now;
        await foreach (var keys in ScanKeysAsync(prefix))
        {
            var batch = db.CreateBatch();
            var tasks = keys.Select(key => batch.StringGetAsync(EntryKey(key))).ToList();
            batch.Execute();
            for (var i = 0; i < keys.Count; i++)
            {
                RedisValue text;
                try { text = await tasks[i]; }
                catch (RedisException ex) { _gate.Note(ex); continue; }
                if (text.IsNull) continue;
                var stored = JsonSerializer.Deserialize<CliCacheStored>((string)text!, Json);
                if (stored != null && now < stored.StaleUntil) output.Add((keys[i], stored));
            }
        }
        return output;
    }

    public async Task<(IReadOnlyList<CliCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default)
    {
        if (Internal(prefix)) return ([], 0);
        var matching = (await EntriesAsync(prefix)).Where(e => q.Length == 0 || e.Key.Contains(q, StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.Key, StringComparer.Ordinal).ToList();
        var from = Math.Max(0, (page - 1) * size);
        var items = matching.Skip(from).Take(size)
            .Select(e => new CliCacheKeyInfo(e.Key, System.Text.Encoding.UTF8.GetByteCount(e.Stored.Value), DateTimeOffset.FromUnixTimeMilliseconds(e.Stored.ExpiresAt).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture), [.. e.Stored.Tags]))
            .ToList();
        return (items, matching.Count);
    }

    public async Task<CliCacheStoreStats> StatsAsync(CancellationToken ct = default)
    {
        var byNamespace = new SortedDictionary<string, (int Entries, long Bytes)>(StringComparer.Ordinal);
        var entries = 0;
        long bytes = 0;
        foreach (var (key, stored) in await EntriesAsync(""))
        {
            var size = System.Text.Encoding.UTF8.GetByteCount(stored.Value);
            entries++;
            bytes += size;
            var ns = CliCacheLimitsAndNames.NamespaceOf(key);
            var row = byNamespace.GetValueOrDefault(ns);
            byNamespace[ns] = (row.Entries + 1, row.Bytes + size);
        }
        return new CliCacheStoreStats(entries, bytes, byNamespace.Select(p => new CliCacheStoreNamespace(p.Key, p.Value.Entries, p.Value.Bytes)).ToList());
    }

    /// <summary><c>SET NX PX</c>, released by compare-and-delete; null when another holder has it.</summary>
    public async Task<Func<Task>?> LockAsync(string key, int milliseconds, CancellationToken ct = default)
    {
        if (Internal(key)) return null;
        var db = await _gate.RunAsync(DbAsync);
        var lockKey = $"{KeyPrefix}~lock:{key}";
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        if (!await _gate.RunAsync(async () => await db.StringSetAsync(lockKey, token, TimeSpan.FromMilliseconds(Math.Max(1, milliseconds)), When.NotExists))) return null;
        return async () => await _gate.RunAsync(async () => await db.ScriptEvaluateAsync(UnlockScript, [lockKey], [token]));
    }

    public virtual Task StartAsync(CliCacheStoreHost host, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Contacts Redis (connecting when it connects lazily); throws when it does not answer (contract 38).</summary>
    public virtual async Task PingAsync(CancellationToken ct = default)
    {
        // The probe: it always goes to Redis, whatever the window says (an answer closes it)
        await _gate.ProbeAsync(async () =>
        {
            var db = await DbAsync();
            return await db.PingAsync();
        });
    }

    public virtual async Task StopAsync(CancellationToken ct = default)
    {
        if (_ownsConnection && _connection != null)
        {
            await _connection.CloseAsync();
            _connection.Dispose();
            _connection = null;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
