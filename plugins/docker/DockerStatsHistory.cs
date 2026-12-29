using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Docker;

// The history buffer of container stats and the counter of container events behind the Docker Overview
// (GET /stats/history, GET /events/summary). Pure: no engine, no timer, no clock; the service feeds it and the vectors in
// fixtures/overview drive it directly. The rules are in fixtures/overview/CONTRACT.md. A port of Node's stats-history.ts:
// double arithmetic in the same order, half-up rounding written out (never Math.Round).

/// <summary>A bad query value: the service answers it as a 400.</summary>
public sealed class StatsInputException(string message) : Exception(message)
{
    public int Status => 400;
}

/// <summary>What the buffer keeps of one container's stats (the fields of <see cref="DockerStats"/> it uses).</summary>
public sealed record StatsSampleInput(
    string Id, string Name, double CpuPercent, double MemoryBytes, double MemoryLimitBytes,
    double NetRxBytes, double NetTxBytes, double BlockReadBytes, double BlockWriteBytes);

/// <summary>A query of the history; <c>From</c>, <c>To</c> and <c>Step</c> are numbers or the text of a query string.</summary>
public sealed record StatsHistoryQuery(IReadOnlyList<string>? Ids = null, JsonNode? From = null, JsonNode? To = null, JsonNode? Step = null);

/// <summary>Number formatting of the answers: whole numbers are written without a fraction.</summary>
internal static class StatsJson
{
    public static JsonNode Num(double value) =>
        double.IsFinite(value) && value == Math.Floor(value) && Math.Abs(value) < 9e15 ? JsonValue.Create((long)value) : JsonValue.Create(value);

    public static JsonArray Point(double[] p)
    {
        var array = new JsonArray();
        foreach (var v in p) array.Add(Num(v));
        return array;
    }
}

public sealed partial class DockerStatsHistory(int historyHours)
{
    public const int MaxSeries = 500;
    public const int CompactBucketSeconds = 300;
    private const int CompactAfterSeconds = 3600;
    private const int MaxPointsPerSeries = 240;
    private static readonly double[] StepCandidates = [60, 120, 300, 600, 900, 1800, 3600];

    [GeneratedRegex("^-?[0-9]+\\z")]
    private static partial Regex WholeText();

    /// <summary>The interval the sampler really uses: 0 is off, 1-4 are used as 5.</summary>
    public static int EffectiveInterval(double statsIntervalSeconds)
    {
        var n = Math.Floor(statsIntervalSeconds);
        if (!double.IsFinite(n) || n <= 0) return 0;
        return n < 5 ? 5 : (int)Math.Min(n, int.MaxValue);
    }

    public static double Round2(double x) => Math.Floor(x * 100 + 0.5) / 100;

    public static double RoundInt(double x) => Math.Floor(x + 0.5);

    /// <summary>Folds the points of one bucket into one: means of cpu and memory (rounded), the other values of the newest point.</summary>
    public static double[] FoldPoints(double start, IReadOnlyList<double[]> points)
    {
        double cpu = 0, mem = 0;
        var last = points[0];
        foreach (var p in points)
        {
            cpu += p[1];
            mem += p[2];
            if (p[0] >= last[0]) last = p;
        }
        return [start, Round2(cpu / points.Count), RoundInt(mem / points.Count), last[3], last[4], last[5], last[6], last[7]];
    }

    private sealed class Stored(double[] p, bool raw)
    {
        public double[] P { get; } = p;

        /// <summary>False once the point is the result of a compaction (never folded again).</summary>
        public bool Raw { get; } = raw;
    }

    private sealed class SeriesRecord(string id, string name)
    {
        public string Id { get; } = id;
        public string Name { get; set; } = name;
        public List<Stored> Points { get; set; } = [];
    }

    // insertion order matters: the totals add the series in it, in double arithmetic
    private readonly List<SeriesRecord> _series = [];
    private readonly Dictionary<string, SeriesRecord> _byId = [];
    private readonly object _lock = new();

    public int SeriesCount { get { lock (_lock) return _series.Count; } }

    /// <summary>Whole seconds from a number or the text of a query value; null when absent.</summary>
    private static double? WholeSeconds(JsonNode? value, string name)
    {
        if (value == null) return null;
        var fail = () => new StatsInputException($"{name} must be a whole number of seconds");
        if (value is JsonValue v)
        {
            if (v.GetValueKind() == JsonValueKind.String)
            {
                var text = v.GetValue<string>();
                if (text == "") return null;
                if (!WholeText().IsMatch(text)) throw fail();
                return double.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
            }
            if (v.GetValueKind() == JsonValueKind.Number)
            {
                var n = double.Parse(v.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
                if (!double.IsFinite(n) || n != Math.Floor(n)) throw fail();
                return n;
            }
        }
        throw fail();
    }

    /// <summary>Adds one point per sample at <paramref name="t"/> (a container beyond <see cref="MaxSeries"/> series is not tracked).</summary>
    public void Record(double t, IEnumerable<StatsSampleInput> samples)
    {
        lock (_lock)
        {
            foreach (var s in samples)
            {
                if (!_byId.TryGetValue(s.Id, out var record))
                {
                    if (_series.Count >= MaxSeries) continue;
                    record = new SeriesRecord(s.Id, s.Name);
                    _series.Add(record);
                    _byId[s.Id] = record;
                }
                record.Name = s.Name;
                record.Points.Add(new Stored([t, s.CpuPercent, s.MemoryBytes, s.MemoryLimitBytes, s.NetRxBytes, s.NetTxBytes, s.BlockReadBytes, s.BlockWriteBytes], true));
            }
        }
    }

    /// <summary>Folds the whole 300 s buckets that ended more than an hour before <paramref name="now"/>, once.</summary>
    public void Compact(double now)
    {
        lock (_lock)
        {
            var limit = now - CompactAfterSeconds;
            foreach (var record in _series)
            {
                var output = new List<Stored>();
                var group = new List<double[]>();
                double groupStart = 0;
                void Flush()
                {
                    if (group.Count > 0) output.Add(new Stored(FoldPoints(groupStart, group), false));
                    group = [];
                }
                foreach (var stored in record.Points)
                {
                    var start = Math.Floor(stored.P[0] / CompactBucketSeconds) * CompactBucketSeconds;
                    if (stored.Raw && start + CompactBucketSeconds <= limit)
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
                record.Points = output;
            }
        }
    }

    /// <summary>Drops the points older than the history and the series left without points.</summary>
    public void Drop(double now)
    {
        lock (_lock)
        {
            var limit = now - historyHours * 3600.0;
            foreach (var record in _series) record.Points = record.Points.Where(s => s.P[0] >= limit).ToList();
            foreach (var gone in _series.Where(r => r.Points.Count == 0).ToList())
            {
                _series.Remove(gone);
                _byId.Remove(gone.Id);
            }
        }
    }

    /// <summary>One tick: record, then compact and drop with <c>now</c> = <paramref name="t"/>.</summary>
    public void Tick(double t, IEnumerable<StatsSampleInput> samples)
    {
        // the lock is re-entrant: a reader never sees the buffer between the three steps
        lock (_lock)
        {
            Record(t, samples);
            Compact(t);
            Drop(t);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _series.Clear();
            _byId.Clear();
        }
    }

    /// <summary>The answer of <c>GET /stats/history</c> (without <c>host</c>); throws <see cref="StatsInputException"/> for a bad query.</summary>
    public JsonObject Answer(StatsHistoryQuery query, double now, double statsIntervalSeconds)
    {
        var intervalSeconds = EffectiveInterval(statsIntervalSeconds);
        var to = WholeSeconds(query.To, "to") ?? now;
        var from = WholeSeconds(query.From, "from") ?? to - 3600;
        var explicitStep = WholeSeconds(query.Step, "step");
        if (explicitStep is < 1 or > 86400) throw new StatsInputException("step must be a whole number of seconds from 1 to 86400");
        if (from >= to) throw new StatsInputException("from must be before to");
        from = Math.Max(from, now - historyHours * 3600.0);
        double step = explicitStep ?? FirstStep(intervalSeconds > 0 ? intervalSeconds : 30, to - from);

        JsonObject Base(bool enabled, JsonArray series, JsonArray totals) => new()
        {
            ["enabled"] = enabled,
            ["intervalSeconds"] = intervalSeconds,
            ["from"] = StatsJson.Num(from),
            ["to"] = StatsJson.Num(to),
            ["step"] = StatsJson.Num(step),
            ["series"] = series,
            ["totals"] = totals,
        };
        if (intervalSeconds == 0) return Base(false, [], []);

        var wanted = query.Ids is { Count: > 0 } ? query.Ids : null;
        bool Matches(SeriesRecord record) =>
            wanted == null || wanted.Any(r => record.Id == r || (r.Length >= 12 && record.Id.StartsWith(r, StringComparison.Ordinal)) || record.Name == r);

        var matching = new List<(string Id, string Name, List<double[]> Points)>();
        var totalsByBucket = new Dictionary<double, List<double[]>>();
        lock (_lock)
        {
            foreach (var record in _series)
            {
                var folded = FoldRange(record, from, to, step);
                if (folded.Count == 0) continue;
                foreach (var p in folded)
                {
                    if (!totalsByBucket.TryGetValue(p[0], out var list)) totalsByBucket[p[0]] = list = [];
                    list.Add(p);
                }
                if (Matches(record)) matching.Add((record.Id, record.Name, folded));
            }
        }
        matching.Sort((a, b) =>
        {
            var c = string.CompareOrdinal(a.Name, b.Name);
            return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
        });
        var series = new JsonArray();
        foreach (var m in matching)
        {
            var points = new JsonArray();
            foreach (var p in m.Points) points.Add(StatsJson.Point(p));
            series.Add(new JsonObject { ["id"] = m.Id, ["name"] = m.Name, ["points"] = points });
        }
        var totals = new JsonArray();
        foreach (var t in totalsByBucket.Keys.Order())
        {
            var sum = new double[] { t, 0, 0, 0, 0, 0, 0, 0 };
            foreach (var p in totalsByBucket[t])
                foreach (var i in new[] { 1, 2, 4, 5, 6, 7 }) sum[i] += p[i];
            sum[1] = Round2(sum[1]);
            totals.Add(StatsJson.Point(sum));
        }
        return Base(true, series, totals);
    }

    private static double FirstStep(double interval, double span)
    {
        if (span / interval <= MaxPointsPerSeries) return interval;
        foreach (var s in StepCandidates)
            if (span / s <= MaxPointsPerSeries) return s;
        return 3600;
    }

    private static List<double[]> FoldRange(SeriesRecord record, double from, double to, double step)
    {
        var buckets = new Dictionary<double, List<double[]>>();
        foreach (var stored in record.Points)
        {
            var p = stored.P;
            if (p[0] < from || p[0] > to) continue;
            var start = Math.Floor(p[0] / step) * step;
            if (!buckets.TryGetValue(start, out var list)) buckets[start] = list = [];
            list.Add(p);
        }
        return buckets.Keys.Order().Select(start => FoldPoints(start, buckets[start])).ToList();
    }

    /// <summary>The upper bound of <c>hours</c> and the error text of <c>GET /events/summary</c>.</summary>
    public static int ParseSummaryHours(JsonNode? value, int limit, int defaultHours)
    {
        if (value == null) return Math.Min(defaultHours, limit);
        var fail = () => new StatsInputException($"hours must be a whole number from 1 to {limit}");
        double n;
        if (value is JsonValue v && v.GetValueKind() == JsonValueKind.String)
        {
            var text = v.GetValue<string>();
            if (text == "") return Math.Min(defaultHours, limit);
            if (!text.All(char.IsAsciiDigit)) throw fail();
            n = double.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (value is JsonValue num && num.GetValueKind() == JsonValueKind.Number) n = double.Parse(num.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
        else throw fail();
        if (!double.IsFinite(n) || n != Math.Floor(n) || n < 1 || n > limit) throw fail();
        return (int)n;
    }
}

/// <summary>An event as the counter reads it (<c>Time</c> in epoch seconds).</summary>
public sealed record CountedEvent(double Time, string Type, string Action, string Id, IReadOnlyDictionary<string, string> Attributes);

/// <summary>Per host and per hour (UTC), the container events by action, and per container the same counts.</summary>
public sealed class DockerEventCounter(int historyHours)
{
    public static readonly string[] Actions = ["start", "stop", "die", "oom", "restart", "health_status"];
    public const int MaxSummaryContainers = 20;

    private sealed class HourRecord
    {
        public int[] Total { get; } = new int[6];
        public Dictionary<string, int[]> Containers { get; } = [];
    }

    private readonly Dictionary<double, HourRecord> _hours = [];
    private readonly Dictionary<string, string> _names = [];
    private readonly object _lock = new();

    /// <summary>The index in <see cref="Actions"/> of an event's action text, or -1 when it is not counted.</summary>
    public static int CountedAction(string action) => action switch
    {
        "start" => 0,
        "stop" => 1,
        "die" => 2,
        "oom" => 3,
        "restart" => 4,
        _ => action.StartsWith("health_status", StringComparison.Ordinal) ? 5 : -1,
    };

    /// <summary>Counts the container events that are of a counted action and not of a hidden container.</summary>
    public void Add(IEnumerable<CountedEvent> events, IEnumerable<string>? hidden = null)
    {
        var hiddenIds = new HashSet<string>(hidden ?? []);
        lock (_lock)
        {
            foreach (var e in events)
            {
                if (e.Type != "container" || hiddenIds.Contains(e.Id)) continue;
                var action = CountedAction(e.Action);
                if (action < 0) continue;
                var hour = Math.Floor(e.Time / 3600) * 3600;
                if (!_hours.TryGetValue(hour, out var record)) _hours[hour] = record = new HourRecord();
                record.Total[action]++;
                if (!record.Containers.TryGetValue(e.Id, out var own)) record.Containers[e.Id] = own = new int[6];
                own[action]++;
                _names[e.Id] = e.Attributes != null && e.Attributes.TryGetValue("name", out var name) ? name : "";
            }
        }
    }

    /// <summary>Drops the hours older than the history (the window is <c>historyHours</c> hours ending with the hour of <paramref name="now"/>).</summary>
    public void Drop(double now)
    {
        lock (_lock)
        {
            var oldest = Math.Floor(now / 3600) * 3600 - (historyHours - 1) * 3600.0;
            foreach (var hour in _hours.Keys.Where(h => h < oldest).ToList()) _hours.Remove(hour);
            var alive = _hours.Values.SelectMany(r => r.Containers.Keys).ToHashSet();
            foreach (var id in _names.Keys.Where(id => !alive.Contains(id)).ToList()) _names.Remove(id);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _hours.Clear();
            _names.Clear();
        }
    }

    /// <summary>The answer of <c>GET /events/summary</c> (without <c>host</c>) for the last <paramref name="hours"/> hours.</summary>
    public JsonObject Summary(double now, int hours)
    {
        var currentHour = Math.Floor(now / 3600) * 3600;
        var first = currentHour - (hours - 1) * 3600.0;
        var buckets = new JsonArray();
        var perContainer = new Dictionary<string, int[]>();
        var order = new List<string>();
        lock (_lock)
        {
            for (var hour = first; hour <= currentHour; hour += 3600)
            {
                _hours.TryGetValue(hour, out var record);
                var bucket = new JsonObject { ["t"] = StatsJson.Num(hour) };
                for (var i = 0; i < Actions.Length; i++) bucket[Actions[i]] = record?.Total[i] ?? 0;
                buckets.Add(bucket);
                if (record == null) continue;
                foreach (var (id, counts) in record.Containers)
                {
                    if (!perContainer.TryGetValue(id, out var sum))
                    {
                        perContainer[id] = sum = new int[6];
                        order.Add(id);
                    }
                    for (var i = 0; i < 6; i++) sum[i] += counts[i];
                }
            }
            var containers = order.Select(id => (Id: id, Name: _names.GetValueOrDefault(id, ""), Counts: perContainer[id])).ToList();
            containers.Sort((a, b) =>
            {
                var c = b.Counts[3].CompareTo(a.Counts[3]);
                if (c == 0) c = b.Counts[2].CompareTo(a.Counts[2]);
                if (c == 0) c = b.Counts[4].CompareTo(a.Counts[4]);
                if (c == 0) c = string.CompareOrdinal(a.Name, b.Name);
                if (c == 0) c = string.CompareOrdinal(a.Id, b.Id);
                return c;
            });
            var list = new JsonArray();
            foreach (var c in containers.Take(MaxSummaryContainers))
            {
                var item = new JsonObject { ["id"] = c.Id, ["name"] = c.Name };
                for (var i = 0; i < Actions.Length; i++) item[Actions[i]] = c.Counts[i];
                list.Add(item);
            }
            return new JsonObject
            {
                ["hours"] = hours,
                ["from"] = StatsJson.Num(first),
                ["to"] = StatsJson.Num(currentHour + 3600),
                ["step"] = 3600,
                ["actions"] = new JsonArray(Actions.Select(a => (JsonNode)a).ToArray()),
                ["buckets"] = buckets,
                ["containers"] = list,
            };
        }
    }
}
