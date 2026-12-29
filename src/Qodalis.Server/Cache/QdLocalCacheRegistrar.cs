using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Cache;

namespace Qodalis.Server.Cache;

/// <summary>
/// Registers the caches a plugin keeps in its own process on the Cache tab when the server starts and drops them when it stops (contract 35.4). The plugin passes the
/// registrations (stats functions and clear actions); the code that keeps the values never calls the cache itself.
/// </summary>
public sealed class QdLocalCacheRegistrar(IQdCache? cache, IEnumerable<QdLocalCacheRegistration> registrations) : IHostedService, IDisposable
{
    private readonly List<IDisposable> _handles = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (cache == null) return Task.CompletedTask;
        lock (_handles)
            foreach (var registration in registrations)
                _handles.Add(cache.RegisterLocal(registration));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (_handles)
        {
            foreach (var handle in _handles) handle.Dispose();
            _handles.Clear();
        }
    }
}
