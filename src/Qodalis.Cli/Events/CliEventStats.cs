using System.Collections.Concurrent;
using System.Text.Json.Serialization;

namespace Qodalis.Cli.Events;

/// <summary>
/// One point of a history: <c>T</c> in whole epoch seconds; <c>Published</c>, <c>Delivered</c> and <c>Failed</c> are the counts of the interval that ends at <c>T</c>, the rest
/// are gauges (contract 27.1).
/// </summary>
public readonly record struct CliStatsPoint(long T, long Published, long Delivered, long Failed, long Pending, long InFlight, long Dead);

/// <summary>A point as the API writes it.</summary>
public sealed record CliStatsPointJson(
    [property: JsonPropertyName("t")] long T,
    [property: JsonPropertyName("published")] long Published,
    [property: JsonPropertyName("delivered")] long Delivered,
    [property: JsonPropertyName("failed")] long Failed,
    [property: JsonPropertyName("pending")] long Pending,
    [property: JsonPropertyName("inFlight")] long InFlight,
    [property: JsonPropertyName("dead")] long Dead)
{
    public static CliStatsPointJson Of(CliStatsPoint p) => new(p.T, p.Published, p.Delivered, p.Failed, p.Pending, p.InFlight, p.Dead);
}

/// <summary>A wrong <c>from</c>, <c>to</c> or <c>step</c> of a history query: the API answers 400 with the field.</summary>
public sealed class CliStatsInputException(string message, string field) : Exception(message)
{
    public string Field { get; } = field;
}

/// <summary>A type's row of <c>GET /events/stats</c>.</summary>
public sealed record CliTypeStatsRow
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("published")] public long Published { get; init; }
    [JsonPropertyName("delivered")] public long Delivered { get; init; }
    [JsonPropertyName("rate")] public double Rate { get; init; }
    [JsonPropertyName("lastPublishedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LastPublishedAt { get; init; }

    /// <summary>The type's declared audience is <c>internal</c> (heartbeats, forwarded logs, ...): traffic of the server itself. Written only when true.</summary>
    [JsonPropertyName("internal"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Internal { get; init; }

    /// <summary>Delayed events of this type waiting for their time (contract 28.1); set by the API.</summary>
    [JsonPropertyName("scheduled"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Scheduled { get; init; }
}

/// <summary>A subscriber's row of <c>GET /events/stats</c>.</summary>
public sealed record CliSubscriberStatsRow
{
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    [JsonPropertyName("source")] public required string Source { get; init; }
    [JsonPropertyName("group"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Group { get; init; }
    [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Id { get; init; }
    [JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Title { get; init; }
    [JsonPropertyName("delivered")] public long Delivered { get; init; }
    [JsonPropertyName("failed")] public long Failed { get; init; }
    [JsonPropertyName("retried")] public long Retried { get; init; }
    [JsonPropertyName("deadLettered")] public long DeadLettered { get; init; }
    [JsonPropertyName("pending")] public long Pending { get; init; }
    [JsonPropertyName("inFlight")] public long InFlight { get; init; }
    [JsonPropertyName("dead")] public long Dead { get; init; }
    [JsonPropertyName("rate")] public double Rate { get; init; }
    [JsonPropertyName("lastDeliveredAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LastDeliveredAt { get; init; }
    [JsonPropertyName("lastFailedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LastFailedAt { get; init; }
    [JsonPropertyName("lastError"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LastError { get; init; }
}

/// <summary>A group's gauges from the transport.</summary>
public readonly record struct CliGroupGauges(long Pending, long InFlight, long Dead);

/// <summary>What <see cref="CliEventStats.Sample"/> reads from outside the counters: the time and the gauges per subscriber key that is a group.</summary>
public sealed record CliStatsSampleInput(long NowMs, IReadOnlyDictionary<string, CliGroupGauges> Gauges);

/// <summary>Who a subscriber counter stands for.</summary>
public sealed record CliSubscriberMeta(string Kind, string Source, string? Pattern = null, string? Group = null, string? Id = null);

/// <summary>
/// The pure parts of the event numbers (contract 27): folding, rates, ordering, the busiest rule and the history window. They take plain values and no clock, so
/// <c>2026-12-26-event-stats-vectors.json</c> drives them for every port.
/// </summary>
public static class CliEventStatsMath
{
    /// <summary>Seconds between two samples.</summary>
    public const int IntervalSeconds = 10;

    /// <summary>Points at full resolution are kept for this long (seconds); older ones are folded into buckets.</summary>
    public const int FullResolutionSeconds = 3600;

    public const int BucketSeconds = 300;
    public const int HistorySeconds = 24 * 3600;
    public const int MaxCountedTypes = 2000;
    public const int MaxCountedSubscribers = 2000;

    /// <summary>The types that are not declared (anyone with <c>events:publish</c> can invent them) share this many counters; the rest are counted together (contract 30).</summary>
    public const int MaxUndeclaredTypes = 200;

    /// <summary>The name of the shared counter of the undeclared types past <see cref="MaxUndeclaredTypes"/>.</summary>
    public const string OtherUndeclaredType = "(other undeclared)";

    /// <summary>Per interval, this many of the busiest types and subscriber keys get a point in their own series.</summary>
    public const int BusiestPerInterval = 50;

    /// <summary>Series kept per kind (types, subscribers); the one that had no point for the longest leaves.</summary>
    public const int MaxSeries = 200;

    public const int MaxErrorChars = 300;

    /// <summary>Intervals the rates look at: the last minute.</summary>
    public const int RateIntervals = 6;

    /// <summary>Folds the points of one bucket into one at <paramref name="start"/>: counts add up, gauges are the newest point's.</summary>
    public static CliStatsPoint Fold(long start, IReadOnlyList<CliStatsPoint> points)
    {
        long published = 0, delivered = 0, failed = 0;
        var newest = points[0];
        foreach (var p in points)
        {
            published += p.Published;
            delivered += p.Delivered;
            failed += p.Failed;
            if (p.T >= newest.T) newest = p;
        }
        return new CliStatsPoint(start, published, delivered, failed, newest.Pending, newest.InFlight, newest.Dead);
    }

    /// <summary>The per-second rate over the last minute from the latest per-interval counts (oldest first); fewer intervals than a minute divide by the time they cover. Three decimals.</summary>
    public static double RateOf(IReadOnlyList<long> deltas, int intervalSeconds = IntervalSeconds)
    {
        var count = Math.Min(deltas.Count, RateIntervals);
        if (count == 0) return 0;
        long sum = 0;
        for (var i = deltas.Count - count; i < deltas.Count; i++) sum += deltas[i];
        return Math.Floor((double)sum / (count * intervalSeconds) * 1000 + 0.5) / 1000;
    }

    /// <summary>The window and step of a history query (<c>from</c>, <c>to</c>, <c>step</c>, whole epoch seconds): the default is the last hour at 10 seconds; a window that starts earlier is 300.</summary>
    public static (long From, long To, int Step) HistoryWindow(string? from, string? to, string? step, long now)
    {
        var toValue = Whole(to, "to") ?? now;
        var fromGiven = Whole(from, "from");
        var fromValue = Math.Max(fromGiven ?? toValue - FullResolutionSeconds, now - HistorySeconds);
        if (fromValue >= toValue) throw new CliStatsInputException("from must be before to", "from");
        var explicitStep = Whole(step, "step");
        if (explicitStep is < IntervalSeconds or > 86400) throw new CliStatsInputException("step must be a whole number of seconds from 10 to 86400", "step");
        var stepValue = explicitStep ?? (fromValue >= now - FullResolutionSeconds ? IntervalSeconds : BucketSeconds);
        return (fromValue, toValue, (int)stepValue);
    }

    private static long? Whole(string? value, string name)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (value[0] == '+' || !long.TryParse(value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var n))
            throw new CliStatsInputException($"{name} must be a whole number of seconds", name);
        return n;
    }

    /// <summary>Busiest first: the rate over the last minute, then everything published, then the type's name.</summary>
    public static List<CliTypeStatsRow> OrderTypes(IEnumerable<CliTypeStatsRow> rows, bool includeInternal = true) =>
        [.. rows.Where(r => includeInternal || r.Internal != true).OrderByDescending(r => r.Rate).ThenByDescending(r => r.Published).ThenBy(r => r.Type, StringComparer.Ordinal)];

    /// <summary>The ones with failures, dead letters or a backlog first, then the busiest (rate, then everything delivered), then the key.</summary>
    public static List<CliSubscriberStatsRow> OrderSubscribers(IEnumerable<CliSubscriberStatsRow> rows) =>
        [.. rows.OrderByDescending(r => r.Failed > 0 || r.Dead > 0 || r.Pending > 0 ? 1 : 0).ThenByDescending(r => r.Rate).ThenByDescending(r => r.Delivered).ThenBy(r => r.Key, StringComparer.Ordinal)];

    /// <summary>The busiest keys of one interval: activity first, then backlog, then the name; only those with something to show; the first <paramref name="n"/>.</summary>
    public static List<T> Busiest<T>(IEnumerable<T> candidates, Func<T, string> name, Func<T, long> activity, Func<T, long> backlog, int n = BusiestPerInterval) =>
        [.. candidates.Where(c => activity(c) > 0 || backlog(c) > 0)
            .OrderByDescending(activity).ThenByDescending(backlog).ThenBy(name, StringComparer.Ordinal).Take(n)];

    /// <summary>
    /// The busiest keys of one interval across tiers: the first tier takes what it can (its own busiest order, at most <paramref name="n"/>), the next only what is left.
    /// Types use declared public, then declared internal, then undeclared (contract 27 and 30).
    /// </summary>
    public static List<T> BusiestTiered<T>(IEnumerable<IEnumerable<T>> tiers, Func<T, string> name, Func<T, long> activity, Func<T, long> backlog, int n = BusiestPerInterval)
    {
        var output = new List<T>();
        foreach (var tier in tiers) output.AddRange(Busiest(tier, name, activity, backlog, Math.Max(0, n - output.Count)));
        return output;
    }
}

/// <summary>The points of one series: full resolution for the last hour, 5-minute buckets up to 24 hours. Not thread-safe (the stats object holds its lock).</summary>
public sealed class CliStatsSeries
{
    private sealed record Stored(CliStatsPoint P, bool Raw);

    private List<Stored> _points = [];

    /// <summary>The newest point's <c>T</c> at the time it was added.</summary>
    public long LastT { get; private set; }

    public int Length => _points.Count;

    public void Add(CliStatsPoint p)
    {
        _points.Add(new Stored(p, true));
        LastT = p.T;
    }

    /// <summary>Folds the whole buckets that ended more than an hour before <paramref name="now"/>, once, and drops what is older than 24 hours.</summary>
    public void Compact(long now)
    {
        var limit = now - CliEventStatsMath.FullResolutionSeconds;
        var oldest = now - CliEventStatsMath.HistorySeconds;
        var output = new List<Stored>(_points.Count);
        var group = new List<CliStatsPoint>();
        long groupStart = 0;
        void Flush()
        {
            if (group.Count > 0) output.Add(new Stored(CliEventStatsMath.Fold(groupStart, group), false));
            group = [];
        }
        foreach (var stored in _points)
        {
            if (stored.P.T < oldest) continue;
            var start = (long)Math.Floor((double)stored.P.T / CliEventStatsMath.BucketSeconds) * CliEventStatsMath.BucketSeconds;
            if (stored.Raw && start + CliEventStatsMath.BucketSeconds <= limit)
            {
                if (group.Count > 0 && start != groupStart) Flush();
                groupStart = start;
                group.Add(stored.P);
            }
            else
            {
                Flush();
                output.Add(stored);
            }
        }
        Flush();
        _points = output;
    }

    /// <summary>The points from <paramref name="from"/> to <paramref name="to"/> (inclusive) folded into buckets of <paramref name="step"/> seconds.</summary>
    public List<CliStatsPoint> Range(long from, long to, int step)
    {
        var buckets = new SortedDictionary<long, List<CliStatsPoint>>();
        foreach (var stored in _points)
        {
            var p = stored.P;
            if (p.T < from || p.T > to) continue;
            var start = (long)Math.Floor((double)p.T / step) * step;
            if (!buckets.TryGetValue(start, out var list)) buckets[start] = list = [];
            list.Add(p);
        }
        return [.. buckets.Select(b => CliEventStatsMath.Fold(b.Key, b.Value))];
    }
}

/// <summary>A counter of one event type. Fields are changed with <see cref="Interlocked"/>.</summary>
public sealed class CliTypeCounter(string type)
{
    public readonly string Type = type;
    public long Published;
    public long Delivered;
    public long LastPublishedAt;
    internal long Used;
    // The sampler's: counts at the previous sample and the latest intervals
    internal long SampledPublished, SampledDelivered;
    internal long[] Ring = [];
}

/// <summary>A counter of one subscriber key. Fields are changed with <see cref="Interlocked"/>.</summary>
public sealed class CliSubscriberCounter(string key, CliSubscriberMeta meta)
{
    public readonly string Key = key;
    public readonly CliSubscriberMeta Meta = meta;
    public long Delivered;
    public long Failed;
    public long Retried;
    public long DeadLettered;
    public long LastDeliveredAt;
    public long LastFailedAt;
    public string? LastError;
    internal long Used;
    internal long SampledDelivered, SampledFailed;
    internal long[] Ring = [];
}

/// <summary>
/// The numbers the bus keeps (contract 27.1): counters per event type and per subscriber key, totals and a sampler's history. Counting is a dictionary lookup and
/// integer increments (no lock, nothing allocated per event once a key is known); the least recently used keys leave past 2,000 of each kind.
/// </summary>
public sealed class CliEventStats
{
    private readonly ConcurrentDictionary<string, CliTypeCounter> _types = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CliSubscriberCounter> _subs = new(StringComparer.Ordinal);
    private readonly object _evict = new();
    private readonly ConcurrentDictionary<string, CliTypeCounter> _undeclared = new(StringComparer.Ordinal);
    private readonly object _undeclaredLock = new();
    private CliTypeCounter? _otherUndeclared;
    private readonly object _series = new();
    private long _tick;
    private long _published, _delivered, _failed;
    private long _sampledPublished, _sampledDelivered, _sampledFailed;
    private long[] _ringPublished = [], _ringDelivered = [], _ringFailed = [];
    private readonly CliStatsSeries _total = new();
    private readonly Dictionary<string, CliStatsSeries> _typeSeries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CliStatsSeries> _subSeries = new(StringComparer.Ordinal);
    private long _socketsSent, _socketsDropped;

    /// <summary>When the counting began (epoch milliseconds).</summary>
    public long SinceMs { get; }

    public CliEventStats(long sinceMs) => SinceMs = sinceMs;

    /// <summary>Says whether a type is declared (in the catalog); without it every type counts as declared. Declared types are bounded by the catalog, a publisher's invented ones are not.</summary>
    public Func<string, bool>? Declared { get; set; }

    /// <summary>Says whether a type is declared with the audience <c>internal</c>; without it no type is internal.</summary>
    public Func<string, bool>? Internal { get; set; }

    /// <summary>Whether a type is declared with the audience <c>internal</c>.</summary>
    public bool IsInternal(string type) => Internal?.Invoke(type) == true;

    public long SocketsSent => Interlocked.Read(ref _socketsSent);
    public long SocketsDropped => Interlocked.Read(ref _socketsDropped);

    /// <summary>A frame of an event was queued for a socket.</summary>
    public void SocketSent() => Interlocked.Increment(ref _socketsSent);

    /// <summary>An event was dropped for a socket whose queue was full.</summary>
    public void SocketDropped() => Interlocked.Increment(ref _socketsDropped);

    // ---- counting (the hot paths) ----------------------------------------------------------------------------------

    /// <summary>An event passed validation and was published on this copy.</summary>
    public void Publish(string type, long nowMs)
    {
        Interlocked.Increment(ref _published);
        var c = TypeOf(type);
        Interlocked.Increment(ref c.Published);
        Volatile.Write(ref c.LastPublishedAt, nowMs);
    }

    /// <summary>An event of <paramref name="type"/> was handed to a subscriber of this copy (a handler or a group).</summary>
    public void TypeDelivered(string type)
    {
        Interlocked.Increment(ref _delivered);
        // A type published on another copy is counted here too
        Interlocked.Increment(ref TypeOf(type).Delivered);
    }

    private CliTypeCounter TypeOf(string type)
    {
        // Undeclared types live in a small set of their own, then one shared bucket, so they never evict a declared type (contract 30)
        if (Declared is { } declared && !declared(type))
        {
            if (_undeclared.TryGetValue(type, out var known)) return known;
            lock (_undeclaredLock)
            {
                if (_undeclared.TryGetValue(type, out known)) return known;
                if (_undeclared.Count < MaxUndeclared) return _undeclared[type] = new CliTypeCounter(type);
                return _otherUndeclared ??= new CliTypeCounter(CliEventStatsMath.OtherUndeclaredType);
            }
        }
        if (_types.TryGetValue(type, out var c))
        {
            Volatile.Write(ref c.Used, Interlocked.Increment(ref _tick));
            return c;
        }
        c = _types.GetOrAdd(type, static t => new CliTypeCounter(t));
        Volatile.Write(ref c.Used, Interlocked.Increment(ref _tick));
        if (_types.Count > CliEventStatsMath.MaxCountedTypes) Evict(_types, static x => x.Used, CliEventStatsMath.MaxCountedTypes);
        return c;
    }

    /// <summary>The counter of a subscriber key (made from <paramref name="meta"/> the first time).</summary>
    public CliSubscriberCounter Subscriber(string key, CliSubscriberMeta meta)
    {
        if (_subs.TryGetValue(key, out var c))
        {
            Volatile.Write(ref c.Used, Interlocked.Increment(ref _tick));
            return c;
        }
        c = _subs.GetOrAdd(key, static (k, m) => new CliSubscriberCounter(k, m), meta);
        Volatile.Write(ref c.Used, Interlocked.Increment(ref _tick));
        if (_subs.Count > CliEventStatsMath.MaxCountedSubscribers) Evict(_subs, static x => x.Used, CliEventStatsMath.MaxCountedSubscribers);
        return c;
    }

    /// <summary>Past the limit the oldest tenth leaves at once, so a flood of one-off keys costs one scan per 10% of the limit.</summary>
    private void Evict<T>(ConcurrentDictionary<string, T> map, Func<T, long> used, int limit)
    {
        lock (_evict)
        {
            if (map.Count <= limit) return;
            var drop = map.Count - limit + (int)Math.Ceiling(limit / 10.0);
            foreach (var key in map.OrderBy(p => used(p.Value)).Take(drop).Select(p => p.Key).ToList()) map.TryRemove(key, out _);
        }
    }

    public void DeliveredTo(CliSubscriberCounter counter, long nowMs)
    {
        Interlocked.Increment(ref counter.Delivered);
        Volatile.Write(ref counter.LastDeliveredAt, nowMs);
    }

    public void FailedFor(CliSubscriberCounter counter, long nowMs, string? error = null)
    {
        Interlocked.Increment(ref counter.Failed);
        Volatile.Write(ref counter.LastFailedAt, nowMs);
        Interlocked.Increment(ref _failed);
        if (error != null) Volatile.Write(ref counter.LastError, error.Length > CliEventStatsMath.MaxErrorChars ? error[..CliEventStatsMath.MaxErrorChars] : error);
    }

    public void RetriedFor(CliSubscriberCounter counter) => Interlocked.Increment(ref counter.Retried);

    public void DeadFor(CliSubscriberCounter counter) => Interlocked.Increment(ref counter.DeadLettered);

    // ---- reading ---------------------------------------------------------------------------------------------------

    private static int MaxUndeclared => CliEventStatsMath.MaxUndeclaredTypes;

    public int TypeCount => _types.Count + _undeclared.Count + (_otherUndeclared != null ? 1 : 0);
    public int SubscriberCount => _subs.Count;
    public CliTypeCounter? TypeCounter(string type) =>
        type == CliEventStatsMath.OtherUndeclaredType && _otherUndeclared != null ? _otherUndeclared : _types.GetValueOrDefault(type) ?? _undeclared.GetValueOrDefault(type);
    public CliSubscriberCounter? SubscriberCounter(string key) => _subs.GetValueOrDefault(key);
    public IReadOnlyCollection<CliTypeCounter> AllTypes() => [.. _types.Values, .. _undeclared.Values, .. (_otherUndeclared != null ? [_otherUndeclared] : Array.Empty<CliTypeCounter>())];
    public IReadOnlyCollection<CliSubscriberCounter> AllSubscribers() => [.. _subs.Values];

    /// <summary>The totals; the rates are per second over the last minute.</summary>
    public (long Published, long Delivered, long Failed, double RatePublished, double RateDelivered, double RateFailed) Totals() => (
        Interlocked.Read(ref _published), Interlocked.Read(ref _delivered), Interlocked.Read(ref _failed),
        CliEventStatsMath.RateOf(Volatile.Read(ref _ringPublished)), CliEventStatsMath.RateOf(Volatile.Read(ref _ringDelivered)), CliEventStatsMath.RateOf(Volatile.Read(ref _ringFailed)));

    public CliTypeStatsRow TypeRow(CliTypeCounter c)
    {
        var last = Volatile.Read(ref c.LastPublishedAt);
        return new CliTypeStatsRow
        {
            Type = c.Type, Published = Interlocked.Read(ref c.Published), Delivered = Interlocked.Read(ref c.Delivered),
            Rate = CliEventStatsMath.RateOf(Volatile.Read(ref c.Ring)), LastPublishedAt = last != 0 ? Iso(last) : null,
        };
    }

    /// <summary>ISO 8601 UTC with milliseconds, like the other timestamps of the API.</summary>
    public static string Iso(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    // ---- the sampler -----------------------------------------------------------------------------------------------

    private static long[] Push(long[] ring, long value)
    {
        var next = new long[Math.Min(ring.Length + 1, CliEventStatsMath.RateIntervals)];
        Array.Copy(ring, ring.Length - (next.Length - 1), next, 0, next.Length - 1);
        next[^1] = value;
        return next;
    }

    /// <summary>One tick: a point for the totals and for the busiest types and subscribers of the interval; counters keep what they had.</summary>
    public void Sample(CliStatsSampleInput input)
    {
        var t = input.NowMs / 1000;
        long pending = 0, inFlight = 0, dead = 0;
        foreach (var g in input.Gauges.Values)
        {
            pending += g.Pending;
            inFlight += g.InFlight;
            dead += g.Dead;
        }
        lock (_series)
        {
            var published = Interlocked.Read(ref _published);
            var delivered = Interlocked.Read(ref _delivered);
            var failed = Interlocked.Read(ref _failed);
            long dp = published - _sampledPublished, dd = delivered - _sampledDelivered, df = failed - _sampledFailed;
            (_sampledPublished, _sampledDelivered, _sampledFailed) = (published, delivered, failed);
            Volatile.Write(ref _ringPublished, Push(_ringPublished, dp));
            Volatile.Write(ref _ringDelivered, Push(_ringDelivered, dd));
            Volatile.Write(ref _ringFailed, Push(_ringFailed, df));
            _total.Add(new CliStatsPoint(t, dp, dd, df, pending, inFlight, dead));
            _total.Compact(t);

            var typeCandidates = new List<(string Name, long Activity, long Dp, long Dd)>();
            var internalCandidates = new List<(string Name, long Activity, long Dp, long Dd)>();
            var undeclaredCandidates = new List<(string Name, long Activity, long Dp, long Dd)>();
            foreach (var c in AllTypes())
            {
                var p = Interlocked.Read(ref c.Published) - c.SampledPublished;
                var d = Interlocked.Read(ref c.Delivered) - c.SampledDelivered;
                c.SampledPublished += p;
                c.SampledDelivered += d;
                Volatile.Write(ref c.Ring, Push(c.Ring, p));
                if (p == 0 && d == 0) continue;
                // Declared types come first in the busiest list, the server's own (internal) ones after them: invented ones only fill what is left (contract 27, 30)
                var isDeclared = _types.TryGetValue(c.Type, out var own) && ReferenceEquals(own, c);
                (!isDeclared ? undeclaredCandidates : IsInternal(c.Type) ? internalCandidates : typeCandidates).Add((c.Type, p + d, p, d));
            }
            foreach (var b in CliEventStatsMath.BusiestTiered([typeCandidates, internalCandidates, undeclaredCandidates], x => x.Name, x => x.Activity, _ => 0))
                Record(_typeSeries, b.Name, new CliStatsPoint(t, b.Dp, b.Dd, 0, 0, 0, 0));

            var subCandidates = new List<(string Name, long Activity, long Backlog, long Dd, long Df, CliGroupGauges? G)>();
            foreach (var c in _subs.Values)
            {
                var d = Interlocked.Read(ref c.Delivered) - c.SampledDelivered;
                var f = Interlocked.Read(ref c.Failed) - c.SampledFailed;
                c.SampledDelivered += d;
                c.SampledFailed += f;
                Volatile.Write(ref c.Ring, Push(c.Ring, d));
                CliGroupGauges? g = input.Gauges.TryGetValue(c.Key, out var gauge) ? gauge : null;
                var backlog = g is { } x ? x.Pending + x.InFlight + x.Dead : 0;
                if (d != 0 || f != 0 || backlog != 0) subCandidates.Add((c.Key, d + f, backlog, d, f, g));
            }
            foreach (var b in CliEventStatsMath.Busiest(subCandidates, x => x.Name, x => x.Activity, x => x.Backlog))
                Record(_subSeries, b.Name, new CliStatsPoint(t, 0, b.Dd, b.Df, b.G?.Pending ?? 0, b.G?.InFlight ?? 0, b.G?.Dead ?? 0));
            Trim(_typeSeries, t);
            Trim(_subSeries, t);
        }
    }

    private static void Record(Dictionary<string, CliStatsSeries> map, string name, CliStatsPoint p)
    {
        if (!map.TryGetValue(name, out var series)) map[name] = series = new CliStatsSeries();
        series.Add(p);
    }

    /// <summary>Compacts every series, drops the empty ones, and keeps at most <see cref="CliEventStatsMath.MaxSeries"/> (the ones with the oldest newest point leave).</summary>
    private static void Trim(Dictionary<string, CliStatsSeries> map, long t)
    {
        foreach (var (name, series) in map.ToList())
        {
            series.Compact(t);
            if (series.Length == 0) map.Remove(name);
        }
        if (map.Count <= CliEventStatsMath.MaxSeries) return;
        var excess = map.Count - CliEventStatsMath.MaxSeries;
        foreach (var name in map.OrderBy(p => p.Value.LastT).ThenBy(p => p.Key, StringComparer.Ordinal).Take(excess).Select(p => p.Key).ToList()) map.Remove(name);
    }

    // ---- history ---------------------------------------------------------------------------------------------------

    public bool HasSeries(bool type, string name)
    {
        lock (_series) return (type ? _typeSeries : _subSeries).ContainsKey(name);
    }

    /// <summary>The history of the totals (<paramref name="kind"/> total), of one type or of one subscriber key; null when that one was never among the busiest.</summary>
    public List<CliStatsPoint>? History(CliStatsKind kind, string? name, long from, long to, int step)
    {
        lock (_series)
        {
            if (kind == CliStatsKind.Total) return _total.Range(from, to, step);
            return (kind == CliStatsKind.Type ? _typeSeries : _subSeries).TryGetValue(name ?? "", out var series) ? series.Range(from, to, step) : null;
        }
    }

    /// <summary>Forgets the counters and the series (tests).</summary>
    public void Reset()
    {
        _types.Clear();
        _subs.Clear();
        lock (_series)
        {
            _typeSeries.Clear();
            _subSeries.Clear();
        }
    }
}

/// <summary>What a history is of.</summary>
public enum CliStatsKind
{
    Total,
    Type,
    Subscriber,
}
