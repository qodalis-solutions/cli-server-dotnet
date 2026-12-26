using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Events;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Cache;

/// <summary>Registers a cache store (a store plugin calls it while it mounts).</summary>
public static class CliCacheStoreExtensions
{
    /// <summary>
    /// Sets <typeparamref name="T"/> as the cache store of the server. Two plugins setting one is an error that names both (found when the cache is created);
    /// <c>QCLI_CACHE_BACKEND=memory</c> ignores it.
    /// </summary>
    public static IServiceCollection AddCliCacheStore<T>(this IServiceCollection services) where T : class, ICliCacheStore
    {
        services.AddSingleton<ICliCacheStore, T>();
        return services;
    }

    /// <summary>Sets an already built store.</summary>
    public static IServiceCollection AddCliCacheStore(this IServiceCollection services, ICliCacheStore store)
    {
        services.AddSingleton(store);
        return services;
    }

    /// <summary>Sets a store made when the server's services are built.</summary>
    public static IServiceCollection AddCliCacheStore(this IServiceCollection services, Func<IServiceProvider, ICliCacheStore> factory)
    {
        services.AddSingleton(factory);
        return services;
    }
}

internal static class CliCacheStores
{
    /// <summary>The store of the cache: a mounted plugin's, or memory (<c>memory</c> ignores plugins; <c>redis</c> and <c>hybrid</c> need the plugin).</summary>
    public static ICliCacheStore Resolve(IEnumerable<ICliCacheStore> mounted, CliCacheSettings settings, TimeProvider? time = null)
    {
        var plugins = mounted.ToList();
        var wanted = settings.ResolveBackend();
        if (wanted == "memory") return NewMemory(settings, time);
        if (plugins.Count > 1) throw new InvalidOperationException($"two plugins set a cache store: {string.Join(" and ", plugins.Select(p => $"{p.GetType().Name} ({p.Name})"))}");
        if (wanted.Length > 0)
        {
            var found = plugins.FirstOrDefault(p => string.Equals(p.Name, wanted, StringComparison.OrdinalIgnoreCase));
            return found ?? throw new InvalidOperationException($"the cache backend {wanted} is configured but its plugin is not mounted");
        }
        return plugins.FirstOrDefault() ?? NewMemory(settings, time);
    }

    private static MemoryCacheStore NewMemory(CliCacheSettings settings, TimeProvider? time) =>
        new(new MemoryCacheStoreOptions { MaxEntries = settings.ResolveMaxEntries(), MaxBytes = settings.ResolveMaxBytes(), Time = time ?? TimeProvider.System });
}

/// <summary>Starts the cache's store when the server starts (after the event bus) and stops it with the server.</summary>
internal sealed class CliCacheStartup(CliCache cache, CliEventBus bus, CliServerInstance instance) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => cache.StartAsync(instance.InstanceId, bus, cancellationToken, () => bus.TransportName != "memory");

    public Task StopAsync(CancellationToken cancellationToken) => cache.StopAsync(cancellationToken);
}
