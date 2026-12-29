using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Health;

namespace Qodalis.Server.Config;

/// <summary>
/// The <c>config</c> health entry while the settings store cannot be reached (contract 40): <see cref="Failing"/> fails it, and every <see cref="Interval"/> the stores that can be pinged
/// (<see cref="IQdConfigStore.CanPing"/>) are pinged until every one answers, which turns the entry ok again, so an idle server recovers too. Stops with the server.
/// </summary>
public sealed class QdConfigStoreHealth(QdConfigRegistry registry, IQdServiceHealth? health, TimeProvider? time = null) : IDisposable
{
    /// <summary>The id of the entry.</summary>
    public const string HealthId = "config";

    /// <summary>How often the stores are pinged while the entry fails.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private ITimer? _timer;
    private bool _stopped;

    /// <summary>The store could not be reached: the entry fails with <paramref name="message"/> (only while the settings are kept in a store) and the pings start.</summary>
    public void Failing(string message)
    {
        if (health == null || !registry.HasDefaultStore) return;
        health.ReportFailure(HealthId, message);
        if (!registry.Stores.Any(s => s.CanPing)) return;
        lock (_lock)
        {
            if (_stopped || _timer != null) return;
            _timer = _time.CreateTimer(_ => _ = PingAsync(), null, Interval, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task PingAsync()
    {
        try
        {
            foreach (var store in registry.Stores.Where(s => s.CanPing)) await store.PingAsync();
            ITimer? done;
            lock (_lock)
            {
                if (_stopped) return;
                done = _timer;
                _timer = null;
            }
            done?.Dispose();
            health!.ReportOk(HealthId);
            return;
        }
        catch (Exception)
        {
            // still down: again in five seconds
        }
        lock (_lock)
        {
            if (!_stopped) _timer?.Change(Interval, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Stops the pings (the server stops).</summary>
    public void Dispose()
    {
        ITimer? timer;
        lock (_lock)
        {
            _stopped = true;
            timer = _timer;
            _timer = null;
        }
        timer?.Dispose();
    }
}
