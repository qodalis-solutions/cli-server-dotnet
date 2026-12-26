using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Events;

/// <summary>A line from another copy, as the logs page shows it.</summary>
public sealed record CliRemoteLogEntry(DateTime Timestamp, string Level, string Message, string Source, string Copy, string InstanceId);

/// <summary>
/// Forwards this copy's warnings and errors to the other copies and shows theirs (contract 29.1). Only on a shared transport. A forwarded line is never forwarded again, and a
/// copy that sends more than 20 lines a second is cut off (on both sides).
/// </summary>
public sealed class CliRemoteLogs(CliEventBus bus, Func<Action<CliRemoteLogEntry>?> sink) : IDisposable
{
    /// <summary>Lines one copy forwards (and one peer is accepted) per second.</summary>
    public const int PerSecond = 20;

    /// <summary>The plugin service that takes a forwarded line (the admin plugin's log buffer).</summary>
    public const string Service = "logs.remote";

    private readonly object _lock = new();
    private readonly CliEventTokenBucket _send = new(PerSecond, bus.Time.GetTimestamp() * 1000.0 / bus.Time.TimestampFrequency);
    private readonly Dictionary<string, (CliEventTokenBucket Bucket, double LastMs)> _peers = new(StringComparer.Ordinal);
    private readonly string _host = CliCopyHeartbeats.Clean(JsonValue.Create(Environment.MachineName), 100);
    private List<IDisposable> _offs = [];
    private long _skipped;

    /// <summary>Lines not forwarded because of the rate limit.</summary>
    public long Skipped => Interlocked.Read(ref _skipped);

    private double NowMs() => bus.Time.GetTimestamp() * 1000.0 / bus.Time.TimestampFrequency;

    public void Start()
    {
        lock (_lock)
        {
            if (_offs.Count > 0) return;
            _offs =
            [
                bus.SubscribeUnlisted("log:entry", (e, _) => { Forward(e); return Task.CompletedTask; }),
                bus.SubscribeUnlisted(CliCopyLimits.LogRemoteEvent, (e, _) => { Receive(e); return Task.CompletedTask; }),
            ];
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            foreach (var off in _offs) off.Dispose();
            _offs = [];
        }
    }

    public void Dispose() => Stop();

    private static string? LevelOf(object? level) => level is string text ? text.ToUpperInvariant() switch
    {
        "WARN" or "WARNING" => "WARN",
        "ERROR" or "FATAL" or "CRITICAL" => "ERROR",
        _ => null,
    } : null;

    private static string? TextOf(object? value) => value switch { string s => s, JsonNode n when n is JsonValue v && v.TryGetValue<string>(out var s) => s, _ => null };

    private void Forward(CliEvent e)
    {
        var d = e.Data;
        // On the memory transport there is no other copy; a line that came from another copy is not sent on
        if (bus.TransportName == "memory" || d.ContainsKey("copy")) return;
        var level = LevelOf(TextOf(d.GetValueOrDefault("level")));
        var message = TextOf(d.GetValueOrDefault("message"));
        if (level == null || message == null) return;
        if (_send.Take(1, NowMs()) < 1)
        {
            Interlocked.Increment(ref _skipped);
            return;
        }
        var source = TextOf(d.GetValueOrDefault("source"));
        var timestamp = d.GetValueOrDefault("timestamp") switch
        {
            DateTime t => CliEventWire.FormatTime(t.ToUniversalTime()),
            string s => s,
            _ => CliEventWire.FormatTime(bus.Time.GetUtcNow().UtcDateTime),
        };
        _ = PublishAsync(new Dictionary<string, object?>
        {
            ["instanceId"] = bus.InstanceId, ["host"] = _host, ["level"] = level, ["message"] = message.Length > 2000 ? message[..2000] : message,
            ["source"] = source == null ? "" : source.Length > 100 ? source[..100] : source, ["timestamp"] = timestamp,
        });
    }

    private async Task PublishAsync(Dictionary<string, object?> data)
    {
        try
        {
            await bus.PublishAsync(CliCopyLimits.LogRemoteEvent, data);
        }
        catch
        {
            // Never log here: a log line is an event too
        }
    }

    /// <summary>A forwarded line as data from a peer: the level must be warn or error, text is cleaned and cut; anything else is dropped (null).</summary>
    public static CliRemoteLogEntry? Validate(JsonNode? raw, DateTime now)
    {
        if (raw is not JsonObject r) return null;
        var level = LevelOf(r["level"] is JsonValue lv && lv.TryGetValue<string>(out var l) ? l : null);
        var instanceId = CliCopyHeartbeats.Clean(r["instanceId"], 100);
        var message = CliCopyHeartbeats.Clean(r["message"], 2000);
        if (level == null || instanceId.Length == 0 || message.Length == 0) return null;
        var time = r["timestamp"] is JsonValue tv && tv.TryGetValue<string>(out var ts)
            && DateTimeOffset.TryParse(ts, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed.UtcDateTime : now;
        var copy = CliCopyHeartbeats.Clean(r["host"], 100);
        return new CliRemoteLogEntry(time, level, message, CliCopyHeartbeats.Clean(r["source"], 100), copy.Length > 0 ? copy : instanceId[..Math.Min(8, instanceId.Length)], instanceId);
    }

    /// <summary>Forgets the senders that wrote nothing for 2 minutes (the copy time-to-live); when that frees nothing the stalest goes, so a new copy is never refused (section 32).</summary>
    private void Forget(double now)
    {
        foreach (var id in _peers.Where(p => now - p.Value.LastMs > CliCopyLimits.CopyTtlMs).Select(p => p.Key).ToList()) _peers.Remove(id);
        if (_peers.Count >= CliCopyLimits.MaxCopies) _peers.Remove(_peers.MinBy(p => p.Value.LastMs).Key);
    }

    private void Receive(CliEvent e)
    {
        var entry = Validate(CliEventWire.DataToJson(e.Data), bus.Time.GetUtcNow().UtcDateTime);
        if (entry == null || entry.InstanceId == bus.InstanceId) return;
        if (sink() is not { } target) return;
        var now = NowMs();
        lock (_lock)
        {
            if (!_peers.TryGetValue(entry.InstanceId, out var peer))
            {
                if (_peers.Count >= CliCopyLimits.MaxCopies) Forget(now);
                peer = (new CliEventTokenBucket(PerSecond, now), now);
            }
            _peers[entry.InstanceId] = (peer.Bucket, now);
            if (peer.Bucket.Take(1, now) < 1) return;
        }
        target(entry);
    }
}
