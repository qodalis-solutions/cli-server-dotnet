using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Security;
using Qodalis.Server.Services;

namespace Qodalis.Server.Cache;

/// <summary>Registers a cache store (a store plugin calls it while it mounts).</summary>
public static class QdCacheStoreExtensions
{
    /// <summary>
    /// Sets <typeparamref name="T"/> as the cache store of the server. Two plugins setting one is an error that names both (found when the cache is created);
    /// <c>QD_CACHE_BACKEND=memory</c> ignores it.
    /// </summary>
    public static IServiceCollection AddQdCacheStore<T>(this IServiceCollection services) where T : class, IQdCacheStore
    {
        services.AddSingleton<IQdCacheStore, T>();
        return services;
    }

    /// <summary>Sets an already built store.</summary>
    public static IServiceCollection AddQdCacheStore(this IServiceCollection services, IQdCacheStore store)
    {
        services.AddSingleton(store);
        return services;
    }

    /// <summary>Sets a store made when the server's services are built.</summary>
    public static IServiceCollection AddQdCacheStore(this IServiceCollection services, Func<IServiceProvider, IQdCacheStore> factory)
    {
        services.AddSingleton(factory);
        return services;
    }
}

internal static class QdCacheStores
{
    /// <summary>The store of the cache: a mounted plugin's, or memory (<c>memory</c> ignores plugins; <c>redis</c> and <c>hybrid</c> need the plugin).</summary>
    public static IQdCacheStore Resolve(IEnumerable<IQdCacheStore> mounted, QdCacheSettings settings, TimeProvider? time = null)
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

    private static MemoryCacheStore NewMemory(QdCacheSettings settings, TimeProvider? time) =>
        new(new MemoryCacheStoreOptions { MaxEntries = settings.ResolveMaxEntries(), MaxBytes = settings.ResolveMaxBytes(), Time = time ?? TimeProvider.System });
}

/// <summary>Starts the cache's store when the server starts (after the event bus) and stops it with the server.</summary>
internal sealed class QdCacheStartup(QdCache cache, QdEventBus bus, QdServerInstance instance) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => cache.StartAsync(instance.InstanceId, bus, cancellationToken, () => bus.TransportName != "memory");

    public Task StopAsync(CancellationToken cancellationToken) => cache.StopAsync(cancellationToken);
}
