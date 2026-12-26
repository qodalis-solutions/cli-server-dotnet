using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Events;

/// <summary>Delayed events in memory (contract 28.1): lost with the process, at most 10,000 and 16 MB of data; for the memory transport only.</summary>
public sealed class MemoryScheduledEventStore(TimeProvider? time = null) : ICliScheduledEventStore
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);
    private long _bytes;

    public bool Durable => false;

    public int Limit => CliScheduledEvents.MaxMemory;

    /// <summary>One step under the lock (no await between the checks and the insert), so concurrent callers cannot pass a cap together.</summary>
    public Task<CliScheduledAddResult> AddAsync(CliScheduledEvent e, CliScheduledLimits limits, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_rows.ContainsKey(e.Id)) return Task.FromResult(CliScheduledAddResult.Exists);
            var size = e.Data.ToJsonString().Length;
            if (_rows.Count >= limits.MaxRows || (limits.MaxBytes is { } max && _bytes + size > max)) return Task.FromResult(CliScheduledAddResult.Full);
            if (!string.IsNullOrEmpty(e.RequestedBy) && _rows.Values.Count(r => r.Event.RequestedBy == e.RequestedBy) >= limits.MaxOwnerRows)
                return Task.FromResult(CliScheduledAddResult.OwnerFull);
            _rows[e.Id] = new Row(e, size);
            _bytes += size;
            return Task.FromResult(CliScheduledAddResult.Added);
        }
    }

    private void Drop(string id)
    {
        if (!_rows.Remove(id, out var row)) return;
        _bytes -= row.Bytes;
    }

    public Task<int> CountAsync(CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(_rows.Count);
    }

    public Task<CliScheduledEvent?> GetAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(_rows.TryGetValue(id, out var row) ? row.Event : null);
    }

    public Task<IReadOnlyDictionary<string, int>> CountsByTypeAsync(CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult<IReadOnlyDictionary<string, int>>(_rows.Values.GroupBy(r => r.Event.Type).ToDictionary(g => g.Key, g => g.Count()));
    }

    public Task<(IReadOnlyList<CliScheduledEvent> Items, int Total)> ListAsync(string? pattern, int skip, int take, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var all = _rows.Values.Select(r => r.Event)
                .Where(e => string.IsNullOrEmpty(pattern) || CliEventPattern.Matches(e.Type, pattern))
                .OrderBy(e => e.NotBefore, StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
            return Task.FromResult(((IReadOnlyList<CliScheduledEvent>)[.. all.Skip(skip).Take(take)], all.Count));
        }
    }

    public Task<bool> CancelAsync(string id, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_rows.TryGetValue(id, out var row) || (row.Token != null && row.LeaseUntil > _time.GetUtcNow())) return Task.FromResult(false);
            Drop(id);
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<CliScheduledClaim>> ClaimDueAsync(DateTimeOffset now, int limit, TimeSpan claim, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var nowIso = CliScheduledEvents.Iso(now);
            var due = _rows.Values
                .Where(r => string.CompareOrdinal(r.Event.NotBefore, nowIso) <= 0 && !(r.Token != null && r.LeaseUntil > now))
                .OrderBy(r => r.Event.NotBefore, StringComparer.Ordinal).Take(limit).ToList();
            var claims = new List<CliScheduledClaim>();
            foreach (var row in due)
            {
                row.Token = Guid.NewGuid().ToString();
                row.LeaseUntil = now + claim;
                claims.Add(new CliScheduledClaim(row.Event, row.Token));
            }
            return Task.FromResult<IReadOnlyList<CliScheduledClaim>>(claims);
        }
    }

    public Task CompleteAsync(CliScheduledClaim claim, CancellationToken ct = default)
    {
        lock (_lock)
            if (_rows.TryGetValue(claim.Event.Id, out var row) && row.Token == claim.Token) Drop(claim.Event.Id);
        return Task.CompletedTask;
    }

    public Task UnclaimAsync(CliScheduledClaim claim, CancellationToken ct = default)
    {
        lock (_lock)
            if (_rows.TryGetValue(claim.Event.Id, out var row) && row.Token == claim.Token)
            {
                row.Token = null;
                row.LeaseUntil = null;
            }
        return Task.CompletedTask;
    }

    private sealed class Row(CliScheduledEvent e, int bytes)
    {
        public CliScheduledEvent Event { get; } = e;
        public int Bytes { get; } = bytes;
        public string? Token { get; set; }
        public DateTimeOffset? LeaseUntil { get; set; }
    }
}
