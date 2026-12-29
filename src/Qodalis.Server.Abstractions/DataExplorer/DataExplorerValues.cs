using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Abstractions.DataExplorer;

/// <summary>A value as JSON can carry it, and its type (<see cref="DataExplorerValues.Normalize"/>).</summary>
/// <param name="Value">The JSON-safe value.</param>
/// <param name="Type">The type: <c>string</c>, <c>number</c>, <c>boolean</c>, <c>object</c>, <c>array</c>, <c>null</c>, <c>bigint</c>, <c>decimal</c>, <c>date</c> or <c>binary</c>.</param>
public readonly record struct NormalizedValue(object? Value, string Type);

/// <summary>Turns the values a database driver returns into ones JSON can carry.</summary>
public static class DataExplorerValues
{
    /// <summary>Longest binary value sent to a client: the first bytes are kept and <c>size</c> tells the total.</summary>
    private const int BinaryPreviewBytes = 4096;

    /// <summary>Values nested deeper than this are returned as they are.</summary>
    private const int MaxDepth = 32;

    /// <summary>Values visited at most: a value that shares parts of itself many times is cut here, the rest returned as it is.</summary>
    private const int MaxVisited = 100_000;

    private const long MaxSafeInteger = 9007199254740991;

    private sealed class Walk
    {
        public int Visited;

        /// <summary>The arrays and objects being converted, from the top to the current one: meeting one again is a cycle.</summary>
        public readonly HashSet<object> Path = new(ReferenceEqualityComparer.Instance);
    }

    /// <summary>
    /// Turns a value a database driver returned into one JSON can carry, and names its type. Integers beyond 2^53 and
    /// decimals travel as strings, dates as ISO 8601 (UTC), bytes as <c>{ $binary, size }</c> (base64 of the first
    /// 4096 bytes), <c>NaN</c> and infinities as <c>null</c>. Lists and dictionaries with text keys are converted
    /// inside too (a new <see cref="List{T}"/> or insertion-ordered dictionary; the input is not changed), down to 32
    /// levels; deeper values and instances of other classes are returned as they are. A value that holds itself (a
    /// cycle) becomes <c>null</c> where it repeats. After 100,000 visited values (shared parts are visited each time
    /// they are met) the rest is returned as it is, so a value of many shared parts cannot take long. The type names
    /// the top-level value only. A <see cref="DateTime"/> of unspecified kind is read as UTC; a <see cref="DateOnly"/>
    /// is the text <c>yyyy-MM-dd</c> with the type <c>date</c>; a <see cref="Guid"/> is its text.
    /// </summary>
    /// <param name="value">The value as the driver returned it.</param>
    /// <returns>The JSON-safe value and its type.</returns>
    public static NormalizedValue Normalize(object? value) => NormalizeAt(value, 0, new Walk());

    private static NormalizedValue NormalizeAt(object? value, int depth, Walk walk)
    {
        if (++walk.Visited > MaxVisited)
        {
            // Out of budget: as it is (the type is only a hint here)
            var hint = value is null or DBNull ? "null" : value is string ? "string" : value is IEnumerable and not IDictionary ? "array" : "object";
            return new NormalizedValue(value, hint);
        }
        if (value is null or DBNull) return new NormalizedValue(null, "null");
        if (value is JsonNode node) value = FromNode(node);
        else if (value is JsonElement element) value = FromElement(element);
        if (value is null) return new NormalizedValue(null, "null");

        switch (value)
        {
            case string:
                return new NormalizedValue(value, "string");
            case char c:
                return new NormalizedValue(c.ToString(), "string");
            case bool:
                return new NormalizedValue(value, "boolean");
            case sbyte or byte or short or ushort or int or uint:
                return new NormalizedValue(Convert.ToInt64(value, CultureInfo.InvariantCulture), "number");
            case long l:
                return IntegerValue(l);
            case ulong ul:
                return ul <= MaxSafeInteger ? new NormalizedValue((long)ul, "number") : new NormalizedValue(ul.ToString(CultureInfo.InvariantCulture), "bigint");
            case BigInteger big:
                return big >= -MaxSafeInteger && big <= MaxSafeInteger
                    ? new NormalizedValue((long)big, "number")
                    : new NormalizedValue(big.ToString(CultureInfo.InvariantCulture), "bigint");
            case Int128 i128:
                return i128 >= -MaxSafeInteger && i128 <= MaxSafeInteger
                    ? new NormalizedValue((long)i128, "number")
                    : new NormalizedValue(i128.ToString(CultureInfo.InvariantCulture), "bigint");
            case UInt128 u128:
                return u128 <= MaxSafeInteger
                    ? new NormalizedValue((long)u128, "number")
                    : new NormalizedValue(u128.ToString(CultureInfo.InvariantCulture), "bigint");
            case double d:
                return DoubleValue(d);
            case float f:
                return float.IsFinite(f) ? new NormalizedValue(f, "number") : new NormalizedValue(null, "number");
            case Half h:
                return Half.IsFinite(h) ? new NormalizedValue((double)h, "number") : new NormalizedValue(null, "number");
            case decimal m:
                return new NormalizedValue(m.ToString(CultureInfo.InvariantCulture), "decimal");
            case DateTime dt:
                return new NormalizedValue(IsoDate(dt), "date");
            case DateTimeOffset dto:
                return new NormalizedValue(IsoDate(dto.UtcDateTime), "date");
            case DateOnly dateOnly:
                return new NormalizedValue(dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "date");
            case TimeOnly timeOnly:
                return new NormalizedValue(timeOnly.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture), "string");
            case TimeSpan span:
                return new NormalizedValue(span.ToString("c", CultureInfo.InvariantCulture), "string");
            case Guid guid:
                return new NormalizedValue(guid.ToString("D", CultureInfo.InvariantCulture), "string");
            case Enum e:
                return new NormalizedValue(e.ToString(), "string");
            case byte[] bytes:
                return Binary(bytes);
            case ReadOnlyMemory<byte> rom:
                return Binary(rom.Span);
            case Memory<byte> mem:
                return Binary(mem.Span);
            case ArraySegment<byte> segment:
                return Binary(segment.AsSpan());
        }

        if (walk.Path.Contains(value)) return new NormalizedValue(null, "null");

        if (value is IDictionary<string, object?> or IReadOnlyDictionary<string, object?> or IDictionary)
        {
            if (depth >= MaxDepth || !HasTextKeys(value)) return new NormalizedValue(value, "object");
            var copy = new OrderedDictionary<string, object?>(StringComparer.Ordinal);
            walk.Path.Add(value);
            foreach (var (key, item) in Entries(value))
            {
                copy[key] = NormalizeAt(item, depth + 1, walk).Value;
            }
            walk.Path.Remove(value);
            return new NormalizedValue(copy, "object");
        }

        if (value is IEnumerable enumerable)
        {
            if (depth >= MaxDepth) return new NormalizedValue(value, "array");
            walk.Path.Add(value);
            var items = new List<object?>();
            foreach (var item in enumerable) items.Add(NormalizeAt(item, depth + 1, walk).Value);
            walk.Path.Remove(value);
            return new NormalizedValue(items, "array");
        }

        // An instance of another class: as it is
        return new NormalizedValue(value, "object");
    }

    private static NormalizedValue IntegerValue(long l) =>
        l >= -MaxSafeInteger && l <= MaxSafeInteger
            ? new NormalizedValue(l, "number")
            : new NormalizedValue(l.ToString(CultureInfo.InvariantCulture), "bigint");

    private static NormalizedValue DoubleValue(double d)
    {
        if (!double.IsFinite(d)) return new NormalizedValue(null, "number");
        if (double.IsInteger(d) && Math.Abs(d) > MaxSafeInteger)
        {
            return new NormalizedValue(new BigInteger(d).ToString(CultureInfo.InvariantCulture), "bigint");
        }
        return new NormalizedValue(d, "number");
    }

    private static string IsoDate(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    private static NormalizedValue Binary(ReadOnlySpan<byte> bytes)
    {
        var head = bytes.Length > BinaryPreviewBytes ? bytes[..BinaryPreviewBytes] : bytes;
        var plain = new OrderedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["$binary"] = Convert.ToBase64String(head),
            ["size"] = (long)bytes.Length,
        };
        return new NormalizedValue(plain, "binary");
    }

    private static bool HasTextKeys(object dictionary)
    {
        if (dictionary is IDictionary<string, object?> or IReadOnlyDictionary<string, object?>) return true;
        foreach (DictionaryEntry entry in (IDictionary)dictionary)
        {
            if (entry.Key is not string) return false;
        }
        return true;
    }

    private static IEnumerable<(string Key, object? Value)> Entries(object dictionary)
    {
        switch (dictionary)
        {
            case IDictionary<string, object?> generic:
                foreach (var pair in generic) yield return (pair.Key, pair.Value);
                break;
            case IReadOnlyDictionary<string, object?> readOnly:
                foreach (var pair in readOnly) yield return (pair.Key, pair.Value);
                break;
            default:
                foreach (DictionaryEntry entry in (IDictionary)dictionary) yield return ((string)entry.Key, entry.Value);
                break;
        }
    }

    /// <summary>One level of a <see cref="JsonNode"/> as plain values (the children convert when they are visited).</summary>
    private static object? FromNode(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                var dict = new OrderedDictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (key, v) in obj) dict[key] = v;
                return dict;
            case JsonArray array:
                return array.ToList<object?>();
            case JsonValue scalar:
                return FromElement(JsonSerializer.SerializeToElement(scalar));
            default:
                return null;
        }
    }

    /// <summary>One level of a <see cref="JsonElement"/> as plain values (the children convert when they are visited).</summary>
    private static object? FromElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var dict = new OrderedDictionary<string, object?>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject()) dict[property.Name] = property.Value;
                return dict;
            case JsonValueKind.Array:
                return element.EnumerateArray().Select(e => (object?)e).ToList();
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var l)) return l;
                if (element.TryGetDecimal(out var m) && !element.GetRawText().Contains('e', StringComparison.OrdinalIgnoreCase) && !element.GetRawText().Contains('.')) return new BigInteger(m);
                return element.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                return null;
        }
    }
}
