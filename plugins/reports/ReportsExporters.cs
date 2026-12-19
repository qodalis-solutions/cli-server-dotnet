using System.Text;
using System.Text.Json;

namespace Qodalis.Cli.Plugin.Reports;

/// <summary>Helpers of the exporters.</summary>
public static class ReportsExport
{
    /// <summary><c>&lt;report-id&gt;-&lt;yyyy-MM-dd-HHmm&gt;.&lt;ext&gt;</c> in the run's time zone (contract section 8); <paramref name="part"/> adds a dataset or block id.</summary>
    public static string FileName(ReportRun run, string extension, string? part = null) =>
        $"{run.ReportId}{(string.IsNullOrEmpty(part) ? "" : $"-{part}")}-{ReportsTime.FileStamp(ReportsTime.ParseInstant(run.StartedAt, "UTC")!.Value, run.TimeZone)}.{extension}";

    /// <summary>The columns a table shows: not hidden, in the given order when <paramref name="keys"/> is set.</summary>
    public static List<(ReportColumn Column, int Index)> VisibleColumns(List<ReportColumn> columns, IReadOnlyList<string>? keys = null)
    {
        if (keys is { Count: > 0 })
        {
            var list = new List<(ReportColumn, int)>();
            foreach (var k in keys)
            {
                var index = columns.FindIndex(c => c.Key == k);
                if (index >= 0) list.Add((columns[index], index));
            }
            return list;
        }
        return columns.Select((column, index) => (column, index)).Where(c => c.column.Hidden != true).ToList();
    }

    public static ReportDatasetResult RequireDataset(ReportRun run, string id) =>
        run.Datasets.TryGetValue(id, out var ds) ? ds : throw ReportException.Of("not_found", $"the dataset \"{id}\" is not in the run");
}

/// <summary>An exporter whose work is synchronous; failures come back as a faulted task, like an exporter that awaits.</summary>
public abstract class ReportExporterBase : IReportExporter
{
    public abstract string Format { get; }
    public abstract string Title { get; }
    public abstract string ContentType { get; }
    public abstract string Extension { get; }

    public virtual (string ContentType, string Extension)? Describe(ReportRun run, ReportExportOptions options) => null;

    public abstract byte[] Export(ReportRun run, ReportDefinition definition, ReportExportOptions options);

    public Task<byte[]> ExportAsync(ReportRun run, ReportDefinition definition, ReportExportOptions options, CancellationToken cancellationToken = default)
    {
        try
        {
            return Task.FromResult(Export(run, definition, options));
        }
        catch (Exception e)
        {
            return Task.FromException<byte[]>(e);
        }
    }
}

public sealed class CsvReportExporter : ReportExporterBase
{
    private const string Bom = "﻿";

    public override string Format => "csv";
    public override string Title => "CSV";
    public override string ContentType => "text/csv; charset=utf-8";
    public override string Extension => "csv";

    /// <summary>One CSV field (RFC 4180): quoted when it holds the separator, a quote, CR or LF; quotes doubled.</summary>
    public static string Field(object? v, string separator = ",")
    {
        if (v == null) return "";
        var s = v is System.Collections.IEnumerable and not string || v is IReadOnlyDictionary<string, object?> ? JsonSerializer.Serialize(v, ReportsJson.Options) : Js.Str(v);
        return s.Contains(separator, StringComparison.Ordinal) || s.IndexOfAny(['"', '\r', '\n']) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
    }

    /// <summary>
    /// Formula injection guard: a value of a text column (not number, integer or boolean; never a number or boolean) whose
    /// text starts with <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, a tab or a carriage return gets a leading <c>'</c>, so a spreadsheet shows it as text.
    /// </summary>
    public static object? GuardFormula(object? v, string type)
    {
        if (v is not string s || type is "number" or "integer" or "boolean") return v;
        return s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + s : s;
    }

    /// <summary>The CSV text of rows: a header of labels (or keys), CRLF line ends, no BOM.</summary>
    public static string Text(List<ReportColumn> columns, IEnumerable<object?[]> rows, string separator = ",")
    {
        var shown = ReportsExport.VisibleColumns(columns);
        var lines = new List<string> { string.Join(separator, shown.Select(c => Field(c.Column.Label ?? c.Column.Key, separator))) };
        foreach (var r in rows) lines.Add(string.Join(separator, shown.Select(c => Field(GuardFormula(r[c.Index], c.Column.Type), separator))));
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static string SeparatorOf(ReportExportOptions options) => options.Separator switch
    {
        null or "comma" or "," => ",",
        "semicolon" or ";" => ";",
        _ => throw ReportException.Of("invalid_parameter", "separator is comma or semicolon", ("parameter", "separator")),
    };

    private static List<string> Usable(ReportRun run) => run.Datasets.Where(d => d.Value.Error == null).Select(d => d.Key).ToList();

    public override (string ContentType, string Extension)? Describe(ReportRun run, ReportExportOptions options) =>
        options.Dataset != null || Usable(run).Count == 1 ? ("text/csv; charset=utf-8", "csv") : ("application/zip", "zip");

    public override byte[] Export(ReportRun run, ReportDefinition definition, ReportExportOptions options)
    {
        var sep = SeparatorOf(options);
        var ids = Usable(run);
        var one = options.Dataset ?? (ids.Count == 1 ? ids[0] : null);
        if (one != null)
        {
            var ds = ReportsExport.RequireDataset(run, one);
            if (ds.Error != null) throw ReportException.Of("not_found", $"the dataset \"{one}\" failed: {ds.Error.Message}");
            return Encoding.UTF8.GetBytes(Bom + Text(ds.Columns, ds.Rows, sep));
        }
        return ReportsZip.Store(ids.Select(id => ($"{id}.csv", Encoding.UTF8.GetBytes(Bom + Text(run.Datasets[id].Columns, run.Datasets[id].Rows, sep)))).ToList(), ReportsTime.ParseInstant(run.StartedAt, "UTC") is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null);
    }

    /// <summary>The file name of a CSV export (a zip when every dataset is exported).</summary>
    public static string FileName(ReportRun run, ReportExportOptions options)
    {
        var ext = new CsvReportExporter().Describe(run, options)!.Value.Extension;
        return ReportsExport.FileName(run, ext, options.Dataset);
    }
}

/// <summary>The run as JSON (datasets, charts, stats, texts).</summary>
public sealed class JsonReportExporter : ReportExporterBase
{
    public override string Format => "json";
    public override string Title => "JSON";
    public override string ContentType => "application/json; charset=utf-8";
    public override string Extension => "json";

    public override byte[] Export(ReportRun run, ReportDefinition definition, ReportExportOptions options) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(run, ReportsJson.Indented));
}

/// <summary>One chart block (<c>block=</c>) as a standalone SVG file.</summary>
public sealed class SvgReportExporter : ReportExporterBase
{
    public override string Format => "svg";
    public override string Title => "SVG";
    public override string ContentType => "image/svg+xml; charset=utf-8";
    public override string Extension => "svg";

    public override byte[] Export(ReportRun run, ReportDefinition definition, ReportExportOptions options)
    {
        var id = options.Block;
        var chartBlocks = definition.Blocks.Where(b => b.Type == "chart").ToList();
        var block = id != null ? definition.Blocks.FirstOrDefault(b => b.Id == id) : chartBlocks.Count == 1 ? chartBlocks[0] : null;
        if (block == null || block.Type != "chart")
            throw ReportException.Of(id != null ? "not_found" : "invalid_parameter", id != null ? $"the chart block \"{id}\" does not exist" : "block= is required: the report has several chart blocks", ("parameter", "block"));
        if (!run.Charts.TryGetValue(block.Id, out var data)) throw ReportException.Of("not_found", $"the chart \"{block.Id}\" has no data in this run");
        var c = block.Chart!;
        var svg = ReportsSvg.Render(data, new ChartSvgOptions { Width = 800, Height = 420, Title = block.Title, Format = c.YFormat, Format2 = c.Y2Format, Stacked = c.Stacked == true, Horizontal = c.Horizontal == true, Percent = c.Percent == true, TimeZone = run.TimeZone });
        return Encoding.UTF8.GetBytes($"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n{svg}\n");
    }
}

/// <summary>One self-contained page: title, parameters, run time, blocks in a 12-column grid (stats, tables, inline SVG charts, text), print CSS.</summary>
public sealed class HtmlReportExporter : ReportExporterBase
{
    public override string Format => "html";
    public override string Title => "HTML";
    public override string ContentType => "text/html; charset=utf-8";
    public override string Extension => "html";

    private const string Css = """

        *{box-sizing:border-box}body{margin:0;padding:24px;font:14px/1.5 system-ui,-apple-system,"Segoe UI",Roboto,sans-serif;color:#111827;background:#fff}
        h1{font-size:24px;margin:0 0 4px}h2{font-size:16px;margin:0 0 8px}.muted{color:#6b7280;font-size:12px}
        .meta{margin:8px 0 20px;padding:10px 12px;background:#f9fafb;border:1px solid #e5e7eb;border-radius:8px;font-size:12px}
        .meta span{display:inline-block;margin-right:16px}.grid{display:grid;grid-template-columns:repeat(12,minmax(0,1fr));gap:16px}
        .block{border:1px solid #e5e7eb;border-radius:8px;padding:12px;min-width:0;break-inside:avoid;overflow:auto}
        .stat .value{font-size:28px;font-weight:600}.stat .change{font-size:12px}.up{color:#047857}.down{color:#b91c1c}
        table{border-collapse:collapse;width:100%;font-size:12px}th,td{padding:4px 8px;border-bottom:1px solid #e5e7eb;text-align:left;white-space:nowrap}
        th{background:#f9fafb;font-weight:600}td.n,th.n{text-align:right}tfoot td{font-weight:600;border-top:2px solid #d1d5db}
        .err{color:#b91c1c}.badge{display:inline-block;padding:0 6px;border-radius:9999px;background:#e0e7ff;color:#3730a3}
        svg{max-width:100%;height:auto}pre{background:#f3f4f6;padding:8px;border-radius:6px;overflow:auto}
        @media (max-width:700px){.grid{grid-template-columns:1fr}.grid>.block{grid-column:auto!important}}
        @media print{body{padding:0}.block{border-color:#d1d5db}table{font-size:10px}.grid{gap:10px}}
        @page{margin:14mm}
        """;

    private static string Esc(string s) => ReportsMarkdown.Escape(s);

    private static string ParamText(object? v, string tz)
    {
        switch (v)
        {
            case null: return "";
            case string s: return s;
            case ReportRange r: return $"{ReportsFormat.DateValue(r.From, "datetime", tz)} → {ReportsFormat.DateValue(r.To, "datetime", tz)}";
            case IReadOnlyDictionary<string, object?> d:
                if (d.GetValueOrDefault("from") is string f && f != "" && d.GetValueOrDefault("to") is string t && t != "") return $"{ReportsFormat.DateValue(f, "datetime", tz)} → {ReportsFormat.DateValue(t, "datetime", tz)}";
                return JsonSerializer.Serialize(v, ReportsJson.Options);
            case System.Collections.IEnumerable list: return string.Join(", ", list.Cast<object?>().Select(Js.Str));
            default: return Js.Str(v);
        }
    }

    private static string Cell(object? v, ReportColumn col, object?[] row, List<ReportColumn> columns, string tz)
    {
        if (v == null) return "";
        string? currency = null;
        if (!string.IsNullOrEmpty(col.CurrencyColumn))
        {
            var i = columns.FindIndex(c => c.Key == col.CurrencyColumn);
            var cv = i >= 0 && i < row.Length && row[i] != null ? Js.Str(row[i]) : "";
            currency = cv == "" ? null : cv;
        }
        var text = Esc(ReportsFormat.Value(v, null, col, tz, currency));
        return col.Format == "badge" ? $"<span class=\"badge\">{text}</span>" : text;
    }

    private static int CompareCells(object? x, object? y, int dir)
    {
        if (Equals(x, y) || (Js.IsNumber(x) && Js.IsNumber(y) && Js.ToDouble(x!) == Js.ToDouble(y!))) return 0;
        if (x == null) return 1;
        if (y == null) return -1;
        var nx = ReportsChartData.ToNumber(x);
        var ny = ReportsChartData.ToNumber(y);
        if (nx != null && ny != null) return Math.Sign(dir * (nx.Value - ny.Value));
        return dir * (string.CompareOrdinal(Js.Str(x), Js.Str(y)) < 0 ? -1 : 1);
    }

    private static string Table(ReportDatasetResult ds, ReportBlock block, string tz)
    {
        if (ds.Error != null) return $"<p class=\"err\">{Esc(ds.Error.Message)}</p>";
        var shown = ReportsExport.VisibleColumns(ds.Columns, block.Columns);
        IEnumerable<object?[]> rows = ds.Rows;
        if (block.Sort != null)
        {
            var i = ds.Columns.FindIndex(c => c.Key == block.Sort.Column);
            if (i >= 0)
            {
                var dir = block.Sort.Desc == true ? -1 : 1;
                rows = rows.OrderBy(r => r[i], Comparer<object?>.Create((a, b) => CompareCells(a, b, dir))).ToList();
            }
        }
        var rowList = rows.ToList();
        static bool Numeric(ReportColumn c) => c.Type is "number" or "integer" or "duration";
        var head = string.Concat(shown.Select(s => $"<th{(Numeric(s.Column) ? " class=\"n\"" : "")}>{Esc(s.Column.Label ?? s.Column.Key)}</th>"));
        var body = string.Concat(rowList.Select(r => $"<tr>{string.Concat(shown.Select(s => $"<td{(Numeric(s.Column) ? " class=\"n\"" : "")}>{Cell(r[s.Index], s.Column, r, ds.Columns, tz)}</td>"))}</tr>"));
        var foot = "";
        if (block.Totals is { Count: > 0 })
        {
            foot = $"<tfoot><tr>{string.Concat(shown.Select((s, n) =>
            {
                if (!block.Totals.Contains(s.Column.Key)) return $"<td>{(n == 0 ? "Total" : "")}</td>";
                var sum = 0.0;
                foreach (var r in rowList) sum += ReportsChartData.ToNumber(r[s.Index]) ?? 0;
                return $"<td class=\"n\">{Esc(ReportsFormat.Value(sum, null, s.Column, tz))}</td>";
            }))}</tr></tfoot>";
        }
        var note = ds.Truncated ? $"<p class=\"muted\">Showing the first {ds.RowCount} rows.</p>" : "";
        return $"<table><thead><tr>{head}</tr></thead><tbody>{body}</tbody>{foot}</table>{note}";
    }

    private static string Percent(double n) => $"{(n >= 0 ? "+" : "")}{Js.Num(Js.Round(n * 1000) / 10)}%";

    private static string BlockHtml(ReportBlock b, ReportRun run, ReportDefinition def)
    {
        var tz = run.TimeZone;
        var title = !string.IsNullOrEmpty(b.Title) ? $"<h2>{Esc(b.Title)}</h2>" : "";
        var span = $"style=\"grid-column:span {b.Width ?? 12}\"";
        switch (b.Type)
        {
            case "text":
                return $"<section class=\"block\" {span}>{title}{ReportsMarkdown.Render(run.Texts.GetValueOrDefault(b.Id) ?? b.Markdown ?? "")}</section>";
            case "stat":
            {
                run.Stats.TryGetValue(b.Id, out var s);
                var ds = def.Datasets.FirstOrDefault(d => d.Id == b.Dataset);
                run.Datasets.TryGetValue(b.Dataset!, out var result);
                var col = result?.Columns.FirstOrDefault(c => c.Key == b.Value) ?? ds?.Columns?.FirstOrDefault(c => c.Key == b.Value);
                var value = s?.Value != null ? ReportsFormat.Value(s.Value, b.Format, col, tz) : "–";
                var change = s?.Change != null ? $"<div class=\"change {(s.Change >= 0 ? "up" : "down")}\">{Esc(Percent(s.Change.Value))} vs previous period</div>" : "";
                var err = result?.Error != null ? $"<div class=\"err\">{Esc(result.Error.Message)}</div>" : "";
                return $"<section class=\"block stat\" {span}>{title}<div class=\"muted\">{Esc(b.Label ?? b.Value ?? "")}</div><div class=\"value\">{Esc(value)}</div>{change}{err}</section>";
            }
            case "table":
                return $"<section class=\"block\" {span}>{title}{Table(run.Datasets.GetValueOrDefault(b.Dataset!) ?? new ReportDatasetResult(), b, tz)}</section>";
            default:
            {
                run.Charts.TryGetValue(b.Id, out var data);
                var err = run.Datasets.GetValueOrDefault(b.Dataset!)?.Error;
                var c = b.Chart!;
                var svg = data != null
                    ? ReportsSvg.Render(data, new ChartSvgOptions { Width = 760, Height = 340, Format = c.YFormat, Format2 = c.Y2Format, Stacked = c.Stacked == true, Horizontal = c.Horizontal == true, Percent = c.Percent == true, TimeZone = tz }).Replace(" xmlns=\"http://www.w3.org/2000/svg\"", "")
                    : "";
                return $"<section class=\"block\" {span}>{title}{(err != null ? $"<p class=\"err\">{Esc(err.Message)}</p>" : svg)}</section>";
            }
        }
    }

    public override byte[] Export(ReportRun run, ReportDefinition definition, ReportExportOptions options)
    {
        var tz = run.TimeZone;
        var parameters = string.Concat(definition.Parameters.Select(p =>
        {
            run.Params.TryGetValue(p.Key, out var v);
            return $"<span><b>{Esc(string.IsNullOrEmpty(p.Label) ? p.Key : p.Label)}:</b> {Esc(ParamText(v, tz))}</span>";
        }));
        var failed = run.Datasets.Where(d => d.Value.Error != null).ToList();
        var html = $"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{Esc(run.ReportTitle)}</title>
            <style>{Css}</style></head>
            <body>
            <h1>{Esc(run.ReportTitle)}</h1>
            {(!string.IsNullOrEmpty(definition.Description) ? $"<div class=\"muted\">{Esc(definition.Description)}</div>" : "")}
            <div class="meta"><span><b>Run:</b> {Esc(ReportsFormat.DateValue(run.StartedAt, "datetime", tz))} ({Esc(tz)})</span><span><b>Status:</b> {Esc(run.Status)}</span>{parameters}</div>
            {(failed.Count > 0 ? $"<p class=\"err\">{string.Join("<br>", failed.Select(f => $"{Esc(f.Key)}: {Esc(f.Value.Error!.Message)}"))}</p>" : "")}
            <main class="grid">
            {string.Join("\n", definition.Blocks.Select(b => BlockHtml(b, run, definition)))}
            </main>
            </body></html>

            """;
        return Encoding.UTF8.GetBytes(html);
    }
}

public static class ReportsExporters
{
    /// <summary>The exporters of the reports package: csv, json, html, svg.</summary>
    public static IReadOnlyList<IReportExporter> Builtin() => [new CsvReportExporter(), new JsonReportExporter(), new HtmlReportExporter(), new SvgReportExporter()];
}
