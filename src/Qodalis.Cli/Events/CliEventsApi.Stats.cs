using System.Text.Json.Serialization;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Events;

/// <summary>A refused call of the stats routes: a 400 (<c>invalid_request</c>, with the field) or a 404 (<c>unknown_type</c>, <c>unknown_subscriber</c>, <c>no_history</c>).</summary>
public sealed class CliStatsLookupException(int status, string code, string message, string? field = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Field { get; } = field;
}

/// <summary>The totals of <c>GET /events/stats</c>.</summary>
public sealed record CliStatsTotals(
    [property: JsonPropertyName("published")] long Published,
    [property: JsonPropertyName("delivered")] long Delivered,
    [property: JsonPropertyName("failed")] long Failed,
    [property: JsonPropertyName("pending")] long Pending,
    [property: JsonPropertyName("inFlight")] long InFlight,
    [property: JsonPropertyName("dead")] long Dead,
    [property: JsonPropertyName("socketsSent")] long SocketsSent,
    [property: JsonPropertyName("socketsDropped")] long SocketsDropped,
    [property: JsonPropertyName("connections")] int Connections,
    [property: JsonPropertyName("rates")] CliStatsRates Rates,
    [property: JsonPropertyName("scheduled")] int Scheduled = 0);

public sealed record CliStatsRates(
    [property: JsonPropertyName("published")] double Published,
    [property: JsonPropertyName("delivered")] double Delivered,
    [property: JsonPropertyName("failed")] double Failed);

/// <summary><c>GET /events/stats</c>.</summary>
public sealed record CliEventStatsAnswer(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("instanceId")] string InstanceId,
    [property: JsonPropertyName("instances")] int Instances,
    [property: JsonPropertyName("since")] string Since,
    [property: JsonPropertyName("totals")] CliStatsTotals Totals,
    [property: JsonPropertyName("types")] IReadOnlyList<CliTypeStatsRow> Types,
    [property: JsonPropertyName("subscribers")] IReadOnlyList<CliSubscriberStatsRow> Subscribers,
    [property: JsonPropertyName("copies"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Copies = null);

/// <summary><c>GET /events/stats/history</c>.</summary>
public sealed record CliEventHistoryAnswer(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("step")] int Step,
    [property: JsonPropertyName("points")] IReadOnlyList<CliStatsPointJson> Points);

/// <summary><c>GET /events/types/&lt;type&gt;/stats</c>.</summary>
public sealed record CliEventTypeStatsAnswer(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("published")] long Published,
    [property: JsonPropertyName("delivered")] long Delivered,
    [property: JsonPropertyName("rate")] double Rate,
    [property: JsonPropertyName("lastPublishedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastPublishedAt,
    [property: JsonPropertyName("scheduled")] int Scheduled,
    [property: JsonPropertyName("step")] int Step,
    [property: JsonPropertyName("points")] IReadOnlyList<CliStatsPointJson> Points,
    [property: JsonPropertyName("internal"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Internal = null);

/// <summary><c>GET /events/subscribers/&lt;key&gt;/stats</c>.</summary>
public sealed record CliEventSubscriberStatsAnswer(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("group"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Group,
    [property: JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id,
    [property: JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title,
    [property: JsonPropertyName("delivered")] long Delivered,
    [property: JsonPropertyName("failed")] long Failed,
    [property: JsonPropertyName("retried")] long Retried,
    [property: JsonPropertyName("deadLettered")] long DeadLettered,
    [property: JsonPropertyName("pending")] long Pending,
    [property: JsonPropertyName("inFlight")] long InFlight,
    [property: JsonPropertyName("dead")] long Dead,
    [property: JsonPropertyName("rate")] double Rate,
    [property: JsonPropertyName("lastDeliveredAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastDeliveredAt,
    [property: JsonPropertyName("lastFailedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastFailedAt,
    [property: JsonPropertyName("lastError"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LastError,
    [property: JsonPropertyName("step")] int Step,
    [property: JsonPropertyName("points")] IReadOnlyList<CliStatsPointJson> Points);

/// <summary>The answer when the numbers are off (<c>EventStats = false</c>, <c>QCLI_EVENT_STATS=0</c>).</summary>
public sealed record CliEventStatsDisabled([property: JsonPropertyName("enabled")] bool Enabled = false);

public sealed partial class CliEventsApi
{
    private const int DefaultTop = 10, MaxTop = 100;

    /// <summary>Whether the event numbers are kept.</summary>
    public bool StatsEnabled => bus.Stats != null;

    /// <summary>The visible subscribers of the caller by key (a flow or job the caller may not read has none).</summary>
    private async Task<Dictionary<string, CliEventSubscriber>> VisibleSubscribersAsync(CliPrincipal? principal, CancellationToken ct)
    {
        var entries = subscribers == null ? [] : (await subscribers.CollectAsync(ct)).Entries;
        var all = CliEventSubscribers.Query(entries, new CliEventSubscribersQuery(1, int.MaxValue), permission => Can(principal, permission)).Items;
        var map = new Dictionary<string, CliEventSubscriber>(StringComparer.Ordinal);
        foreach (var item in all) if (item.Key != null) map.TryAdd(item.Key, item);
        return map;
    }

    private async Task<(Dictionary<string, CliGroupGauges> Gauges, int Instances, Dictionary<string, (string Key, string Source)> GroupKeys)> GaugesAsync(CancellationToken ct)
    {
        var gauges = new Dictionary<string, CliGroupGauges>(StringComparer.Ordinal);
        var groupKeys = new Dictionary<string, (string Key, string Source)>(StringComparer.Ordinal);
        var instances = 1;
        try
        {
            var t = await bus.TransportStatsAsync(ct);
            instances = t.Instances ?? 1;
            foreach (var g in t.Groups)
            {
                var key = CliEventSubscribers.KeyOf(new CliEventSubscriber { Kind = CliEventSubscriberKinds.Handler, Pattern = g.Pattern, Source = g.Source, Group = g.Group })!;
                gauges[key] = new CliGroupGauges(g.Pending, g.InFlight, g.Dead);
                groupKeys[g.Group] = (key, g.Source);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The transport does not answer: no backlog numbers
        }
        return (gauges, instances, groupKeys);
    }

    private static CliSubscriberStatsRow? RowOf(CliSubscriberCounter c, IReadOnlyDictionary<string, CliGroupGauges> gauges, CliEventSubscriber? item)
    {
        // The counter of a flow or job is shown only to a caller who may see that flow or job (its key holds the id)
        if (c.Meta.Kind is CliEventSubscriberKinds.Flow or CliEventSubscriberKinds.Job && item == null) return null;
        gauges.TryGetValue(c.Key, out var g);
        var lastDelivered = Volatile.Read(ref c.LastDeliveredAt);
        var lastFailed = Volatile.Read(ref c.LastFailedAt);
        return new CliSubscriberStatsRow
        {
            Key = c.Key, Kind = c.Meta.Kind, Source = c.Meta.Source,
            Group = string.IsNullOrEmpty(c.Meta.Group) ? null : c.Meta.Group, Id = item?.Id, Title = string.IsNullOrEmpty(item?.Title) ? null : item.Title,
            Delivered = Interlocked.Read(ref c.Delivered), Failed = Interlocked.Read(ref c.Failed), Retried = Interlocked.Read(ref c.Retried), DeadLettered = Interlocked.Read(ref c.DeadLettered),
            Pending = g.Pending, InFlight = g.InFlight, Dead = g.Dead, Rate = CliEventStatsMath.RateOf(Volatile.Read(ref c.Ring)),
            LastDeliveredAt = lastDelivered != 0 ? CliEventStats.Iso(lastDelivered) : null, LastFailedAt = lastFailed != 0 ? CliEventStats.Iso(lastFailed) : null, LastError = Volatile.Read(ref c.LastError),
        };
    }

    /// <summary>Every subscriber row: the counters, plus the groups of the transport that have no counter yet.</summary>
    private async Task<(List<CliSubscriberStatsRow> Rows, int Instances, Dictionary<string, CliGroupGauges> Gauges, Dictionary<string, (string Key, string Source)> GroupKeys)> AllSubscriberRowsAsync(CliPrincipal? principal, CancellationToken ct)
    {
        var stats = bus.Stats!;
        var gaugesTask = GaugesAsync(ct);
        var items = await VisibleSubscribersAsync(principal, ct);
        var (gauges, instances, groupKeys) = await gaugesTask;
        var rows = new List<CliSubscriberStatsRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in stats.AllSubscribers())
        {
            seen.Add(c.Key);
            if (RowOf(c, gauges, items.GetValueOrDefault(c.Key)) is { } row) rows.Add(row);
        }
        foreach (var (key, g) in gauges)
        {
            if (seen.Contains(key) || (g.Pending == 0 && g.InFlight == 0 && g.Dead == 0)) continue;
            items.TryGetValue(key, out var item);
            rows.Add(new CliSubscriberStatsRow
            {
                Key = key, Kind = item?.Kind ?? CliEventSubscriberKinds.Handler, Source = item?.Source ?? CliEventPublishOptions.CoreSource,
                Group = item?.Group, Title = string.IsNullOrEmpty(item?.Title) ? null : item.Title, Pending = g.Pending, InFlight = g.InFlight, Dead = g.Dead,
            });
        }
        return (rows, instances, gauges, groupKeys);
    }

    /// <summary>A true/false query value: absent is true; <c>0</c>/<c>false</c> is false, <c>1</c>/<c>true</c> is true, anything else is a 400.</summary>
    private static bool Flag(string? raw, string name) => raw switch
    {
        null => true,
        "0" or "false" => false,
        "1" or "true" => true,
        _ => throw new CliStatsLookupException(400, "invalid_request", $"{name} must be 0, 1, true or false", name),
    };

    private static int Limit(string? raw, string name, int fallback)
    {
        if (string.IsNullOrEmpty(raw)) return fallback;
        if (!raw.All(char.IsAsciiDigit) || !int.TryParse(raw, out var n) || n < 1 || n > MaxTop)
            throw new CliStatsLookupException(400, "invalid_request", $"{name} must be a whole number from 1 to {MaxTop}");
        return n;
    }

    /// <summary>What the other copies did, added to this copy's rows and totals (contract 29.1).</summary>
    internal static (double Published, double Delivered, double Failed) AddCopies(IEnumerable<CliHeartbeat> others, List<CliSubscriberStatsRow> rows, List<CliTypeStatsRow> typeRows,
        IReadOnlyDictionary<string, (string Key, string Source)> groupKeys, IReadOnlyDictionary<string, CliEventSubscriber> items, Func<string, bool> declared)
    {
        var sum = CliCopyProblems.Sum(others);
        foreach (var g in sum.Groups.Values)
        {
            var found = groupKeys.TryGetValue(g.Group, out var at);
            var index = found ? rows.FindIndex(r => r.Key == at.Key) : rows.FindIndex(r => r.Group == g.Group && r.Kind == CliEventSubscriberKinds.Handler);
            if (index >= 0)
                rows[index] = rows[index] with { Delivered = rows[index].Delivered + (long)g.Delivered, Failed = rows[index].Failed + (long)g.Failed, Retried = rows[index].Retried + (long)g.Retried, DeadLettered = rows[index].DeadLettered + (long)g.Dead };
            else if (found)
            {
                items.TryGetValue(at.Key, out var item);
                rows.Add(new CliSubscriberStatsRow
                {
                    Key = at.Key, Kind = CliEventSubscriberKinds.Handler, Source = at.Source, Group = g.Group, Title = string.IsNullOrEmpty(item?.Title) ? null : item.Title,
                    Delivered = (long)g.Delivered, Failed = (long)g.Failed, Retried = (long)g.Retried, DeadLettered = (long)g.Dead,
                });
            }
        }
        // One pass over a map; undeclared types of the peers share the budget of 200 names that the local counters have (section 30 and 32), the rest add to "(other undeclared)"
        var typeAt = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < typeRows.Count; i++) typeAt[typeRows[i].Type] = i;
        var undeclared = typeRows.Count(t => t.Type != CliEventStatsMath.OtherUndeclaredType && !declared(t.Type));
        foreach (var (type, published) in sum.Types)
        {
            var name = type;
            if (!typeAt.ContainsKey(name) && !declared(name))
            {
                if (undeclared < CliEventStatsMath.MaxUndeclaredTypes) undeclared++;
                else name = CliEventStatsMath.OtherUndeclaredType;
            }
            var add = (long)published;
            if (typeAt.TryGetValue(name, out var index)) typeRows[index] = typeRows[index] with { Published = (long)Math.Min(typeRows[index].Published + add, CliCopyLimits.MaxCount) };
            else
            {
                typeAt[name] = typeRows.Count;
                typeRows.Add(new CliTypeStatsRow { Type = name, Published = add });
            }
        }
        return (sum.Published, sum.Delivered, sum.Failed);
    }

    /// <summary>
    /// <c>GET /events/stats</c> (and the command's overview): the totals, the busiest types and the subscribers that need attention first, the numbers of every copy added together;
    /// <paramref name="copy"/> (an instance id) asks for one copy's.
    /// </summary>
    public async Task<object> StatsAsync(string? types, string? subscribersLimit, CliPrincipal? principal, CancellationToken ct = default, string? copy = null, string? includeInternal = null)
    {
        if (bus.Stats is not { } stats) return new CliEventStatsDisabled();
        var nTypes = Limit(types, "types", DefaultTop);
        var nSubs = Limit(subscribersLimit, "subscribers", DefaultTop);
        // `?internal=0|false` leaves the declared internal types out of `types` (the totals still count them)
        var withInternal = Flag(includeInternal, "internal");
        var copies = services.GetService(typeof(CliCopiesService)) as CliCopiesService;
        if (copy != null && copy.Length == 0) throw new CliStatsLookupException(400, "invalid_request", "copy must be the instance id of a copy");
        var other = copy != null && copy != bus.InstanceId ? copies?.HeartbeatOf(copy) : null;
        if (copy != null && copy != bus.InstanceId && other == null)
            throw new CliStatsLookupException(404, "unknown_copy", $"no copy {(copy.Length > 100 ? copy[..100] : copy)} sent a heartbeat in the last 2 minutes");
        var (rows, instances, gauges, groupKeys) = await AllSubscriberRowsAsync(principal, ct);
        var typeRows = stats.AllTypes().Select(stats.TypeRow).ToList();
        var t = stats.Totals();
        double published = t.Published, delivered = t.Delivered, failed = t.Failed;
        if (other != null)
        {
            // One other copy: its heartbeat is all that is known, the backlog is the transport's and is shared
            rows = [];
            typeRows = [];
            (published, delivered, failed) = AddCopies([other], rows, typeRows, groupKeys, await VisibleSubscribersAsync(principal, ct), t => catalog.Find(t) != null);
            for (var i = 0; i < rows.Count; i++)
                if (gauges.TryGetValue(rows[i].Key, out var g)) rows[i] = rows[i] with { Pending = g.Pending, InFlight = g.InFlight, Dead = g.Dead };
        }
        else if (copy == null && copies != null)
        {
            var (p, d, f) = AddCopies(copies.Heartbeats().Skip(1), rows, typeRows, groupKeys, await VisibleSubscribersAsync(principal, ct), t => catalog.Find(t) != null);
            (published, delivered, failed) = (published + p, delivered + d, failed + f);
        }
        long pending = 0, inFlight = 0, dead = 0;
        foreach (var g in gauges.Values)
        {
            pending += g.Pending;
            inFlight += g.InFlight;
            dead += g.Dead;
        }
        // The delayed events waiting for their time (contract 28.1): per type, and in all
        IReadOnlyDictionary<string, int> scheduled;
        try { scheduled = await bus.ScheduledCountsAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { scheduled = new Dictionary<string, int>(); }
        var rates = other != null ? new CliStatsRates(0, 0, 0) : new CliStatsRates(t.RatePublished, t.RateDelivered, t.RateFailed);
        return new CliEventStatsAnswer(true, other?.InstanceId ?? bus.InstanceId, instances, CliEventStats.Iso(stats.SinceMs),
            new CliStatsTotals((long)published, (long)delivered, (long)failed, pending, inFlight, dead, other != null ? 0 : stats.SocketsSent, other != null ? 0 : stats.SocketsDropped, other != null ? 0 : sockets.GetClients().Count, rates, scheduled.Values.Sum()),
            [.. CliEventStatsMath.OrderTypes(typeRows.Select(r => stats.IsInternal(r.Type) ? r with { Internal = true } : r), withInternal).Take(nTypes).Select(r => r with { Scheduled = scheduled.GetValueOrDefault(r.Type) })], [.. CliEventStatsMath.OrderSubscribers(rows).Take(nSubs)],
            copies != null ? (copy != null ? 1 : copies.Heartbeats().Count) : null);
    }

    private long NowSeconds() => bus.Time.GetUtcNow().ToUnixTimeSeconds();

    /// <summary><c>GET /events/stats/history</c>: the totals, or one type or one subscriber key.</summary>
    public async Task<object> StatsHistoryAsync(string? from, string? to, string? step, string? type, string? subscriber, CliPrincipal? principal, CancellationToken ct = default)
    {
        if (bus.Stats is not { } stats) return new CliEventStatsDisabled();
        if (!string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(subscriber)) throw new CliStatsLookupException(400, "invalid_request", "ask for a type or a subscriber, not both");
        // A flow's or job's numbers are for a caller who may read it: for anyone else its key answers as one that does not exist (contract 30)
        if (!string.IsNullOrEmpty(subscriber) && (subscriber.StartsWith("flow~", StringComparison.Ordinal) || subscriber.StartsWith("job~", StringComparison.Ordinal) || subscriber.StartsWith("flow-wait~", StringComparison.Ordinal))
            && !(await VisibleSubscribersAsync(principal, ct)).ContainsKey(subscriber))
            throw new CliStatsLookupException(404, "unknown_subscriber", $"no subscriber {subscriber}");
        var kind = !string.IsNullOrEmpty(type) ? CliStatsKind.Type : !string.IsNullOrEmpty(subscriber) ? CliStatsKind.Subscriber : CliStatsKind.Total;
        var window = CliEventStatsMath.HistoryWindow(from, to, step, NowSeconds());
        var points = stats.History(kind, type ?? subscriber, window.From, window.To, window.Step);
        if (points == null)
            throw new CliStatsLookupException(404, "no_history", $"{(kind == CliStatsKind.Type ? $"the type {type}" : $"the subscriber {subscriber}")} was never among the busiest, so it has no history");
        return new CliEventHistoryAnswer(true, window.Step, [.. points.Select(CliStatsPointJson.Of)]);
    }

    private IReadOnlyList<CliStatsPointJson> LastHour(CliStatsKind kind, string name)
    {
        var now = NowSeconds();
        return [.. (bus.Stats!.History(kind, name, now - 3600, now, 10) ?? []).Select(CliStatsPointJson.Of)];
    }

    /// <summary><c>GET /events/types/&lt;type&gt;/stats</c>: also a declared type nobody published (zeros).</summary>
    public async Task<object> TypeStatsAsync(string type, CancellationToken ct = default)
    {
        if (bus.Stats is not { } stats) return new CliEventStatsDisabled();
        var counter = stats.TypeCounter(type);
        if (counter == null && catalog.Find(type) == null) throw new CliStatsLookupException(404, "unknown_type", $"no event type {type} was published or declared");
        var row = counter != null ? stats.TypeRow(counter) : new CliTypeStatsRow { Type = type };
        var scheduled = 0;
        try { scheduled = (await bus.ScheduledCountsAsync(ct)).GetValueOrDefault(type); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return new CliEventTypeStatsAnswer(true, row.Type, row.Published, row.Delivered, row.Rate, row.LastPublishedAt, scheduled, 10, LastHour(CliStatsKind.Type, type), stats.IsInternal(type) ? true : null);
    }

    /// <summary><c>GET /events/subscribers/&lt;key&gt;/stats</c>: <paramref name="keys"/> are the spellings of the key to try (the raw path segment first).</summary>
    public async Task<object> SubscriberStatsAsync(IReadOnlyList<string> keys, CliPrincipal? principal, CancellationToken ct = default)
    {
        if (bus.Stats == null) return new CliEventStatsDisabled();
        var (rows, _, _, _) = await AllSubscriberRowsAsync(principal, ct);
        Dictionary<string, CliEventSubscriber>? items = null;
        foreach (var key in keys)
        {
            var row = rows.Find(r => r.Key == key);
            if (row == null)
            {
                // A subscriber that exists but was never counted (nothing delivered yet) answers zeros
                items ??= await VisibleSubscribersAsync(principal, ct);
                if (!items.TryGetValue(key, out var item)) continue;
                row = new CliSubscriberStatsRow { Key = key, Kind = item.Kind, Source = item.Source, Group = item.Group, Id = item.Id, Title = string.IsNullOrEmpty(item.Title) ? null : item.Title };
            }
            return new CliEventSubscriberStatsAnswer(true, row.Key, row.Kind, row.Source, row.Group, row.Id, row.Title, row.Delivered, row.Failed, row.Retried, row.DeadLettered, row.Pending, row.InFlight, row.Dead,
                row.Rate, row.LastDeliveredAt, row.LastFailedAt, row.LastError, 10, LastHour(CliStatsKind.Subscriber, row.Key));
        }
        throw new CliStatsLookupException(404, "unknown_subscriber", $"no subscriber {keys[0]}");
    }

    /// <summary>
    /// <c>GET /events/history?subscriber=</c>: what one subscriber received. Only a transport that records its deliveries can say; the others (every bundled one) answer
    /// <c>recorded: false</c> with no items. An unknown key is a 404.
    /// </summary>
    public async Task<(IReadOnlyList<CliEvent> Items, int Total, bool Recorded)> SubscriberHistoryAsync(string key, CliPrincipal? principal, int page, int size, CancellationToken ct = default)
    {
        var items = await VisibleSubscribersAsync(principal, ct);
        if (!items.TryGetValue(key, out var item)) throw new CliStatsLookupException(404, "unknown_subscriber", $"no subscriber {key}");
        var delivered = item.Group != null ? await bus.DeliveredToAsync(item.Group, page, size, ct) : null;
        return delivered is { } d ? (d.Items, d.Total, true) : ([], 0, false);
    }
}
