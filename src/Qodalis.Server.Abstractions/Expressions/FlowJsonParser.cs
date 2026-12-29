using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Expressions;

/// <summary>
/// A strict RFC 8259 JSON reader for the expression language's <c>parseJson</c>: white space around the value is allowed, a duplicate key keeps its
/// first position with the last value (as JavaScript), numbers become doubles. Anything that is not JSON, a number that is not finite (<c>1e999</c>) or
/// a value nested deeper than 64 levels (the depth .NET writes) answers null.
/// </summary>
internal static class FlowJsonParser
{
    private const int MaxDepth = 64;

    private sealed class Invalid : Exception;

    public static JsonNode? Parse(string text)
    {
        try
        {
            var pos = 0;
            Skip(text, ref pos);
            var value = Value(text, ref pos, 0);
            Skip(text, ref pos);
            return pos == text.Length ? value : null;
        }
        catch (Invalid)
        {
            return null;
        }
    }

    private static void Skip(string t, ref int pos)
    {
        while (pos < t.Length && t[pos] is ' ' or '\t' or '\n' or '\r') pos++;
    }

    private static JsonNode? Value(string t, ref int pos, int depth)
    {
        if (pos >= t.Length) throw new Invalid();
        switch (t[pos])
        {
            case '{':
                {
                    if (depth >= MaxDepth) throw new Invalid();
                    pos++;
                    var obj = new JsonObject();
                    Skip(t, ref pos);
                    if (pos < t.Length && t[pos] == '}')
                    {
                        pos++;
                        return obj;
                    }
                    for (; ; )
                    {
                        Skip(t, ref pos);
                        if (pos >= t.Length || t[pos] != '"') throw new Invalid();
                        var key = Str(t, ref pos);
                        Skip(t, ref pos);
                        if (pos >= t.Length || t[pos] != ':') throw new Invalid();
                        pos++;
                        Skip(t, ref pos);
                        obj[key] = Value(t, ref pos, depth + 1);
                        Skip(t, ref pos);
                        if (pos >= t.Length) throw new Invalid();
                        if (t[pos] == ',') { pos++; continue; }
                        if (t[pos] == '}') { pos++; return obj; }
                        throw new Invalid();
                    }
                }
            case '[':
                {
                    if (depth >= MaxDepth) throw new Invalid();
                    pos++;
                    var array = new JsonArray();
                    Skip(t, ref pos);
                    if (pos < t.Length && t[pos] == ']')
                    {
                        pos++;
                        return array;
                    }
                    for (; ; )
                    {
                        Skip(t, ref pos);
                        array.Add(Value(t, ref pos, depth + 1));
                        Skip(t, ref pos);
                        if (pos >= t.Length) throw new Invalid();
                        if (t[pos] == ',') { pos++; continue; }
                        if (t[pos] == ']') { pos++; return array; }
                        throw new Invalid();
                    }
                }
            case '"':
                return JsonValue.Create(Str(t, ref pos));
            case 't': Literal(t, ref pos, "true"); return JsonValue.Create(true);
            case 'f': Literal(t, ref pos, "false"); return JsonValue.Create(false);
            case 'n': Literal(t, ref pos, "null"); return null;
            default:
                return Number(t, ref pos);
        }
    }

    private static void Literal(string t, ref int pos, string word)
    {
        if (string.CompareOrdinal(t, pos, word, 0, word.Length) != 0) throw new Invalid();
        pos += word.Length;
    }

    private static JsonNode Number(string t, ref int pos)
    {
        var start = pos;
        if (pos < t.Length && t[pos] == '-') pos++;
        if (pos >= t.Length) throw new Invalid();
        if (t[pos] == '0') pos++;
        else if (t[pos] is >= '1' and <= '9') while (pos < t.Length && t[pos] is >= '0' and <= '9') pos++;
        else throw new Invalid();
        if (pos < t.Length && t[pos] == '.')
        {
            pos++;
            var digits = pos;
            while (pos < t.Length && t[pos] is >= '0' and <= '9') pos++;
            if (pos == digits) throw new Invalid();
        }
        if (pos < t.Length && t[pos] is 'e' or 'E')
        {
            pos++;
            if (pos < t.Length && t[pos] is '+' or '-') pos++;
            var digits = pos;
            while (pos < t.Length && t[pos] is >= '0' and <= '9') pos++;
            if (pos == digits) throw new Invalid();
        }
        var value = double.Parse(t.AsSpan(start, pos - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        if (!double.IsFinite(value)) throw new Invalid();
        return JsonValue.Create(value);
    }

    private static string Str(string t, ref int pos)
    {
        pos++; // the opening quote
        var sb = new StringBuilder();
        while (pos < t.Length)
        {
            var c = t[pos++];
            if (c == '"') return sb.ToString();
            if (c < ' ') throw new Invalid();
            if (c != '\\')
            {
                sb.Append(c);
                continue;
            }
            if (pos >= t.Length) throw new Invalid();
            var e = t[pos++];
            switch (e)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (pos + 4 > t.Length || !int.TryParse(t.AsSpan(pos, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)) throw new Invalid();
                    sb.Append((char)code);
                    pos += 4;
                    break;
                default: throw new Invalid();
            }
        }
        throw new Invalid();
    }
}
