using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The request-body helpers of the site service (the Node plugin's <c>validation.ts</c>, same semantics and the same messages naming the field).
/// Absent keys and <c>null</c> both read as "not given"; use <see cref="Has"/> where the two differ.
/// </summary>
public static class SiteValidation
{
    /// <summary>The characters JavaScript's <c>trim</c> and <c>\s</c> treat as white space.</summary>
    public const string JsWhitespaceClass = "\\t\\n\\v\\f\\r \\u00A0\\u1680\\u2000-\\u200A\\u2028\\u2029\\u202F\\u205F\\u3000\\uFEFF";

    private static bool IsJsWhitespace(char c) =>
        c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u00A0' or '\u1680' or '\u2028' or '\u2029' or '\u202F' or '\u205F' or '\u3000' or '\uFEFF'
        || (c >= '\u2000' && c <= '\u200A');

    /// <summary>JavaScript's <c>String.prototype.trim</c>.</summary>
    public static string JsTrim(string s)
    {
        var start = 0;
        var end = s.Length;
        while (start < end && IsJsWhitespace(s[start])) start++;
        while (end > start && IsJsWhitespace(s[end - 1])) end--;
        return s[start..end];
    }

    /// <summary>True when the key is in the object (a value of null counts: JavaScript's <c>body[field] !== undefined</c> for parsed JSON).</summary>
    public static bool Has(JsonObject body, string field) => body.ContainsKey(field);

    /// <summary>The kind of a node (null node: <see cref="JsonValueKind.Null"/>).</summary>
    public static JsonValueKind Kind(JsonNode? node) => node == null ? JsonValueKind.Null : node.GetValueKind();

    /// <summary>The text of a string node, or null for any other node.</summary>
    public static string? AsString(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>The number of a number node, or null.</summary>
    public static double? AsNumber(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? double.Parse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture) : null;

    /// <summary>The boolean of a true or false node, or null.</summary>
    public static bool? AsBool(JsonNode? node) => Kind(node) switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };

    /// <summary>Length in code points (the engine counts the same way; a lone surrogate counts as one).</summary>
    public static int CodePoints(string s)
    {
        var n = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            n++;
        }
        return n;
    }

    /// <summary>A string field: null when absent or null, else the trimmed text within <paramref name="max"/> code points (400 naming the field).</summary>
    public static string? Text(JsonObject body, string field, int max, bool required = false, bool keepWhitespace = false)
    {
        var node = body[field];
        if (node == null)
        {
            if (required) throw new SiteException($"{field} is required", 400, field);
            return null;
        }
        var value = AsString(node) ?? throw new SiteException($"{field} must be a string", 400, field);
        // NUL cannot be stored by PostgreSQL (text) and means nothing in a title or a body: dropped
        var clean = value.Replace("\0", "");
        var result = keepWhitespace ? clean : JsTrim(clean);
        if (required && JsTrim(result) == "") throw new SiteException($"{field} is required", 400, field);
        if (CodePoints(result) > max) throw new SiteException($"{field} is longer than {max} characters", 400, field);
        return result;
    }

    /// <summary>One of the allowed texts, or null when absent.</summary>
    public static string? OneOf(JsonObject body, string field, IReadOnlyCollection<string> allowed)
    {
        var node = body[field];
        if (node == null) return null;
        var value = AsString(node);
        if (value == null || !allowed.Contains(value)) throw new SiteException($"{field} must be one of: {string.Join(", ", allowed)}", 400, field);
        return value;
    }

    /// <summary>A boolean, or null when absent.</summary>
    public static bool? Boolean(JsonObject body, string field)
    {
        var node = body[field];
        if (node == null) return null;
        return AsBool(node) ?? throw new SiteException($"{field} must be true or false", 400, field);
    }

    /// <summary>A whole number from <paramref name="min"/> to <paramref name="max"/>, or null when absent.</summary>
    public static int? Integer(JsonObject body, string field, double min, double max)
    {
        var node = body[field];
        if (node == null) return null;
        var n = AsNumber(node);
        if (n == null || n != Math.Floor(n.Value) || double.IsInfinity(n.Value) || n < min || n > max)
            throw new SiteException($"{field} must be a whole number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}", 400, field);
        return (int)n.Value;
    }

    private static readonly Regex LanguagePattern = new(@"^[A-Za-z]{2,8}(-[A-Za-z0-9]{1,8})*\z", RegexOptions.Compiled);

    /// <summary>A language tag such as <c>en</c> or <c>pt-BR</c>, or null when none was given.</summary>
    public static string? Language(string? value, string field = "language")
    {
        if (value == null) return null;
        if (!LanguagePattern.IsMatch(value)) throw new SiteException($"{field} must be a language tag such as en or pt-BR", 400, field);
        return value;
    }

    /// <summary>An absolute http or https URL (no check of the trailing slash).</summary>
    public static bool IsAbsoluteHttpUrl(string value)
    {
        var trimmed = value.Trim(' ', '\t', '\n', '\r', '\f');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        return (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) && !string.IsNullOrEmpty(uri.Host);
    }

    private static bool IsDigits(string s)
    {
        if (s.Length == 0) return false;
        foreach (var c in s) if (c < '0' || c > '9') return false;
        return true;
    }

    /// <summary>Page and size of a list request: <c>page</c> >= 1, <c>size</c> 1..<paramref name="maxSize"/> (default 20); anything else is a 400, never clamped.</summary>
    public static (int Page, int Size, int Skip) PageParams(IReadOnlyDictionary<string, string?>? query, int maxSize = 100, int defaultSize = 20)
    {
        int Read(string name, int fallback, int max)
        {
            var raw = query != null && query.TryGetValue(name, out var r) ? r : null;
            if (string.IsNullOrEmpty(raw)) return fallback;
            var n = IsDigits(raw) ? double.Parse(raw, CultureInfo.InvariantCulture) : double.NaN;
            if (double.IsNaN(n) || n < 1) throw new SiteException($"{name} must be a whole number of at least 1", 400, name);
            if (n > max && name == "size") throw new SiteException($"size must be between 1 and {max}", 400, name);
            return (int)Math.Min(n, max);
        }
        var page = Read("page", 1, 1_000_000);
        var size = Read("size", defaultSize, maxSize);
        return (page, size, (int)Math.Min((long)(page - 1) * size, int.MaxValue));
    }

    /// <summary>One query value, or null when absent or empty.</summary>
    public static string? QueryString(IReadOnlyDictionary<string, string?>? query, string name)
    {
        var raw = query != null && query.TryGetValue(name, out var r) ? r : null;
        return string.IsNullOrEmpty(raw) ? null : raw;
    }

    /// <summary>Strips NUL characters (every text a visitor or an editor sends).</summary>
    public static string StripNul(string s) => s.Replace("\0", "");

    /// <summary>The UTF-8 size of a text.</summary>
    public static int Utf8Length(string s) => Encoding.UTF8.GetByteCount(s);
}
