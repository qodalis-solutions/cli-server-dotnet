using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Docker;

/// <summary>What one tick of a host's sampler did.</summary>
public enum SampleResult
{
    Ok,
    Failed,
    Skipped,
    Off,
}

// The stats sampler, GET /stats/history and GET /events/summary behind the Docker Overview (fixtures/overview/CONTRACT.md).
public sealed partial class DockerService
{
    /// <summary>After this many failed ticks in a row a host is tried only every <c>max(interval, 300)</c> seconds.</summary>
    private const int SamplerFailures = 3;

    private const int SamplerBackoffSeconds = 300;

    /// <summary>How often the sampler looks at the settings (a change restarts it).</summary>
    private static readonly TimeSpan SamplerWatch = TimeSpan.FromSeconds(5);

    /// <summary>What the sampler keeps of one host.</summary>
    private sealed class HostSampler(int historyHours)
    {
        public DockerStatsHistory History { get; } = new(historyHours);
        public DockerEventCounter Counter { get; } = new(historyHours);

        /// <summary>The raw engine sample of each container of the previous tick.</summary>
        public Dictionary<string, JsonNode> Previous { get; set; } = [];

        public bool Running { get; set; }
        public int Failures { get; set; }

        /// <summary><c>t</c> of the last attempt, and the last second whose events were read.</summary>
        public double? LastAttempt { get; set; }

        public double? LastEvents { get; set; }
        public Timer? Timer { get; set; }
    }

    private readonly Dictionary<string, HostSampler> _samplers = [];
    private readonly object _samplerLock = new();
    private string _samplerKey = "";
    private Timer? _watcher;
    private bool _started;

    private int StatsInterval => DockerStatsHistory.EffectiveInterval(Settings.StatsIntervalSeconds);

    private int HistoryHours
    {
        get
        {
            var n = Math.Floor(Settings.StatsHistoryHours);
            return double.IsFinite(n) ? (int)Math.Min(168, Math.Max(1, n)) : 24;
        }
    }

    private double NowSeconds() => Clock.ToUnixTimeSeconds();

    /// <summary>The sampler's state of a host (created on first use). Call under <see cref="_samplerLock"/>.</summary>
    private HostSampler SamplerOf(string name)
    {
        if (!_samplers.TryGetValue(name, out var state)) _samplers[name] = state = new HostSampler(HistoryHours);
        return state;
    }

    private HostSampler Sampler(string name)
    {
        lock (_samplerLock) return SamplerOf(name);
    }

    /// <summary>Starts the sampler: one timer per host, restarted (with empty buffers) when a stats setting or the host list changes. Never throws.</summary>
    public void StartSampler()
    {
        lock (_samplerLock)
        {
            _started = true;
            SyncSampler();
            _watcher ??= new Timer(_ => SyncSampler(), null, SamplerWatch, SamplerWatch);
        }
    }

    public void StopSampler()
    {
        lock (_samplerLock)
        {
            _started = false;
            _watcher?.Dispose();
            _watcher = null;
            StopTimers();
            _samplers.Clear();
            _samplerKey = "";
        }
    }

    /// <summary>The hosts that have a sampler timer (tests).</summary>
    public IReadOnlyList<string> SamplerTimers()
    {
        lock (_samplerLock) return _samplers.Where(s => s.Value.Timer != null).Select(s => s.Key).Order(StringComparer.Ordinal).ToList();
    }

    private void StopTimers()
    {
        foreach (var state in _samplers.Values) state.Timer?.Dispose();
    }

    /// <summary>Applies a change of <c>statsIntervalSeconds</c>, <c>statsHistoryHours</c> or of the hosts: empty buffers, new timers. A bad configuration means no sampling until a later sync succeeds; nothing is thrown.</summary>
    private void SyncSampler()
    {
        lock (_samplerLock)
        {
            try
            {
                ApplySampler();
            }
            catch (Exception)
            {
                StopTimers();
                _samplers.Clear();
                _samplerKey = "";
            }
        }
    }

    private void ApplySampler()
    {
        var interval = StatsInterval;
        var hosts = Hosts.Configs().Keys.ToList();
        var key = System.Text.Json.JsonSerializer.Serialize(new object[] { interval, HistoryHours, hosts });
        if (key == _samplerKey) return;
        StopTimers();
        _samplers.Clear();
        _samplerKey = key;
        if (interval == 0 || !_started) return;
        foreach (var name in hosts)
        {
            var state = SamplerOf(name);
            var period = TimeSpan.FromSeconds(interval);
            state.Timer = new Timer(_ => _ = TickSafeAsync(name), null, period, period);
        }
    }

    private async Task TickSafeAsync(string name)
    {
        try
        {
            await SampleTickAsync(name).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // a timer never throws
        }
    }

    /// <summary>
    /// One tick of a host's sampler (the timer calls it; tests call it directly): one engine sample of each running, visible
    /// container, a point for those with a previous sample, then the events of the seconds since the previous read. A failing
    /// tick records nothing and never throws; after 3 failures in a row the host is tried only every max(interval, 300) seconds.
    /// </summary>
    public async Task<SampleResult> SampleTickAsync(string? hostName = null, CancellationToken ct = default)
    {
        HostSampler state;
        DockerHostContext h;
        double t;
        int interval;
        try
        {
            interval = StatsInterval;
            if (interval == 0) return SampleResult.Off;
            h = Host(hostName);
            SyncSampler();
            state = Sampler(h.Name);
            t = NowSeconds();
        }
        catch (Exception)
        {
            return SampleResult.Failed;
        }
        lock (_samplerLock)
        {
            if (state.Running) return SampleResult.Skipped;
            if (state.Failures >= SamplerFailures && state.LastAttempt != null && t < state.LastAttempt + Math.Max(interval, SamplerBackoffSeconds)) return SampleResult.Skipped;
            state.Running = true;
            state.LastAttempt = t;
        }
        try
        {
            List<JsonNode> running;
            try
            {
                running = Visible(await AllRawContainersAsync(h, false, ct: ct).ConfigureAwait(false)).Where(c => Raw.Str(c["State"]) == "running").ToList();
            }
            catch (Exception)
            {
                lock (_samplerLock) state.Failures++;
                return SampleResult.Failed;
            }
            lock (_samplerLock) state.Failures = 0;
            var previous = state.Previous;
            async Task<(string Id, JsonNode? Raw, DockerStats? Stats)> One(JsonNode c)
            {
                var id = Raw.Str(c["Id"]);
                try
                {
                    var raw = await h.Client.JsonAsync("GET", $"/containers/{id}/stats", new EngineRequestOptions { Query = Q(("stream", 0), ("one-shot", 1)), Timeout = TimeSpan.FromSeconds(30) }, ct).ConfigureAwait(false) ?? new JsonObject();
                    return (id, raw, previous.TryGetValue(id, out var before) ? DockerShapes.MapStats(id, DockerShapes.ContainerName(c), before, raw) : null);
                }
                catch (Exception)
                {
                    // a container that stopped between the list and the sample: no point, no remembered sample
                    return (id, null, null);
                }
            }
            var current = new Dictionary<string, JsonNode>();
            var samples = new List<StatsSampleInput>();
            for (var i = 0; i < running.Count; i += StatsAtATime)
            {
                foreach (var (id, raw, stats) in await Task.WhenAll(running.Skip(i).Take(StatsAtATime).Select(One)).ConfigureAwait(false))
                {
                    if (raw != null) current[id] = raw;
                    if (stats != null)
                        samples.Add(new StatsSampleInput(stats.Id, stats.Name, stats.CpuPercent, stats.MemoryBytes, stats.MemoryLimitBytes, stats.NetRxBytes, stats.NetTxBytes, stats.BlockReadBytes, stats.BlockWriteBytes));
                }
            }
            state.Previous = current;
            state.History.Tick(t, samples);
            await CountEventsAsync(h, state, t, ct).ConfigureAwait(false);
            return SampleResult.Ok;
        }
        catch (Exception)
        {
            lock (_samplerLock) state.Failures++;
            return SampleResult.Failed;
        }
        finally
        {
            lock (_samplerLock) state.Running = false;
        }
    }

    /// <summary>Reads the engine's events of the seconds after the previous read up to <c>t - 1</c> and counts them (a failure leaves them for the next tick).</summary>
    private async Task CountEventsAsync(DockerHostContext h, HostSampler state, double t, CancellationToken ct)
    {
        // the tick's own second is read by the next tick
        var since = (state.LastEvents ?? t - HistoryHours * 3600.0 - 1) + 1;
        var until = t - 1;
        if (until < since) return;
        try
        {
            var (events, hidden) = await ReadCountedEventsAsync(h, since, until, ct).ConfigureAwait(false);
            state.Counter.Add(events, hidden);
            state.Counter.Drop(t);
            state.LastEvents = until;
        }
        catch (Exception)
        {
            // the next tick reads from the same since
        }
    }

    /// <summary>The counted-event candidates between two instants and the ids of the hidden containers.</summary>
    private async Task<(List<CountedEvent> Events, List<string> Hidden)> ReadCountedEventsAsync(DockerHostContext h, double since, double until, CancellationToken ct)
    {
        var res = await h.Client.RequestAsync("GET", "/events", new EngineRequestOptions { Query = Q(("since", (long)since), ("until", (long)until)), Timeout = TimeSpan.FromSeconds(30) }, ct).ConfigureAwait(false);
        var hidden = await HiddenIdsAsync(h, ct).ConfigureAwait(false);
        var events = ParseEvents(Encoding.UTF8.GetString(res.Body))
            .Where(e => !string.IsNullOrEmpty(e.Time) && !IsHiddenEvent(e, hidden))
            .Select(e => new CountedEvent(DateTimeOffset.Parse(e.Time!, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeSeconds(), e.Type, e.Action, e.Id, e.Attributes))
            .ToList();
        return (events, hidden.ToList());
    }

    private static T InputError<T>(Func<T> fn)
    {
        try
        {
            return fn();
        }
        catch (StatsInputException ex)
        {
            throw new DockerEngineException(ex.Status, ex.Message);
        }
    }

    private static JsonObject WithHost(string host, JsonObject answer)
    {
        var result = new JsonObject { ["host"] = host };
        foreach (var (key, value) in answer.ToList())
        {
            answer.Remove(key);
            result[key] = value;
        }
        return result;
    }

    /// <summary><c>GET /stats/history</c>: the answer of the host's history buffer (CONTRACT.md section 4).</summary>
    public Task<JsonObject> StatsHistoryAsync(string? hostName, IReadOnlyList<string>? ids = null, string? from = null, string? to = null, string? step = null)
    {
        if (ids != null && ids.Count > MaxStatsIds) throw new DockerEngineException(400, $"too many ids ({MaxStatsIds} at most)");
        var h = Host(hostName);
        SyncSampler();
        var state = Sampler(h.Name);
        var query = new StatsHistoryQuery(ids, Text(from), Text(to), Text(step));
        return Task.FromResult(WithHost(h.Name, InputError(() => state.History.Answer(query, NowSeconds(), StatsInterval))));
    }

    private static JsonNode? Text(string? value) => value == null ? null : JsonValue.Create(value);

    /// <summary><c>GET /events/summary</c>: counted container events per hour (the sampler's counter, or on demand when it is off).</summary>
    public async Task<JsonObject> EventsSummaryAsync(string? hostName, string? hoursText = null, CancellationToken ct = default)
    {
        var h = Host(hostName);
        SyncSampler();
        var on = StatsInterval > 0;
        var keep = HistoryHours;
        var limit = on ? keep : Math.Min(24, keep);
        var hours = InputError(() => DockerStatsHistory.ParseSummaryHours(Text(hoursText), limit, 24));
        var now = NowSeconds();
        if (on) return WithHost(h.Name, Sampler(h.Name).Counter.Summary(now, hours));
        // the sampler is off: count the engine's events of the whole hours of the window now
        var first = Math.Floor(now / 3600) * 3600 - (hours - 1) * 3600.0;
        var (events, hidden) = await ReadCountedEventsAsync(h, first, now, ct).ConfigureAwait(false);
        var counter = new DockerEventCounter(hours);
        counter.Add(events, hidden);
        return WithHost(h.Name, counter.Summary(now, hours));
    }
}
