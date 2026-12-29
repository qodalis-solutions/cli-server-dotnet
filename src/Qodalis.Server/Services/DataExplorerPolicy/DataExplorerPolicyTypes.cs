using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services;

/// <summary>What a statement does: reads, or the kind of write. Ordered by severity: a piece that holds several statements is the most severe kind of anything in it.</summary>
public enum DataExplorerStatementKind
{
    /// <summary>The statement only reads.</summary>
    Read,

    /// <summary>The statement inserts rows or documents.</summary>
    Insert,

    /// <summary>The statement updates rows or documents.</summary>
    Update,

    /// <summary>The statement deletes rows or documents.</summary>
    Delete,

    /// <summary>The statement changes the structure (<c>CREATE</c>, <c>ALTER</c>, <c>DROP</c>, <c>SELECT ... INTO</c>).</summary>
    Ddl,

    /// <summary>Any other write, or a statement that cannot be told from one.</summary>
    OtherWrite,
}

/// <summary>Names the statement kinds the way the wire does.</summary>
public static class DataExplorerStatementKindExtensions
{
    /// <summary>The kind as the API names it: <c>read</c>, <c>insert</c>, <c>update</c>, <c>delete</c>, <c>ddl</c> or <c>other-write</c>.</summary>
    public static string ToWireName(this DataExplorerStatementKind kind) => kind switch
    {
        DataExplorerStatementKind.Read => "read",
        DataExplorerStatementKind.Insert => "insert",
        DataExplorerStatementKind.Update => "update",
        DataExplorerStatementKind.Delete => "delete",
        DataExplorerStatementKind.Ddl => "ddl",
        _ => "other-write",
    };
}

/// <summary>What a write is counted by before it runs (the confirmation shows the count).</summary>
/// <param name="Object">The table or collection, without quotes.</param>
/// <param name="CountQuery">A query that counts the rows or documents the write touches, in the source's own language.</param>
public sealed record DataExplorerWriteEstimate(string Object, string CountQuery);

/// <summary>Sliding-window counter of data explorer executes per source and caller (<c>RateLimit</c>).</summary>
public sealed class DataExplorerRateLimiter
{
    /// <summary>Source and caller pairs kept at most before the ones whose window has passed are dropped.</summary>
    public const int MaxTrackedCallers = 10_000;

    private readonly TimeProvider _time;
    private readonly Dictionary<string, Window> _hits = new(StringComparer.Ordinal);

    private sealed class Window(long windowMs)
    {
        public readonly Queue<long> Times = new();
        public long WindowMs = windowMs;
    }

    /// <summary>Creates a limiter.</summary>
    /// <param name="time">The clock (the system clock by default).</param>
    public DataExplorerRateLimiter(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Records an execute; false when the caller is over the source's limit (not recorded then).</summary>
    public bool TryAcquire(DataExplorerProviderOptions options, DataExplorerCaller? caller)
    {
        var limit = options.RateLimit;
        if (limit == null || limit.MaxQueries <= 0 || limit.WindowSeconds <= 0) return true;
        var key = $"{options.Name}\u0000{caller?.UserId ?? caller?.RemoteAddress ?? "anonymous"}";
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var windowMs = limit.WindowSeconds * 1000L;
        lock (_hits)
        {
            if (!_hits.TryGetValue(key, out var window)) _hits[key] = window = new Window(windowMs);
            window.WindowMs = windowMs;
            while (window.Times.Count > 0 && window.Times.Peek() <= now - windowMs) window.Times.Dequeue();
            if (window.Times.Count >= limit.MaxQueries) return false;
            window.Times.Enqueue(now);
            if (_hits.Count > MaxTrackedCallers) Sweep(now);
            return true;
        }
    }

    /// <summary>Drops the callers whose last query is out of the window (remote addresses seen once).</summary>
    private void Sweep(long now)
    {
        var stale = new List<string>();
        foreach (var (key, window) in _hits)
        {
            if (window.Times.Count == 0 || window.Times.Last() <= now - window.WindowMs) stale.Add(key);
        }
        foreach (var key in stale) _hits.Remove(key);
    }
}
