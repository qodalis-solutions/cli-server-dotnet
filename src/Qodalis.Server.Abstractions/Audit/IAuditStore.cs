namespace Qodalis.Server.Abstractions.Audit;

/// <summary>
/// Where the audit log is kept (audit plugin). The default keeps the latest entries in memory; implement it to keep
/// the log elsewhere and register it with <c>qd.SetAuditStore&lt;T&gt;()</c> (or use the EF Core store,
/// <c>Qodalis.Server.Plugin.Audit.EfCore</c>).
/// </summary>
public interface IAuditStore
{
    /// <summary>Records an entry; an empty <see cref="AuditEntry.Id"/> gets a new id.</summary>
    Task LogAsync(AuditEntry entry);

    /// <summary>Returns entries newest first, filtered by <paramref name="options"/>.</summary>
    Task<List<AuditEntry>> GetEntriesAsync(AuditQueryOptions? options = null);

    /// <summary>
    /// How many entries match the filters (<c>Limit</c> and <c>Offset</c> are ignored). The default reads the log in chunks;
    /// a database store overrides it with a count query.
    /// </summary>
    async Task<int> CountAsync(AuditQueryOptions? options = null)
    {
        var total = 0;
        for (var offset = 0; ; offset += 1000)
        {
            var chunk = await GetEntriesAsync(new AuditQueryOptions
            {
                Event = options?.Event, Username = options?.Username, Actor = options?.Actor, From = options?.From, To = options?.To, Q = options?.Q,
                Limit = 1000, Offset = offset,
            });
            total += chunk.Count;
            if (chunk.Count < 1000) return total;
        }
    }

    /// <summary>
    /// Counts over the whole range <c>[From, To)</c> of <paramref name="options"/> (its <c>Limit</c> and <c>Offset</c> are ignored): the total, the entries
    /// per time bucket (<paramref name="buckets"/> buckets of <paramref name="bucketMs"/> whole milliseconds from <c>From</c>; the last one also takes what is left of the range) and per event.
    /// The default reads the log in chunks; a database store overrides it with queries.
    /// </summary>
    async Task<AuditStatistics> GetStatisticsAsync(AuditQueryOptions options, long bucketMs, int buckets)
    {
        var from = options.From!.Value.ToUnixTimeMilliseconds();
        var counts = new int[buckets];
        var events = new Dictionary<string, int>();
        var actors = new Dictionary<string, int>();
        var perBucket = new Dictionary<string, int>[buckets];
        long? oldest = null, newest = null;
        var total = 0;
        for (var offset = 0; ; offset += 1000)
        {
            var chunk = await GetEntriesAsync(new AuditQueryOptions
            {
                Event = options.Event, Username = options.Username, Actor = options.Actor, From = options.From, To = options.To, Q = options.Q,
                Limit = 1000, Offset = offset,
            });
            foreach (var e in chunk)
            {
                total++;
                events[e.Event] = events.GetValueOrDefault(e.Event) + 1;
                if (!string.IsNullOrEmpty(e.Actor)) actors[e.Actor] = actors.GetValueOrDefault(e.Actor) + 1;
                var index = (int)Math.Min((e.Timestamp - from) / bucketMs, buckets - 1);
                if (e.Timestamp >= from)
                {
                    counts[index]++;
                    var inBucket = perBucket[index] ??= [];
                    inBucket[e.Event] = inBucket.GetValueOrDefault(e.Event) + 1;
                }
                oldest = oldest is { } o && o <= e.Timestamp ? o : e.Timestamp;
                newest = newest is { } n && n >= e.Timestamp ? n : e.Timestamp;
            }
            if (chunk.Count < 1000) break;
        }
        return new AuditStatistics(total, counts, [.. events.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => new AuditEventCount(p.Key, p.Value))],
            [.. actors.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Take(AuditStatistics.MaxActors).Select(p => new AuditActorCount(p.Key, p.Value))], actors.Count,
            [.. perBucket.Select(b => b == null ? [] : b.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => new AuditEventCount(p.Key, p.Value)).ToList())],
            oldest, newest);
    }

    /// <summary>Deletes every entry.</summary>
    Task ClearAsync();

    /// <summary>
    /// Deletes the entries recorded before <paramref name="before"/>; returns how many. Run it on a schedule to keep
    /// the log bounded. The default keeps everything and returns 0.
    /// </summary>
    Task<int> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default) => Task.FromResult(0);
}
