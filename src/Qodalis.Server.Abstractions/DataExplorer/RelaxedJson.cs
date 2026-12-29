using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Abstractions.DataExplorer;

/// <summary>Thrown by <see cref="RelaxedJson.Parse"/> for a text that is not relaxed JSON; the message names the position.</summary>
public class RelaxedJsonException(string message) : FormatException(message);

/// <summary>
/// A hand-written reader over relaxed JSON, the notation of the Mongo shell. It never evaluates anything: arguments
/// are data. It reads JSON extended with unquoted keys, single-quoted strings, trailing commas and the constructors
/// <c>ObjectId</c>, <c>ISODate</c>, <c>NumberLong</c> and <c>NumberDecimal</c>, which become extended JSON
/// (<c>{ $oid }</c>, <c>{ $date }</c>, <c>{ $numberLong }</c>, <c>{ $numberDecimal }</c>). Values are
/// <see cref="JsonNode"/>s: objects keep the order the keys were written in, numbers are doubles (as in JavaScript).
/// </summary>
public static class RelaxedJson
{
    /// <summary>Nesting deeper than this is refused, so a hostile query cannot overflow the stack.</summary>
    internal const int MaxDepth = 64;

    /// <summary>
    /// Reads relaxed JSON as data, never as code.
    /// </summary>
    /// <param name="text">The text to read.</param>
    /// <returns>The value (<c>null</c> for the JSON <c>null</c>).</returns>
    /// <exception cref="RelaxedJsonException">For anything else (identifiers, calls, <c>new</c>, template strings, operators), naming the position.</exception>
    public static JsonNode? Parse(string text)
    {
        var reader = new RelaxedJsonReader(text);
        var value = reader.ReadValue(0);
        if (!reader.AtEnd()) throw reader.Fail("Unexpected text after the value");
        return value;
    }

    /// <summary>
    /// Writes a value the way JavaScript's <c>JSON.stringify</c> does: no spaces, keys in order, numbers as
    /// JavaScript writes them, only <c>"</c>, <c>\</c> and control characters (and lone surrogates) escaped.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The JSON text.</returns>
    public static string Stringify(JsonNode? value)
    {
        var sb = new StringBuilder();
        WriteValue(sb, value);
        return sb.ToString();
    }

    private static void WriteValue(StringBuilder sb, JsonNode? value)
    {
        switch (value)
        {
            case null:
                sb.Append("null");
                break;
            case JsonObject obj:
                sb.Append('{');
                var first = true;
                foreach (var (key, v) in InJavaScriptOrder(obj))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, key);
                    sb.Append(':');
                    WriteValue(sb, v);
                }
                sb.Append('}');
                break;
            case JsonArray array:
                sb.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteValue(sb, array[i]);
                }
                sb.Append(']');
                break;
            case JsonValue scalar:
                if (scalar.TryGetValue<string>(out var text)) WriteString(sb, text);
                else if (scalar.TryGetValue<bool>(out var flag)) sb.Append(flag ? "true" : "false");
                else if (scalar.TryGetValue<double>(out var number)) sb.Append(double.IsFinite(number) ? JavaScriptNumber.ToString(number) : "null");
                else sb.Append(scalar.ToJsonString());
                break;
        }
    }

    /// <summary>The properties in the order JavaScript lists them: keys that are array indices (<c>"0"</c>, <c>"17"</c>) first, ascending, then the others as written.</summary>
    private static IEnumerable<KeyValuePair<string, JsonNode?>> InJavaScriptOrder(JsonObject obj)
    {
        List<KeyValuePair<string, JsonNode?>>? indexKeys = null;
        foreach (var pair in obj)
        {
            if (IsArrayIndex(pair.Key))
            {
                indexKeys ??= [];
                indexKeys.Add(pair);
            }
        }
        if (indexKeys is null) return obj;
        indexKeys.Sort((a, b) => uint.Parse(a.Key, CultureInfo.InvariantCulture).CompareTo(uint.Parse(b.Key, CultureInfo.InvariantCulture)));
        return indexKeys.Concat(obj.Where(pair => !IsArrayIndex(pair.Key)));
    }

    private static bool IsArrayIndex(string key)
    {
        if (key.Length == 0 || key.Length > 10) return false;
        if (key.Length > 1 && key[0] == '0') return false;
        foreach (var c in key) if (!IsAsciiDigit(c)) return false;
        return uint.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n < uint.MaxValue;
    }

    private static void WriteString(StringBuilder sb, string text)
    {
        sb.Append('"');
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        sb.Append(c).Append(text[i + 1]);
                        i++;
                    }
                    else if (char.IsSurrogate(c)) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>JavaScript's <c>\s</c> (and <c>String.prototype.trim</c>): the ECMAScript white space and line terminators.</summary>
    internal static bool IsSpace(char c)
    {
        if (c <= 0x20) return c == 0x20 || (c >= 0x09 && c <= 0x0d);
        return c == 0xa0 || c == 0x1680 || (c >= 0x2000 && c <= 0x200a) || c == 0x2028 || c == 0x2029
            || c == 0x202f || c == 0x205f || c == 0x3000 || c == 0xfeff;
    }

    internal static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';
}

/// <summary>JavaScript's number to text conversion (<c>Number.prototype.toString</c>).</summary>
internal static class JavaScriptNumber
{
    /// <summary>The number as JavaScript writes it: shortest round-trip digits, no exponent between 1e-6 and 1e21.</summary>
    internal static string ToString(double x)
    {
        if (double.IsNaN(x)) return "NaN";
        if (x == 0) return "0";
        if (double.IsPositiveInfinity(x)) return "Infinity";
        if (double.IsNegativeInfinity(x)) return "-Infinity";
        if (x < 0) return "-" + ToString(-x);
        // The shortest digits that read back as x, and the position n of the decimal point: x = 0.DIGITS * 10^n
        var r = x.ToString("R", CultureInfo.InvariantCulture);
        var exponent = 0;
        var e = r.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            exponent = int.Parse(r.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            r = r[..e];
        }
        var dot = r.IndexOf('.');
        var intPart = dot < 0 ? r : r[..dot];
        var fraction = dot < 0 ? string.Empty : r[(dot + 1)..];
        var digits = intPart + fraction;
        var n = intPart.Length + exponent;
        var lead = 0;
        while (lead < digits.Length - 1 && digits[lead] == '0')
        {
            lead++;
            n--;
        }
        digits = digits[lead..].TrimEnd('0');
        if (digits.Length == 0) digits = "0";
        var k = digits.Length;
        if (k <= n && n <= 21) return digits + new string('0', n - k);
        if (0 < n && n <= 21) return digits[..n] + "." + digits[n..];
        if (-6 < n && n <= 0) return "0." + new string('0', -n) + digits;
        var exp = n - 1;
        var sign = exp < 0 ? "-" : "+";
        var tail = "e" + sign + Math.Abs(exp).ToString(CultureInfo.InvariantCulture);
        return k == 1 ? digits + tail : digits[0] + "." + digits[1..] + tail;
    }
}

internal sealed class RelaxedJsonReader(string text)
{
    private static readonly HashSet<string> Constructors = new(StringComparer.Ordinal) { "ObjectId", "ISODate", "NumberLong", "NumberDecimal" };

    internal int Pos;
    internal readonly string Text = text;

    internal RelaxedJsonException Fail(string message, int? at = null) =>
        new($"{message} at position {(at ?? Pos).ToString(CultureInfo.InvariantCulture)}");

    internal static bool IsIdentifierStart(int c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_' or '$';

    internal static bool IsIdentifierPart(int c) => IsIdentifierStart(c) || (c >= '0' && c <= '9');

    internal void SkipSpace()
    {
        while (Pos < Text.Length && RelaxedJson.IsSpace(Text[Pos])) Pos++;
    }

    /// <summary>The next character after the blanks, or -1 at the end.</summary>
    internal int Peek()
    {
        SkipSpace();
        return Pos < Text.Length ? Text[Pos] : -1;
    }

    internal bool Eat(char c)
    {
        if (Peek() == c)
        {
            Pos++;
            return true;
        }
        return false;
    }

    internal void Expect(char c)
    {
        if (!Eat(c)) throw Fail($"Expected '{c}'");
    }

    internal bool AtEnd()
    {
        SkipSpace();
        return Pos >= Text.Length;
    }

    internal string Identifier()
    {
        SkipSpace();
        var start = Pos;
        if (Pos >= Text.Length || !IsIdentifierStart(Text[Pos])) throw Fail("Expected a name");
        while (Pos < Text.Length && IsIdentifierPart(Text[Pos])) Pos++;
        return Text[start..Pos];
    }

    internal string ReadString()
    {
        SkipSpace();
        var start = Pos;
        var quote = Pos < Text.Length ? Text[Pos] : '\0';
        if (Pos >= Text.Length || (quote != '"' && quote != '\'')) throw Fail("Expected a string");
        Pos++;
        var sb = new StringBuilder();
        while (Pos < Text.Length)
        {
            var c = Text[Pos++];
            if (c == quote) return sb.ToString();
            if (c == '\n') break;
            if (c != '\\')
            {
                sb.Append(c);
                continue;
            }
            var e = Pos < Text.Length ? Text[Pos] : '\0';
            var hasEscape = Pos < Text.Length;
            Pos++;
            if (!hasEscape) throw Fail("Invalid escape", Pos - 2);
            switch (e)
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case '/': case '\\': case '"': case '\'': sb.Append(e); break;
                case 'u':
                    {
                        if (Pos + 4 > Text.Length || !IsHex4(Pos)) throw Fail("Invalid \\u escape", Pos - 2);
                        sb.Append((char)int.Parse(Text.AsSpan(Pos, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                        Pos += 4;
                        break;
                    }
                default:
                    throw Fail("Invalid escape", Pos - 2);
            }
        }
        throw Fail("Unterminated string", start);
    }

    private bool IsHex4(int at)
    {
        for (var i = at; i < at + 4; i++)
        {
            var c = Text[i];
            if (!(c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F')) return false;
        }
        return true;
    }

    internal double ReadNumber()
    {
        SkipSpace();
        var start = Pos;
        var i = Pos;
        var n = Text.Length;
        if (i < n && Text[i] == '-') i++;
        if (i < n && Text[i] == '0') i++;
        else if (i < n && Text[i] >= '1' && Text[i] <= '9')
        {
            i++;
            while (i < n && RelaxedJson.IsAsciiDigit(Text[i])) i++;
        }
        else throw Fail("Expected a value");
        if (i + 1 < n && Text[i] == '.' && RelaxedJson.IsAsciiDigit(Text[i + 1]))
        {
            i += 2;
            while (i < n && RelaxedJson.IsAsciiDigit(Text[i])) i++;
        }
        if (i < n && (Text[i] == 'e' || Text[i] == 'E'))
        {
            var j = i + 1;
            if (j < n && (Text[j] == '+' || Text[j] == '-')) j++;
            if (j < n && RelaxedJson.IsAsciiDigit(Text[j]))
            {
                while (j < n && RelaxedJson.IsAsciiDigit(Text[j])) j++;
                i = j;
            }
        }
        var value = double.Parse(Text.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        Pos = i;
        // `1e400` reads as Infinity, which a count query or a driver would write as null
        if (!double.IsFinite(value)) throw Fail("Number is out of range", start);
        return value;
    }

    internal JsonNode? ReadValue(int depth)
    {
        if (depth > RelaxedJson.MaxDepth) throw Fail("Nesting is too deep");
        var c = Peek();
        if (c < 0) throw Fail("Unexpected end of text");
        if (c == '{') return ReadObject(depth);
        if (c == '[') return ReadArray(depth);
        if (c == '"' || c == '\'') return JsonValue.Create(ReadString());
        if (c == '-' || (c >= '0' && c <= '9')) return JsonValue.Create(ReadNumber());
        if (IsIdentifierStart(c))
        {
            var start = Pos;
            var name = Identifier();
            if (name == "true") return JsonValue.Create(true);
            if (name == "false") return JsonValue.Create(false);
            if (name == "null") return null;
            if (Peek() == '(' && Constructors.Contains(name)) return ReadConstructor(name);
            throw Fail($"Unexpected '{name}'", start);
        }
        throw Fail($"Unexpected '{(char)c}'");
    }

    private JsonNode ReadConstructor(string name)
    {
        Expect('(');
        var start = Pos;
        var hasArg = Peek() != ')';
        var arg = hasArg ? ReadValue(RelaxedJson.MaxDepth) : null;
        Expect(')');
        var text = hasArg && arg is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        switch (name)
        {
            case "ObjectId":
                if (text is null) throw Fail("ObjectId expects a string", start);
                return new JsonObject { ["$oid"] = text };
            case "ISODate":
                if (text is null) throw Fail("ISODate expects a string", start);
                return new JsonObject { ["$date"] = text };
            case "NumberDecimal":
                if (text is null) throw Fail("NumberDecimal expects a string", start);
                return new JsonObject { ["$numberDecimal"] = text };
            default:
                if (text is null && !(arg is JsonValue n && n.TryGetValue<double>(out _) && hasArg)) throw Fail("NumberLong expects a number or a string", start);
                return new JsonObject
                {
                    ["$numberLong"] = text ?? JavaScriptNumber.ToString(arg!.GetValue<double>()),
                };
        }
    }

    private JsonArray ReadArray(int depth)
    {
        Expect('[');
        var items = new JsonArray();
        while (Peek() != ']')
        {
            items.Add(ReadValue(depth + 1));
            if (!Eat(',')) break;
        }
        Expect(']');
        return items;
    }

    private JsonObject ReadObject(int depth)
    {
        Expect('{');
        var output = new JsonObject();
        while (Peek() != '}')
        {
            var c = Peek();
            var key = c == '"' || c == '\'' ? ReadString() : Identifier();
            Expect(':');
            // A repeated key keeps its first position and takes the last value, as in JavaScript
            output[key] = ReadValue(depth + 1);
            if (!Eat(',')) break;
        }
        Expect('}');
        return output;
    }

    /// <summary>Reads <c>(&lt;value&gt;, ...)</c>, a trailing comma allowed.</summary>
    internal List<JsonNode?> ReadArguments()
    {
        Expect('(');
        var args = new List<JsonNode?>();
        while (Peek() != ')')
        {
            args.Add(ReadValue(0));
            if (!Eat(',')) break;
        }
        Expect(')');
        return args;
    }
}
