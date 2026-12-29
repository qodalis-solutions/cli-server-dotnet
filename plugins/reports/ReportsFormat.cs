using System.Globalization;
using System.Text;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>Display formatting of cell values (tables of the HTML export, axis labels). Locale-neutral: en-US digits.</summary>
public static class ReportsFormat
{
    /// <summary><c>Intl.NumberFormat('en-US')</c>: grouped digits; with <paramref name="decimals"/> exactly that many, else up to 2. Rounds half away from zero on the shortest decimal text of the number.</summary>
    public static string Number(double n, int? decimals = null)
    {
        if (double.IsNaN(n)) return "NaN";
        if (double.IsInfinity(n)) return n > 0 ? "∞" : "-∞";
        var minFraction = decimals ?? 0;
        var maxFraction = decimals ?? 2;
        string text;
        if (Math.Abs(n) < 7.9e27 && decimal.TryParse(n.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            var rounded = Math.Round(d, maxFraction, MidpointRounding.AwayFromZero);
            text = rounded.ToString("N" + maxFraction, CultureInfo.InvariantCulture);
        }
        else text = n.ToString("N" + maxFraction, CultureInfo.InvariantCulture);
        // trim trailing zeros beyond the minimum
        var dot = text.IndexOf('.');
        if (dot >= 0)
        {
            var keep = text.Length;
            while (keep > dot + 1 + minFraction && text[keep - 1] == '0') keep--;
            if (keep == dot + 1) keep = dot;
            text = text[..keep];
        }
        // -0 shows as 0 (Intl: "-0" for negative zero, but a rounded-to-zero negative shows "-0" too; keep the JavaScript behavior)
        return text;
    }

    /// <summary><c>1h 2m 3s</c> from milliseconds.</summary>
    public static string Duration(double ms)
    {
        if (!double.IsFinite(ms)) return "";
        if (Math.Abs(ms) < 1000) return $"{Js.Num(Js.Round(ms))}ms";
        var s = (long)Math.Floor(Math.Abs(ms) / 1000);
        var days = s / 86400;
        s -= days * 86400;
        var h = s / 3600;
        s -= h * 3600;
        var m = s / 60;
        s -= m * 60;
        var parts = new List<string>();
        if (days != 0) parts.Add($"{days}d");
        if (h != 0) parts.Add($"{h}h");
        if (m != 0) parts.Add($"{m}m");
        if (s != 0 || (days == 0 && h == 0 && m == 0)) parts.Add($"{s}s");
        return (ms < 0 ? "-" : "") + string.Join(' ', parts);
    }

    public static string Bytes(double n)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        var v = Math.Abs(n);
        var u = 0;
        while (v >= 1024 && u < units.Length - 1)
        {
            v /= 1024;
            u++;
        }
        return $"{(n < 0 ? "-" : "")}{(u == 0 ? Js.Num(Js.Round(v)) : Number(v, 1))} {units[u]}";
    }

    /// <summary>A date or datetime (ISO text) as <c>yyyy-MM-dd</c> / <c>yyyy-MM-dd HH:mm</c> in the zone.</summary>
    public static string DateValue(object? v, string kind, string timeZone)
    {
        if (v is string t && System.Text.RegularExpressions.Regex.IsMatch(t, @"^\d{4}-\d{2}-\d{2}\z")) return t;
        long? ms = null;
        if (v is string s)
        {
            var withZone = System.Text.RegularExpressions.Regex.IsMatch(s, @"[zZ]\z|[+-]\d{2}:?\d{2}\z") ? s : s.Replace(' ', 'T') + "Z";
            ms = ReportsTime.ParseInstant(withZone, "UTC");
            // Date.parse also reads a few forms the strict parser does not; fall back to the framework for those
            if (ms == null && DateTimeOffset.TryParse(withZone, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto)) ms = dto.ToUnixTimeMilliseconds();
        }
        if (ms == null) return Js.Str(v);
        var p = ReportsTime.Parts(ms.Value, timeZone);
        var day = $"{Js.Pad(p.Year, 4)}-{Js.Pad(p.Month)}-{Js.Pad(p.Day)}";
        return kind == "date" ? day : $"{day} {Js.Pad(p.Hour)}:{Js.Pad(p.Minute)}";
    }

    /// <summary>Formats a value for display by a format (or the column's type). <c>percent</c> values are percentages already (25 = 25%).</summary>
    public static string Value(object? v, string? format, ReportColumn? column = null, string timeZone = "UTC", string? currencyOf = null)
    {
        if (v == null) return "";
        var f = format ?? column?.Format ?? column?.Type switch
        {
            "date" => "date",
            "datetime" => "datetime",
            "duration" => "duration",
            "number" or "integer" => "number",
            _ => null,
        };
        if (format == null && column?.Format != null) f = column.Format;
        double? n = Js.IsNumber(v) ? Js.ToDouble(v) : v is string str && str.Trim() != "" && Js.ParseNumber(str) is { } parsed ? parsed : null;
        switch (f)
        {
            case "number":
                return n == null ? Js.Str(v) : Number(n.Value, column?.Decimals ?? (column?.Type == "integer" ? 0 : null));
            case "percent":
                return n == null ? Js.Str(v) : $"{Number(n.Value, column?.Decimals ?? 1)}%";
            case "currency":
            {
                if (n == null) return Js.Str(v);
                var cur = currencyOf ?? column?.Currency;
                var d = column?.Decimals ?? 2;
                return cur != null ? $"{Number(n.Value, d)} {cur}" : Number(n.Value, d);
            }
            case "bytes":
                return n == null ? Js.Str(v) : Bytes(n.Value);
            case "duration":
                return n == null ? Js.Str(v) : Duration(n.Value);
            case "date":
                return DateValue(v, "date", timeZone);
            case "datetime":
                return DateValue(v, "datetime", timeZone);
            default:
                return v is System.Collections.IEnumerable and not string || v is IReadOnlyDictionary<string, object?> ? System.Text.Json.JsonSerializer.Serialize(v, ReportsJson.Options) : Js.Str(v);
        }
    }

    /// <summary>
    /// The text of a stat: the block's <c>format</c> wins over the column's; decimals and currency come from the column; with
    /// <c>currencyColumn</c> the first row's value of that column.
    /// </summary>
    public static string Stat(object? value, ReportBlock block, ReportDatasetResult? result, ReportColumn? column, string timeZone = "UTC")
    {
        if (value == null) return "–";
        string? currency = null;
        if (column?.CurrencyColumn is { Length: > 0 } cc && result != null)
        {
            var i = result.Columns.FindIndex(c => c.Key == cc);
            if (i >= 0 && result.Rows.Count > 0 && i < result.Rows[0].Length && result.Rows[0][i] is { } first) currency = Js.Str(first);
        }
        return Value(value, block.Format, column, timeZone, currency);
    }

    /// <summary>A short axis label: 1.2k, 3.4M.</summary>
    public static string Compact(double n)
    {
        var a = Math.Abs(n);
        static string Trim(string s) => s.EndsWith(".0", StringComparison.Ordinal) ? s[..^2] : s;
        if (a >= 1e9) return Trim(Number(n / 1e9, 1)) + "B";
        if (a >= 1e6) return Trim(Number(n / 1e6, 1)) + "M";
        if (a >= 1e4) return Trim(Number(n / 1e3, 1)) + "k";
        return Number(n);
    }
}
