using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Plugins;
using Qodalis.Server.Secrets;
using StackExchange.Redis;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Cache.Redis.CacheRedisPluginEntry), Id = "cache-redis", Order = 40)]

namespace Qodalis.Server.Plugin.Cache.Redis;

/// <summary>
/// The cache-redis plugin from the Console (or <c>qd.AddPlugin&lt;CacheRedisPluginEntry&gt;()</c>): the server's cache is kept in Redis, so every copy of the
/// server sees the same entries (mode <c>redis</c>), or in Redis with a small memory in front that the other copies empty through the event <c>cache:invalidated</c> (mode <c>hybrid</c>, the default).
/// The Redis is a connection of kind <c>redis</c> (the setting <c>connection</c>); without one the plugin is <c>needs-configuration</c> and the cache stays in memory.
/// <c>QD_CACHE_BACKEND=redis|hybrid</c> makes the server fail the start without the plugin and sets the mode.
/// <para>
/// The Redis is, in this order: the connection the setting names; the old setting <c>url</c> (stored, or the code option <c>url</c>) while the upgrade step has not turned it into a connection
/// (the first start after updating the package: it works as it did); the environment variable <c>QD_CACHE_REDIS_URL</c>; the default Redis connection. The connection is opened from its
/// fields (<see cref="CacheRedisConnections.ConfigurationOf"/>), so a password may hold any character. When the records cannot be read while the server registers its plugins (a shared
/// settings store), the connection is read when the cache first connects.
/// </para>
/// </summary>
public sealed class CacheRedisPluginEntry : IQdPluginEntry
{
    /// <summary>
    /// Settings the setup wizard (the package's <c>qodalis.json</c>) treats as required although the plugin runs without them: an empty connection falls back to the
    /// environment variable or the default connection, so the setting is not <c>Required</c> at run time (the plugin would be <c>needs-configuration</c>), but the person
    /// installing it is asked to choose one, as on the Node server.
    /// </summary>
    public static IReadOnlyList<string> SetupRequired => ["connection"];

    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "connection", Label = "Redis", Type = QdConfigEntryTypes.Connection, RequiresRestart = true,
            Description = "The Redis connection (kind redis). Empty: the environment variable QD_CACHE_REDIS_URL, else the default Redis connection",
            Connection = new QdConfigConnectionDeclaration { Kind = "redis", Optional = true, NoneLabel = "None (the cache stays in memory)", Legacy = new QdConnectionLegacy { From = "url", Type = "redis" } },
        },
        new()
        {
            Key = "keyPrefix", Label = "Key prefix", Type = QdConfigEntryTypes.String, Default = RedisCacheStore.DefaultKeyPrefix, RequiresRestart = true, Placeholder = "qd:cache:app:", Validation = new QdConfigValidation { Max = 200 },
            Description = "Prepended to every key: <prefix><key>. Default qd:cache:<id>: (the deployment id, QD_DEPLOYMENT_ID, is `default` when not set). Every deployment that shares this Redis needs its own",
        },
        new()
        {
            Key = "mode", Label = "Mode", Type = QdConfigEntryTypes.Enum, Default = "hybrid", RequiresRestart = true, Validation = new QdConfigValidation { Options = ["hybrid", "redis"] },
            Description = "`hybrid`: Redis with a small memory in front (other copies empty it through the event cache:invalidated); `redis`: Redis only. QD_CACHE_BACKEND overrides it",
        },
    ];

    public void Register(QdPluginContext context)
    {
        var settings = context.BootSettings(new QdPluginSettingsOptions { Title = "Cache on Redis", Description = "Redis as the server's cache", Settings = [.. Settings] });
        context.Builder.AddConnectionTester("redis", CacheRedisConnections.Tester());
        var prefix = settings.Text("keyPrefix");
        var mode = settings.Text("mode");
        void Common(CacheRedisOptions o)
        {
            if (prefix.Length > 0) o.KeyPrefix = prefix;
            if (mode.Length > 0) o.Mode = mode;
        }

        var setting = settings.Text("connection");
        var named = setting.Length > 0 && setting != "none" ? setting : "";

        // 1. The connection the setting names
        if (named.Length > 0)
        {
            if (!context.Connections.CanRead)
            {
                context.Builder.AddCacheRedis(o =>
                {
                    Common(o);
                    o.ConfigurationFactory = () => Lazy(context, named);
                });
                return;
            }
            var chosen = context.Connections.ForSetting("connection");
            if (chosen == null)
            {
                context.NeedsConfiguration($"connection (there is no connection {named})");
                return;
            }
            Open(context, chosen, Common);
            return;
        }

        // 2. The old url of an install the upgrade step has not converted yet (stored, or a code option): what it used until now
        var old = context.OldSetting(settings, "url");
        if (old.Length > 0)
        {
            context.Builder.AddCacheRedis(o =>
            {
                Common(o);
                o.Url = old;
            });
            return;
        }

        // 3. The environment variable
        var env = Environment.GetEnvironmentVariable("QD_CACHE_REDIS_URL")?.Trim() ?? "";
        if (env.Length > 0)
        {
            context.Builder.AddCacheRedis(o =>
            {
                Common(o);
                o.Url = env;
            });
            return;
        }

        // 4. The default Redis connection (none: no connection)
        if (setting == "none")
        {
            context.NeedsConfiguration("settings.connection: no connection chosen");
            return;
        }
        if (!context.Connections.CanRead)
        {
            context.Builder.AddCacheRedis(o =>
            {
                Common(o);
                o.ConfigurationFactory = () => Lazy(context, "");
            });
            return;
        }
        if (context.Connections.ForSetting("connection") is { } fallback)
        {
            Open(context, fallback, Common);
            return;
        }
        context.NeedsConfiguration("connection");
    }

    /// <summary>Adds the cache on a resolved connection; when it cannot be opened (no host) the plugin needs configuration instead.</summary>
    private static void Open(QdPluginContext context, Qodalis.Server.Abstractions.Connections.QdResolvedConnection connection, Action<CacheRedisOptions> common)
    {
        ConfigurationOptions configuration;
        try
        {
            configuration = CacheRedisConnections.ConfigurationOf(connection);
        }
        catch (InvalidOperationException e)
        {
            context.NeedsConfiguration($"connection ({QdLogSafe.Scrub(e.Message)})");
            return;
        }
        context.Builder.AddCacheRedis(o =>
        {
            common(o);
            o.Configuration = configuration;
        });
    }

    /// <summary>The options of the connection the setting names (empty: the default one), read when the cache first connects (after the connections started).</summary>
    private static ConfigurationOptions Lazy(QdPluginContext context, string named)
    {
        var resolved = context.Connections.ForSetting("connection")
            ?? throw new InvalidOperationException(named.Length > 0
                ? $"cache-redis: there is no connection {named}"
                : "cache-redis: there is no Redis connection (set the setting connection, QD_CACHE_REDIS_URL or a default Redis connection)");
        return CacheRedisConnections.ConfigurationOf(resolved);
    }
}
