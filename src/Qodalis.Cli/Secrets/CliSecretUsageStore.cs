using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Cli.Secrets;

/// <summary>One consumer's use of one secret.</summary>
public sealed record CliSecretUsageRow(string Consumer, string FirstUsedAt, string LastUsedAt, int Count, IReadOnlyDictionary<string, int> Days);

/// <summary>
/// Counts the run-time use of secrets per secret and consumer (<c>plugin:&lt;id&gt;</c>, <c>flow:&lt;id&gt;</c>, <c>setting:...</c>, <c>connection:&lt;name&gt;</c>): the first and last use
/// and a count per day, 90 days, in memory and flushed every minute and at stop. It never holds a value.
/// </summary>
public sealed class CliSecretUsageStore : IDisposable
{
    /// <summary>How long use is kept (days).</summary>
    public const int Days = 90;

    private sealed class Entry
    {
        public string FirstUsedAt = "";
        public string LastUsedAt = "";
        public SortedDictionary<string, int> PerDay = new(StringComparer.Ordinal);
    }

    private readonly string? _file;
    private readonly Func<long> _now;
    private readonly object _lock = new();
    private readonly Dictionary<string, Dictionary<string, Entry>> _data = [];
    private readonly object _flushLock = new();
    private bool _dirty;
    private long _changes;
    private Timer? _timer;

    /// <param name="file">Where the counters are flushed to (<c>&lt;dataDir&gt;/secrets-usage.json</c>); null keeps them in memory.</param>
    public CliSecretUsageStore(string? file, Func<long>? now = null)
    {
        _file = file;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>Reads the file (a missing or damaged one is an empty start) and starts the minute flush.</summary>
    public void Load()
    {
        if (_file != null && File.Exists(_file))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(_file)) is JsonObject { } root && root["items"] is JsonObject items)
                {
                    lock (_lock)
                    {
                        foreach (var (name, consumers) in items)
                        {
                            if (consumers is not JsonObject co) continue;
                            var map = new Dictionary<string, Entry>();
                            foreach (var (consumer, node) in co)
                            {
                                if (node is not JsonObject e || e["lastUsedAt"] is not JsonValue last || !last.TryGetValue<string>(out var lastText) || e["days"] is not JsonObject days) continue;
                                var entry = new Entry { LastUsedAt = lastText, FirstUsedAt = e["firstUsedAt"] is JsonValue f && f.TryGetValue<string>(out var ft) ? ft : lastText };
                                foreach (var (day, count) in days)
                                    if (count is JsonValue cv && cv.TryGetValue<int>(out var n)) entry.PerDay[day] = n;
                                map[consumer] = entry;
                            }
                            if (map.Count > 0) _data[name] = map;
                        }
                    }
                }
            }
            catch (Exception e) when (e is JsonException or IOException or InvalidOperationException or FormatException)
            {
                // A damaged file is the start of new counters
            }
        }
        if (_file != null && _timer == null) _timer = new Timer(_ => Flush(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    private static string IsoOf(long ms) => CliSecretExpiry.Iso(ms);

    public void Record(string name, string consumer)
    {
        var ms = _now();
        var iso = IsoOf(ms);
        var day = iso[..10];
        lock (_lock)
        {
            if (!_data.TryGetValue(name, out var consumers)) _data[name] = consumers = [];
            if (!consumers.TryGetValue(consumer, out var entry)) consumers[consumer] = entry = new Entry { FirstUsedAt = iso, LastUsedAt = iso };
            entry.LastUsedAt = iso;
            entry.PerDay[day] = entry.PerDay.GetValueOrDefault(day) + 1;
            _dirty = true;
            _changes++;
        }
    }

    /// <summary>The consumers of a secret in the kept days, the days older than that dropped, the most recent first.</summary>
    public IReadOnlyList<CliSecretUsageRow> Consumers(string name)
    {
        var cutoff = IsoOf(_now() - Days * CliSecretExpiry.DayMs)[..10];
        var rows = new List<CliSecretUsageRow>();
        lock (_lock)
        {
            if (!_data.TryGetValue(name, out var consumers)) return [];
            foreach (var (consumer, entry) in consumers)
            {
                var days = entry.PerDay.Where(d => string.CompareOrdinal(d.Key, cutoff) > 0).ToDictionary(d => d.Key, d => d.Value);
                var count = days.Values.Sum();
                if (count > 0) rows.Add(new CliSecretUsageRow(consumer, entry.FirstUsedAt, entry.LastUsedAt, count, days));
            }
        }
        rows.Sort((a, b) => a.LastUsedAt != b.LastUsedAt ? string.CompareOrdinal(b.LastUsedAt, a.LastUsedAt) : string.CompareOrdinal(a.Consumer, b.Consumer));
        return rows;
    }

    public string? LastUsedAt(string name) => Consumers(name) is { Count: > 0 } rows ? rows[0].LastUsedAt : null;

    /// <summary>The counters of a renamed secret move with it.</summary>
    public void Rename(string from, string to)
    {
        lock (_lock)
        {
            if (!_data.Remove(from, out var entry)) return;
            _data[to] = entry;
            _dirty = true;
            _changes++;
        }
    }

    public void Forget(string name)
    {
        lock (_lock)
        {
            if (_data.Remove(name))
            {
                _dirty = true;
                _changes++;
            }
        }
    }

    /// <summary>Writes the counters (older days dropped) when something changed.</summary>
    public void Flush()
    {
        if (_file == null) return;
        // One flush at a time (the minute timer and Stop); what is recorded while it writes keeps the file marked as changed
        lock (_flushLock) FlushLocked();
    }

    private void FlushLocked()
    {
        List<string> names;
        long seen;
        lock (_lock)
        {
            if (!_dirty) return;
            seen = _changes;
            names = [.. _data.Keys];
        }
        var items = new JsonObject();
        foreach (var name in names)
        {
            var rows = Consumers(name);
            if (rows.Count == 0) continue;
            var consumers = new JsonObject();
            foreach (var row in rows)
            {
                var days = new JsonObject();
                foreach (var (day, count) in row.Days.OrderBy(d => d.Key, StringComparer.Ordinal)) days[day] = count;
                consumers[row.Consumer] = new JsonObject { ["firstUsedAt"] = row.FirstUsedAt, ["lastUsedAt"] = row.LastUsedAt, ["days"] = days };
            }
            items[name] = consumers;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var tmp = $"{_file}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, new JsonObject { ["format"] = 1, ["items"] = items }.ToJsonString());
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, _file, true);
            lock (_lock)
            {
                if (_changes == seen) _dirty = false;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The next flush tries again
        }
    }

    /// <summary>Ends the minute flush and writes what is left.</summary>
    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        Flush();
    }

    public void Dispose() => Stop();
}
