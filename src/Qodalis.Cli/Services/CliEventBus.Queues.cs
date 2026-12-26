using System.Text.Json.Serialization;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Services;

/// <summary>What <c>GET /events/groups</c> lists for a group (contract 28.3).</summary>
public sealed record CliEventGroupInfo
{
    [JsonPropertyName("group")] public required string Group { get; init; }
    [JsonPropertyName("pattern")] public required string Pattern { get; init; }
    [JsonPropertyName("source")] public required string Source { get; init; }

    [JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    /// <summary>True for a system group; left out otherwise.</summary>
    [JsonPropertyName("system"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? System { get; init; }

    [JsonPropertyName("purge")] public bool Purge { get; init; }

    [JsonPropertyName("pauseEffect"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PauseEffect { get; init; }

    /// <summary><c>running</c> or <c>paused</c>.</summary>
    [JsonPropertyName("state")] public string State { get; init; } = "running";

    /// <summary>The pause survives a restart.</summary>
    [JsonPropertyName("durable")] public bool Durable { get; init; }

    [JsonPropertyName("parallel")] public int Parallel { get; init; }

    [JsonPropertyName("ratePerSecond"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? RatePerSecond { get; init; }

    [JsonPropertyName("maxAttempts")] public int MaxAttempts { get; init; }
    [JsonPropertyName("pending")] public int Pending { get; init; }
    [JsonPropertyName("inFlight")] public int InFlight { get; init; }
    [JsonPropertyName("dead")] public int Dead { get; init; }
    [JsonPropertyName("consumers")] public int Consumers { get; init; }
}

/// <summary>A refused action on a group: the route and the command answer with <see cref="Status"/> and <see cref="Code"/>.</summary>
public sealed class CliEventGroupException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>What replay-all and discard-all answer: how many were handled, whether older dead letters are left, and the time the run began.</summary>
public sealed record CliDeadLetterRun(int Count, bool More, string Before);

public sealed partial class CliEventBus
{
    /// <summary>Dead letters one <c>replay-all</c> or <c>discard-all</c> call acts on.</summary>
    public const int DeadLetterBatch = 500;

    /// <summary>A copy's own broadcast group (<c>instance.&lt;id&gt;</c>) is not a queue (contract 28.2).</summary>
    public static bool IsInstanceGroup(string name) => name.StartsWith("instance.", StringComparison.Ordinal);

    // ---- groups ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The groups of the transport as <c>GET /events/groups</c> shows them. A copy's own broadcast group is never listed. <c>Consumers</c> is how many copies consume the group, from their
    /// heartbeats (this copy alone when there is no copies service).
    /// </summary>
    public async Task<IReadOnlyList<CliEventGroupInfo>> ListGroupsAsync(CancellationToken ct = default)
    {
        var stats = await _transport.StatsAsync(ct);
        var list = new List<CliEventGroupInfo>();
        foreach (var g in stats.Groups.Where(g => !IsInstanceGroup(g.Group)))
        {
            CliEventGroup? local;
            lock (_lock) _groups.TryGetValue(g.Group, out local);
            var meta = DeclarationOf(g.Group, g.Declaration);
            list.Add(new CliEventGroupInfo
            {
                Group = g.Group, Pattern = g.Pattern, Source = g.Source, Title = meta.Title, System = meta.System ? true : null, Purge = meta.Purge, PauseEffect = meta.PauseEffect,
                State = g.State ?? "running", Durable = g.PauseDurable ?? false,
                Parallel = local != null ? (local.Batch != null ? 1 : local.Parallel) : CliEventGroups.DefaultParallel,
                RatePerSecond = local?.RatePerSecond,
                MaxAttempts = local?.MaxAttempts ?? g.MaxAttempts ?? CliEventGroups.DefaultAttempts,
                Pending = g.Pending, InFlight = g.InFlight, Dead = g.Dead, Consumers = ConsumersOf?.Invoke(g.Group) ?? (local is { Consume: true } ? 1 : 0),
            });
        }
        return list;
    }

    /// <summary>
    /// What a group's declaration is for this copy (contract 30), the first that exists: what this copy subscribed, what the transport stored with the group (written by whichever
    /// copy declared it), the shared list of official groups, else <c>system</c> (a group nobody here declared is not known to be harmless, so acting on it needs <c>confirm</c>).
    /// </summary>
    public CliEventGroupDeclaration DeclarationOf(string group, CliEventGroupDeclaration? stored = null)
    {
        lock (_lock)
            if (_groupMeta.TryGetValue(group, out var meta)) return new(meta.Title, meta.System, meta.Purge, meta.PauseEffect);
        if (stored != null) return stored;
        if (CliEventGroupDeclarations.OfficialFor(group) is { } official) return official;
        return new(System: true, Purge: true);
    }

    /// <summary>One listed group; null for an unknown one and for a broadcast (instance) group, which every action treats as unknown.</summary>
    public async Task<CliEventGroupInfo?> FindGroupAsync(string name, CancellationToken ct = default)
    {
        if (IsInstanceGroup(name)) return null;
        return (await ListGroupsAsync(ct)).FirstOrDefault(g => g.Group == name);
    }

    /// <summary>The listed group, or a 404 <c>unknown_group</c>.</summary>
    public async Task<CliEventGroupInfo> RequireGroupAsync(string name, CancellationToken ct = default) =>
        await FindGroupAsync(name, ct) ?? throw new CliEventGroupException(404, "unknown_group", $"unknown group {name}");

    /// <summary>An action on a system group needs <c>confirm</c> to be the group's name (contract 28.2): an acknowledgement, not an access control.</summary>
    private static void Confirmed(CliEventGroupInfo info, string? confirm)
    {
        if (info.System == true && confirm != info.Group)
            throw new CliEventGroupException(409, "confirm_required", $"{info.Group} is a system group: repeat its name as confirm to act on it");
    }

    /// <summary>Pauses or resumes a group (contract 28.2); answers the previous state and whether the new one survives a restart.</summary>
    public async Task<(string State, string Previous, bool Durable)> SetGroupStateAsync(string name, bool paused, string? confirm = null, CancellationToken ct = default)
    {
        var info = await RequireGroupAsync(name, ct);
        Confirmed(info, confirm);
        var durable = await _transport.SetGroupStateAsync(name, paused, ct) ?? throw new CliEventGroupException(409, "not_supported_by_transport", $"the {_transport.Name} transport cannot pause a group");
        return (paused ? "paused" : "running", info.State, durable);
    }

    /// <summary>Drops a group's pending deliveries (contract 28.2): never the ones in flight, the dead letters or the events themselves.</summary>
    public async Task<int> PurgeGroupAsync(string name, string? confirm = null, CancellationToken ct = default)
    {
        var info = await RequireGroupAsync(name, ct);
        if (!info.Purge) throw new CliEventGroupException(409, "not_purgeable", $"{name} cannot be purged: dropping its events loses what cannot be recomputed");
        Confirmed(info, confirm);
        return await _transport.PurgeGroupAsync(name, ct) ?? throw new CliEventGroupException(409, "not_supported_by_transport", $"the {_transport.Name} transport cannot purge a group");
    }

    /// <summary>
    /// Replays or discards the dead letters of a group, at most 500 per call. <c>More</c> says whether dead letters older than the run are left; the answer carries <c>Before</c>, the
    /// time the run began, and a client that repeats while <c>More</c> sends it back so that a handler that fails at once, burying the replayed letters again with a newer time,
    /// cannot keep the run going for ever (contract 30).
    /// </summary>
    public async Task<CliDeadLetterRun> ActOnAllDeadLettersAsync(string name, bool replay, string? confirm = null, string? before = null, CancellationToken ct = default)
    {
        var info = await RequireGroupAsync(name, ct);
        Confirmed(info, confirm);
        var runBefore = before != null && CliScheduledEvents.ParseRealIso(before) is { } asked ? CliScheduledEvents.Iso(asked) : CliEventWire.FormatTime(_time.GetUtcNow().UtcDateTime);
        var count = replay ? await _transport.ReplayAsync(name, null, DeadLetterBatch, runBefore, ct) : await _transport.DiscardAsync(name, null, DeadLetterBatch, runBefore, ct);
        var more = false;
        if (count >= DeadLetterBatch)
        {
            var (_, total) = await _transport.DeadLettersAsync(name, 1, 1, ct);
            if (total > 0)
            {
                var oldest = (await _transport.DeadLettersAsync(name, total, 1, ct)).Items.FirstOrDefault();
                more = oldest == null || string.IsNullOrEmpty(oldest.FailedAt) || string.CompareOrdinal(oldest.FailedAt, runBefore) < 0;
            }
        }
        return new CliDeadLetterRun(count, more, runBefore);
    }

    // ---- delayed events ----------------------------------------------------------------------------------------------

    /// <summary>The store the delayed events of this transport wait in: its own (the database transport's), else memory for a transport that is not durable; null otherwise.</summary>
    public ICliScheduledEventStore? ScheduledStore => _transport.ScheduledEvents ?? (_transport.Durable ? null : _memoryScheduled);

    /// <summary>The audience of an event from this copy's catalog as it is now, with only the publisher's narrowing kept (contract 21.1 and 30). Undeclared types keep their audience.</summary>
    private CliEventAudience AudienceNow(CliEvent e, bool keepUndeclared)
    {
        var declared = _options.Catalog?.Invoke()?.Find(e.Type);
        if (declared == null && keepUndeclared) return e.Audience;
        return CliEventPolicy.ResolveCarried(declared?.Audience, e.Audience);
    }

    private CliEventScheduleException NoStore() => new(409, "delay_needs_database", $"the {_transport.Name} transport needs a database to hold delayed events (configure one for it)");

    private static CliEventScheduleException TooLarge() => new(400, "invalid_event", $"the data of a delayed event is at most {CliScheduledEvents.MaxDataBytes / 1024} KB");

    /// <summary>
    /// What an enqueue in the outbox with a delay asks first (section 32): throws the refusal the relay would meet later, while the caller's transaction can still take it back: no store for delayed
    /// events on this transport (409 <c>delay_needs_database</c>), or data over 16 KB (400 <c>invalid_event</c>).
    /// </summary>
    public void EnsureCanDelay(string dataJson)
    {
        if (ScheduledStore == null) throw NoStore();
        if (System.Text.Encoding.UTF8.GetByteCount(dataJson) > CliScheduledEvents.MaxDataBytes) throw TooLarge();
    }

    /// <summary>
    /// Stores a delayed publish (<c>options.NotBefore</c>, at most 7 days ahead; not after now: published at once). The event waits in the scheduled events store and is published as an
    /// ordinary event when due: nothing sees it before (contract 28.1). Throws <see cref="CliEventScheduleException"/>: 400 <c>invalid_event</c>, 409 <c>delay_needs_database</c>, 429 <c>too_many_scheduled</c>.
    /// </summary>
    public async Task<(string Id, DateTimeOffset? NotBefore)> ScheduleEventAsync(string type, object? data, CliEventAudience? audience, CliEventPublishOptions options, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var due = options.NotBefore!.Value.ToUniversalTime();
        if (due - now > CliScheduledEvents.MaxDelay) throw new CliEventScheduleException(400, "invalid_event", "an event can be delayed by at most 7 days");
        CliEvent? e;
        try
        {
            e = Prepare(type, data, audience, options with { NotBefore = null }, strict: true);
        }
        catch (CliEventRefusedException ex)
        {
            throw new CliEventScheduleException(400, "invalid_event", ex.Reason);
        }
        if (e == null) throw new CliEventScheduleException(400, "invalid_event", "the event was dropped");
        if (due <= now)
        {
            // Not in the future: an ordinary publish
            await PublishPreparedAsync(e, ct);
            return (e.Id, null);
        }
        if (e.Local) throw new CliEventScheduleException(400, "invalid_event", "a local event never leaves this process and cannot be delayed");
        var store = ScheduledStore ?? throw NoStore();
        var json = CliEventWire.DataToJson(e.Data);
        // A delayed event is small (contract 30): the 256 KB of an immediate one, times the cap, would be gigabytes
        if (System.Text.Encoding.UTF8.GetByteCount(json.ToJsonString(CliEventPolicy.WireJson)) > CliScheduledEvents.MaxDataBytes) throw TooLarge();
        var asRequested = options.RequestedAt != null && CliScheduledEvents.ParseRealIso(options.RequestedAt) is { } at && at <= now ? CliScheduledEvents.Iso(at) : null;
        var row = new CliScheduledEvent
        {
            Id = e.Id, Type = e.Type, Data = json, Audience = CliEventWire.AudienceToJson(e.Audience), Source = e.Source,
            CorrelationId = e.CorrelationId, CausationId = e.CausationId, Hops = e.Hops,
            NotBefore = CliScheduledEvents.Iso(due), RequestedAt = asRequested ?? CliScheduledEvents.Iso(now),
            RequestedBy = string.IsNullOrEmpty(options.RequestedBy) ? null : options.RequestedBy.Length > 200 ? options.RequestedBy[..200] : options.RequestedBy,
        };
        var stored = await store.AddAsync(row, new CliScheduledLimits(store.Limit, CliScheduledEvents.MaxPerCaller, store.Durable ? null : CliScheduledEvents.MaxMemoryBytes), ct);
        if (stored == CliScheduledAddResult.Full) throw new CliEventScheduleException(429, "too_many_scheduled", $"{store.Limit:N0} events are scheduled already");
        if (stored == CliScheduledAddResult.OwnerFull) throw new CliEventScheduleException(429, "too_many_scheduled", $"you have {CliScheduledEvents.MaxPerCaller} scheduled events already");
        return (e.Id, due);
    }

    /// <inheritdoc />
    public async Task PublishCheckedAsync(string type, object? data, CliEventAudience? audience, CliEventPublishOptions? options, CancellationToken cancellationToken = default)
    {
        if (options?.NotBefore != null)
        {
            await ScheduleEventAsync(type, data, audience, options, cancellationToken);
            return;
        }
        CliEvent? e;
        try
        {
            e = Prepare(type, data, audience, options, strict: true);
        }
        catch (CliEventRefusedException ex)
        {
            throw new CliEventScheduleException(400, "invalid_event", ex.Reason);
        }
        if (e != null) await PublishPreparedAsync(e, cancellationToken);
    }

    /// <summary>
    /// Lists the scheduled events (a bus pattern for the type), oldest due first. With <paramref name="visible"/>, rows it refuses are left out and the total counts what is left
    /// (contract 30); the rows are read in pages of 200 and filtered, so the page is taken after the filter.
    /// </summary>
    public async Task<(IReadOnlyList<CliScheduledEvent> Items, int Total)> ListScheduledAsync(string? pattern, int page, int size, Func<CliScheduledEvent, bool>? visible = null, CancellationToken ct = default)
    {
        if (ScheduledStore is not { } store) return ([], 0);
        var skip = (Math.Max(page, 1) - 1) * size;
        if (visible == null) return await store.ListAsync(pattern, skip, size, ct);
        var items = new List<CliScheduledEvent>();
        var total = 0;
        for (var at = 0; ; at += 200)
        {
            var (chunk, all) = await store.ListAsync(pattern, at, 200, ct);
            foreach (var e in chunk)
            {
                if (!visible(e)) continue;
                if (total >= skip && items.Count < size) items.Add(e);
                total++;
            }
            if (chunk.Count < 200 || at + 200 >= all) break;
        }
        return (items, total);
    }

    /// <summary>One scheduled event that is still waiting.</summary>
    public Task<CliScheduledEvent?> FindScheduledAsync(string id, CancellationToken ct = default) =>
        ScheduledStore is { } store ? store.GetAsync(id, ct) : Task.FromResult<CliScheduledEvent?>(null);

    /// <summary>Cancels a scheduled event; false when it already went out (or was never there).</summary>
    public async Task<bool> CancelScheduledAsync(string id, CancellationToken ct = default) =>
        ScheduledStore is { } store && await store.CancelAsync(id, ct);

    /// <summary>Scheduled events per exact type, for the numbers of contract 27.</summary>
    public async Task<IReadOnlyDictionary<string, int>> ScheduledCountsAsync(CancellationToken ct = default) =>
        ScheduledStore is { } store ? await store.CountsByTypeAsync(ct) : new Dictionary<string, int>();

    /// <summary>
    /// Releases the scheduled events that are due (contract 30): this copy claims a page of rows (a conditional update), releases each as an ordinary event and claims the next page
    /// until one comes back short. A row whose claim is close to expiring is given back to the next sweep, and a failing release ends the sweep. One sweep at a time.
    /// </summary>
    public async Task<int> SweepScheduledAsync()
    {
        if (_stopped || !_transportStarted || ScheduledStore is not { } store) return 0;
        if (Interlocked.Exchange(ref _sweeping, 1) == 1) return 0;
        var released = 0;
        var claimFor = _options.ScheduledClaim;
        var margin = TimeSpan.FromTicks(Math.Min(CliScheduledEvents.ClaimMargin.Ticks, claimFor.Ticks / 6));
        try
        {
            while (true)
            {
                var claims = await store.ClaimDueAsync(_time.GetUtcNow(), CliScheduledEvents.Page, claimFor);
                var claimedAt = _time.GetTimestamp();
                var stop = false;
                foreach (var claim in claims)
                {
                    if (stop || _time.GetElapsedTime(claimedAt) > claimFor - margin)
                    {
                        // Too late to publish this row safely: another copy may take it once the claim lapses, so give it back now
                        stop = true;
                        try { await store.UnclaimAsync(claim); } catch { }
                        continue;
                    }
                    if (await ReleaseAsync(store, claim)) released++;
                    else stop = true;
                }
                if (stop || claims.Count < CliScheduledEvents.Page) break;
            }
        }
        catch (Exception ex)
        {
            LogOnce("scheduled-sweep", $"releasing scheduled events failed: {ex.Message}", true);
        }
        finally
        {
            Volatile.Write(ref _sweeping, 0);
        }
        return released;
    }

    /// <summary>
    /// One due row becomes an ordinary event: the same id, <c>Timestamp</c> now, <c>RequestedAt</c> the time it was asked for, the audience of the type's declaration as it is now. The row is deleted
    /// as soon as the transport took the event, before any local handler runs (contract 30). A publish that fails leaves the row for the next sweep.
    /// </summary>
    private async Task<bool> ReleaseAsync(ICliScheduledEventStore store, CliScheduledClaim claim)
    {
        var e = CliScheduledEvents.Release(claim.Event, _time.GetUtcNow().UtcDateTime);
        e = e.WithAudience(AudienceNow(e, keepUndeclared: true));
        try
        {
            await _transport.PublishAsync([e]);
            _options.Health?.ReportOk("events");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _options.Health?.ReportFailure("events", $"events transport {_transport.Name}: {ex.Message}");
            LogOnce("scheduled-release", $"releasing the scheduled event {e.Type} failed, trying again: {ex.Message}", true);
            try { await store.UnclaimAsync(claim); } catch { }
            return false;
        }
        try { await store.CompleteAsync(claim); } catch { }
        // Counted as published when it is released, not when it was asked for
        Stats?.Publish(e.Type, _time.GetUtcNow().ToUnixTimeMilliseconds());
        Remember(e);
        await RunBroadcastAsync(e, CancellationToken.None);
        return true;
    }
}
