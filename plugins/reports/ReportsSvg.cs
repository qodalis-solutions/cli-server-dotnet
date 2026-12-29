using System.Text;

namespace Qodalis.Server.Plugin.Reports;

public sealed class ChartSvgOptions
{
    public int Width { get; init; }
    public int Height { get; init; }
    public string? Title { get; init; }

    /// <summary>Format of the left axis (and the donut values).</summary>
    public string? Format { get; init; }

    /// <summary>Format of the right axis of a combo chart.</summary>
    public string? Format2 { get; init; }

    // <see cref="ReportChartData"/> does not carry these chart options: pass them from the chart definition.
    public bool Stacked { get; init; }
    public bool Horizontal { get; init; }
    public bool Percent { get; init; }

    /// <summary>Zone of the date labels (default UTC).</summary>
    public string TimeZone { get; init; } = "UTC";
}

/// <summary>
/// Server-side chart drawing: <see cref="ReportChartData"/> to an SVG string (line, area, bar incl. stacked and horizontal, donut,
/// scatter, combo) with axes on nice ticks, a legend and the light palette of the Console. Text is escaped and the
/// image has no external reference (the <c>xmlns</c> of a standalone file is the only URL; the HTML export strips it).
/// </summary>
public static class ReportsSvg
{
    /// <summary>The Console's light palette (the solid tones of its tag colors: indigo, sky, emerald, amber, violet, pink, cyan, orange, lime).</summary>
    public static readonly string[] Palette = ["#4338ca", "#0369a1", "#047857", "#b45309", "#6d28d9", "#be185d", "#0e7490", "#c2410c", "#4d7c0f"];

    public const string OtherColor = "#9ca3af";
    private const string Grid = "#e5e7eb";
    private const string Text = "#374151";
    private const string Muted = "#6b7280";

    public static string EscapeXml(string s) => ReportsMarkdown.Escape(s);

    private static string N2(double n) => Js.Num(Js.Round(n * 100) / 100);

    private static string ColorOf(ReportChartData data, int i) => data.Kind == "donut" ? "" : data.Series[i].Label == "Other" ? OtherColor : Palette[i % Palette.Length];

    private static List<string> CategoryLabels(ReportChartData data, string timeZone)
    {
        if (data.XType != "date") return data.Categories.Select(c => Js.IsNumber(c) ? ReportsFormat.Compact(Js.ToDouble(c)) : Js.Str(c)).ToList();
        var count = data.Categories.Count;
        var times = data.Categories.Select(c => ReportsTime.ParseInstant(Js.Str(c), "UTC") ?? long.MinValue).ToList();
        var parts = times.Select(t => ReportsTime.Parts(t, timeZone)).ToList();
        var midnight = parts.All(p => p.Hour == 0 && p.Minute == 0);
        var gaps = times.Skip(1).Select((t, i) => t - times[i]).ToList();
        var monthly = midnight && count >= 2 && parts.All(p => p.Day == 1) && gaps.All(g => g >= 27 * 86_400_000L);
        return parts.Select(p => monthly ? $"{p.Year}-{Js.Pad(p.Month)}" : midnight ? $"{p.Year}-{Js.Pad(p.Month)}-{Js.Pad(p.Day)}" : $"{Js.Pad(p.Month)}-{Js.Pad(p.Day)} {Js.Pad(p.Hour)}:{Js.Pad(p.Minute)}").ToList();
    }

    private sealed class Canvas
    {
        public readonly List<string> Parts = [];
        public void Add(string s) => Parts.Add(s);

        public void Text(double x, double y, string s, string anchor = "start", double size = 11, string fill = Muted, string? weight = null) =>
            Add($"<text x=\"{N2(x)}\" y=\"{N2(y)}\" font-size=\"{Js.Num(size)}\" fill=\"{fill}\" text-anchor=\"{anchor}\"{(weight != null ? $" font-weight=\"{weight}\"" : "")}>{EscapeXml(s)}</text>");
    }

    /// <summary>Renders the chart; a chart without data draws "No data".</summary>
    public static string Render(ReportChartData data, ChartSvgOptions options)
    {
        var width = options.Width;
        var height = options.Height;
        var tz = options.TimeZone;
        var c = new Canvas();
        var empty = data.Categories.Count == 0 || data.Series.Count == 0;
        double top = 12;
        if (!string.IsNullOrEmpty(options.Title))
        {
            c.Text(12, 20, options.Title, size: 14, fill: Text, weight: "600");
            top = 32;
        }
        // Legend (wrapped rows) under the title
        var showLegend = !empty && (data.Series.Count > 1 || data.Kind == "donut");
        if (showLegend)
        {
            var entries = data.Kind == "donut"
                ? data.Categories.Select((cat, i) => (Label: Js.Str(cat), Color: Js.Str(cat) == "Other" ? OtherColor : Palette[i % Palette.Length])).ToList()
                : data.Series.Select((s, i) => (Label: s.Label, Color: ColorOf(data, i))).ToList();
            double x = 12;
            var y = top + 8;
            foreach (var e in entries)
            {
                var w = 22 + e.Label.Length * 6.2;
                if (x + w > width - 8 && x > 12)
                {
                    x = 12;
                    y += 16;
                }
                c.Add($"<rect x=\"{N2(x)}\" y=\"{N2(y - 8)}\" width=\"10\" height=\"10\" rx=\"2\" fill=\"{e.Color}\"/>");
                c.Text(x + 15, y + 1, e.Label, fill: Text);
                x += w;
            }
            top = y + 12;
        }
        if (empty) c.Text(width / 2.0, (height + top) / 2, "No data", "middle", 13);
        else if (data.Kind == "donut") DrawDonut(c, data, options, top);
        else DrawXY(c, data, options, top, tz);
        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {width} {height}\" width=\"{width}\" height=\"{height}\" font-family=\"system-ui, -apple-system, Segoe UI, Roboto, sans-serif\" role=\"img\"{(!string.IsNullOrEmpty(options.Title) ? $" aria-label=\"{EscapeXml(options.Title)}\"" : "")}><rect width=\"{width}\" height=\"{height}\" fill=\"#ffffff\"/>{string.Concat(c.Parts)}</svg>";
    }

    private static void DrawDonut(Canvas c, ReportChartData data, ChartSvgOptions o, double top)
    {
        var values = (data.Series.Count > 0 ? data.Series[0].Values : []).Select(v => v is > 0 ? v.Value : 0).ToList();
        var sum = values.Sum();
        double cx = o.Width / 2.0;
        var cy = top + (o.Height - top) / 2;
        var r = Math.Max(10, Math.Min(o.Width, o.Height - top) / 2 - 14);
        var inner = r * 0.62;
        if (sum <= 0)
        {
            c.Text(cx, cy, "No data", "middle", 13);
            return;
        }
        var angle = -Math.PI / 2;
        for (var i = 0; i < values.Count; i++)
        {
            var v = values[i];
            if (v <= 0) continue;
            var fill = Js.Str(data.Categories[i]) == "Other" ? OtherColor : Palette[i % Palette.Length];
            var sweep = v / sum * Math.PI * 2;
            var title = $"<title>{EscapeXml($"{Js.Str(data.Categories[i])}: {ReportsFormat.Value(data.Series[0].Values[i], o.Format)}")}</title>";
            if (sweep >= Math.PI * 2 - 1e-6)
            {
                c.Add($"<path d=\"M{N2(cx - r)},{N2(cy)}A{N2(r)},{N2(r)} 0 1 1 {N2(cx + r)},{N2(cy)}A{N2(r)},{N2(r)} 0 1 1 {N2(cx - r)},{N2(cy)}ZM{N2(cx - inner)},{N2(cy)}A{N2(inner)},{N2(inner)} 0 1 0 {N2(cx + inner)},{N2(cy)}A{N2(inner)},{N2(inner)} 0 1 0 {N2(cx - inner)},{N2(cy)}Z\" fill=\"{fill}\" fill-rule=\"evenodd\">{title}</path>");
            }
            else
            {
                var a2 = angle + sweep;
                var large = sweep > Math.PI ? 1 : 0;
                string P(double rad, double a) => $"{N2(cx + rad * Math.Cos(a))},{N2(cy + rad * Math.Sin(a))}";
                c.Add($"<path d=\"M{P(r, angle)}A{N2(r)},{N2(r)} 0 {large} 1 {P(r, a2)}L{P(inner, a2)}A{N2(inner)},{N2(inner)} 0 {large} 0 {P(inner, angle)}Z\" fill=\"{fill}\" stroke=\"#ffffff\" stroke-width=\"1\">{title}</path>");
            }
            angle += sweep;
        }
        var total = data.Total ?? sum;
        c.Text(cx, cy + 5, o.Percent ? "100%" : ReportsFormat.Value(total, o.Format), "middle", 16, Text, "600");
    }

    private sealed record Axis(double Min, double Max, List<double> Ticks);

    private static Axis AxisFor(List<List<double?>> values, bool integerHint, bool includeZero = true)
    {
        var flat = values.SelectMany(v => v).Where(v => v.HasValue && double.IsFinite(v.Value)).Select(v => v!.Value).ToList();
        var min = includeZero ? Math.Min(0, flat.Count > 0 ? flat.Min() : 0) : flat.Min();
        var max = Math.Max(0, flat.Count > 0 ? flat.Max() : 0);
        var r = ReportsScale.NiceRange(flat.Count > 0 ? min : 0, flat.Count > 0 ? max : 1, integerHint && flat.All(Js.IsInteger));
        return new Axis(r.Min, r.Max, r.Ticks);
    }

    private static void DrawXY(Canvas c, ReportChartData data, ChartSvgOptions o, double top, string tz)
    {
        var horizontal = o.Horizontal && data.Kind == "bar";
        var scatter = data.Kind == "scatter";
        var labels = scatter ? [] : CategoryLabels(data, tz);
        var n = data.Categories.Count;
        bool IsBarKind(int i) => data.Kind == "bar" || (data.Kind == "combo" && data.Series[i].Kind != "line");
        var stacked = o.Stacked && data.Kind is "bar" or "area" or "combo";
        var rightIdx = data.Series.Select((s, i) => data.Kind == "combo" && s.Axis == "right" ? i : -1).Where(i => i >= 0).ToList();
        var leftIdx = data.Series.Select((_, i) => i).Where(i => !rightIdx.Contains(i)).ToList();

        // Value axes: stacked totals for stacked series
        List<(double Pos, double Neg)> StackedSums(List<int> idx) => Enumerable.Range(0, n).Select(k =>
        {
            double pos = 0, neg = 0;
            foreach (var i in idx)
            {
                var v = data.Series[i].Values.ElementAtOrDefault(k) ?? 0;
                if (v >= 0) pos += v;
                else neg += v;
            }
            return (pos, neg);
        }).ToList();
        Axis AxisOf(List<int> idx)
        {
            if (idx.Count == 0) return new Axis(0, 1, [0, 1]);
            if (stacked)
            {
                var sums = StackedSums(idx);
                return AxisFor([sums.Select(s => (double?)s.Pos).ToList(), sums.Select(s => (double?)s.Neg).ToList()], false);
            }
            return AxisFor(idx.Select(i => data.Series[i].Values).ToList(), false);
        }
        var left = AxisOf(leftIdx);
        var right = AxisOf(rightIdx);
        string FmtLeft(double v) => o.Format != null ? ReportsFormat.Value(v, o.Format) : ReportsFormat.Compact(v);
        string FmtRight(double v) => o.Format2 != null ? ReportsFormat.Value(v, o.Format2) : ReportsFormat.Compact(v);
        double Widest(Axis a, Func<double, string> f) => a.Ticks.Max(t => f(t).Length) * 6.4 + 10;

        // Scatter x axis (numeric)
        var xs = scatter ? data.Categories.Select(Js.ToDouble).ToList() : [];
        Axis xAxis;
        if (scatter)
        {
            var r = ReportsScale.NiceRange(Math.Min(xs.Count > 0 ? xs.Min() : 0, 0), Math.Max(xs.Count > 0 ? xs.Max() : 1, 1), false);
            xAxis = new Axis(r.Min, r.Max, r.Ticks);
        }
        else xAxis = new Axis(0, 1, []);

        const double bottom = 28;
        var leftPad = horizontal ? labels.Max(l => l.Length) * 6 + 12 : Widest(left, FmtLeft);
        var rightPad = rightIdx.Count > 0 ? Widest(right, FmtRight) : 14;
        var x0 = Math.Min(leftPad, o.Width * 0.4);
        double x1 = o.Width - rightPad;
        var y0 = top + 6;
        double y1 = o.Height - bottom;
        var plotW = Math.Max(10, x1 - x0);
        var plotH = Math.Max(10, y1 - y0);

        double Vy(Axis a, double v) => y1 - (v - a.Min) / (NonZero(a.Max - a.Min)) * plotH;
        double Vx(Axis a, double v) => x0 + (v - a.Min) / (NonZero(a.Max - a.Min)) * plotW;
        double Band(int k) => (horizontal ? plotH / n : plotW / n) * k;

        // Grid and value axis ticks
        if (horizontal)
        {
            foreach (var t in left.Ticks)
            {
                var x = Vx(left, t);
                c.Add($"<line x1=\"{N2(x)}\" y1=\"{N2(y0)}\" x2=\"{N2(x)}\" y2=\"{N2(y1)}\" stroke=\"{Grid}\" stroke-width=\"1\"/>");
                c.Text(x, y1 + 14, FmtLeft(t), "middle");
            }
            var step = ReportsScale.SpreadTicks(n, Math.Max(2, (int)Math.Floor(plotH / 16)));
            foreach (var k in step) c.Text(x0 - 6, y0 + Band(k) + Band(1) / 2 + 4, labels[k], "end");
            c.Add($"<line x1=\"{N2(x0)}\" y1=\"{N2(y0)}\" x2=\"{N2(x0)}\" y2=\"{N2(y1)}\" stroke=\"{Muted}\" stroke-width=\"1\"/>");
        }
        else
        {
            foreach (var t in left.Ticks)
            {
                var y = Vy(left, t);
                c.Add($"<line x1=\"{N2(x0)}\" y1=\"{N2(y)}\" x2=\"{N2(x1)}\" y2=\"{N2(y)}\" stroke=\"{(t == 0 ? Muted : Grid)}\" stroke-width=\"1\"/>");
                c.Text(x0 - 6, y + 4, FmtLeft(t), "end");
            }
            if (rightIdx.Count > 0)
                foreach (var t in right.Ticks) c.Text(x1 + 6, Vy(right, t) + 4, FmtRight(t), "start");
            if (scatter)
            {
                foreach (var t in xAxis.Ticks) c.Text(Vx(xAxis, t), y1 + 14, ReportsFormat.Compact(t), "middle");
            }
            else
            {
                var barLike0 = Enumerable.Range(0, data.Series.Count).Any(IsBarKind);
                double XPos0(int k) => barLike0 ? x0 + Band(k) + Band(1) / 2 : n == 1 ? x0 + plotW / 2 : x0 + plotW * k / (n - 1);
                foreach (var k in ReportsScale.SpreadTicks(n, Math.Max(2, (int)Math.Floor(plotW / 64)))) c.Text(XPos0(k), y1 + 14, labels[k], "middle");
            }
        }

        // Marks
        var barLike = Enumerable.Range(0, data.Series.Count).Any(IsBarKind);
        double XPos(int k) => scatter ? 0 : barLike ? x0 + Band(k) + Band(1) / 2 : n == 1 ? x0 + plotW / 2 : x0 + plotW * k / (n - 1);
        var barSeries = Enumerable.Range(0, data.Series.Count).Where(IsBarKind).ToList();
        var groupW = (horizontal ? plotH : plotW) / Math.Max(n, 1);
        var slot = stacked ? groupW * 0.7 : groupW * 0.7 / Math.Max(barSeries.Count, 1);
        var stackPos = new double[n];
        var stackNeg = new double[n];
        var areaBase = new double[n];

        for (var i = 0; i < data.Series.Count; i++)
        {
            var s = data.Series[i];
            var col = ColorOf(data, i);
            var axis = rightIdx.Contains(i) ? right : left;
            var label = s.Label;
            if (IsBarKind(i))
            {
                var order = barSeries.IndexOf(i);
                for (var k = 0; k < s.Values.Count; k++)
                {
                    var v = s.Values[k];
                    if (v == null || v == 0) continue;
                    double a, b;
                    if (stacked)
                    {
                        var baseArr = v >= 0 ? stackPos : stackNeg;
                        a = baseArr[k];
                        b = a + v.Value;
                        baseArr[k] = b;
                    }
                    else
                    {
                        a = 0;
                        b = v.Value;
                    }
                    var lo = Math.Min(a, b);
                    var hi = Math.Max(a, b);
                    var tip = $"<title>{EscapeXml($"{Js.Str(data.Categories[k])} · {label}: {ReportsFormat.Value(v, rightIdx.Contains(i) ? o.Format2 : o.Format)}")}</title>";
                    var offset = (groupW - slot * (stacked ? 1 : barSeries.Count)) / 2 + (stacked ? 0 : order * slot);
                    if (horizontal)
                    {
                        var y = y0 + Band(k) + offset;
                        c.Add($"<rect x=\"{N2(Vx(axis, lo))}\" y=\"{N2(y)}\" width=\"{N2(Math.Max(0.5, Vx(axis, hi) - Vx(axis, lo)))}\" height=\"{N2(slot)}\" fill=\"{col}\">{tip}</rect>");
                    }
                    else
                    {
                        var x = x0 + Band(k) + offset;
                        c.Add($"<rect x=\"{N2(x)}\" y=\"{N2(Vy(axis, hi))}\" width=\"{N2(slot)}\" height=\"{N2(Math.Max(0.5, Vy(axis, lo) - Vy(axis, hi)))}\" fill=\"{col}\">{tip}</rect>");
                    }
                }
            }
            else if (scatter)
            {
                for (var k = 0; k < s.Values.Count; k++)
                {
                    var v = s.Values[k];
                    if (v == null) continue;
                    c.Add($"<circle cx=\"{N2(Vx(xAxis, xs[k]))}\" cy=\"{N2(Vy(axis, v.Value))}\" r=\"3.5\" fill=\"{col}\" fill-opacity=\"0.75\"><title>{EscapeXml($"{label}: {ReportsFormat.Value(xs[k], null)}, {ReportsFormat.Value(v, o.Format)}")}</title></circle>");
                }
            }
            else
            {
                // line / area (and combo lines): segments split at nulls
                var stackLine = stacked && data.Kind == "area";
                var ys = s.Values.Select((v, k) => v == null ? (double?)null : stackLine ? areaBase[k] + v.Value : v.Value).ToList();
                var seg = new List<string>();
                void Flush()
                {
                    if (seg.Count == 0) return;
                    c.Add($"<polyline points=\"{string.Join(' ', seg)}\" fill=\"none\" stroke=\"{col}\" stroke-width=\"2\" stroke-linejoin=\"round\"/>");
                    if (seg.Count == 1)
                    {
                        var xy = seg[0].Split(',');
                        c.Add($"<circle cx=\"{xy[0]}\" cy=\"{xy[1]}\" r=\"2.5\" fill=\"{col}\"/>");
                    }
                    seg = [];
                }
                if (data.Kind == "area")
                {
                    var run = new List<double[]>();
                    void Close()
                    {
                        if (run.Count > 1) c.Add($"<path d=\"M{string.Join('L', run.Select(p => $"{N2(p[0])},{N2(p[1])}"))}L{string.Join('L', Enumerable.Reverse(run).Select(p => $"{N2(p[0])},{N2(p[2])}"))}Z\" fill=\"{col}\" fill-opacity=\"0.18\"/>");
                        run = [];
                    }
                    for (var k = 0; k < ys.Count; k++)
                    {
                        if (ys[k] is { } v) run.Add([XPos(k), Vy(axis, v), Vy(axis, stackLine ? areaBase[k] : 0)]);
                        else Close();
                    }
                    Close();
                }
                for (var k = 0; k < ys.Count; k++)
                {
                    if (ys[k] is { } v) seg.Add($"{N2(XPos(k))},{N2(Vy(axis, v))}");
                    else Flush();
                }
                Flush();
                if (stackLine)
                    for (var k = 0; k < s.Values.Count; k++) areaBase[k] += s.Values[k] ?? 0;
                if (n <= 40)
                    for (var k = 0; k < ys.Count; k++)
                        if (ys[k] is { } v)
                            c.Add($"<circle cx=\"{N2(XPos(k))}\" cy=\"{N2(Vy(axis, v))}\" r=\"2.5\" fill=\"{col}\"><title>{EscapeXml($"{Js.Str(data.Categories[k])} · {label}: {ReportsFormat.Value(s.Values[k], rightIdx.Contains(i) ? o.Format2 : o.Format)}")}</title></circle>");
            }
        }
        if (!horizontal) c.Add($"<line x1=\"{N2(x0)}\" y1=\"{N2(y1)}\" x2=\"{N2(x1)}\" y2=\"{N2(y1)}\" stroke=\"{Muted}\" stroke-width=\"1\"/>");
    }

    private static double NonZero(double d) => d == 0 || double.IsNaN(d) ? 1 : d;
}
