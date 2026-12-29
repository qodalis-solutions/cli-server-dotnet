using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Qodalis.Server.Models;

namespace Qodalis.Server.Abstractions.Output;

/// <summary>
/// Plain text of typed values (output v2, spec section 2): what a v1 client and MCP see for a typed table cell or
/// key-value entry. The same rules in the Node and Python servers; numbers always in the invariant culture.
/// </summary>
public static class CliOutputFormat
{
    private static readonly string[] ByteUnits = ["B", "KB", "MB", "GB", "TB"];

    /// <summary>
    /// The plain text of a raw <paramref name="value"/> of a column or entry <paramref name="type"/>.
    /// <c>null</c> is an empty string for every type; a value of the wrong JSON type is shown as text
    /// (JavaScript's <c>String(value)</c>). Accepts CLR values and <see cref="JsonElement"/>s.
    /// </summary>
    public static string FormatCell(string? type, object? value)
    {
        value = Normalize(value);
        if (value == null) return string.Empty;

        switch (type)
        {
            case CliColumnTypes.Number:
                return IsNumber(value) ? JsNumber(ToDouble(value), value) : JsString(value);
            case CliColumnTypes.Bytes:
                return IsNumber(value) ? Bytes(ToDouble(value), value) : JsString(value);
            case CliColumnTypes.Duration:
                return IsNumber(value) ? Duration(ToDouble(value)) : JsString(value);
            case CliColumnTypes.Bool:
                return value is bool b ? (b ? "yes" : "no") : JsString(value);
            case CliColumnTypes.Link:
                if (value is IDictionary<string, object?> link
                    && link.TryGetValue("url", out var url) && url is string u)
                {
                    return link.TryGetValue("text", out var text) && text is string t && t.Length > 0
                        ? $"{t} ({u})"
                        : u;
                }
                return JsString(value);
            case CliColumnTypes.Tags:
                return value is IList<object?> tags
                    ? string.Join(", ", tags.Select(JsString))
                    : JsString(value);
            default:
                // text, code, status, datetime and unknown types
                return JsString(value);
        }
    }

    /// <summary>Base 1024, one decimal truncated: <c>512 B</c>, <c>1.0 KB</c>, <c>1.5 MB</c>, up to TB.</summary>
    public static string Bytes(double bytes) => Bytes(bytes, bytes);

    private static string Bytes(double bytes, object raw)
    {
        if (bytes < 1024) return $"{JsNumber(bytes, raw)} B";
        var value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < ByteUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        var truncated = Math.Floor(value * 10) / 10;
        return $"{truncated.ToString("F1", CultureInfo.InvariantCulture)} {ByteUnits[unit]}";
    }

    /// <summary>
    /// Milliseconds as <c>250 ms</c>, <c>1.5 s</c> (one decimal truncated, <c>.0</c> dropped), <c>5m 3s</c>,
    /// <c>2h 5m</c>, <c>3d 4h</c>; parts are floored.
    /// </summary>
    public static string Duration(double ms)
    {
        if (ms < 1000) return $"{JsNumber(Math.Floor(ms), null)} ms";
        if (ms < 60_000) return $"{JsNumber(Math.Floor(ms / 100) / 10, null)} s";
        var total = (long)Math.Floor(ms);
        if (ms < 3_600_000) return $"{total / 60_000}m {total % 60_000 / 1000}s";
        if (ms < 86_400_000) return $"{total / 3_600_000}h {total % 3_600_000 / 60_000}m";
        return $"{total / 86_400_000}d {total % 86_400_000 / 3_600_000}h";
    }

    /// <summary>
    /// JavaScript's <c>String(value)</c> of a normalized value: strings as is, numbers in JSON form, booleans
    /// <c>true</c>/<c>false</c>, arrays joined with <c>,</c>, objects <c>[object Object]</c>.
    /// </summary>
    internal static string JsString(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        bool b => b ? "true" : "false",
        IList<object?> list => string.Join(",", list.Select(JsString)),
        IDictionary<string, object?> => "[object Object]",
        _ when IsNumber(value) => JsNumber(ToDouble(value), value),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    /// <summary>A number in JSON / JavaScript form: <c>42</c>, <c>1234.5</c>, <c>1e+21</c>.</summary>
    public static string JsNumber(double value) => JsNumber(value, null);

    private static string JsNumber(double value, object? raw)
    {
        switch (raw)
        {
            case long or int or short or sbyte or byte or ushort or uint:
                return Convert.ToString(raw, CultureInfo.InvariantCulture)!;
            case ulong ul:
                return ul.ToString(CultureInfo.InvariantCulture);
            case decimal d:
                return NormalizeDecimal(d).ToString(CultureInfo.InvariantCulture);
        }

        if (double.IsNaN(value)) return "NaN";
        if (double.IsPositiveInfinity(value)) return "Infinity";
        if (double.IsNegativeInfinity(value)) return "-Infinity";
        if (value == 0) return "0";
        if (value == Math.Floor(value) && Math.Abs(value) <= 9007199254740992d)
            return new BigInteger(value).ToString(CultureInfo.InvariantCulture);

        // Shortest round-trip digits, laid out like JavaScript (decimal notation for 1e-7 < |x| < 1e21)
        var shortest = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var e = shortest.IndexOfAny(['E', 'e']);
        var mantissa = e >= 0 ? shortest[..e] : shortest;
        var exp = e >= 0 ? int.Parse(shortest[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : 0;
        var dot = mantissa.IndexOf('.');
        var intPart = dot >= 0 ? mantissa[..dot] : mantissa;
        var digits = intPart + (dot >= 0 ? mantissa[(dot + 1)..] : string.Empty);
        // The decimal point sits after `point` digits of `all`
        var point = intPart.Length + exp;
        var all = digits.TrimStart('0');
        point -= digits.Length - all.Length;
        all = all.TrimEnd('0');
        if (all.Length == 0) return "0";
        var exponent = point - 1;
        var negative = value < 0;

        string text;
        if (exponent >= 21 || exponent < -6)
        {
            var m = all.Length == 1 ? all : $"{all[0]}.{all[1..]}";
            text = $"{m}e{(exponent >= 0 ? "+" : "-")}{Math.Abs(exponent)}";
        }
        else if (point <= 0)
        {
            text = "0." + new string('0', -point) + all;
        }
        else if (point >= all.Length)
        {
            text = all + new string('0', point - all.Length);
        }
        else
        {
            text = $"{all[..point]}.{all[point..]}";
        }
        return negative ? "-" + text : text;
    }

    /// <summary>The decimal without trailing zeros (<c>42.0m</c> becomes <c>42m</c>, serialized <c>42</c>).</summary>
    public static decimal NormalizeDecimal(decimal value) => value / 1.000000000000000000000000000000000m;

    /// <summary>
    /// A cell value as the JSON model sees it: <see cref="JsonElement"/>s become CLR values (strings, booleans,
    /// numbers, <c>IList&lt;object?&gt;</c>, <c>IDictionary&lt;string, object?&gt;</c>), as do other lists and
    /// dictionaries; <c>null</c> stays null.
    /// </summary>
    internal static object? Normalize(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case JsonElement element:
                return element.ValueKind switch
                {
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    JsonValueKind.String => element.GetString(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
                    JsonValueKind.Array => element.EnumerateArray().Select(e => Normalize(e)).ToList(),
                    JsonValueKind.Object => element.EnumerateObject()
                        .ToDictionary(p => p.Name, p => Normalize(p.Value)),
                    _ => element.GetRawText(),
                };
            case string or bool:
                return value;
            case IDictionary<string, object?> dict:
                return dict.ToDictionary(p => p.Key, p => Normalize(p.Value));
            case IDictionary dictionary:
                {
                    var result = new Dictionary<string, object?>();
                    foreach (DictionaryEntry entry in dictionary)
                        result[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = Normalize(entry.Value);
                    return result;
                }
            case IEnumerable enumerable:
                return enumerable.Cast<object?>().Select(Normalize).ToList();
            case CliLinkValue link:
                return new Dictionary<string, object?> { ["text"] = link.Text, ["url"] = link.Url };
            default:
                return value;
        }
    }

    internal static bool IsNumber(object value) =>
        value is int or long or double or float or decimal or short or byte or sbyte or ushort or uint or ulong;

    private static double ToDouble(object value) => Convert.ToDouble(value, CultureInfo.InvariantCulture);
}

/// <summary>A link cell or entry value with a text: <c>{ "text": "Docs", "url": "https://..." }</c>.</summary>
/// <param name="Text">The text shown.</param>
/// <param name="Url">The URL.</param>
public sealed record CliLinkValue(
    [property: System.Text.Json.Serialization.JsonPropertyName("text")] string Text,
    [property: System.Text.Json.Serialization.JsonPropertyName("url")] string Url);
