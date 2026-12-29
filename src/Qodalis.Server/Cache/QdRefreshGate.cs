using System.Collections.Concurrent;

namespace Qodalis.Server.Cache;

/// <summary>Lets a <c>refresh=1</c> through at most once per interval (default 10 seconds) for each key, so a client cannot make every request read the source again.</summary>
public sealed class QdRefreshGate(TimeProvider? time = null, TimeSpan? interval = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _last = new();

    public bool Allow(string key)
    {
        var now = _time.GetUtcNow();
        if (_last.Count > 1000) foreach (var (k, at) in _last) if (now - at >= _interval) _last.TryRemove(k, out _);
        var allowed = false;
        _last.AddOrUpdate(key, _ => { allowed = true; return now; }, (_, at) =>
        {
            if (now - at < _interval) return at;
            allowed = true;
            return now;
        });
        return allowed;
    }
}
