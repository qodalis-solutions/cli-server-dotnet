using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using StackExchange.Redis;

namespace Qodalis.Server.Plugin.Config.Redis;

/// <summary>The Redis commands <see cref="RedisConfigStore"/> uses; <see cref="RedisConfigClient"/> runs them on StackExchange.Redis.</summary>
public interface IRedisConfigClient
{
    /// <summary>Where it connects, as <c>host:port/db</c> (or a socket path); never the password or user.</summary>
    string Where { get; }

    /// <summary>Connects (once); <see cref="RedisConfigStore.ReadyAsync"/> waits for it.</summary>
    Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary><c>HGETALL key</c>: the hash's fields, empty when the key is missing.</summary>
    Task<IReadOnlyDictionary<string, string>> HashGetAllAsync(string key);

    /// <summary><c>EVAL script 1 key args...</c>.</summary>
    Task<RedisResult> EvaluateAsync(string script, string key, RedisValue[] args);

    /// <summary><c>EVAL script N key... args...</c> with several keys; a client without it makes <see cref="RedisConfigStore.VersionsAsync"/> answer null.</summary>
    Task<RedisResult> EvaluateAsync(string script, string[] keys, RedisValue[] args) => throw new NotSupportedException("this Redis client runs scripts with one key only");

    /// <summary>
    /// Renames the keys that start with <paramref name="from"/> to <paramref name="to"/> (the config sections of 3.0.0 → <c>qd:config:*</c>); a key
    /// that already exists under the new name is left alone. Answers how many it renamed. A client that cannot do it renames none.
    /// </summary>
    Task<int> RenameKeysAsync(string from, string to) => Task.FromResult(0);

    /// <summary>Contacts Redis and throws when it does not answer; a client without a ping reads a key instead.</summary>
    Task PingAsync(CancellationToken cancellationToken = default) => HashGetAllAsync("qd:config:~ping");
}

/// <summary>Options of <see cref="RedisConfigStore"/>: a <see cref="Url"/>, a shared <see cref="Connection"/> or a <see cref="Client"/>.</summary>
public sealed class RedisConfigStoreOptions
{
    /// <summary>
    /// A Redis URL (<c>redis://[[user]:password@]host:6379/0</c>, <c>rediss://</c> for TLS) or a StackExchange.Redis
    /// configuration string (<c>cache:6379,password=...,defaultDatabase=0</c>): the store connects on first use (or
    /// when the server's config is made ready) and closes the connection when disposed.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>A connection of the app, shared; the store never closes it (resolved from the container when neither this nor <see cref="Url"/> is set).</summary>
    public IConnectionMultiplexer? Connection { get; set; }

    /// <summary>The database of <see cref="Connection"/> (default its configured one, else 0); a <see cref="Url"/> names its own.</summary>
    public int? Database { get; set; }

    /// <summary>The commands as another client runs them (tests, a custom client); wins over <see cref="Url"/> and <see cref="Connection"/>.</summary>
    public IRedisConfigClient? Client { get; set; }

    /// <summary>Prepended to every key (default <c>qd:config:</c>): <c>qd:config:&lt;provider&gt;:&lt;section&gt;</c>.</summary>
    public string KeyPrefix { get; set; } = RedisConfigStore.DefaultKeyPrefix;

    /// <summary>Expire a section this many seconds after its last change (default none: kept until deleted).</summary>
    public int? TtlSeconds { get; set; }

    /// <summary>How often a write without an expected version is retried when another write came first (default 10).</summary>
    public int MaxRetries { get; set; } = 10;

    /// <summary>How long a command, or the connection attempt, waits for a Redis that does not answer before it fails (default 2000 ms; a <see cref="Url"/> configuration string that sets its own timeouts keeps them).</summary>
    public int CommandTimeoutMs { get; set; } = RedisConfigClient.DefaultCommandTimeoutMs;
}

/// <summary>
/// Keeps writable config settings in Redis (source <c>database</c>, kind <c>redis</c>): one hash per provider section
/// (<c>qd:config:&lt;provider&gt;:&lt;section&gt;</c>) with the fields <c>values</c> (JSON), <c>version</c> and
/// <c>updatedAt</c>. A write reads the section, applies the changes and stores them with a Lua script
/// (<see cref="WriteScript"/>) that checks the version first, so servers sharing the Redis never lose a change: a stale
/// expected version is refused (<see cref="QdConfigConflictException"/>, 409), a write without one is retried.
/// Use it for every provider, or for some only, next to other stores:
/// <code>
/// qd.SetConfigStore(new JsonFileConfigStore("qd-config.json"));                     // the default store
/// qd.AddRedisConfigStore(o =&gt; o.Url = "redis://cache:6379/0", providerId: "jobs");   // jobs in Redis
/// </code>
/// </summary>
public sealed class RedisConfigStore : IQdConfigStore, IAsyncDisposable, IDisposable
{
    /// <summary>The key prefix when none is given.</summary>
    public const string DefaultKeyPrefix = "qd:config:";

    /// <summary>
    /// The atomic write: sets the section's values and the next version only when the stored version is still the one
    /// the change was computed from (<c>ARGV[1]</c>); answers <c>{1, newVersion}</c>, or <c>{0, currentVersion}</c> when
    /// another write came first. <c>ARGV[2]</c> the values as JSON, <c>ARGV[3]</c> the time (ISO 8601), <c>ARGV[4]</c>
    /// the TTL in seconds (0: none). The same script as the Node and Python servers.
    /// </summary>
    public const string WriteScript = """

        local current = tonumber(redis.call('HGET', KEYS[1], 'version') or '0') or 0
        if current ~= tonumber(ARGV[1]) then
            return {0, current}
        end
        local nextVersion = current + 1
        redis.call('HSET', KEYS[1], 'version', nextVersion, 'values', ARGV[2], 'updatedAt', ARGV[3])
        local ttl = tonumber(ARGV[4]) or 0
        if ttl > 0 then
            redis.call('EXPIRE', KEYS[1], ttl)
        end
        return {1, nextVersion}

        """;

    /// <summary>The versions of the keys in <c>KEYS</c>, in order (0 for a key without one): one round trip, no values. The same script as the Node server.</summary>
    public const string VersionsScript = """

        local out = {}
        for i, key in ipairs(KEYS) do
            out[i] = tonumber(redis.call('HGET', key, 'version') or '0') or 0
        end
        return out

        """;

    private readonly int _ttlSeconds;
    private readonly int _maxRetries;
    private readonly TimeProvider _time;

    public RedisConfigStore(RedisConfigStoreOptions options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Client != null) Client = options.Client;
        else if (!string.IsNullOrWhiteSpace(options.Url)) Client = RedisConfigClient.FromUrl(options.Url, options.CommandTimeoutMs, time);
        else if (options.Connection != null) Client = new RedisConfigClient(options.Connection, options.Database, time);
        else throw new ArgumentException("RedisConfigStore needs a Url, a Connection or a Client");
        if (options.TtlSeconds is < 0) throw new ArgumentException("TtlSeconds must be a whole number of seconds, 0 or more");
        KeyPrefix = options.KeyPrefix ?? DefaultKeyPrefix;
        _ttlSeconds = options.TtlSeconds ?? 0;
        _maxRetries = Math.Max(0, options.MaxRetries);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The client running the commands.</summary>
    public IRedisConfigClient Client { get; }

    /// <summary>Prepended to every key.</summary>
    public string KeyPrefix { get; }

    public string Source => QdConfigSources.Database;

    /// <summary><c>cache:6379/0, prefix qd:config</c>: host, port, database and key prefix; never the password or user.</summary>
    public QdConfigStoreDescription? Describe()
    {
        var prefix = KeyPrefix.TrimEnd(':');
        return new QdConfigStoreDescription
        {
            Kind = QdConfigStoreKinds.Redis,
            Title = "Redis",
            Detail = $"{Client.Where}{(prefix.Length > 0 ? $", prefix {prefix}" : "")}",
            Persistent = true,
        };
    }

    /// <summary>Redis can be pinged: the settings health entry turns ok again only when a ping works (contract 40).</summary>
    public bool CanPing => true;

    /// <summary>Contacts Redis; throws when it does not answer.</summary>
    public Task PingAsync(CancellationToken cancellationToken = default) => Client.PingAsync(cancellationToken);

    /// <summary>Redis not answering (a timeout, a lost or refused connection, a command refused at once while the store is unavailable); an error reply is Redis answering.</summary>
    private static bool NotAnswered(Exception ex, CancellationToken ct) =>
        ex is RedisConfigUnavailableException or TimeoutException or RedisException and not RedisServerException
        || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private static string Reason(Exception ex) => ex switch
    {
        RedisConfigUnavailableException => "it did not answer a moment ago",
        RedisTimeoutException or TimeoutException => "the command timed out",
        RedisConnectionException => "the connection failed",
        OperationCanceledException => "the command was cancelled",
        _ => ex.Message.Split('\n')[0],
    };

    /// <summary>Runs a store call; a Redis that does not answer is a <see cref="QdConfigStoreUnavailableException"/> (HTTP 503 <c>store_unavailable</c>).</summary>
    private static async Task<T> Reaching<T>(Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (NotAnswered(ex, ct))
        {
            throw new QdConfigStoreUnavailableException($"the settings store (Redis) cannot be reached: {Reason(ex)}", ex);
        }
    }

    /// <summary>Connects to Redis (once): config ready fails when it cannot.</summary>
    public Task ReadyAsync(CancellationToken cancellationToken = default) => Reaching(async () =>
    {
        await Client.ConnectAsync(cancellationToken);
        await UpgradePreviousKeysAsync();
        return true;
    }, cancellationToken);

    private int _keysUpgraded;

    /// <summary>The sections of 3.0.0 under the default prefix move to <c>qd:config:*</c>, once per process; a custom prefix is left alone.</summary>
    private async Task UpgradePreviousKeysAsync()
    {
        if (KeyPrefix != DefaultKeyPrefix || Interlocked.Exchange(ref _keysUpgraded, 1) == 1) return;
        try
        {
            await Client.RenameKeysAsync(Qodalis.Server.Abstractions.Helpers.QdPreviousNames.RedisConfigPrefix, DefaultKeyPrefix);
        }
        catch
        {
            Volatile.Write(ref _keysUpgraded, 0);
            throw;
        }
    }

    /// <summary>The section's key: <c>&lt;prefix&gt;&lt;provider&gt;:&lt;section&gt;</c>.</summary>
    public string KeyOf(string provider, string section) => $"{KeyPrefix}{provider}:{section}";

    public async Task<QdConfigStoredSection> ReadAsync(string provider, string section, CancellationToken cancellationToken = default) =>
        Parse(await Reaching(() => Client.HashGetAllAsync(KeyOf(provider, section)), cancellationToken));

    public async Task<IReadOnlyList<long>?> VersionsAsync(IReadOnlyList<(string Provider, string Section)> sections, CancellationToken cancellationToken = default)
    {
        if (sections.Count == 0) return [];
        RedisResult reply;
        try
        {
            reply = await Reaching(() => Client.EvaluateAsync(VersionsScript, sections.Select(s => KeyOf(s.Provider, s.Section)).ToArray(), []), cancellationToken);
        }
        catch (NotSupportedException)
        {
            return null;
        }
        if (reply.Resp2Type != ResultType.Array || (RedisResult[]?)reply is not { } items || items.Length != sections.Count)
            return sections.Select(_ => 0L).ToList();
        return items.Select(i => (long?)i ?? 0L).ToList();
    }

    public async Task<QdConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, JsonNode?> changes,
        long? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        var key = KeyOf(provider, section);
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = await ReadAsync(provider, section, cancellationToken);
            if (expectedVersion != null && expectedVersion != current.Version)
                throw new QdConfigConflictException(current.Version.ToString(CultureInfo.InvariantCulture));
            var values = QdConfigStoreHelpers.ApplyChanges(current.Values, changes);
            var json = new QdConfigStoredSection(values, 0).ValuesToJson().ToJsonString();
            var reply = await Reaching(() => Client.EvaluateAsync(WriteScript, key,
            [
                current.Version,
                json,
                _time.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                _ttlSeconds,
            ]), cancellationToken);
            var (ok, version) = ReadReply(reply);
            if (ok == 1) return new QdConfigStoredSection(values, version).Clone();
            // Another write came first
            if (expectedVersion != null) throw new QdConfigConflictException(version.ToString(CultureInfo.InvariantCulture));
            if (attempt >= _maxRetries)
                throw new InvalidOperationException($"config section {provider}.{section}: too many concurrent writes");
        }
    }

    private static (long Ok, long Version) ReadReply(RedisResult reply)
    {
        try
        {
            if (reply.Resp2Type == ResultType.Array && (RedisResult[]?)reply is { Length: 2 } items)
            {
                var ok = (long)items[0];
                if (ok is 0 or 1) return (ok, (long)items[1]);
            }
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
        {
            // reported below
        }
        throw new InvalidOperationException($"unexpected reply from Redis: {reply}");
    }

    /// <summary>A section from its hash: empty at version 0 when missing; unreadable values or versions read as empty / 0.</summary>
    private static QdConfigStoredSection Parse(IReadOnlyDictionary<string, string>? hash)
    {
        if (hash == null || hash.Count == 0) return QdConfigStoredSection.Empty;
        Dictionary<string, JsonNode?> values;
        try
        {
            values = QdConfigStoredSection.ValuesFromJson(hash.TryGetValue("values", out var text) ? JsonNode.Parse(text) : null);
        }
        catch (JsonException)
        {
            values = new Dictionary<string, JsonNode?>();
        }
        var version = hash.TryGetValue("version", out var v) && long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        return new QdConfigStoredSection(values, version);
    }

    /// <summary>Ends the connection the store opened from a URL; a connection or client given to it is left open.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Client is RedisConfigClient own) await own.DisposeAsync();
    }

    public void Dispose()
    {
        if (Client is RedisConfigClient own) own.Dispose();
    }
}

/// <summary>Runs the store's commands on StackExchange.Redis: a shared <see cref="IConnectionMultiplexer"/>, or one it opens from a URL.</summary>
public sealed class RedisConfigClient : IRedisConfigClient, IAsyncDisposable, IDisposable
{
    private readonly ConfigurationOptions? _configuration;
    private readonly int? _database;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly RedisFailFast _gate;
    private IConnectionMultiplexer? _connection;
    private readonly bool _ownsConnection;

    /// <summary>Uses <paramref name="connection"/> (never closed by the store), database <paramref name="database"/> (default the connection's).</summary>
    public RedisConfigClient(IConnectionMultiplexer connection, int? database = null, TimeProvider? time = null)
    {
        _gate = new RedisFailFast(time ?? TimeProvider.System);
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _database = database;
        var endPoint = connection.GetEndPoints().FirstOrDefault();
        Where = $"{EndPointText(endPoint)}/{database ?? 0}";
    }

    private RedisConfigClient(ConfigurationOptions configuration, TimeProvider? time)
    {
        _gate = new RedisFailFast(time ?? TimeProvider.System);
        _configuration = configuration;
        _ownsConnection = true;
        _database = configuration.DefaultDatabase;
        Where = $"{EndPointText(configuration.EndPoints.FirstOrDefault())}/{configuration.DefaultDatabase ?? 0}";
    }

    /// <summary>A client connecting (on first use) to a <c>redis://</c> / <c>rediss://</c> URL or a StackExchange.Redis configuration string.</summary>
    public static RedisConfigClient FromUrl(string url, int commandTimeoutMs = DefaultCommandTimeoutMs, TimeProvider? time = null) => new(ParseUrl(url, commandTimeoutMs), time);

    public const int DefaultCommandTimeoutMs = 2000;

    public string Where { get; }

    /// <summary>
    /// <c>redis://[[user]:password@]host[:port][/db]</c> (<c>rediss://</c>: TLS) as StackExchange.Redis options; anything
    /// else is read as a configuration string. Connecting does not abort on failure (it retries in the background).
    /// </summary>
    public static ConfigurationOptions ParseUrl(string url, int commandTimeoutMs = DefaultCommandTimeoutMs)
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
                if (!int.TryParse(path, NumberStyles.None, CultureInfo.InvariantCulture, out var db))
                    throw new ArgumentException("invalid Redis URL: the path must be the database number");
                options.DefaultDatabase = db;
            }
        }
        else
        {
            options = ConfigurationOptions.Parse(url);
        }
        options.AbortOnConnectFail = false;
        // A Redis that drops packets or hangs must not hold every settings call for the library's 5 seconds (or for ever): short timeouts unless the configuration string sets its own
        if (options.ConnectTimeout == 5000) options.ConnectTimeout = commandTimeoutMs;
        if (options.ConnectRetry == 3) options.ConnectRetry = 1; // the library tries three times, each as long as the timeout
        if (options.SyncTimeout == 5000) options.SyncTimeout = commandTimeoutMs;
        if (options.AsyncTimeout == 5000) options.AsyncTimeout = commandTimeoutMs;
        return options;
    }

    private static string EndPointText(EndPoint? endPoint) => endPoint switch
    {
        DnsEndPoint dns => $"{dns.Host}:{(dns.Port > 0 ? dns.Port : 6379)}",
        IPEndPoint ip => ip.ToString(),
        System.Net.Sockets.UnixDomainSocketEndPoint unix => unix.ToString(),
        null => "localhost:6379",
        _ => endPoint.ToString() ?? "localhost:6379",
    };

    public async Task ConnectAsync(CancellationToken cancellationToken = default) => await _gate.RunAsync(async () => await ConnectionAsync(cancellationToken));

    public async Task<int> RenameKeysAsync(string from, string to) => await _gate.RunAsync(async () =>
    {
        var connection = await ConnectionAsync();
        var db = connection.GetDatabase(_database ?? -1);
        var renamed = 0;
        try
        {
            foreach (var endpoint in connection.GetEndPoints())
            {
                var server = connection.GetServer(endpoint);
                if (server.IsReplica) continue;
                await foreach (var key in server.KeysAsync(db.Database, from + "*", pageSize: 250))
                {
                    var name = (string?)key;
                    if (name == null) continue;
                    if (await db.KeyRenameAsync(key, to + name[from.Length..], When.NotExists)) renamed++;
                }
            }
        }
        catch (RedisServerException)
        {
            // A Redis that refuses SCAN or RENAME (a managed service with the commands turned off): the sections of 3.0.0 stay where they are, the server starts
        }
        return renamed;
    });

    private async Task<IConnectionMultiplexer> ConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (_connection != null) return _connection;
        await _connectLock.WaitAsync(cancellationToken);
        try
        {
            return _connection ??= await ConnectionMultiplexer.ConnectAsync(_configuration!);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task<IDatabase> DatabaseAsync() => (await ConnectionAsync()).GetDatabase(_database ?? -1);

    public async Task<IReadOnlyDictionary<string, string>> HashGetAllAsync(string key)
    {
        var entries = await _gate.RunAsync(async () => await (await DatabaseAsync()).HashGetAllAsync(key));
        return entries.ToDictionary(e => e.Name.ToString(), e => e.Value.ToString());
    }

    public async Task<RedisResult> EvaluateAsync(string script, string key, RedisValue[] args) =>
        await _gate.RunAsync(async () => await (await DatabaseAsync()).ScriptEvaluateAsync(script, [key], args));

    public async Task<RedisResult> EvaluateAsync(string script, string[] keys, RedisValue[] args) =>
        await _gate.RunAsync(async () => await (await DatabaseAsync()).ScriptEvaluateAsync(script, keys.Select(k => (RedisKey)k).ToArray(), args));

    /// <summary>The probe: it always goes to Redis, whatever the window says; an answer closes the window.</summary>
    public async Task PingAsync(CancellationToken cancellationToken = default) =>
        await _gate.ProbeAsync(async () => await (await DatabaseAsync()).PingAsync());

    public async ValueTask DisposeAsync()
    {
        if (_ownsConnection && _connection != null) await _connection.DisposeAsync();
    }

    public void Dispose()
    {
        if (_ownsConnection) _connection?.Dispose();
    }
}
