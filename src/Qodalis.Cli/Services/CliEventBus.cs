using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Events;
using Qodalis.Cli.Health;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Services;

/// <summary>Options of <see cref="CliEventBus"/>; every member is optional.</summary>
public sealed class CliEventBusOptions
{
    /// <summary>The event catalog: declarations decide audience, ownership and locality (without one every type is undeclared, so internal).</summary>
    public Func<ICliEventCatalog?>? Catalog { get; init; }

    /// <summary>This copy's id (default: a new UUID); given to the transport.</summary>
    public string? InstanceId { get; init; }

    /// <summary>The transport events travel over (default: memory, one process).</summary>
    public ICliEventTransport? Transport { get; init; }

    /// <summary>Reports the service <c>events</c> as ok or failing.</summary>
    public ICliServiceHealth? Health { get; init; }

    /// <summary>Types a source may publish although another source declares them (the admin plugin publishes <c>config:changed</c>).</summary>
    public IReadOnlyDictionary<string, IReadOnlyCollection<string>>? Trusted { get; init; }

    /// <summary>Keep the event numbers (contract 27.1; default true). <c>false</c> turns the counters and the sampler off.</summary>
    public bool Stats { get; init; } = true;

    /// <summary>How often this copy releases the scheduled events that are due (default 5 s, contract 28.1).</summary>
    public TimeSpan ScheduledSweep { get; init; } = CliScheduledEvents.SweepInterval;

    /// <summary>How long a claim on scheduled rows lasts (default 60 s, contract 30); tests shorten it.</summary>
    public TimeSpan ScheduledClaim { get; init; } = CliScheduledEvents.ClaimDuration;
}

/// <summary>One subscription of the bus as <c>GET /events/subscribers</c> lists it.</summary>
public sealed record CliEventSubscriptionInfo(string Pattern, string Source, string? Group, string? Title, bool System);

/// <summary>The bus refuses this event for good (it belongs to another plugin, is over a limit or too deep): retrying will never help.</summary>
public sealed class CliEventRefusedException(string reason) : Exception($"refused: {reason}")
{
    /// <summary>Why the bus refused the event.</summary>
    public string Reason { get; } = reason;
}

/// <summary>
/// Default <see cref="ICliEventBus"/>, registered as a singleton by <c>AddCli</c>. Broadcast handlers run one after the other in
/// subscription order; a handler's exception is logged and delivery continues with the next one.
/// <para>
/// The bus decides, once, who may see an event (contract 3A.1): the declaration's audience (an undeclared type is internal) narrowed by
/// the publisher's, the owner of a declared type (a publish from another source is refused unless the type is <c>publishable</c>), and
/// the chain: an event published while a handler runs takes that event as its cause (<c>CausationId</c>, <c>CorrelationId</c>,
/// <c>Hops + 1</c>), and a chain over 16 hops is dropped. Events travel over an <see cref="ICliEventTransport"/> (memory by default).
/// </para>
/// </summary>
public sealed partial class CliEventBus : ICliEventBus, ICliEventIdle, IAsyncDisposable, IDisposable
{
    /// <summary>JSON options of the event fields (camelCase, like the rest of the API).</summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Events published before the bus attached to its transport are held, up to this many.</summary>
    public const int MaxHeldEvents = 10_000;

    /// <summary>The events this copy saw last (published here or delivered from another copy).</summary>
    public const int HistorySize = 1_000;

    private readonly object _lock = new();
    private Subscription[] _subscriptions = [];
    private readonly ILogger<CliEventBus> _logger;
    private readonly TimeProvider _time;
    private readonly CliEventBusOptions _options;
    private readonly AsyncLocal<CliEvent?> _chain = new();
    private readonly Dictionary<string, DateTimeOffset> _loggedAt = new();
    private readonly Dictionary<string, HashSet<string>> _trusted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CliEventGroup> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string? Title, bool System, bool Purge, string? PauseEffect)> _groupMeta = new(StringComparer.Ordinal);
    private readonly List<CliEvent> _held = [];
    private readonly List<CliEvent> _history = [];
    private ICliEventTransport _transport;
    private volatile bool _transportStarted;
    private Task? _starting;
    private volatile bool _stopped;
    private readonly Host _host;
    private readonly ConcurrentDictionary<string, (string Key, CliSubscriberMeta Meta)> _groupStat = new(StringComparer.Ordinal);
    private ITimer? _sampler;
    private int _sampling;
    private readonly MemoryScheduledEventStore _memoryScheduled;
    private ITimer? _sweepTimer;
    private int _sweeping;

    /// <summary>The clock of this bus (the numbers' timestamps and the sampler).</summary>
    public TimeProvider Time => _time;

    /// <summary>The event numbers of this copy (contract 27.1); null when switched off.</summary>
    public CliEventStats? Stats { get; }

    /// <summary>Initializes a new instance of <see cref="CliEventBus"/>.</summary>
    /// <param name="logger">Logs the handlers' exceptions.</param>
    /// <param name="timeProvider">The clock of events published without a timestamp.</param>
    /// <param name="options">The catalog, instance id, transport and health.</param>
    public CliEventBus(ILogger<CliEventBus>? logger = null, TimeProvider? timeProvider = null, CliEventBusOptions? options = null)
    {
        _logger = logger ?? NullLogger<CliEventBus>.Instance;
        _time = timeProvider ?? TimeProvider.System;
        _memoryScheduled = new MemoryScheduledEventStore(_time);
        _options = options ?? new CliEventBusOptions();
        InstanceId = _options.InstanceId ?? Guid.NewGuid().ToString();
        _host = new Host(this);
        if (_options.Stats) Stats = new CliEventStats(_time.GetUtcNow().ToUnixTimeMilliseconds()) { Declared = type => _options.Catalog?.Invoke()?.Find(type) != null, Internal = type => _options.Catalog?.Invoke()?.Find(type)?.Audience.Kind == CliEventAudienceKind.Internal };
        // The cache and the Redis cache plugin announce their invalidations (the type is reserved: nobody else publishes it)
        foreach (var source in new[] { "cache", "cache-redis" }) Trust(source, ["cache:invalidated"]);
        foreach (var (source, types) in _options.Trusted ?? new Dictionary<string, IReadOnlyCollection<string>>()) Trust(source, types);
        // The default transport is usable at once; a transport plugin's is attached when the server starts the bus
        _transport = _options.Transport ?? new MemoryEventTransport(new MemoryEventTransportOptions { Time = _time });
        // Listed from the start (contract 37): unknown until the transport started
        _options.Health?.Register(EventsHealthId, "Events");
        if (_options.Transport == null)
        {
            _transportStarted = true;
            _transport.StartAsync(_host).GetAwaiter().GetResult();
            EventsStarted();
        }
    }

    /// <summary>The health entry of the event transport.</summary>
    public const string EventsHealthId = "events";

    // Whether the entry is failing now: the start makes it ok only when nothing failed meanwhile (a transport may report a failure while it starts)
    private volatile bool _eventsFailing;

    private void EventsOk()
    {
        _eventsFailing = false;
        _options.Health?.ReportOk(EventsHealthId);
    }

    private void EventsFailed(string message)
    {
        _eventsFailing = true;
        _options.Health?.ReportFailure(EventsHealthId, message);
    }

    /// <summary>The start is the first check: the entry says what the transport is and is ok, unless a failure was reported while it started (contract 37).</summary>
    private void EventsStarted()
    {
        _options.Health?.Register(EventsHealthId, "Events", CliHealthDescriptions.EventTransport(_transport));
        if (!_eventsFailing) _options.Health?.ReportOk(EventsHealthId);
    }

    /// <summary>This copy's id (the option, <c>QCLI_INSTANCE_ID</c>, or a UUID made at start).</summary>
    public string InstanceId { get; }

    /// <summary>How many copies consume a group, from their heartbeats (contract 29.1); set by the copies service. Without it only this copy counts.</summary>
    public Func<string, int>? ConsumersOf { get; set; }

    /// <summary>One read of the copies' heartbeats that answers <c>ConsumersOf</c> for many groups (a groups list builds them once, not once per group).</summary>
    public Func<Func<string, int>>? ConsumersSnapshot { get; set; }

    /// <summary>The groups this copy consumes (what its heartbeat says).</summary>
    public IReadOnlyList<string> ConsumedGroups()
    {
        lock (_lock) return [.. _groups.Values.Where(g => g.Consume && !IsInstanceGroup(g.Name)).Select(g => g.Name)];
    }

    /// <summary>The name of the transport (<c>memory</c>, <c>database</c>, <c>rabbitmq</c>).</summary>
    public string TransportName => _transport.Name;

    /// <summary>Whether the transport keeps groups and dead letters across a restart.</summary>
    public bool TransportDurable => _transport.Durable;

    /// <summary>Replaces the transport (a transport plugin, while mounting); events and groups wait for <see cref="StartAsync"/>.</summary>
    public void UseTransport(ICliEventTransport transport)
    {
        var previous = _transport;
        _transport = transport;
        _transportStarted = false;
        _starting = null;
        _ = previous.StopAsync().ContinueWith(_ => { }, TaskScheduler.Default);
    }

    /// <summary>Lets <paramref name="source"/> publish these types although another source declares them.</summary>
    public void Trust(string source, IEnumerable<string> types)
    {
        lock (_lock)
        {
            if (!_trusted.TryGetValue(source, out var set)) _trusted[source] = set = [];
            foreach (var type in types) set.Add(type);
        }
    }

    /// <summary>Attaches to the transport: the groups subscribed so far are added, the held events sent in order. Called by the server once mounting finished.</summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        _stopped = false;
        StartSampler();
        // Due scheduled events are released on a timer of their own, by whichever copy claims them (contract 28.1)
        _sweepTimer ??= _time.CreateTimer(_ => _ = SweepScheduledAsync(), null, _options.ScheduledSweep, _options.ScheduledSweep);
        return StartTransportAsync(ct).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) _ = SweepScheduledAsync();
            return t;
        }, ct, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private Task StartTransportAsync(CancellationToken ct)
    {
        if (_transportStarted) return Task.CompletedTask;
        lock (_lock)
        {
            return _starting ??= Run();
        }

        async Task Run()
        {
            try
            {
                var transport = _transport;
                await transport.StartAsync(_host, ct);
                // A group subscribed while the groups are being added must not fall between the snapshot and the flag: the flag is set under the
                // lock that finds nothing left to add, and a subscription checks the flag under the same lock
                var added = new HashSet<string>(StringComparer.Ordinal);
                CliEvent[] held;
                while (true)
                {
                    CliEventGroup[] groups;
                    lock (_lock)
                    {
                        groups = [.. _groups.Values.Where(g => !added.Contains(g.Name))];
                        if (groups.Length == 0)
                        {
                            _transportStarted = true;
                            held = [.. _held];
                            _held.Clear();
                            break;
                        }
                    }
                    foreach (var group in groups)
                    {
                        await transport.AddGroupAsync(group, ct);
                        added.Add(group.Name);
                    }
                }
                if (held.Length > 0) await SendAsync(held, ct);
                EventsStarted();
            }
            catch (Exception ex)
            {
                lock (_lock) _starting = null;
                if (ex is not OperationCanceledException) EventsFailed($"events transport {_transport.Name}: {ex.Message}");
                throw;
            }
        }
    }

    /// <summary>Stops consuming, waits for running handlers (the transport waits up to 10 s) and stops the transport.</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        _stopped = true;
        StopSampler();
        _sweepTimer?.Dispose();
        _sweepTimer = null;
        if (!_transportStarted) return;
        _transportStarted = false;
        lock (_lock) _starting = null;
        await _transport.StopAsync(ct);
    }

    private void StartSampler()
    {
        if (Stats == null || _sampler != null) return;
        var interval = TimeSpan.FromSeconds(CliEventStatsMath.IntervalSeconds);
        _sampler = _time.CreateTimer(_ =>
        {
            // One sample at a time: a slow transport must not pile them up
            if (Interlocked.Exchange(ref _sampling, 1) == 1) return;
            _ = TickAsync();
        }, null, interval, interval);
    }

    private async Task TickAsync()
    {
        try
        {
            await SampleAsync();
        }
        finally
        {
            Volatile.Write(ref _sampling, 0);
        }
    }

    private void StopSampler()
    {
        _sampler?.Dispose();
        _sampler = null;
    }

    /// <summary>Takes one sample of the numbers now (the sampler's tick; tests call it under a fake clock).</summary>
    public async Task SampleAsync()
    {
        if (Stats is not { } stats) return;
        try
        {
            stats.Sample(await SampleInputAsync());
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Sampling the event numbers failed: {Failure}", CliLogSafe.Failure(ex));
        }
    }

    /// <summary>The gauges the sampler records: the transport's groups by subscriber key (none when the transport does not answer).</summary>
    public async Task<CliStatsSampleInput> SampleInputAsync()
    {
        var gauges = new Dictionary<string, CliGroupGauges>(StringComparer.Ordinal);
        try
        {
            foreach (var g in (await _transport.StatsAsync()).Groups)
                gauges[CliEventSubscribers.KeyOf(new CliEventSubscriber { Kind = CliEventSubscriberKinds.Handler, Pattern = g.Pattern, Source = g.Source, Group = g.Group })!] = new CliGroupGauges(g.Pending, g.InFlight, g.Dead);
        }
        catch
        {
            // The transport does not answer: the gauges are left out of this point
        }
        return new CliStatsSampleInput(_time.GetUtcNow().ToUnixTimeMilliseconds(), gauges);
    }

    /// <summary>The events delivered to a group, when the transport records deliveries; null when it does not.</summary>
    public Task<(IReadOnlyList<CliEvent> Items, int Total)?> DeliveredToAsync(string group, int page, int size, CancellationToken ct = default) =>
        _transport.DeliveredToAsync(group, page, size, ct);

    /// <summary>What a transport tells about a delivery to one of this copy's groups (contract 27.1).</summary>
    private void Observe(string group, CliEventDelivery outcome, CliEvent e, string? error)
    {
        if (Stats is not { } stats) return;
        var (key, meta) = _groupStat.TryGetValue(group, out var known) ? known : GroupStatOf(group, null);
        var counter = stats.Subscriber(key, meta);
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        switch (outcome)
        {
            case CliEventDelivery.Delivered:
                stats.DeliveredTo(counter, now);
                stats.TypeDelivered(e.Type);
                break;
            case CliEventDelivery.Failed: stats.FailedFor(counter, now, error ?? "failed"); break;
            case CliEventDelivery.Retried: stats.RetriedFor(counter); break;
            default: stats.DeadFor(counter); break;
        }
    }

    private static (string Key, CliSubscriberMeta Meta) GroupStatOf(string name, CliEventGroup? g)
    {
        var source = g?.Source ?? CliEventPublishOptions.CoreSource;
        return (CliEventSubscribers.KeyOf(new CliEventSubscriber { Kind = CliEventSubscriberKinds.Handler, Pattern = g?.Pattern ?? "", Source = source, Group = name })!,
            new CliSubscriberMeta(CliEventSubscriberKinds.Handler, source, g?.Pattern, name));
    }

    /// <summary>Counts what one flow or job did with an event (the <c>events.subscribers</c> registrar's <c>Count</c>).</summary>
    public void CountSubscriber(string source, string kind, string id, CliEventSubscriberOutcome outcome)
    {
        if (Stats is not { } stats) return;
        var key = CliEventSubscribers.KeyOf(new CliEventSubscriber { Kind = kind, Pattern = "", Source = source, Id = id });
        if (key == null) return;
        var counter = stats.Subscriber(key, new CliSubscriberMeta(kind, source, null, null, id));
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        // A start and a resume are both an event handed to the flow or job
        if (outcome == CliEventSubscriberOutcome.Failed) stats.FailedFor(counter, now);
        else stats.DeliveredTo(counter, now);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => new(StopAsync());

    /// <inheritdoc />
    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    /// <summary>Completes when no group delivery is pending or running (tests and shutdown); at once on a transport that cannot tell.</summary>
    public Task IdleAsync() => _transport is ICliEventIdle idle ? idle.IdleAsync() : Task.CompletedTask;

    /// <summary>The last events this copy saw, oldest first (a copy of the ring).</summary>
    public IReadOnlyList<CliEvent> History()
    {
        lock (_lock) return [.. _history];
    }

    /// <summary>The transport's groups and counters.</summary>
    public Task<CliEventTransportStats> TransportStatsAsync(CancellationToken ct = default) => _transport.StatsAsync(ct);

    /// <summary>The dead letters of a group, newest first.</summary>
    public Task<(IReadOnlyList<CliEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default) =>
        _transport.DeadLettersAsync(group, page, size, ct);

    /// <summary>Puts dead letters of a group back (ids omitted: all of them); answers how many.</summary>
    public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => _transport.ReplayAsync(group, ids, ct);

    /// <summary>Discards dead letters of a group (ids omitted: all of them); answers how many.</summary>
    public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => _transport.DiscardAsync(group, ids, ct);

    private async Task SendAsync(IReadOnlyList<CliEvent> events, CancellationToken ct)
    {
        try
        {
            await _transport.PublishAsync(events, ct);
            EventsOk();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The event still reached this copy's broadcast subscribers; the rest of the copies miss it
            EventsFailed($"events transport {_transport.Name}: {ex.Message}");
            LogOnce("transport", $"the {_transport.Name} transport refused {events.Count} event(s): {ex.Message}", true);
        }
    }

    private void Remember(CliEvent e)
    {
        // Contract 4.6/21.1: no local event and no type that opted out (log:entry would flood the ring)
        if (e.Local || _options.Catalog?.Invoke()?.Find(e.Type) is { History: false }) return;
        lock (_lock)
        {
            _history.Add(e);
            if (_history.Count > HistorySize) _history.RemoveRange(0, _history.Count - HistorySize);
        }
    }

    private async Task DeliverFromOtherCopyAsync(CliEvent e, CancellationToken ct)
    {
        // The copy that delivers decides who may receive, from its own catalog; only the publisher's narrowing travelled (contract 21.1), so a type
        // changed or deleted here takes effect here whatever the publishing copy still believed
        e = e.WithAudience(AudienceNow(e, keepUndeclared: false));
        Remember(e);
        await RunBroadcastAsync(e, ct);
    }

    /// <inheritdoc />
    public Task PublishAsync(string type, object? data = null, CliEventAudience? audience = null,
        CancellationToken cancellationToken = default) =>
        PublishAsync(type, data, audience, (CliEventPublishOptions?)null, cancellationToken);

    /// <inheritdoc />
    public async Task PublishAsync(string type, object? data, CliEventAudience? audience, CliEventPublishOptions? options,
        CancellationToken cancellationToken = default)
    {
        if (options?.NotBefore != null)
        {
            // Never throws: a delay the server refuses is logged (the checked variant tells the caller)
            try
            {
                await ScheduleEventAsync(type, data, audience, options, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogOnce($"delay:{(type.Length > 60 ? type[..60] : type)}", $"could not delay {(type.Length > 60 ? type[..60] : type)}: {ex.Message}", true);
            }
            return;
        }
        var cliEvent = Prepare(type, data, audience, options, strict: false);
        if (cliEvent == null) return;
        await PublishPreparedAsync(cliEvent, cancellationToken);
    }

    /// <summary>The rest of a publish once the event is built: this copy's subscribers, then the transport.</summary>
    private async Task PublishPreparedAsync(CliEvent cliEvent, CancellationToken cancellationToken)
    {
        var type = cliEvent.Type;
        // A local event never leaves this copy: it is not traffic of the deployment, so it is not counted as published (contract 4.2, 27)
        if (!cliEvent.Local) Stats?.Publish(type, _time.GetUtcNow().ToUnixTimeMilliseconds());
        if (!cliEvent.Local) Remember(cliEvent);
        await RunBroadcastAsync(cliEvent, cancellationToken);
        // A local event never leaves this copy: no group, no transport
        if (cliEvent.Local || _stopped) return;
        // Held or sent is decided under the lock the start drains the held events under: an event is never held after that drain
        var heldNow = false;
        var heldCount = 0;
        lock (_lock)
        {
            if (!_transportStarted)
            {
                heldNow = true;
                _held.Add(cliEvent);
                if (_held.Count > MaxHeldEvents) _held.RemoveRange(0, _held.Count - MaxHeldEvents);
                heldCount = _held.Count;
            }
        }
        if (heldNow)
        {
            if (heldCount >= MaxHeldEvents) LogOnce("held", $"more than {MaxHeldEvents} events are waiting for the events transport: the oldest were dropped");
            return;
        }
        await SendAsync([cliEvent], cancellationToken);
    }

    /// <summary>
    /// Publishes for a caller that must see a refusal (the outbox relay): the transport takes the event first, then this copy's broadcast
    /// subscribers get it; when the transport refuses (or is not started) nothing is delivered and this throws, so the caller keeps the event and
    /// tries again. An event the bus refuses for good (ownership, limits, hops) throws <see cref="CliEventRefusedException"/>. Not on a plugin's view of the bus.
    /// </summary>
    public async Task PublishDurableAsync(string type, object? data, CliEventAudience? audience, CliEventPublishOptions? options, CancellationToken cancellationToken = default)
    {
        // A delayed publish is done when the row is stored; a row due already is published at once, below
        if (options?.NotBefore is { } asked)
        {
            var now = _time.GetUtcNow();
            if (asked > now)
            {
                if (asked - now > CliScheduledEvents.MaxDelay) throw new CliEventScheduleException(400, "invalid_event", "an event can be delayed by at most 7 days");
                await ScheduleEventAsync(type, data, audience, options, cancellationToken);
                return;
            }
            options = options with { NotBefore = null };
        }
        var cliEvent = Prepare(type, data, audience, options, strict: true)!;
        if (!cliEvent.Local) Stats?.Publish(type, _time.GetUtcNow().ToUnixTimeMilliseconds());
        if (!cliEvent.Local)
        {
            if (_stopped || !_transportStarted) throw new InvalidOperationException("the events transport is not started");
            try
            {
                await _transport.PublishAsync([cliEvent], cancellationToken);
                EventsOk();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                EventsFailed($"events transport {_transport.Name}: {ex.Message}");
                throw;
            }
            Remember(cliEvent);
        }
        await RunBroadcastAsync(cliEvent, cancellationToken);
    }

    /// <summary>Builds the event of a publish (chain, source, ownership, limits, audience); null when it is dropped (or throws when <paramref name="strict"/>).</summary>
    private CliEvent? Prepare(string type, object? data, CliEventAudience? audience, CliEventPublishOptions? options, bool strict)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        var fields = ToFields(data);
        // What a person or a flow hands over carries the server's time; server code may name a time, but only a real one
        var timestamp = TakeTimestamp(fields, options?.ServerTime == true) ?? _time.GetUtcNow().UtcDateTime;
        fields.Remove("type");

        // A chain: an event published while a handler runs takes that event as its cause
        var parent = _chain.Value;
        var causation = string.IsNullOrEmpty(options?.CausationId) ? parent?.Id : options.CausationId;
        var correlation = string.IsNullOrEmpty(options?.CorrelationId) ? parent == null ? null : parent.CorrelationId ?? parent.Id : options.CorrelationId;
        var hops = options is { Hops: > 0 } ? options.Hops : parent != null ? parent.Hops + 1 : 0;
        var source = string.IsNullOrEmpty(options?.Source) ? CliEventPublishOptions.CoreSource : options.Source;
        var id = string.IsNullOrEmpty(options?.Id) ? Guid.NewGuid().ToString() : options.Id;

        string? problem;
        try
        {
            // Writing the data out is the exact check; most events are small, so only a field that may be large (or of an unknown shape) pays for it
            problem = CliEventPolicy.LimitProblem(type, MayBeLarge(fields) ? JsonSerializer.SerializeToNode(fields, JsonOptions) as JsonObject : null, id, source);
        }
        catch (Exception)
        {
            problem = "the event data cannot be written as JSON";
        }
        if (problem != null)
        {
            LogOnce($"limit:{(type.Length > 60 ? type[..60] : type)}:{source}", $"refused {(type.Length > 60 ? type[..60] : type)} from {source}: {problem}", true);
            if (strict) throw new CliEventRefusedException(problem);
            return null;
        }
        if (hops > CliEventPolicy.MaxHops)
        {
            LogOnce($"hops:{type}", $"dropped {type}: its chain is more than {CliEventPolicy.MaxHops} events long");
            if (strict) throw new CliEventRefusedException($"its chain is more than {CliEventPolicy.MaxHops} events long");
            return null;
        }

        var declared = _options.Catalog?.Invoke()?.Find(type);
        // The host's own bus reference (source core, which a plugin's view can never claim) may publish any declared type
        if (declared != null && declared.Source != source && source != CliEventPublishOptions.CoreSource && !declared.Publishable && !IsTrusted(source, type))
        {
            // Delivered to nobody: the type belongs to its plugin
            LogOnce($"owner:{type}:{source}", $"refused {type} from {source}: it belongs to {declared.Source}", true);
            if (strict) throw new CliEventRefusedException($"{type} belongs to {declared.Source}, not to {source}");
            return null;
        }

        return new CliEvent
        {
            Type = type,
            Timestamp = timestamp,
            Data = fields,
            // The declaration decides who may see it; the publisher's audience can only narrow it
            Audience = CliEventPolicy.Resolve(declared?.Audience, audience),
            Id = id,
            Source = source,
            CorrelationId = correlation,
            CausationId = causation,
            Hops = hops,
            Local = options?.Local == true || declared?.Local == true,
            RequestedAt = options?.RequestedAt,
        };
    }

    private static bool MayBeLarge(Dictionary<string, object?> fields)
    {
        long chars = 0;
        foreach (var value in fields.Values)
        {
            switch (value)
            {
                case null or bool or int or long or double or float or decimal or DateTime or DateTimeOffset or Guid: chars += 32; break;
                case string text: chars += text.Length; break;
                case JsonElement { ValueKind: JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.String } element: chars += element.GetRawText().Length; break;
                case JsonElement: chars += 32; break;
                default: return true;
            }
            // 3 bytes per character at most
            if (chars > CliEventPolicy.MaxDataBytes / 3) return true;
        }
        return false;
    }

    private bool IsTrusted(string source, string type)
    {
        lock (_lock) return _trusted.TryGetValue(source, out var set) && set.Contains(type);
    }

    private async Task RunBroadcastAsync(CliEvent cliEvent, CancellationToken cancellationToken)
    {
        var stats = Stats;
        foreach (var subscription in Volatile.Read(ref _subscriptions))
        {
            if (!CliEventPattern.Matches(cliEvent.Type, subscription.Pattern)) continue;
            _chain.Value = cliEvent;
            try
            {
                await subscription.Handler(cliEvent, cancellationToken);
                if (stats != null && !subscription.Unlisted)
                {
                    stats.DeliveredTo(stats.Subscriber(subscription.StatKey, subscription.StatMeta), _time.GetUtcNow().ToUnixTimeMilliseconds());
                    if (!cliEvent.Local) stats.TypeDelivered(cliEvent.Type);
                }
            }
            catch (Exception ex)
            {
                if (stats != null && !subscription.Unlisted)
                    stats.FailedFor(stats.Subscriber(subscription.StatKey, subscription.StatMeta), _time.GetUtcNow().ToUnixTimeMilliseconds(), ex.Message);
                // A captured log line is an event too: failures while handling log events are not logged again
                if (!cliEvent.Type.StartsWith("log:", StringComparison.Ordinal))
                    _logger.LogWarning("Event handler ({Pattern}) failed on {Type}: {Failure}", subscription.Pattern, cliEvent.Type, CliLogSafe.Failure(ex));
            }
            finally
            {
                _chain.Value = null;
            }
        }
    }

    /// <inheritdoc />
    public IDisposable Subscribe(string pattern, Func<CliEvent, CancellationToken, Task> handler) => Subscribe(pattern, handler, null);

    /// <inheritdoc />
    public IDisposable Subscribe(string pattern, Func<CliEvent, CancellationToken, Task> handler, CliEventSubscribeOptions? options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentNullException.ThrowIfNull(handler);
        if (options?.Group != null) return SubscribeGroup(pattern, handler, options);
        return AddPlain(pattern, handler, options?.Source ?? CliEventPublishOptions.CoreSource, options?.Title, options?.System == true, false);
    }

    private Subscription AddPlain(string pattern, Func<CliEvent, CancellationToken, Task> handler, string source, string? title, bool system, bool unlisted)
    {
        var subscription = new Subscription(this, pattern, handler)
        {
            Source = source, Title = string.IsNullOrWhiteSpace(title) ? null : title, System = system && CliEventSubscribers.MaySetSystem(source), Unlisted = unlisted,
            StatKey = CliEventSubscribers.KeyOf(new CliEventSubscriber { Kind = CliEventSubscriberKinds.Handler, Pattern = pattern, Source = source })!,
            StatMeta = new CliSubscriberMeta(CliEventSubscriberKinds.Handler, source, pattern),
        };
        lock (_lock) _subscriptions = [.. _subscriptions, subscription];
        return subscription;
    }

    /// <summary>
    /// The single fan-out of every event to the sockets and the tails of <c>events tail</c>: they work like any subscription but are not listed as handlers (the
    /// <c>socket</c> entries are the fan-out). Only the host's own reference has it, not a plugin's view.
    /// </summary>
    public IDisposable SubscribeUnlisted(string pattern, Func<CliEvent, CancellationToken, Task> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentNullException.ThrowIfNull(handler);
        return AddPlain(pattern, handler, CliEventPublishOptions.CoreSource, null, true, true);
    }

    /// <summary>
    /// The bus for a built-in service (the cache): its subscriptions are listed with <paramref name="source"/> (or the source they name) and are system plumbing.
    /// Only the host has it, never a plugin.
    /// </summary>
    public ICliEventBus SystemView(string source) => new SystemEventBus(this, source);

    /// <summary>What is subscribed on this bus, for <c>GET /events/subscribers</c>: plain handlers and groups, with source, title, group and whether they are system plumbing.</summary>
    public IReadOnlyList<CliEventSubscriptionInfo> Subscriptions()
    {
        var list = new List<CliEventSubscriptionInfo>();
        foreach (var s in Volatile.Read(ref _subscriptions))
            if (!s.Unlisted) list.Add(new(s.Pattern, s.Source, null, s.Title, s.System));
        lock (_lock)
            foreach (var g in _groups.Values)
            {
                _groupMeta.TryGetValue(g.Name, out var meta);
                list.Add(new(g.Pattern, g.Source, g.Name, meta.Title, meta.System));
            }
        return list;
    }

    /// <inheritdoc />
    public IDisposable SubscribeBatch(string pattern, Func<IReadOnlyList<CliEvent>, CancellationToken, Task> handler, CliEventSubscribeOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentNullException.ThrowIfNull(handler);
        if (options?.Group == null) throw new ArgumentException("a batch subscription needs a group", nameof(options));
        var maxBatch = options.MaxBatch ?? CliEventGroups.DefaultBatch;
        if (maxBatch is < 1 or > CliEventGroups.MaxBatch) throw new ArgumentOutOfRangeException(nameof(options), $"MaxBatch is 1 to {CliEventGroups.MaxBatch}");
        return SubscribeGroup(pattern, (_, _) => Task.CompletedTask, options, new CliEventBatch(maxBatch, async (events, ct) =>
        {
            // The batch runs inside the chain of its first event (an async method, so the chain stays out of the caller's context)
            _chain.Value = events[0];
            await handler(events, ct);
        }));
    }

    private IDisposable SubscribeGroup(string pattern, Func<CliEvent, CancellationToken, Task> handler, CliEventSubscribeOptions options, CliEventBatch? batch = null)
    {
        var name = options.Group!;
        if (!CliEventGroups.IsValidName(name)) throw new ArgumentException($"invalid event group \"{name}\": use <plugin>.<purpose>, such as flows.triggers");
        var maxAttempts = options.MaxAttempts ?? CliEventGroups.DefaultAttempts;
        if (maxAttempts is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(options), "MaxAttempts is 1 to 10");
        var parallel = options.Parallel ?? CliEventGroups.DefaultParallel;
        if (parallel is < 1 or > CliEventGroups.MaxParallel) throw new ArgumentOutOfRangeException(nameof(options), $"Parallel is 1 to {CliEventGroups.MaxParallel}");
        if (options.RatePerSecond is { } rate && !(double.IsFinite(rate) && rate >= CliEventGroupDeclarations.MinRate && rate <= CliEventGroupDeclarations.MaxRate))
            throw new ArgumentOutOfRangeException(nameof(options), $"RatePerSecond is {CliEventGroupDeclarations.MinRate} to {CliEventGroupDeclarations.MaxRate:N0}");
        var pauseEffect = string.IsNullOrWhiteSpace(options.PauseEffect) ? null : options.PauseEffect.Trim()[..Math.Min(options.PauseEffect.Trim().Length, 300)];
        var declaration = new CliEventGroupDeclaration(string.IsNullOrWhiteSpace(options.Title) ? null : options.Title, options.System && CliEventSubscribers.MaySetSystem(options.Source ?? CliEventPublishOptions.CoreSource), options.Purge, pauseEffect);
        var group = new CliEventGroup(name, pattern, maxAttempts, options.Source ?? CliEventPublishOptions.CoreSource, async (e, ct) =>
        {
            // The handler runs inside the event's chain, so what it publishes is caused by it (an async method, so the chain stays out of the caller's context)
            _chain.Value = e;
            await handler(e, ct);
        }, parallel, batch, RatePerSecond: options.RatePerSecond, Declaration: declaration);
        bool started;
        lock (_lock)
        {
            if (_groups.ContainsKey(name)) throw new InvalidOperationException($"the event group {name} is already subscribed in this process");
            _groups[name] = group;
            _groupStat[name] = GroupStatOf(name, group);
            _groupMeta[name] = (declaration.Title, declaration.System, declaration.Purge, declaration.PauseEffect);
            started = _transportStarted;
        }
        if (started) _ = AddGroupWithRetryAsync(group);
        return new GroupSubscription(() =>
        {
            lock (_lock)
            {
                if (!_groups.TryGetValue(name, out var current) || current != group) return;
                _groups.Remove(name);
                _groupMeta.Remove(name);
                // The counter stays (its numbers are the group's history); only a later observation of an unknown group falls back to the core
                _groupStat.TryRemove(name, out _);
            }
            if (_transportStarted) _ = _transport.RemoveGroupAsync(name).ContinueWith(_ => { }, TaskScheduler.Default);
        });
    }

    /// <summary>Adds a group to the running transport; a failure is retried a few times (a database that blinks must not leave the group without a consumer), then logged.</summary>
    private async Task AddGroupWithRetryAsync(CliEventGroup group)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _transport.AddGroupAsync(group);
                return;
            }
            catch (Exception ex)
            {
                lock (_lock)
                    if (!_groups.TryGetValue(group.Name, out var current) || current != group || _stopped) return;
                if (attempt >= 5)
                {
                    _logger.LogError("Adding the event group {Group} failed after {Attempts} attempts: {Failure}", group.Name, attempt, CliLogSafe.Failure(ex));
                    return;
                }
                _logger.LogWarning("Adding the event group {Group} failed (attempt {Attempt}); trying again: {Failure}", group.Name, attempt, CliLogSafe.Failure(ex));
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(5000, 250 * attempt * attempt)), _time);
            }
        }
    }

    private void Unsubscribe(Subscription subscription)
    {
        lock (_lock) _subscriptions = _subscriptions.Where(s => s != subscription).ToArray();
    }

    /// <summary>Logs a refusal once per key per minute (a type published in a loop must not flood the log, which is an event stream too).</summary>
    private void LogOnce(string key, string message, bool error = false)
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (_loggedAt.TryGetValue(key, out var last) && now - last < TimeSpan.FromMinutes(1)) return;
            _loggedAt[key] = now;
        }
        if (error) _logger.LogError("{Message}", message);
        else _logger.LogWarning("{Message}", message);
    }

    /// <summary>
    /// The wire message of an event: one flat JSON object with <c>type</c>, <c>timestamp</c> (ISO 8601 UTC) and the
    /// event's fields (protocol v1).
    /// </summary>
    public static string Serialize(CliEvent cliEvent) => Encoding.UTF8.GetString(SerializeToUtf8Bytes(cliEvent));

    /// <summary>The wire message of an event, UTF-8 encoded (see <see cref="Serialize"/>).</summary>
    public static byte[] SerializeToUtf8Bytes(CliEvent cliEvent)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = CliEventPolicy.WireJson.Encoder }))
        {
            writer.WriteStartObject();
            writer.WriteString("type", cliEvent.Type);
            writer.WriteString("timestamp", FormatTimestamp(cliEvent.Timestamp));
            foreach (var (key, value) in cliEvent.Data)
            {
                if (key is "type" or "timestamp") continue;
                writer.WritePropertyName(key);
                JsonSerializer.Serialize(writer, value, value?.GetType() ?? typeof(object), JsonOptions);
            }
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    /// <summary>ISO 8601 UTC with milliseconds, e.g. <c>2026-11-06T10:15:00.000Z</c>.</summary>
    public static string FormatTimestamp(DateTime timestamp) => CliEventWire.FormatTime(timestamp);

    /// <summary>
    /// The publisher's fields: a dictionary as given, any other object by its JSON (camelCase) properties, with
    /// primitive values as CLR values (string, long, double, bool) and objects or arrays as <see cref="JsonElement"/>s.
    /// </summary>
    private static Dictionary<string, object?> ToFields(object? data)
    {
        switch (data)
        {
            case null:
                return new Dictionary<string, object?>();
            case IEnumerable<KeyValuePair<string, object?>> pairs:
                return pairs.ToDictionary(p => p.Key, p => p.Value);
            case IDictionary dictionary:
            {
                var fields = new Dictionary<string, object?>();
                foreach (DictionaryEntry entry in dictionary)
                    fields[Convert.ToString(entry.Key, CultureInfo.InvariantCulture)!] = entry.Value;
                return fields;
            }
            case JsonObject node:
                return node.ToDictionary(p => p.Key, p => ToValue(JsonSerializer.SerializeToElement(p.Value, JsonOptions)));
            case JsonElement { ValueKind: JsonValueKind.Object } objectElement:
                return objectElement.EnumerateObject().ToDictionary(p => p.Name, p => ToValue(p.Value));
        }

        var element = JsonSerializer.SerializeToElement(data, data.GetType(), JsonOptions);
        if (element.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Event data must be an object or a dictionary", nameof(data));
        return element.EnumerateObject().ToDictionary(p => p.Name, p => ToValue(p.Value));
    }

    private static object? ToValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var l) ? l : (object)value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => value.Clone(),
    };

    /// <summary>Removes a publisher-set <c>timestamp</c> (DateTime, DateTimeOffset, epoch milliseconds or an ISO 8601 string); none is honoured when <paramref name="serverTime"/>.</summary>
    private static DateTime? TakeTimestamp(Dictionary<string, object?> fields, bool serverTime)
    {
        if (!fields.Remove("timestamp", out var value) || serverTime) return null;
        return value switch
        {
            DateTime d => d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : DateTime.SpecifyKind(d, DateTimeKind.Utc),
            DateTimeOffset o => o.UtcDateTime,
            long ms => FromEpoch(ms),
            int ms => FromEpoch(ms),
            // Only an ISO 8601 time is a time: free-form text would reach every socket as the event's time
            string s when s.Length <= 30 && IsoTime().IsMatch(s) && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var o) => o.UtcDateTime,
            _ => null,
        };
    }

    private static DateTime? FromEpoch(long ms) => ms is >= -62135596800000 and <= 253402300799999 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null;

    [System.Text.RegularExpressions.GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,9})?(Z|[+-]\d{2}:\d{2})$")]
    private static partial System.Text.RegularExpressions.Regex IsoTime();

    private sealed class Host(CliEventBus bus) : ICliEventTransportHost
    {
        public string InstanceId => bus.InstanceId;
        public Task DeliverBroadcastAsync(CliEvent e, CancellationToken ct = default) => bus.DeliverFromOtherCopyAsync(e, ct);
        public void LogWarning(string message, Exception? error = null) => bus._logger.LogWarning("{Message}", Safe(message, error));
        public void LogError(string message, Exception? error = null) => bus._logger.LogError("{Message}", Safe(message, error));
        /// <summary>A transport reports with a message and the exception its driver threw, whose text can quote a broker URL or a connection string: the log gets the scrubbed message and the exception's type and scrubbed message, never the object.</summary>
        private static string Safe(string message, Exception? error) => Qodalis.Cli.Secrets.CliLogSafe.Scrub(message) + (error == null ? "" : $" ({error.GetType().Name}: {Qodalis.Cli.Secrets.CliLogSafe.Message(error)})");
        public void HealthOk() => bus.EventsOk();
        public void HealthFailing(string message) => bus.EventsFailed(message);
        public void Observe(string group, CliEventDelivery outcome, CliEvent e, string? error = null) => bus.Observe(group, outcome, e, error);
    }

    private sealed class Subscription(CliEventBus bus, string pattern, Func<CliEvent, CancellationToken, Task> handler) : IDisposable
    {
        public string Pattern { get; } = pattern;
        public required string StatKey { get; init; }
        public required CliSubscriberMeta StatMeta { get; init; }
        public Func<CliEvent, CancellationToken, Task> Handler { get; } = handler;
        public string Source { get; init; } = CliEventPublishOptions.CoreSource;
        public string? Title { get; init; }
        public bool System { get; init; }
        public bool Unlisted { get; init; }

        public void Dispose() => bus.Unsubscribe(this);
    }

    private sealed class SystemEventBus(CliEventBus bus, string source) : ICliEventBus
    {
        public Task PublishAsync(string type, object? data = null, CliEventAudience? audience = null, CancellationToken cancellationToken = default) =>
            bus.PublishAsync(type, data, audience, cancellationToken);

        public Task PublishAsync(string type, object? data, CliEventAudience? audience, CliEventPublishOptions? options, CancellationToken cancellationToken = default) =>
            bus.PublishAsync(type, data, audience, options, cancellationToken);

        public Task PublishCheckedAsync(string type, object? data, CliEventAudience? audience, CliEventPublishOptions? options, CancellationToken cancellationToken = default) =>
            bus.PublishCheckedAsync(type, data, audience, options, cancellationToken);

        public IDisposable Subscribe(string pattern, Func<CliEvent, CancellationToken, Task> handler) => Subscribe(pattern, handler, null);

        public IDisposable Subscribe(string pattern, Func<CliEvent, CancellationToken, Task> handler, CliEventSubscribeOptions? options) =>
            bus.Subscribe(pattern, handler, (options ?? new CliEventSubscribeOptions()) with { Source = options?.Source ?? source, System = true });

        public IDisposable SubscribeBatch(string pattern, Func<IReadOnlyList<CliEvent>, CancellationToken, Task> handler, CliEventSubscribeOptions options) =>
            bus.SubscribeBatch(pattern, handler, options with { Source = options.Source ?? source, System = true });
    }

    private sealed class GroupSubscription(Action dispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) dispose();
        }
    }
}
