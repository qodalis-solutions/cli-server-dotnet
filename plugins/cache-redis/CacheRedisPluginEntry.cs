using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Secrets;
using StackExchange.Redis;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.Cache.Redis.CacheRedisPluginEntry), Id = "cache-redis")]

namespace Qodalis.Cli.Plugin.Cache.Redis;

/// <summary>
/// The cache-redis plugin from the Console (or <c>cli.AddPlugin&lt;CacheRedisPluginEntry&gt;()</c>): the server's cache is kept in Redis, so every copy of the
/// server sees the same entries (mode <c>redis</c>), or in Redis with a small memory in front that the other copies empty through the event <c>cache:invalidated</c> (mode <c>hybrid</c>, the default).
/// The Redis is a connection of kind <c>redis</c> (the setting <c>connection</c>); without one the plugin is <c>needs-configuration</c> and the cache stays in memory.
/// <c>QCLI_CACHE_BACKEND=redis|hybrid</c> makes the server fail the start without the plugin and sets the mode.
/// <para>
/// The Redis is, in this order: the connection the setting names; the old setting <c>url</c> (stored, or the code option <c>url</c>) while the upgrade step has not turned it into a connection
/// (the first start after updating the package: it works as it did); the environment variable <c>QCLI_CACHE_REDIS_URL</c>; the default Redis connection. The connection is opened from its
/// fields (<see cref="CacheRedisConnections.ConfigurationOf"/>), so a password may hold any character. When the records cannot be read while the server registers its plugins (a shared
/// settings store), the connection is read when the cache first connects.
/// </para>
/// </summary>
public sealed class CacheRedisPluginEntry : ICliPluginEntry
{
    public static IReadOnlyList<CliConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "connection", Label = "Redis", Type = CliConfigEntryTypes.Connection, RequiresRestart = true,
            Description = "The Redis connection (kind redis). Empty: the environment variable QCLI_CACHE_REDIS_URL, else the default Redis connection",
            Connection = new CliConfigConnectionDeclaration { Kind = "redis", Optional = true, NoneLabel = "None (the cache stays in memory)", Legacy = new CliConnectionLegacy { From = "url", Type = "redis" } },
        },
        new()
        {
            Key = "keyPrefix", Label = "Key prefix", Type = CliConfigEntryTypes.String, Default = RedisCacheStore.DefaultKeyPrefix, RequiresRestart = true, Validation = new CliConfigValidation { Max = 200 },
            Description = "Prepended to every key: <prefix><key>. Default qcli:cache:<id>: (the deployment id, QCLI_DEPLOYMENT_ID, is `default` when not set). Every deployment that shares this Redis needs its own",
        },
        new()
        {
            Key = "mode", Label = "Mode", Type = CliConfigEntryTypes.Enum, Default = "hybrid", RequiresRestart = true, Validation = new CliConfigValidation { Options = ["hybrid", "redis"] },
            Description = "`hybrid`: Redis with a small memory in front (other copies empty it through the event cache:invalidated); `redis`: Redis only. QCLI_CACHE_BACKEND overrides it",
        },
    ];

    public void Register(CliPluginContext context)
    {
        var settings = context.BootSettings(new CliPluginSettingsOptions { Title = "Cache on Redis", Description = "Redis as the server's cache", Settings = [.. Settings] });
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
        var env = Environment.GetEnvironmentVariable("QCLI_CACHE_REDIS_URL")?.Trim() ?? "";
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
    private static void Open(CliPluginContext context, Qodalis.Cli.Abstractions.Connections.CliResolvedConnection connection, Action<CacheRedisOptions> common)
    {
        ConfigurationOptions configuration;
        try
        {
            configuration = CacheRedisConnections.ConfigurationOf(connection);
        }
        catch (InvalidOperationException e)
        {
            context.NeedsConfiguration($"connection ({CliLogSafe.Scrub(e.Message)})");
            return;
        }
        context.Builder.AddCacheRedis(o =>
        {
            common(o);
            o.Configuration = configuration;
        });
    }

    /// <summary>The options of the connection the setting names (empty: the default one), read when the cache first connects (after the connections started).</summary>
    private static ConfigurationOptions Lazy(CliPluginContext context, string named)
    {
        var resolved = context.Connections.ForSetting("connection")
            ?? throw new InvalidOperationException(named.Length > 0
                ? $"cache-redis: there is no connection {named}"
                : "cache-redis: there is no Redis connection (set the setting connection, QCLI_CACHE_REDIS_URL or a default Redis connection)");
        return CacheRedisConnections.ConfigurationOf(resolved);
    }
}
