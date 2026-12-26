using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Events;

/// <summary>What a copy says about itself and its transport, from the host.</summary>
public sealed class CliCopiesSource
{
    public required string Version { get; init; }
    public string Role { get; init; } = "all";
    public string? Host { get; init; }
    public required Func<IReadOnlyList<string>> Plugins { get; init; }

    /// <summary>What this copy runs (<c>null</c>: the plugin is not mounted here).</summary>
    public required Func<(bool? Jobs, bool? Flows, bool? Outbox)> Runs { get; init; }

    public required Func<IReadOnlyList<CliHeartbeatHealth>> Failing { get; init; }
    public required Func<(double? Cpu, double? Memory)> Status { get; init; }

    /// <summary>The cores this process may use (what to divide <c>status.cpu</c> by for a share of the machine).</summary>
    public Func<int?> Cores { get; init; } = () => Math.Max(1, Environment.ProcessorCount);

    /// <summary>The events service is failing now.</summary>
    public required Func<bool> EventsFailing { get; init; }

    /// <summary>Reports a problem as a health entry (failing) or its end.</summary>
    public Action<string, string, bool, string?>? Report { get; init; }
}

/// <summary>One copy as <c>GET /status/copies</c> lists it.</summary>
public sealed record CliCopyInfo(string InstanceId, bool Self, string Role, string Version, string StartedAt, string Host, int HeartbeatAge, IReadOnlyList<string> Plugins, CliHeartbeatRuns Runs,
    IReadOnlyList<CliHeartbeatHealth> Health, double? Cpu, double? Memory, int? Cores = null);

/// <summary>Keeps the last heartbeat of every copy, publishes this copy's, and finds what is wrong with the set (contract 29.1).</summary>
public sealed class CliCopiesService : IDisposable
{
    private readonly CliEventBus _bus;
    private readonly CliCopiesSource _source;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Dictionary<string, (CliHeartbeat Heartbeat, long At)> _seen = new(StringComparer.Ordinal);
    private readonly CliProblemTracker _tracker = new();
    private readonly SemaphoreSlim _beat = new(1, 1);
    private ITimer? _timer;
    private IDisposable? _subscription;
    private long _startedAt;
    private long _dropped;
    private int _ticking;
    private (double? Cpu, double? Memory) _status;
    private HashSet<string> _reportedKeys = new(StringComparer.Ordinal);

    public CliCopiesService(CliEventBus bus, CliCopiesSource source)
    {
        _bus = bus;
        _source = source;
        _time = bus.Time;
        _startedAt = Now();
        Host = CliCopyHeartbeats.Clean(JsonValue.Create(source.Host ?? Environment.MachineName));
        bus.ConsumersOf = ConsumersOf;
        bus.ConsumersSnapshot = () => { var heartbeats = Heartbeats(); return group => CliCopyProblems.ConsumersOf(heartbeats, group); };
    }

    /// <summary>This copy's host name.</summary>
    public string Host { get; }

    public string InstanceId => _bus.InstanceId;

    private long Now() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Starts listening to the other copies and sending this copy's heartbeat.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_timer != null) return;
            _startedAt = Now();
            _subscription = _bus.SubscribeUnlisted(CliCopyLimits.HeartbeatEvent, (e, _) =>
            {
                Receive(e);
                return Task.CompletedTask;
            });
            var every = TimeSpan.FromMilliseconds(CliCopyLimits.HeartbeatMs);
            _timer = _time.CreateTimer(_ =>
            {
                if (Volatile.Read(ref _ticking) == 0) _ = TickAsync();
            }, null, every, every);
        }
        _ = TickAsync();
    }

    public void Stop()
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _timer = null;
            _subscription?.Dispose();
            _subscription = null;
        }
    }

    public void Dispose() => Stop();

    /// <summary>This copy's heartbeat now.</summary>
    public CliHeartbeat Build()
    {
        var groups = new List<CliHeartbeatGroup>();
        var types = new List<(string Type, double Published)>();
        double published = 0, delivered = 0, failed = 0;
        if (_bus.Stats is { } stats)
        {
            var t = stats.Totals();
            (published, delivered, failed) = (t.Published, t.Delivered, t.Failed);
            var byGroup = new Dictionary<string, CliHeartbeatGroup>(StringComparer.Ordinal);
            foreach (var c in stats.AllSubscribers())
            {
                var group = c.Meta.Group;
                if (c.Meta.Kind != CliEventSubscriberKinds.Handler || string.IsNullOrEmpty(group)) continue;
                var at = byGroup.GetValueOrDefault(group) ?? new(group, 0, 0, 0, 0);
                byGroup[group] = new(group, at.Delivered + Interlocked.Read(ref c.Delivered), at.Failed + Interlocked.Read(ref c.Failed), at.Retried + Interlocked.Read(ref c.Retried), at.Dead + Interlocked.Read(ref c.DeadLettered));
            }
            groups.AddRange(byGroup.Values.Take(CliCopyLimits.Groups));
            types.AddRange(stats.AllTypes().Select(c => (c.Type, (double)Interlocked.Read(ref c.Published))).Where(c => c.Item2 > 0)
                .OrderByDescending(c => c.Item2).ThenBy(c => c.Type, StringComparer.Ordinal).Take(CliCopyLimits.Types));
        }
        var runs = _source.Runs();
        // Sampled once per beat, never when an answer is built: a read right after another measures the time between two calls, not the interval (section 32)
        (double? Cpu, double? Memory) status;
        lock (_lock) status = _status;
        return new CliHeartbeat(_bus.InstanceId, _source.Role, _source.Version, CliCopyHeartbeats.Iso(DateTimeOffset.FromUnixTimeMilliseconds(_startedAt)), Host,
            [.. _source.Plugins().Take(CliCopyLimits.Plugins)],
            new CliHeartbeatRuns(runs.Jobs, runs.Flows, runs.Outbox, [.. _bus.ConsumedGroups().Take(CliCopyLimits.Groups)]),
            [.. _source.Failing().Take(CliCopyLimits.Health)], status.Cpu, status.Memory, published, delivered, failed, groups, types, _source.Cores());
    }

    /// <summary>A heartbeat from the transport: dropped (and counted) when it is not valid. Data from a peer is untrusted.</summary>
    private void Receive(CliEvent e)
    {
        JsonNode raw;
        int bytes;
        try
        {
            raw = CliEventWire.DataToJson(e.Data);
            bytes = CliCopyHeartbeats.SizeOf(raw);
        }
        catch
        {
            Interlocked.Increment(ref _dropped);
            return;
        }
        var (heartbeat, _) = CliCopyHeartbeats.Validate(raw, bytes);
        if (heartbeat == null)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }
        // This copy's own numbers are read live; another copy cannot claim this id
        if (heartbeat.InstanceId == _bus.InstanceId) return;
        var now = Now();
        lock (_lock)
        {
            Expire(now);
            // Full of copies: the stalest goes, a new copy is never refused (section 32)
            if (!_seen.ContainsKey(heartbeat.InstanceId) && _seen.Count >= CliCopyLimits.MaxCopies)
            {
                _seen.Remove(_seen.MinBy(s => s.Value.At).Key);
            }
            _seen[heartbeat.InstanceId] = (heartbeat, now);
        }
    }

    private void Expire(long now)
    {
        foreach (var (id, s) in _seen.Where(s => now - s.Value.At > CliCopyLimits.CopyTtlMs).ToList()) _seen.Remove(id);
    }

    /// <summary>The heartbeats of the copies seen in the last 2 minutes, this copy's (built now) first.</summary>
    public IReadOnlyList<CliHeartbeat> Heartbeats()
    {
        var own = Build();
        lock (_lock)
        {
            Expire(Now());
            return [own, .. _seen.Values.Select(s => s.Heartbeat)];
        }
    }

    /// <summary>One copy's heartbeat; null when unknown.</summary>
    public CliHeartbeat? HeartbeatOf(string instanceId)
    {
        if (instanceId == _bus.InstanceId) return Build();
        lock (_lock)
        {
            Expire(Now());
            return _seen.TryGetValue(instanceId, out var s) ? s.Heartbeat : null;
        }
    }

    /// <summary>The copies, this one first, then by start time.</summary>
    public IReadOnlyList<CliCopyInfo> Copies()
    {
        var now = Now();
        var own = Build();
        CliCopyInfo Info(CliHeartbeat hb, bool self, long at) => new(hb.InstanceId, self, hb.Role, hb.Version, hb.StartedAt, hb.Host, self ? 0 : (int)Math.Max(0, Math.Round((now - at) / 1000.0, MidpointRounding.AwayFromZero)),
            hb.Plugins, hb.Runs, hb.Health, hb.Cpu, hb.Memory, hb.Cores);
        List<CliCopyInfo> others;
        lock (_lock)
        {
            Expire(now);
            others = [.. _seen.Values.Select(s => Info(s.Heartbeat, false, s.At))];
        }
        others.Sort((a, b) => { var c = string.CompareOrdinal(a.StartedAt, b.StartedAt); return c != 0 ? c : string.CompareOrdinal(a.InstanceId, b.InstanceId); });
        return [Info(own, true, now), .. others];
    }

    public int ConsumersOf(string group) => CliCopyProblems.ConsumersOf(Heartbeats(), group);

    /// <summary>Heartbeats dropped for being too large, malformed or over the cap of copies.</summary>
    public long DroppedHeartbeats => Interlocked.Read(ref _dropped);

    public IReadOnlyList<CliCopyProblem> Problems() => _tracker.Current();

    /// <summary>One beat: sends the heartbeat (not on the memory transport: one copy) and looks at the set. Beats never overlap: a call waits for the one running.</summary>
    public async Task TickAsync()
    {
        await _beat.WaitAsync();
        Volatile.Write(ref _ticking, 1);
        try
        {
            var sampled = _source.Status();
            lock (_lock) _status = sampled;
            if (_bus.TransportName != "memory")
            {
                // A heartbeat is internal data: never audited, never counted as an error when the transport is away
                try
                {
                    await _bus.PublishAsync(CliCopyLimits.HeartbeatEvent, Build().ToJson().ToDictionary(p => p.Key, p => (object?)p.Value));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                }
            }
            await LookAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The next beat tries again
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
            _beat.Release();
        }
    }

    /// <summary>Waits until the beat that is running ends (tests move the clock, then wait here).</summary>
    internal async Task SettleAsync()
    {
        await _beat.WaitAsync();
        _beat.Release();
    }

    private async Task LookAsync()
    {
        var now = Now();
        List<string> backlog = [];
        var transportDown = false;
        try
        {
            backlog = [.. (await _bus.TransportStatsAsync()).Groups.Where(g => g.Pending > 0 && !CliEventBus.IsInstanceGroup(g.Group)).Select(g => g.Group)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            transportDown = true;
        }
        var problems = _tracker.Observe(now, _startedAt, transportDown || _source.EventsFailing(), Heartbeats(), backlog);
        var keys = problems.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        if (_source.Report is { } report)
        {
            foreach (var p in problems) report(p.Key, p.Title, true, p.Detail);
            foreach (var key in _reportedKeys.Where(k => !keys.Contains(k))) report(key, key, false, null);
        }
        _reportedKeys = keys;
    }
}
