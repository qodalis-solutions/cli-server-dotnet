using System.Globalization;
using System.Text.RegularExpressions;
using ClosedXML.Excel;

namespace Qodalis.Server.Plugin.Reports.Xlsx;

/// <summary>
/// The <c>xlsx</c> exporter of the reports plugin: a "Summary" sheet (title, run time, parameters, stats) and one sheet per
/// dataset with typed cells, number formats, a bold frozen header and an autofilter. Chart blocks are not drawn (a note on
/// the Summary sheet lists them): use the HTML, PDF or PNG export for pictures.
/// <list type="bullet">
/// <item>Dates and datetimes hold the wall-clock time of the run's time zone (a workbook has no zone).</item>
/// <item><c>percent</c> values are percentages already (25 = 25%): the number stays 25, the format is <c>#,##0.0"%"</c>; a stat's <c>change</c> is a fraction (<c>0.0%</c>).</item>
/// <item><c>duration</c> (milliseconds) is a fraction of a day with <c>[h]:mm:ss</c>; <c>bytes</c> a plain number.</item>
/// <item>A string is always a string: a value starting with <c>=</c>, <c>+</c>, <c>-</c> or <c>@</c> is stored as text, never as a formula.</item>
/// </list>
/// </summary>
public sealed partial class XlsxReportExporter : IReportExporter
{
    public const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private const double MsPerDay = 86_400_000;
    private const int MaxWidth = 60;
    private const int MinWidth = 8;
    private const int WidthSample = 1000;
    private const double MaxSafeInteger = 9007199254740991;
    private static readonly XLColor HeaderFill = XLColor.FromHtml("#F3F4F6");

    public string Format => "xlsx";
    public string Title => "Excel";
    public string ContentType => XlsxContentType;
    public string Extension => "xlsx";

    [GeneratedRegex(@"^(\d{4})-(\d{2})-(\d{2})\z")]
    private static partial Regex DateOnlyPattern();

    [GeneratedRegex("[\u0000-\u0008\u000b\u000c\u000e-\u001f]")]
    private static partial Regex ControlChars();

    [GeneratedRegex(@"[\[\]:*?/\\]")]
    private static partial Regex InvalidSheetChars();

    /// <summary>Control characters XML cannot hold.</summary>
    private static string Clean(string s) => ControlChars().Replace(s, "");

    public Task<byte[]> ExportAsync(ReportRun run, ReportDefinition definition, ReportExportOptions options, CancellationToken cancellationToken = default)
    {
        try
        {
            return Task.FromResult(Build(run, definition));
        }
        catch (Exception e)
        {
            return Task.FromException<byte[]>(e);
        }
    }

    /// <summary>The workbook as bytes.</summary>
    public static byte[] Build(ReportRun run, ReportDefinition definition)
    {
        using var wb = new XLWorkbook();
        wb.Properties.Author = "Qodalis CLI reports";
        wb.Properties.Title = Clean(run.ReportTitle);
        var used = new HashSet<string>();
        AddSummarySheet(wb, SheetName("Summary", used), run, definition);
        foreach (var (id, ds) in run.Datasets) AddDatasetSheet(wb, SheetName(id, used), ds, run.TimeZone);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    /// <summary>A sheet name: no <c>[]:*?/\</c>, no apostrophe at the ends, at most 31 characters, unique (case-insensitive) among <paramref name="used"/>.</summary>
    public static string SheetName(string id, ISet<string> used)
    {
        var clean = InvalidSheetChars().Replace(id, "_").Trim('\'').Trim();
        if (clean.Length == 0) clean = "Sheet";
        var name = clean.Length > 31 ? clean[..31] : clean;
        for (var n = 2; used.Contains(name.ToLowerInvariant()); n++)
        {
            var suffix = $"_{n}";
            name = $"{(clean.Length > 31 - suffix.Length ? clean[..(31 - suffix.Length)] : clean)}{suffix}";
        }
        used.Add(name.ToLowerInvariant());
        return name;
    }

    private static string DecimalsFormat(int? decimals, bool whole)
    {
        var d = decimals ?? (whole ? 0 : (int?)null);
        if (d == null) return "General";
        return d <= 0 ? "#,##0" : $"#,##0.{new string('0', Math.Min(d.Value, 15))}";
    }

    private static string? CurrencyCode(string? code)
    {
        var c = new string((code ?? "").Where(char.IsAsciiLetter).ToArray()).ToUpperInvariant();
        return c.Length == 0 ? null : c;
    }

    /// <summary>The effective display format of a column (the column's <c>format</c>, else its type's).</summary>
    private static string? EffectiveFormat(ReportColumn column) => column.Format ?? column.Type switch
    {
        "date" => "date",
        "datetime" => "datetime",
        "duration" => "duration",
        "number" or "integer" => "number",
        _ => null,
    };

    /// <summary>The Excel number format of a cell; <paramref name="currency"/> is the code of the row (<c>currencyColumn</c>) or of the column. Null: none.</summary>
    public static string? NumberFormat(ReportColumn column, string? currency = null)
    {
        switch (EffectiveFormat(column))
        {
            case "number": return DecimalsFormat(column.Decimals, column.Type == "integer");
            case "percent": return $"{DecimalsFormat(column.Decimals ?? 1, false)}\"%\"";
            case "currency":
            {
                var code = CurrencyCode(currency ?? column.Currency);
                return code != null ? $"{DecimalsFormat(column.Decimals ?? 2, false)} \"{code}\"" : DecimalsFormat(column.Decimals ?? 2, false);
            }
            case "bytes": return "#,##0";
            case "duration": return "[h]:mm:ss";
            case "date": return "yyyy-mm-dd";
            case "datetime": return "yyyy-mm-dd hh:mm";
            default: return null;
        }
    }

    private static double? ToNumber(object? v)
    {
        switch (v)
        {
            case null or bool: return null;
            case string s:
            {
                if (Js.ParseNumber(s) is not { } n) return null;
                // A bigint above 2^53 comes as a string: it stays text rather than losing digits
                return !Js.IsInteger(n) || Math.Abs(n) <= MaxSafeInteger ? n : null;
            }
            case long l: return Math.Abs((double)l) <= MaxSafeInteger ? l : null;
            case ulong u: return u <= MaxSafeInteger ? u : null;
            case System.Numerics.BigInteger b: return System.Numerics.BigInteger.Abs(b) <= (System.Numerics.BigInteger)MaxSafeInteger ? (double)b : null;
            default:
                if (!Js.IsNumber(v)) return null;
                var d = Js.ToDouble(v);
                return double.IsFinite(d) ? d : null;
        }
    }

    /// <summary>An instant as the date whose parts are the wall-clock parts of the zone (what Excel shows).</summary>
    private static DateTime WallClock(long ms, string timeZone)
    {
        var p = ReportsTime.Parts(ms, timeZone);
        var millis = (int)(((ms % 1000) + 1000) % 1000);
        return new DateTime((int)p.Year, p.Month, p.Day, p.Hour, p.Minute, p.Second, millis, DateTimeKind.Unspecified);
    }

    private static DateTime? ParseDate(object? v, string timeZone, bool dateOnly)
    {
        try
        {
            if (v is string raw && DateOnlyPattern().Match(raw.Trim()) is { Success: true } d)
                return new DateTime(int.Parse(d.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(d.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(d.Groups[3].Value, CultureInfo.InvariantCulture), 0, 0, 0, DateTimeKind.Unspecified);
            // A text without a zone is UTC (the wire format of the reports plugin)
            if (v is not (string or DateTime or DateTimeOffset) || ReportsTime.ParseInstant(v is string s ? s.Trim().Replace(' ', 'T') : v, "UTC") is not { } ms) return null;
            var local = WallClock(ms, timeZone);
            return dateOnly ? local.Date : local;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private readonly record struct Typed(object? Value, string? Format);

    /// <summary>A report value as a typed cell: a double, bool, DateTime or string (null: an empty cell).</summary>
    private static Typed TypedCell(object? v, ReportColumn column, object?[] row, List<ReportColumn> columns, string timeZone)
    {
        if (v == null) return new Typed(null, null);
        var f = EffectiveFormat(column);
        string? currency = null;
        if (!string.IsNullOrEmpty(column.CurrencyColumn))
        {
            var i = columns.FindIndex(c => c.Key == column.CurrencyColumn);
            var text = i >= 0 && i < row.Length && row[i] != null ? Js.Str(row[i]) : "";
            currency = text == "" ? null : text;
        }
        var format = NumberFormat(column, currency);
        if (column.Type == "boolean")
        {
            if (v is bool b) return new Typed(b, null);
            if (v is "true" or "false") return new Typed(v is "true", null);
            if (Js.IsNumber(v) && Js.ToDouble(v) is 0 or 1) return new Typed(Js.ToDouble(v) == 1, null);
        }
        else if (column.Type is "date" or "datetime" || f is "date" or "datetime")
        {
            if (ParseDate(v, timeZone, column.Type == "date" || f == "date") is { } d)
                return new Typed(d, format ?? (column.Type == "date" ? "yyyy-mm-dd" : "yyyy-mm-dd hh:mm"));
        }
        else if (column.Type == "duration")
        {
            if (ToNumber(v) is { } n) return new Typed(n / MsPerDay, "[h]:mm:ss");
        }
        else if (column.Type is "number" or "integer")
        {
            if (ToNumber(v) is { } n) return new Typed(n, format);
        }
        if (v is bool bb) return new Typed(bb, null);
        if (Js.IsNumber(v) && ToNumber(v) is { } num) return new Typed(num, format);
        if (v is DateTime or DateTimeOffset) return new Typed(Js.Str(v), null);
        var str = v is string s2 ? s2 : v is System.Collections.IEnumerable or IReadOnlyDictionary<string, object?> ? System.Text.Json.JsonSerializer.Serialize(v, ReportsJson.Options) : Js.Str(v);
        return new Typed(Clean(str), null);
    }

    private static string ColumnLabel(ReportColumn c) => Clean(c.Label ?? c.Key);

    /// <summary>Sets a value; a string is text whatever it starts with (never parsed as a formula or a number).</summary>
    private static void Put(IXLCell cell, object value, string? format)
    {
        switch (value)
        {
            case string s: cell.SetValue(s); break;
            case bool b: cell.SetValue(b); break;
            case DateTime d: cell.SetValue(d); break;
            case double n: cell.SetValue(n); break;
        }
        if (format is { Length: > 0 } && format != "General") cell.Style.NumberFormat.Format = format;
    }

    private static void AddDatasetSheet(XLWorkbook wb, string name, ReportDatasetResult ds, string tz)
    {
        var ws = wb.Worksheets.Add(name);
        if (ds.Error != null)
        {
            ws.Cell(1, 1).SetValue("This dataset failed");
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(2, 1).SetValue(Clean(ds.Error.Message));
            ws.Cell(2, 2).SetValue(Clean(ds.Error.Code));
            ws.Column(1).Width = MaxWidth;
            return;
        }
        var shown = ds.Columns.Select((column, index) => (column, index)).Where(c => c.column.Hidden != true).ToList();
        var widths = shown.Select(s => (double)ColumnLabel(s.column).Length + 2).ToArray();
        for (var c = 0; c < shown.Count; c++)
        {
            var cell = ws.Cell(1, c + 1);
            cell.SetValue(ColumnLabel(shown[c].column));
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = HeaderFill;
        }
        for (var rowIndex = 0; rowIndex < ds.Rows.Count; rowIndex++)
        {
            var r = ds.Rows[rowIndex];
            for (var c = 0; c < shown.Count; c++)
            {
                var (column, index) = shown[c];
                var typed = TypedCell(r[index], column, r, ds.Columns, tz);
                if (typed.Value == null) continue;
                Put(ws.Cell(rowIndex + 2, c + 1), typed.Value, typed.Format);
                if (rowIndex < WidthSample)
                {
                    var text = typed.Value is string s ? s : ReportsFormat.Value(r[index], null, column, tz);
                    widths[c] = Math.Max(widths[c], Math.Min(text.Length + 2, MaxWidth));
                }
            }
        }
        for (var i = 0; i < widths.Length; i++) ws.Column(i + 1).Width = Math.Max(MinWidth, Math.Min(MaxWidth, widths[i]));
        if (shown.Count > 0)
        {
            ws.SheetView.FreezeRows(1);
            ws.Range(1, 1, 1, shown.Count).SetAutoFilter();
        }
    }

    private static string ParamText(object? v, string tz)
    {
        switch (v)
        {
            case null: return "";
            case string s: return s;
            case ReportRange r: return $"{ReportsFormat.DateValue(r.From, "datetime", tz)} → {ReportsFormat.DateValue(r.To, "datetime", tz)}";
            case IReadOnlyDictionary<string, object?> d:
                if (d.GetValueOrDefault("from") is string f && f != "" && d.GetValueOrDefault("to") is string t && t != "")
                    return $"{ReportsFormat.DateValue(f, "datetime", tz)} → {ReportsFormat.DateValue(t, "datetime", tz)}";
                return System.Text.Json.JsonSerializer.Serialize(v, ReportsJson.Options);
            case System.Collections.IEnumerable list: return string.Join(", ", list.Cast<object?>().Select(Js.Str));
            default: return Js.Str(v);
        }
    }

    private static void AddSummarySheet(XLWorkbook wb, string name, ReportRun run, ReportDefinition def)
    {
        var tz = run.TimeZone;
        var ws = wb.Worksheets.Add(name);
        ws.Column(1).Width = 28;
        ws.Column(2).Width = 36;
        ws.Column(3).Width = 16;
        var row = 0;
        IXLCell Cell(int col) => ws.Cell(row, col);
        void Heading(string text)
        {
            row += 2;
            Cell(1).SetValue(text);
            Cell(1).Style.Font.Bold = true;
            Cell(1).Style.Font.FontSize = 12;
        }
        void Line(string a, string? b = null)
        {
            row++;
            Cell(1).SetValue(a);
            if (b != null) Cell(2).SetValue(b);
        }

        Line(Clean(run.ReportTitle));
        Cell(1).Style.Font.Bold = true;
        Cell(1).Style.Font.FontSize = 16;
        if (!string.IsNullOrEmpty(def.Description))
        {
            Line(Clean(def.Description));
            Cell(1).Style.Font.FontColor = XLColor.FromHtml("#6B7280");
        }
        row++;
        Line("Run time");
        if (ParseDate(run.StartedAt, tz, false) is { } started)
        {
            Cell(2).SetValue(started);
            Cell(2).Style.NumberFormat.Format = "yyyy-mm-dd hh:mm:ss";
        }
        else Cell(2).SetValue(run.StartedAt);
        Cell(2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
        Line("Time zone", tz);
        Line("Status", run.Status);

        if (def.Parameters.Count > 0)
        {
            Heading("Parameters");
            foreach (var p in def.Parameters)
            {
                run.Params.TryGetValue(p.Key, out var v);
                Line(Clean(string.IsNullOrEmpty(p.Label) ? p.Key : p.Label), Clean(ParamText(v, tz)));
            }
        }

        var stats = def.Blocks.Where(b => b.Type == "stat").ToList();
        if (stats.Count > 0)
        {
            Heading("Stats");
            row++;
            Cell(1).SetValue("Stat");
            Cell(2).SetValue("Value");
            Cell(3).SetValue("Change");
            ws.Row(row).Style.Font.Bold = true;
            foreach (var b in stats)
            {
                run.Stats.TryGetValue(b.Id, out var s);
                var result = b.Dataset != null ? run.Datasets.GetValueOrDefault(b.Dataset) : null;
                var col = result?.Columns.FirstOrDefault(c => c.Key == b.Value) ?? def.Datasets.FirstOrDefault(d => d.Id == b.Dataset)?.Columns?.FirstOrDefault(c => c.Key == b.Value);
                Line(Clean(b.Label ?? b.Title ?? b.Value ?? ""));
                if (s?.Value is { } value)
                {
                    var merged = (col ?? new ReportColumn { Type = "number" }).Clone();
                    if (b.Format != null) merged.Format = b.Format;
                    // with currencyColumn, the first row's value
                    if (!string.IsNullOrEmpty(merged.CurrencyColumn) && result != null)
                    {
                        var ci = result.Columns.FindIndex(c => c.Key == merged.CurrencyColumn);
                        if (ci >= 0 && result.Rows.Count > 0 && ci < result.Rows[0].Length && result.Rows[0][ci] is { } cur) merged.Currency = cur.ToString();
                        merged.CurrencyColumn = null;
                    }
                    Cell(2).SetValue(value);
                    if (NumberFormat(merged) is { } format && format != "General") Cell(2).Style.NumberFormat.Format = format;
                    Cell(2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
                }
                if (s?.Change is { } change)
                {
                    Cell(3).SetValue(change);
                    Cell(3).Style.NumberFormat.Format = "+0.0%;-0.0%;0.0%";
                }
            }
        }

        var charts = def.Blocks.Where(b => b.Type == "chart").ToList();
        if (charts.Count > 0)
        {
            Heading("Charts");
            Line($"{(charts.Count == 1 ? "The chart is" : "The charts are")} not drawn in the workbook (use the HTML, PDF or PNG export): {string.Join(", ", charts.Select(b => Clean(b.Title ?? b.Id)))}");
        }
    }
}
