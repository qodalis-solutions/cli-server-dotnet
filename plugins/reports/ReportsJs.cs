using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>JavaScript-like conversions the Node reference relies on (number text, plain values from JSON, numeric cells).</summary>
internal static class Js
{
    /// <summary>A number as <c>String(n)</c> in JavaScript: shortest round-trip digits, plain notation from 1e-6 up to 1e21.</summary>
    public static string Num(double d)
    {
        if (double.IsNaN(d)) return "NaN";
        if (double.IsPositiveInfinity(d)) return "Infinity";
        if (double.IsNegativeInfinity(d)) return "-Infinity";
        if (d == 0) return "0";
        var s = d.ToString("R", CultureInfo.InvariantCulture);
        var sign = "";
        if (s[0] == '-')
        {
            sign = "-";
            s = s[1..];
        }
        // digits and the decimal exponent n such that value = 0.DIGITS * 10^n
        var exp = 0;
        var e = s.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            exp = int.Parse(s[(e + 1)..], CultureInfo.InvariantCulture);
            s = s[..e];
        }
        var dot = s.IndexOf('.');
        var intPart = dot < 0 ? s : s[..dot];
        var frac = dot < 0 ? "" : s[(dot + 1)..];
        var digits = (intPart + frac).TrimStart('0');
        var lead = (intPart + frac).Length - (intPart + frac).TrimStart('0').Length;
        var point = intPart.Length + exp - lead; // position of the decimal point relative to the first significant digit
        digits = digits.TrimEnd('0');
        if (digits.Length == 0) return "0";
        var k = digits.Length;
        var n = point;
        if (k <= n && n <= 21) return sign + digits + new string('0', n - k);
        if (0 < n && n <= 21) return sign + digits[..n] + "." + digits[n..];
        if (-6 < n && n <= 0) return sign + "0." + new string('0', -n) + digits;
        var ex = n - 1;
        var es = ex < 0 ? "-" : "+";
        var m = k == 1 ? digits : digits[..1] + "." + digits[1..];
        return sign + m + "e" + es + Math.Abs(ex).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary><c>Math.round</c>: halves go up.</summary>
    public static double Round(double x) => Math.Floor(x + 0.5);

    /// <summary><c>Number(x.toPrecision(12))</c>.</summary>
    public static double Precision12(double x) => x == 0 || double.IsNaN(x) || double.IsInfinity(x) ? x : double.Parse(x.ToString("E11", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>A plain value: text, number, boolean, null, a list (<c>List&lt;object?&gt;</c>) or an object (<c>Dictionary&lt;string, object?&gt;</c>).</summary>
    public static object? Plain(object? v)
    {
        switch (v)
        {
            case null: return null;
            case JsonNode n: return FromNode(n);
            case JsonElement e: return FromElement(e);
            case IReadOnlyDictionary<string, object?> d: return d.ToDictionary(p => p.Key, p => Plain(p.Value));
            case System.Collections.IDictionary d:
                var o = new Dictionary<string, object?>();
                foreach (System.Collections.DictionaryEntry p in d) o[p.Key.ToString()!] = Plain(p.Value);
                return o;
            case string: return v;
            case System.Collections.IEnumerable l: return l.Cast<object?>().Select(Plain).ToList();
            default: return v;
        }
    }

    private static object? FromNode(JsonNode n)
    {
        switch (n)
        {
            case JsonObject o: return o.ToDictionary(p => p.Key, p => FromNode2(p.Value));
            case JsonArray a: return a.Select(FromNode2).ToList();
            case JsonValue val:
                if (val.TryGetValue<JsonElement>(out var el)) return FromElement(el);
                if (val.TryGetValue<string>(out var s)) return s;
                if (val.TryGetValue<bool>(out var b)) return b;
                if (val.TryGetValue<long>(out var l)) return (double)l;
                if (val.TryGetValue<double>(out var dbl)) return dbl;
                return val.ToString();
        }
        return null;
    }

    private static object? FromNode2(JsonNode? n) => n == null ? null : FromNode(n);

    public static object? FromElement(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => e.EnumerateArray().Select(FromElement).ToList(),
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => FromElement(p.Value)),
        _ => null,
    };

    /// <summary>True for a number of any CLR numeric type (text and booleans are not numbers).</summary>
    public static bool IsNumber(object? v) => v is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal or BigInteger;

    public static double ToDouble(object v) => v switch
    {
        double d => d,
        float f => f,
        decimal m => (double)m,
        BigInteger b => (double)b,
        ulong u => u,
        _ => Convert.ToDouble(v, CultureInfo.InvariantCulture),
    };

    /// <summary><c>Number(text)</c> of a trimmed, non-empty text (a finite number), else null.</summary>
    public static double? ParseNumber(string s)
    {
        var t = s.Trim();
        if (t.Length == 0) return null;
        if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return null;
        return double.IsFinite(d) ? d : null;
    }

    public static bool IsInteger(double d) => double.IsFinite(d) && Math.Floor(d) == d;

    /// <summary><c>String(v)</c> for a plain value.</summary>
    public static string Str(object? v) => v switch
    {
        null => "null",
        string s => s,
        bool b => b ? "true" : "false",
        DateTime dt => IsoDate(new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime()).ToUnixTimeMilliseconds()),
        DateTimeOffset dto => IsoDate(dto.ToUnixTimeMilliseconds()),
        _ when IsNumber(v) => v is long or int or short or sbyte or byte or ushort or uint ? Convert.ToString(v, CultureInfo.InvariantCulture)! : v is BigInteger bi ? bi.ToString(CultureInfo.InvariantCulture) : Num(ToDouble(v)),
        _ => v.ToString() ?? "",
    };

    /// <summary><c>new Date(ms).toISOString()</c>.</summary>
    public static string IsoDate(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static string Pad(long n, int w = 2) => n.ToString(CultureInfo.InvariantCulture).PadLeft(w, '0');
}
