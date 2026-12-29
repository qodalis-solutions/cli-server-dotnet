using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Extensions;
using StackExchange.Redis;

namespace Qodalis.Cli.Plugin.Cache.Redis;

/// <summary>Options of <see cref="CacheRedisExtensions.AddCacheRedis"/>.</summary>
public sealed class CacheRedisOptions
{
    /// <summary>The Redis URL; default the environment variable <c>QCLI_CACHE_REDIS_URL</c>, else the app's <see cref="IConnectionMultiplexer"/> from the container. Not used when <see cref="Configuration"/> or <see cref="ConfigurationFactory"/> is set.</summary>
    public string? Url { get; set; }

    /// <summary>The options to connect with (what <see cref="CacheRedisConnections.ConfigurationOf"/> makes of a connection); wins over <see cref="Url"/> and the environment variable.</summary>
    public ConfigurationOptions? Configuration { get; set; }

    /// <summary>Builds the options when the cache first connects: for a connection that cannot be read while the server registers its plugins (a shared settings store).</summary>
    public Func<ConfigurationOptions>? ConfigurationFactory { get; set; }

    /// <summary>Prepended to every key; default <c>qcli:cache:&lt;id&gt;:</c> (the deployment id is <c>default</c> without the option).</summary>
    public string? KeyPrefix { get; set; }

    /// <summary><c>hybrid</c> (default: Redis with a memory in front) or <c>redis</c>. <c>QCLI_CACHE_BACKEND</c> overrides it.</summary>
    public string Mode { get; set; } = "hybrid";
}

/// <summary>Keeps the server's cache in Redis.</summary>
public static class CacheRedisExtensions
{
    /// <summary>
    /// The server's cache in Redis: every copy shares the entries, the tags and the single-flight lock. Mode <c>hybrid</c> (default) adds a small memory in front that the other copies empty
    /// through the event <c>cache:invalidated</c> (use a shared event transport with several copies); mode <c>redis</c> reads Redis on every call.
    /// </summary>
    public static CliBuilder AddCacheRedis(this CliBuilder builder, Action<CacheRedisOptions>? configure = null)
    {
        var options = new CacheRedisOptions();
        configure?.Invoke(options);
        var configured = options.Configuration != null || options.ConfigurationFactory != null;
        var url = configured ? null : !string.IsNullOrWhiteSpace(options.Url) ? options.Url : Environment.GetEnvironmentVariable("QCLI_CACHE_REDIS_URL")?.Trim();
        var wanted = builder.ServerOptions.Cache.ResolveBackend();
        var mode = wanted is "redis" or "hybrid" ? wanted : string.Equals(options.Mode, "redis", StringComparison.OrdinalIgnoreCase) ? "redis" : "hybrid";
        var prefix = KeyPrefix(options.KeyPrefix, builder.ServerOptions.ResolveDeploymentId());
        builder.Services.AddCliCacheStore(sp =>
        {
            var redis = new RedisCacheStore(new RedisCacheStoreOptions
            {
                Url = string.IsNullOrWhiteSpace(url) ? null : url,
                Configuration = options.Configuration,
                ConfigurationFactory = options.ConfigurationFactory,
                Connection = string.IsNullOrWhiteSpace(url) && !configured ? sp.GetService<IConnectionMultiplexer>() : null,
                KeyPrefix = prefix,
                Time = sp.GetService<TimeProvider>(),
            });
            return mode == "redis"
                ? redis
                : new HybridCacheStore(redis, new MemoryCacheStore(new MemoryCacheStoreOptions { MaxEntries = HybridCacheStore.FrontEntries, Time = sp.GetService<TimeProvider>() ?? TimeProvider.System }), sp.GetService<TimeProvider>());
        });
        return builder.AddInstalledPlugin(typeof(RedisCacheStore).Assembly);
    }

    /// <summary>The key prefix: the setting when given, else <c>qcli:cache:&lt;id&gt;:</c>; the deployment id is <c>default</c> without the option (contract 25).</summary>
    public static string KeyPrefix(string? setting, string? deploymentId)
    {
        if (!string.IsNullOrWhiteSpace(setting) && setting != RedisCacheStore.DefaultKeyPrefix) return setting;
        return $"{RedisCacheStore.DefaultKeyPrefix}{(string.IsNullOrEmpty(deploymentId) ? "default" : deploymentId)}:";
    }
}
