using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Reports;

public sealed class ExecuteContext
{
    /// <summary>The resolved report parameters (dateRange as <see cref="ReportRange"/>), for handlers.</summary>
    public Dictionary<string, object?> Resolved { get; init; } = [];
    public string TimeZone { get; init; } = "UTC";
    public string? User { get; init; }
    public int MaxRows { get; init; }
}

/// <summary>Runs one dataset. <c>boundParams</c>: report parameters by name (dateRange <c>p</c> as <c>p_from</c>, <c>p_to</c>) plus the dataset's <c>params</c> mappings.</summary>
public delegate Task<ExecutedDataset> ExecuteDataset(ReportDataset dataset, IReadOnlyDictionary<string, object?> boundParams, CancellationToken signal, ExecuteContext context);

public sealed class RunReportOptions
{
    public required ReportDefinition Definition { get; init; }
    public IReadOnlyDictionary<string, object?>? Params { get; init; }
    public string? TimeZone { get; init; }
    public string? User { get; init; }
    public string? Trigger { get; init; }

    /// <summary>The start of the run (default: the current time); presets resolve against it.</summary>
    public DateTimeOffset? Now { get; init; }

    public required int MaxRows { get; init; }
    public required int TimeoutMs { get; init; }
    public required ExecuteDataset ExecuteDataset { get; init; }

    /// <summary>An id for the run (default: a GUID).</summary>
    public string? RunId { get; init; }
}

/// <summary>
/// Runs a report: resolves the parameters, runs the datasets (at most 4 at once) through an injected executor, infers
/// column types, and computes stats, chart data and texts. It knows nothing about the data explorer, storage or HTTP.
/// </summary>
public static partial class ReportsRunEngine
{
    public const int MaxParallelDatasets = 4;
    private const int InferSample = 100;

    private static bool IsRange(object? v, out ReportRange range)
    {
        range = null!;
        if (v is ReportRange r)
        {
            range = r;
            return true;
        }
        if (v is IReadOnlyDictionary<string, object?> d && d.TryGetValue("from", out var f) && f is string fs && d.TryGetValue("to", out var t) && t is string ts)
        {
            range = new ReportRange(fs, ts);
            return true;
        }
        return false;
    }

    /// <summary>Binds the report parameters for a dataset: by name (<c>p_from</c>/<c>p_to</c> for dateRange), then the dataset's <c>params</c> mappings.</summary>
    public static Dictionary<string, object?> BindParams(IEnumerable<ReportParameter> parameters, ReportDataset dataset, IReadOnlyDictionary<string, object?> resolved)
    {
        var bound = new Dictionary<string, object?>();
        foreach (var p in parameters)
        {
            resolved.TryGetValue(p.Key, out var v);
            if (p.Type == "dateRange")
            {
                bound[$"{p.Key}_from"] = IsRange(v, out var r) ? r.From : null;
                bound[$"{p.Key}_to"] = IsRange(v, out r) ? r.To : null;
            }
            else bound[p.Key] = v;
        }
        foreach (var (name, reference) in dataset.Params ?? [])
        {
            var parts = reference.Split('.');
            resolved.TryGetValue(parts[0], out var v);
            if (parts.Length > 1 && v is ReportRange rr) bound[name] = parts[1] switch { "from" => rr.From, "to" => rr.To, _ => null };
            else if (parts.Length > 1 && v is IReadOnlyDictionary<string, object?> d) bound[name] = d.GetValueOrDefault(parts[1]);
            else bound[name] = v;
        }
        return bound;
    }

    /// <summary>The range shifted back by its own length.</summary>
    public static ReportRange PreviousRange(ReportRange range)
    {
        var from = ReportsTime.ParseInstant(range.From, "UTC")!.Value;
        var to = ReportsTime.ParseInstant(range.To, "UTC")!.Value;
        return new ReportRange(Js.IsoDate(from - (to - from)), Js.IsoDate(from));
    }

    /// <summary>Cell values as they go on the wire: ISO dates, numbers (integers above 2^53 as text), null for missing.</summary>
    public static object? WireValue(object? v)
    {
        switch (v)
        {
            case null: return null;
            case DateTime dt: return Js.Str(dt);
            case DateTimeOffset dto: return Js.Str(dto);
            case DateOnly d: return d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            case long l: return l is >= -9007199254740991 and <= 9007199254740991 ? l : l.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case ulong u: return u <= 9007199254740991 ? (long)u : u.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case BigInteger b: return b >= -9007199254740991 && b <= 9007199254740991 ? (long)b : b.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case int or short or sbyte or byte or ushort or uint: return Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture);
            case double dbl: return double.IsFinite(dbl) ? dbl : null;
            case float f: return float.IsFinite(f) ? (double)f : null;
            case decimal m: return (double)m;
            case byte[] bytes: return Convert.ToBase64String(bytes);
            case string or bool: return v;
            case JsonNode or JsonElement: return Js.Plain(v);
            default: return v.ToString();
        }
    }

    private static readonly Regex IsoDate = new(@"^\d{4}-\d{2}-\d{2}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex IsoDateTime = new(@"^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:?\d{2})?\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The type of a column from its first non-null values (section 5).</summary>
    public static string InferColumnType(IEnumerable<object?> values)
    {
        var sample = values.Where(v => v != null).Take(InferSample).ToList();
        if (sample.Count == 0) return "string";
        if (sample.All(v => v is bool)) return "boolean";
        if (sample.All(Js.IsNumber)) return sample.All(v => Js.IsInteger(Js.ToDouble(v!))) ? "integer" : "number";
        if (sample.All(v => v is string s && IsoDate.IsMatch(s) && ReportsTime.ParseInstant(s, "UTC") != null)) return "date";
        if (sample.All(v => v is string s && IsoDateTime.IsMatch(s) && ReportsTime.ParseInstant(s, "UTC") != null)) return "datetime";
        return "string";
    }

    private static ReportColumn Merge(ReportColumn? partial, ReportColumn? declared, string key, string type)
    {
        var c = partial?.Clone() ?? new ReportColumn();
        if (declared != null)
        {
            c.Label = declared.Label ?? c.Label;
            c.Format = declared.Format ?? c.Format;
            c.Decimals = declared.Decimals ?? c.Decimals;
            c.Currency = declared.Currency ?? c.Currency;
            c.CurrencyColumn = declared.CurrencyColumn ?? c.CurrencyColumn;
            c.Hidden = declared.Hidden ?? c.Hidden;
        }
        c.Key = key;
        c.Type = type;
        return c;
    }

    /// <summary>Rows as arrays plus the final columns (the definition's types, labels and formats win; missing ones are inferred).</summary>
    public static ReportDatasetResult NormalizeDataset(ReportDataset ds, ExecutedDataset executed, int maxRows)
    {
        var objectRows = executed.ObjectRows?.ToList();
        var arrayRows = executed.Rows?.ToList() ?? [];
        List<string> keys;
        var partial = new Dictionary<string, ReportColumn>();
        if (executed.Columns is { Count: > 0 })
        {
            keys = executed.Columns.Select(c => c.Key).ToList();
            foreach (var c in executed.Columns) partial[c.Key] = c;
        }
        else if (objectRows is { Count: > 0 }) keys = objectRows[0].Keys.ToList();
        else if (ds.Columns is { Count: > 0 }) keys = ds.Columns.Select(c => c.Key).ToList();
        else keys = [];
        var arrays = new List<object?[]>();
        if (objectRows != null) arrays.AddRange(objectRows.Select(r => keys.Select(k => WireValue(r.GetValueOrDefault(k))).ToArray()));
        else arrays.AddRange(arrayRows.Select(r => r.Select(WireValue).ToArray()));
        var truncated = executed.Truncated || arrays.Count > maxRows;
        var rows = arrays.Count > maxRows ? arrays.Take(maxRows).ToList() : arrays;
        var declared = (ds.Columns ?? []).ToDictionary(c => c.Key, c => c);
        var columns = keys.Select((key, i) =>
        {
            declared.TryGetValue(key, out var d);
            partial.TryGetValue(key, out var s);
            var type = d?.Type ?? (s != null && s.Type != "" ? s.Type : null) ?? InferColumnType(rows.Select(r => i < r.Length ? r[i] : null));
            return Merge(s, d, key, type);
        }).ToList();
        return new ReportDatasetResult { Columns = columns, Rows = rows, RowCount = rows.Count, Truncated = truncated };
    }

    private static async Task Pool(int count, int limit, Func<int, Task> task)
    {
        var next = -1;
        async Task Worker()
        {
            int i;
            while ((i = Interlocked.Increment(ref next)) < count) await task(i);
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Min(limit, count)).Select(_ => Worker()));
    }

    private static ReportDatasetError ErrorOf(Exception e) => e is ReportException r
        ? new ReportDatasetError { Code = r.Code, Message = r.Message }
        : new ReportDatasetError { Code = "dataset_failed", Message = e.Message };

    /// <summary>Runs one aggregate over a column of a dataset result.</summary>
    private static double? StatValue(ReportDatasetResult result, string column, string kind)
    {
        var i = result.Columns.FindIndex(c => c.Key == column);
        if (i < 0) return null;
        var nums = new List<double>();
        foreach (var r in result.Rows)
        {
            var v = r[i];
            if (kind == "count")
            {
                if (v != null) nums.Add(1);
            }
            else if (ReportsChartData.ToNumber(v) is { } n) nums.Add(n);
        }
        return ReportsChartData.Aggregate(nums, kind);
    }

    public static async Task<ReportRun> Run(RunReportOptions options)
    {
        var def = options.Definition;
        var maxRows = options.MaxRows;
        var timeZone = options.TimeZone ?? "UTC";
        var started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var nowMs = options.Now?.ToUnixTimeMilliseconds() ?? started;
        var resolved = ReportsParameters.Resolve(def.Parameters, options.Params, timeZone, nowMs);

        using var cts = new CancellationTokenSource();
        var timedOut = false;
        using var timer = new Timer(_ =>
        {
            timedOut = true;
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }, null, options.TimeoutMs, Timeout.Infinite);
        var aborted = new TaskCompletionSource<ExecutedDataset>(TaskCreationOptions.RunContinuationsAsynchronously);
        cts.Token.Register(() => aborted.TrySetException(ReportException.Of("timeout", $"the run took longer than {Js.Num(Js.Round(options.TimeoutMs / 1000.0))} seconds")));
        _ = aborted.Task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        var context = new ExecuteContext { Resolved = resolved, TimeZone = timeZone, User = options.User, MaxRows = maxRows };

        async Task<ReportDatasetResult> Execute(ReportDataset ds, Dictionary<string, object?> bound)
        {
            if (cts.IsCancellationRequested) throw ReportException.Of("timeout", "the run timed out before this dataset started");
            Task<ExecutedDataset> exec;
            try
            {
                exec = options.ExecuteDataset(ds, bound, cts.Token, context);
            }
            catch (Exception e)
            {
                exec = Task.FromException<ExecutedDataset>(e);
            }
            try
            {
                var first = await Task.WhenAny(exec, aborted.Task);
                var executed = await first;
                return NormalizeDataset(ds, executed, maxRows);
            }
            catch (OperationCanceledException) when (timedOut)
            {
                throw ReportException.Of("timeout", $"the run took longer than {Js.Num(Js.Round(options.TimeoutMs / 1000.0))} seconds");
            }
        }

        try
        {
            var results = new ReportDatasetResult[def.Datasets.Count];
            await Pool(def.Datasets.Count, MaxParallelDatasets, async i =>
            {
                var ds = def.Datasets[i];
                try
                {
                    results[i] = await Execute(ds, BindParams(def.Parameters, ds, resolved));
                }
                catch (Exception e)
                {
                    results[i] = new ReportDatasetResult { Error = ErrorOf(e) };
                }
            });
            // in the order of the definition (not the order the datasets happened to finish)
            var datasets = new Dictionary<string, ReportDatasetResult>();
            for (var i = 0; i < def.Datasets.Count; i++) datasets[def.Datasets[i].Id] = results[i];

            var ranges = def.Parameters.Where(p => p.Type == "dateRange").ToList();
            ReportRange? range = null;
            if (ranges.Count == 1 && resolved.TryGetValue(ranges[0].Key, out var rv) && IsRange(rv, out var rr)) range = rr;
            var stats = new Dictionary<string, ReportStat>();
            var charts = new Dictionary<string, ReportChartData>();
            var previous = new Dictionary<string, ReportDatasetResult?>();

            // Previous-period datasets run again with the shifted range
            var compareDatasets = new List<string>();
            foreach (var b in def.Blocks)
                if (b.Type == "stat" && b.Compare != null && range != null && b.Dataset != null && datasets.TryGetValue(b.Dataset, out var dr) && dr.Error == null && !compareDatasets.Contains(b.Dataset)) compareDatasets.Add(b.Dataset);
            var compareResults = new ReportDatasetResult?[compareDatasets.Count];
            await Pool(compareDatasets.Count, MaxParallelDatasets, async i =>
            {
                var ds = def.Datasets.First(d => d.Id == compareDatasets[i]);
                var shifted = new Dictionary<string, object?>(resolved) { [ranges[0].Key] = PreviousRange(range!) };
                try
                {
                    compareResults[i] = await Execute(ds, BindParams(def.Parameters, ds, shifted));
                }
                catch
                {
                    compareResults[i] = null;
                }
            });
            for (var i = 0; i < compareDatasets.Count; i++) previous[compareDatasets[i]] = compareResults[i];

            foreach (var b in def.Blocks)
            {
                if (b.Type == "stat")
                {
                    if (!datasets.TryGetValue(b.Dataset!, out var result) || result.Error != null)
                    {
                        stats[b.Id] = new ReportStat();
                        continue;
                    }
                    var kind = b.Aggregate ?? "first";
                    var stat = new ReportStat { Value = StatValue(result, b.Value!, kind) };
                    if (b.Compare != null)
                    {
                        previous.TryGetValue(b.Dataset!, out var prev);
                        double? pv = prev != null ? StatValue(prev, b.Value!, kind) : null;
                        stat.Compared = true;
                        stat.Previous = pv;
                        stat.Change = pv == null || stat.Value == null || pv == 0 ? null : (stat.Value - pv) / Math.Abs(pv.Value);
                    }
                    if (b.Sparkline != null)
                    {
                        var spark = ReportsChartData.Compute(
                            new ReportChart
                            {
                                Kind = "line",
                                X = b.Sparkline.X,
                                Bucket = b.Sparkline.Bucket ?? "day",
                                Series = [new ReportChartSeries { Column = b.Value!, Aggregate = kind is "first" or "last" ? "sum" : kind }],
                            },
                            new ChartDataset { Columns = result.Columns, Rows = result.Rows, Truncated = result.Truncated },
                            timeZone,
                            range);
                        stat.Sparkline = (spark.Series.Count > 0 ? spark.Series[0].Values : []).Select(v => v ?? 0).ToList();
                    }
                    stats[b.Id] = stat;
                }
                else if (b.Type == "chart")
                {
                    if (datasets.TryGetValue(b.Dataset!, out var result) && result.Error == null)
                        charts[b.Id] = ReportsChartData.Compute(b.Chart!, new ChartDataset { Columns = result.Columns, Rows = result.Rows, Truncated = result.Truncated }, timeZone, range);
                }
            }

            var failed = datasets.Values.Count(d => d.Error != null);
            var status = failed == 0 ? "completed" : failed == def.Datasets.Count ? "failed" : "partial";
            var startedAt = Js.IsoDate(nowMs);
            var id = options.RunId ?? Guid.NewGuid().ToString();
            var p = ReportsTime.Parts(nowMs, timeZone);
            var textData = new JsonObject
            {
                ["params"] = JsonSerializer.SerializeToNode(resolved, ReportsJson.Options),
                ["report"] = new JsonObject { ["id"] = def.Id, ["title"] = def.Title },
                ["run"] = new JsonObject
                {
                    ["id"] = id,
                    ["startedAt"] = startedAt,
                    ["date"] = $"{Js.Pad(p.Year, 4)}-{Js.Pad(p.Month)}-{Js.Pad(p.Day)}",
                    ["timeZone"] = timeZone,
                    ["user"] = options.User ?? "",
                    ["trigger"] = options.Trigger ?? "manual",
                },
                ["datasets"] = new JsonObject(datasets.Select(kv =>
                {
                    var o = new JsonObject { ["rowCount"] = kv.Value.RowCount, ["truncated"] = kv.Value.Truncated };
                    if (kv.Value.Error != null) o["error"] = kv.Value.Error.Message;
                    return KeyValuePair.Create(kv.Key, (JsonNode?)o);
                })),
            };
            var texts = new Dictionary<string, string>();
            foreach (var b in def.Blocks)
            {
                if (b.Type != "text") continue;
                try
                {
                    texts[b.Id] = ReportsTemplate.Render(b.Markdown ?? "", textData, false, timeZone);
                }
                catch (Exception e)
                {
                    texts[b.Id] = $"[template error: {e.Message}]";
                }
            }

            return new ReportRun
            {
                Id = id,
                ReportId = def.Id,
                ReportVersion = def.Version,
                ReportTitle = def.Title,
                Params = resolved,
                TimeZone = timeZone,
                Status = status,
                StartedAt = startedAt,
                Duration = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - started,
                User = options.User,
                Trigger = options.Trigger ?? "manual",
                Datasets = datasets,
                Charts = charts,
                Stats = stats,
                Texts = texts,
                Files = [],
            };
        }
        finally
        {
            timer.Change(Timeout.Infinite, Timeout.Infinite);
            if (!timedOut)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }
}
