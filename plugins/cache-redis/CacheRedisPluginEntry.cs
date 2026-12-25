using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.Cache.Redis.CacheRedisPluginEntry), Id = "cache-redis")]

namespace Qodalis.Cli.Plugin.Cache.Redis;

/// <summary>
/// The cache-redis plugin from the Console (or <c>cli.AddPlugin&lt;CacheRedisPluginEntry&gt;(new { url = "redis://cache:6379/0" })</c>): the server's cache is kept in Redis, so every copy of the
/// server sees the same entries (mode <c>redis</c>), or in Redis with a small memory in front that the other copies empty through the event <c>cache:invalidated</c> (mode <c>hybrid</c>, the default).
/// Without a url the plugin is <c>needs-configuration</c> and the cache stays in memory. <c>QCLI_CACHE_BACKEND=redis|hybrid</c> makes the server fail the start without the plugin and sets the mode.
/// </summary>
public sealed class CacheRedisPluginEntry : ICliPluginEntry
{
    public static IReadOnlyList<CliConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "url", Label = "Redis URL", Type = CliConfigEntryTypes.Secret, Required = true, RequiresRestart = true,
            Description = "redis://[:password@]host:6379/0 (rediss:// for TLS); kept as a secret, never returned. Default: the environment variable QCLI_CACHE_REDIS_URL",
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
        var url = settings.Text("url") is { Length: > 0 } u ? u : Environment.GetEnvironmentVariable("QCLI_CACHE_REDIS_URL")?.Trim() ?? "";
        if (url.Length == 0)
        {
            context.NeedsConfiguration(["url"]);
            return;
        }
        var prefix = settings.Text("keyPrefix");
        var mode = settings.Text("mode");
        context.Builder.AddCacheRedis(o =>
        {
            o.Url = url;
            if (prefix.Length > 0) o.KeyPrefix = prefix;
            if (mode.Length > 0) o.Mode = mode;
        });
    }
}
