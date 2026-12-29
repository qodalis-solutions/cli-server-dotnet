using System.Globalization;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>The ranges of <c>GET /flows/stats</c> (contract 25.1): the width of the range and of its buckets.</summary>
public static class FlowStatsRanges
{
    public const string Default = "24h";

    public static readonly IReadOnlyDictionary<string, (long Ms, int BucketSeconds)> All = new Dictionary<string, (long, int)>(StringComparer.Ordinal)
    {
        ["1h"] = (3_600_000, 60), ["24h"] = (86_400_000, 3600), ["7d"] = (604_800_000, 3600),
    };
}

public sealed record FlowStatsFlows(int Total, int Enabled);

public sealed record FlowStatsNowAnswer(int Running, int Waiting, int Queued, string? WaitingSince);

public sealed record FlowStatsRuns(int Total, int Completed, int Failed, int TimedOut, int Cancelled, int Active);

public sealed record FlowStatsDuration(long? Avg, long? P95, long? Max, int Sample);

public sealed record FlowStatsBucket(string At, int Started, int Completed, int Failed);

public sealed record FlowStatsTop(string FlowId, string FlowName, int Runs, int Failed, long? AvgMs, string LastRunAt);

public sealed record FlowStatsFailing(string FlowId, string FlowName, int Failed, string LastFailedAt, string? LastError);

/// <summary>The answer of <c>GET /flows/stats</c>.</summary>
public sealed record FlowStatsAnswer(
    string Range, string From, string To, int BucketSeconds, FlowStatsFlows Flows, FlowStatsNowAnswer Now, FlowStatsRuns Runs, FlowStatsDuration DurationMs,
    IReadOnlyList<FlowStatsBucket> Buckets, IReadOnlyList<FlowStatsTop> TopFlows, IReadOnlyList<FlowStatsFailing> Failing);

/// <summary>Reads the grouped rows of the store into the answer (the same assembly as the Node server's <c>stats.ts</c>).</summary>
public static class FlowStats
{
    private const int Top = 10;

    public static async Task<FlowStatsAnswer> ComputeAsync(IFlowsStore store, string range, DateTimeOffset now, CancellationToken ct = default)
    {
        var (ms, bucketSeconds) = FlowStatsRanges.All[range];
        var width = bucketSeconds * 1000L;
        // The next bucket boundary after now (a run created at this very millisecond is in the range)
        var toMs = (Math.DivRem(now.ToUnixTimeMilliseconds(), width, out _) + 1) * width;
        var fromMs = toMs - ms;
        var from = FlowTime.Iso(DateTimeOffset.FromUnixTimeMilliseconds(fromMs));
        var to = FlowTime.Iso(DateTimeOffset.FromUnixTimeMilliseconds(toMs));
        var rows = await store.RunStatsAsync(new FlowStatsQuery(from, to, bucketSeconds, FlowStatsLimits.SampleLimit), ct);

        int completed = 0, failed = 0, timedOut = 0, cancelled = 0, active = 0;
        foreach (var r in rows.ByFlow)
            switch (r.Status)
            {
                case FlowRunStatuses.Completed: completed += r.Runs; break;
                case FlowRunStatuses.Failed: failed += r.Runs; break;
                case FlowRunStatuses.TimedOut: timedOut += r.Runs; break;
                case FlowRunStatuses.Cancelled: cancelled += r.Runs; break;
                default: active += r.Runs; break;
            }

        var buckets = new Dictionary<string, int[]>(StringComparer.Ordinal);
        var order = new List<string>();
        for (var t = fromMs; t < toMs; t += width)
        {
            var at = FlowTime.Iso(DateTimeOffset.FromUnixTimeMilliseconds(t));
            buckets[at] = new int[3];
            order.Add(at);
        }
        foreach (var r in rows.ByBucket)
        {
            if (!buckets.TryGetValue(r.At, out var b)) continue;
            b[0] += r.Runs;
            if (r.Status == FlowRunStatuses.Completed) b[1] += r.Runs;
            else if (r.Status is FlowRunStatuses.Failed or FlowRunStatuses.TimedOut) b[2] += r.Runs;
        }

        var durations = new List<long>(rows.Sample.Count);
        var perFlow = new Dictionary<string, (long Sum, int N)>(StringComparer.Ordinal);
        foreach (var s in rows.Sample)
        {
            var d = Math.Max(0, Millis(s.CompletedAt) - Millis(s.StartedAt));
            durations.Add(d);
            var f = perFlow.GetValueOrDefault(s.FlowId);
            perFlow[s.FlowId] = (f.Sum + d, f.N + 1);
        }
        durations.Sort();
        var n = durations.Count;
        var duration = n == 0 ? new FlowStatsDuration(null, null, null, 0) : new FlowStatsDuration(RoundHalfUp(durations.Sum(), n), durations[(int)Math.Ceiling(0.95 * n) - 1], durations[n - 1], n);

        // One entry per flow id; the name is the one stored on its latest run in the range
        var flows = new Dictionary<string, Acc>(StringComparer.Ordinal);
        foreach (var r in rows.ByFlow)
        {
            if (!flows.TryGetValue(r.FlowId, out var f)) flows[r.FlowId] = f = new Acc { FlowId = r.FlowId, FlowName = r.FlowName, NameAt = r.LastCreatedAt, LastRunAt = r.LastCreatedAt };
            f.Runs += r.Runs;
            if (string.CompareOrdinal(r.LastCreatedAt, f.LastRunAt) > 0) f.LastRunAt = r.LastCreatedAt;
            var c = string.CompareOrdinal(r.LastCreatedAt, f.NameAt);
            if (c > 0 || (c == 0 && string.CompareOrdinal(r.FlowName, f.FlowName) > 0)) (f.FlowName, f.NameAt) = (r.FlowName, r.LastCreatedAt);
            if (r.Status is FlowRunStatuses.Failed or FlowRunStatuses.TimedOut)
            {
                f.Failed += r.Runs;
                if (f.LastFailedAt == null || string.CompareOrdinal(r.LastDoneAt, f.LastFailedAt) > 0) f.LastFailedAt = r.LastDoneAt;
            }
        }
        var all = flows.Values.ToList();
        var topFlows = all
            .OrderByDescending(f => f.Runs).ThenBy(f => f.FlowName, StringComparer.Ordinal).ThenBy(f => f.FlowId, StringComparer.Ordinal).Take(Top)
            .Select(f => new FlowStatsTop(f.FlowId, f.FlowName, f.Runs, f.Failed, perFlow.TryGetValue(f.FlowId, out var p) ? RoundHalfUp(p.Sum, p.N) : null, f.LastRunAt)).ToList();
        var worst = all.Where(f => f.Failed > 0)
            .OrderByDescending(f => f.Failed).ThenByDescending(f => f.LastFailedAt!, StringComparer.Ordinal).ThenBy(f => f.FlowId, StringComparer.Ordinal).Take(Top).ToList();
        var codes = await store.LastFailureCodesAsync([.. worst.Select(f => f.FlowId)], from, to, ct);
        var failing = worst.Select(f => new FlowStatsFailing(f.FlowId, f.FlowName, f.Failed, f.LastFailedAt!, codes.GetValueOrDefault(f.FlowId))).ToList();

        return new FlowStatsAnswer(range, from, to, bucketSeconds, new FlowStatsFlows(rows.FlowsTotal, rows.FlowsEnabled), new FlowStatsNowAnswer(rows.Now.Running, rows.Now.Waiting, rows.Now.Queued, rows.Now.WaitingSince),
            new FlowStatsRuns(completed + failed + timedOut + cancelled + active, completed, failed, timedOut, cancelled, active), duration,
            [.. order.Select(at => new FlowStatsBucket(at, buckets[at][0], buckets[at][1], buckets[at][2]))], topFlows, failing);
    }

    /// <summary>Half up, as JavaScript's <c>Math.round</c> (the durations are never negative).</summary>
    private static long RoundHalfUp(long sum, int n) => (long)Math.Floor((double)sum / n + 0.5);

    private static long Millis(string iso) => DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal).ToUnixTimeMilliseconds();

    private sealed class Acc
    {
        public string FlowId = "", FlowName = "", NameAt = "", LastRunAt = "";
        public int Runs, Failed;
        public string? LastFailedAt;
    }
}
