namespace Qodalis.Server.Connections;

/// <summary>A sliding-window limit per actor. A slot is reserved before the work and released when the work turned out not to count; an actor with no slot left has no entry.</summary>
public sealed class QdActorRateLimit(int max, TimeSpan window, Func<long>? now = null)
{
    private readonly Dictionary<string, List<long>> _calls = [];
    private readonly Func<long> _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private readonly object _gate = new();
    private long _last;

    /// <summary>Actors that hold at least one slot of the window.</summary>
    public int Size { get { lock (_gate) return _calls.Count; } }

    /// <summary>Takes a slot: its id, or null when the actor has none left in the window.</summary>
    public long? Reserve(string key)
    {
        lock (_gate)
        {
            var at = _now();
            SweepLocked(at);
            var recent = _calls.TryGetValue(key, out var list) ? list.Where(t => at - t < window.TotalMilliseconds).ToList() : [];
            if (recent.Count >= max)
            {
                _calls[key] = recent;
                return null;
            }
            // Ids grow, so two slots taken in one millisecond stay apart
            var slot = Math.Max(at, _last + 1);
            _last = slot;
            recent.Add(slot);
            _calls[key] = recent;
            return slot;
        }
    }

    /// <summary>Milliseconds until the actor has a slot again (0 when it has one now).</summary>
    public long RetryAfterMs(string key)
    {
        lock (_gate)
        {
            var at = _now();
            var recent = (_calls.TryGetValue(key, out var list) ? list : []).Where(t => at - t < window.TotalMilliseconds).ToList();
            if (recent.Count < max) return 0;
            return Math.Max(0, (long)(recent[0] + window.TotalMilliseconds - at));
        }
    }

    /// <summary>Gives a slot back (the call was refused for its input and did not run anything).</summary>
    public void Release(string key, long slot)
    {
        lock (_gate)
        {
            var left = (_calls.TryGetValue(key, out var list) ? list : []).Where(t => t != slot).ToList();
            if (left.Count > 0) _calls[key] = left;
            else _calls.Remove(key);
        }
    }

    /// <summary>Drops what left the window and the actors that have nothing left.</summary>
    public void Sweep()
    {
        lock (_gate) SweepLocked(_now());
    }

    private void SweepLocked(long at)
    {
        foreach (var key in _calls.Keys.ToList())
        {
            var recent = _calls[key].Where(t => at - t < window.TotalMilliseconds).ToList();
            if (recent.Count > 0) _calls[key] = recent;
            else _calls.Remove(key);
        }
    }
}
