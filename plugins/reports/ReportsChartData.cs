using System.Globalization;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>The input of <see cref="ReportsChartData.Compute"/>: the columns (key, label, type), the rows, whether the dataset was cut.</summary>
public sealed class ChartDataset
{
    public List<ReportColumn> Columns { get; set; } = [];
    public IReadOnlyList<object?[]> Rows { get; set; } = [];
    public bool Truncated { get; set; }
}

/// <summary>
/// Chart data computed on the server (contract section 7): bucketing in the run's time zone, aggregation, split,
/// top-N and "Other", percent. Everything that draws a chart (Console, terminal, exporters) uses these numbers.
/// </summary>
public static class ReportsChartData
{
    public const string OtherLabel = "Other";
    public const string EmptyLabel = "(empty)";

    /// <summary>At most this many buckets on a filled time axis.</summary>
    public const int MaxBuckets = 10_000;

    private const int SplitLimit = 8;

    /// <summary>A number from a cell (numbers and numeric text), else null.</summary>
    public static double? ToNumber(object? v)
    {
        if (Js.IsNumber(v))
        {
            var d = Js.ToDouble(v!);
            return double.IsFinite(d) ? d : null;
        }
        if (v is string s) return Js.ParseNumber(s);
        if (v is bool b) return b ? 1 : 0;
        return null;
    }

    /// <summary>Aggregates numbers; count counts the non-null values; no values: null.</summary>
    public static double? Aggregate(List<double> values, string kind)
    {
        if (values.Count == 0) return null;
        switch (kind)
        {
            case "count": return values.Count;
            case "avg": return values.Sum() / values.Count;
            case "min": return values.Aggregate((a, b) => b < a ? b : a);
            case "max": return values.Aggregate((a, b) => b > a ? b : a);
            case "first": return values[0];
            case "last": return values[^1];
            default:
            {
                var sum = 0.0;
                foreach (var v in values) sum += v;
                return sum;
            }
        }
    }

    private sealed class Cell
    {
        public object X = "";
        public double Xs = double.NaN;
        public string Split = "";
        public List<double>[] Values = [];
    }

    private static string KeyOf(object x) => x is string s ? "string:" + s : "number:" + Js.Str(x);

    private static string SplitLabel(object? v) => v == null || (v is string s && s == "") ? EmptyLabel : Js.Str(v);

    private static bool IsDateType(string? t) => t is "date" or "datetime";

    /// <summary>
    /// Computes the data of one chart block from a dataset. <paramref name="range"/> (ISO instants, <c>to</c> exclusive) is the report's date
    /// range: with a bucket, empty buckets of the range are filled (null for lines, 0 for bars).
    /// </summary>
    public static ReportChartData Compute(ReportChart chart, ChartDataset dataset, string timeZone, ReportRange? range = null)
    {
        var keys = dataset.Columns.Select(c => c.Key).ToList();
        int Idx(string key) => keys.IndexOf(key);
        var xi = Idx(chart.X);
        var splitIdx = !string.IsNullOrEmpty(chart.SplitBy) ? Idx(chart.SplitBy) : -1;
        var seriesDefs = chart.Series;
        var seriesIdx = seriesDefs.Select(s => Idx(s.Column)).ToList();
        var xType = chart.Kind == "scatter" ? "number" : !string.IsNullOrEmpty(chart.Bucket) || (xi >= 0 && IsDateType(dataset.Columns[xi].Type)) ? "date" : "category";
        var bucket = chart.Kind == "scatter" ? null : chart.Bucket;
        string EffKind(int i) => chart.Kind == "combo" ? seriesDefs[i].Kind ?? "bar" : chart.Kind == "bar" ? "bar" : "line";
        string AggOf(int i) => seriesDefs[i].Aggregate ?? "sum";
        var baseKeys = seriesDefs.Select((s, i) => seriesDefs.Where((o, j) => j != i && o.Column == s.Column).Any() ? $"{s.Column}.{AggOf(i)}" : s.Column).ToList();
        string LabelOf(int i) => seriesDefs[i].Label ?? (seriesIdx[i] >= 0 ? dataset.Columns[seriesIdx[i]].Label : null) ?? seriesDefs[i].Column;
        var truncated = dataset.Truncated;

        ReportChartData Out(List<object> categories, List<ReportChartSeriesData> series, double? total = null)
        {
            var o = new ReportChartData { Kind = chart.Kind, Categories = categories, XType = xType, Series = series };
            if (total != null) o.Total = total;
            if (truncated) o.Truncated = true;
            return o;
        }

        ReportChartSeriesData Series(int i, string key, string label, List<double?> values)
        {
            var s = new ReportChartSeriesData { Key = key, Label = label, Values = values };
            if (chart.Kind == "combo")
            {
                s.Kind = EffKind(i);
                s.Axis = seriesDefs[i].Axis ?? "left";
            }
            return s;
        }

        if (xi < 0 || seriesIdx.Any(i => i < 0))
            return Out([], seriesDefs.Select((s, i) => Series(i, baseKeys[i], LabelOf(i), [])).ToList());

        // --- Scatter: one point per row, no aggregation ---
        if (chart.Kind == "scatter")
        {
            var pts = new List<(double X, string Split, double?[] Ys)>();
            foreach (var row in dataset.Rows)
            {
                var x = ToNumber(row[xi]);
                if (x == null) continue;
                pts.Add((x.Value, splitIdx >= 0 ? SplitLabel(row[splitIdx]) : "", seriesIdx.Select(i => ToNumber(row[i])).ToArray()));
            }
            var cats = pts.Select(p => (object)p.X).ToList();
            var splits = new List<string> { "" };
            Func<string, string> mapSplit = s => s;
            if (splitIdx >= 0)
            {
                splits = RankSplits(pts.Select(p => p.Split).ToList(), v => pts.Where(p => p.Split == v).Sum(p => p.Ys[0] ?? 0));
                mapSplit = TopSplit(splits, pts.Select(p => p.Split).ToList());
            }
            var list = new List<ReportChartSeriesData>();
            foreach (var sp in splits)
            {
                for (var i = 0; i < seriesDefs.Count; i++)
                {
                    var key = splitIdx >= 0 ? $"{baseKeys[i]}:{sp}" : baseKeys[i];
                    var label = splitIdx >= 0 ? (seriesDefs.Count > 1 ? $"{sp} · {LabelOf(i)}" : sp) : LabelOf(i);
                    var ii = i;
                    var spp = sp;
                    list.Add(Series(i, key, label, pts.Select(p => mapSplit(p.Split) == spp ? p.Ys[ii] : null).ToList()));
                }
            }
            return Out(cats, list);
        }

        // --- Group the rows into points (x bucket or category) per split ---
        string SplitOf(object?[] row) => splitIdx >= 0 ? SplitLabel(row[splitIdx]) : "";
        (object X, double Xs)? XOf(object?[] row)
        {
            var v = row[xi];
            if (xType == "date")
            {
                var ms = ReportsTime.ParseInstant(v, timeZone);
                if (ms == null) return null;
                var start = bucket != null ? ReportsTime.BucketStart(ms.Value, bucket, timeZone) : ms.Value;
                return (Js.IsoDate(start), start);
            }
            if (v == null || (v is string vs && vs == "")) return (EmptyLabel, double.NaN);
            return Js.IsNumber(v) ? (Js.ToDouble(v), double.NaN) : (Js.Str(v), double.NaN);
        }

        List<Cell> Build(Func<object, object> xMap, Func<string, string> splitMap)
        {
            var cells = new Dictionary<string, Cell>();
            var order = new List<Cell>();
            foreach (var row in dataset.Rows)
            {
                var xv = XOf(row);
                if (xv == null) continue;
                var x = xType == "date" ? xv.Value.X : xMap(xv.Value.X);
                var split = splitMap(SplitOf(row));
                var k = $"{KeyOf(x)}\u0000{split}";
                if (!cells.TryGetValue(k, out var c))
                {
                    c = new Cell { X = x, Xs = xType == "date" ? xv.Value.Xs : double.NaN, Split = split, Values = seriesDefs.Select(_ => new List<double>()).ToArray() };
                    cells[k] = c;
                    order.Add(c);
                }
                for (var i = 0; i < seriesIdx.Count; i++)
                {
                    var raw = row[seriesIdx[i]];
                    if (AggOf(i) == "count")
                    {
                        if (raw != null) c.Values[i].Add(1);
                    }
                    else if (ToNumber(raw) is { } n) c.Values[i].Add(n);
                }
            }
            return order;
        }
        double? Value(Cell? c, int i) => c == null ? null : Aggregate(c.Values[i], AggOf(i));

        // Top N categories (bar, donut) by the first series, the rest as Other
        Func<object, object> xMapper = x => x;
        List<object>? orderedByValue = null;
        if (chart.Limit != null && xType != "date" && chart.Kind is "bar" or "donut" or "combo")
        {
            var per = new Dictionary<string, double>();
            var order = new List<object>();
            foreach (var c in Build(x => x, s => s))
            {
                var key = KeyOf(c.X);
                if (!per.ContainsKey(key))
                {
                    per[key] = 0;
                    order.Add(c.X);
                }
                per[key] += Value(c, 0) ?? 0;
            }
            var ranked = order.Select((x, n) => (x, n, v: per[KeyOf(x)])).OrderByDescending(r => r.v).ThenBy(r => r.n).ToList();
            if (ranked.Count > chart.Limit)
            {
                var keep = ranked.Take(chart.Limit.Value).Select(r => KeyOf(r.x)).ToHashSet();
                xMapper = x => keep.Contains(KeyOf(x)) ? x : OtherLabel;
                orderedByValue = ranked.Take(chart.Limit.Value).Select(r => r.x).Append(OtherLabel).ToList();
            }
            else orderedByValue = ranked.Select(r => r.x).ToList();
        }

        // Split: top 8 by total, the rest as Other
        Func<string, string> splitMapper = s => s;
        var splitList = new List<string> { "" };
        if (splitIdx >= 0)
        {
            var first = Build(xMapper, s => s);
            var totals = new Dictionary<string, double>();
            var order = new List<string>();
            foreach (var c in first)
            {
                if (!totals.ContainsKey(c.Split))
                {
                    totals[c.Split] = 0;
                    order.Add(c.Split);
                }
                var sum = 0.0;
                for (var i = 0; i < seriesDefs.Count; i++) sum += Value(c, i) ?? 0;
                totals[c.Split] += sum;
            }
            var ranked = order.Select((s, n) => (s, n, v: totals[s])).OrderByDescending(r => r.v).ThenBy(r => r.n).ToList();
            var keep = ranked.Take(SplitLimit).Select(r => r.s).ToList();
            splitList = keep;
            if (ranked.Count > SplitLimit)
            {
                var set = keep.ToHashSet();
                splitMapper = s => set.Contains(s) ? s : OtherLabel;
                splitList = [.. keep, OtherLabel];
            }
        }

        var allCells = Build(xMapper, splitMapper);
        var lookup = new Dictionary<string, Cell>();
        foreach (var c in allCells) lookup[$"{KeyOf(c.X)}\u0000{c.Split}"] = c;

        // Categories
        List<object> categories;
        if (xType == "date")
        {
            var starts = allCells.Select(c => c.Xs).Distinct().OrderBy(x => x).ToList();
            if (bucket != null)
            {
                double? lo = starts.Count > 0 ? starts[0] : null;
                double? hi = starts.Count > 0 ? starts[^1] : null;
                if (range != null)
                {
                    var from = ReportsTime.ParseInstant(range.From, timeZone);
                    var to = ReportsTime.ParseInstant(range.To, timeZone);
                    if (from != null && to != null && to > from)
                    {
                        double fb = ReportsTime.BucketStart(from.Value, bucket, timeZone);
                        lo = lo == null ? fb : Math.Min(lo.Value, fb);
                        double last = ReportsTime.BucketStart(to.Value - 1, bucket, timeZone);
                        hi = hi == null ? last : Math.Max(hi.Value, last);
                    }
                }
                categories = [];
                if (lo != null && hi != null)
                {
                    for (var t = (long)lo.Value; t <= hi.Value; t = ReportsTime.NextBucket(t, bucket, timeZone))
                    {
                        if (categories.Count >= MaxBuckets)
                        {
                            truncated = true;
                            break;
                        }
                        categories.Add(Js.IsoDate(t));
                    }
                }
            }
            else categories = starts.Select(t => (object)Js.IsoDate((long)t)).ToList();
        }
        else if (orderedByValue != null)
        {
            var present = allCells.Select(c => KeyOf(c.X)).ToHashSet();
            categories = orderedByValue.Where(x => lookup.Count == 0 || present.Contains(KeyOf(x))).ToList();
        }
        else
        {
            categories = [];
            var seen = new HashSet<string>();
            foreach (var c in allCells)
                if (seen.Add(KeyOf(c.X))) categories.Add(c.X);
        }

        // Series
        var series = new List<ReportChartSeriesData>();
        double? Empty(int i) => EffKind(i) == "bar" || chart.Kind == "donut" ? 0 : null;
        for (var i = 0; i < seriesDefs.Count; i++)
        {
            foreach (var sp in splitList)
            {
                var values = categories.Select(cat => Value(lookup.GetValueOrDefault($"{KeyOf(cat)}\u0000{sp}"), i) ?? Empty(i)).ToList();
                var key = splitIdx >= 0 ? $"{baseKeys[i]}:{sp}" : baseKeys[i];
                var label = splitIdx >= 0 ? (seriesDefs.Count > 1 ? $"{sp} · {LabelOf(i)}" : sp) : LabelOf(i);
                series.Add(Series(i, key, label, values));
            }
        }

        if (chart.Kind == "donut")
        {
            var raw = series.Count > 0 ? series[0].Values : [];
            var total = 0.0;
            foreach (var v in raw) total += v ?? 0;
            if (chart.Percent == true && total != 0) series[0].Values = raw.Select(v => v == null ? (double?)null : v * 100 / total).ToList();
            return Out(categories, series, total);
        }
        if (chart.Percent == true && chart.Kind is "bar" or "area")
        {
            var sums = categories.Select((_, n) =>
            {
                var sum = 0.0;
                foreach (var s in series) sum += s.Values[n] ?? 0;
                return sum;
            }).ToList();
            foreach (var s in series) s.Values = s.Values.Select((v, n) => v == null || sums[n] == 0 ? v : v * 100 / sums[n]).ToList();
        }
        return Out(categories, series);
    }

    /// <summary>Split values by descending total (ties: first appearance), at most the top 8, the rest folded into Other (last).</summary>
    private static List<string> RankSplits(List<string> all, Func<string, double> total)
    {
        var order = all.Distinct().ToList();
        var ranked = order.Select((s, n) => (s, n, v: total(s))).OrderByDescending(r => r.v).ThenBy(r => r.n).ToList();
        var keep = ranked.Take(SplitLimit).Select(r => r.s).ToList();
        return ranked.Count > SplitLimit ? [.. keep, OtherLabel] : keep;
    }

    private static Func<string, string> TopSplit(List<string> splits, List<string> all)
    {
        if (!splits.Contains(OtherLabel) || all.Distinct().Count() <= splits.Count - 1) return s => s;
        var keep = splits.ToHashSet();
        return s => keep.Contains(s) ? s : OtherLabel;
    }
}
