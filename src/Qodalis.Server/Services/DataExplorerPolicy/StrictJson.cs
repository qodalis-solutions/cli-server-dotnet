using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/// <summary>How <see cref="StrictJson.TryParse"/> ended.</summary>
internal enum StrictJsonStatus { Ok, Invalid, TooDeep }

/// <summary>
/// JavaScript's <c>JSON.parse</c>: the JSON grammar and nothing else (no comments, no trailing commas, white space is space,
/// tab, line feed and carriage return), a repeated key keeps its first position and takes the last value, numbers are
/// doubles, any depth up to <see cref="MaxDepth"/>. Linear in the text.
/// </summary>
internal static class StrictJson
{
    /// <summary>Nesting deeper than this is not read (the status says so): the policy refuses such a value anyway.</summary>
    internal const int MaxDepth = 512;

    internal static StrictJsonStatus TryParse(string text, out JsonNode? value)
    {
        value = null;
        var reader = new Reader(text);
        try
        {
            reader.SkipSpace();
            var parsed = reader.ReadValue(0);
            reader.SkipSpace();
            if (reader.Pos != text.Length) return StrictJsonStatus.Invalid;
            value = parsed;
            return StrictJsonStatus.Ok;
        }
        catch (FormatException)
        {
            return StrictJsonStatus.Invalid;
        }
        catch (TooDeepException)
        {
            return StrictJsonStatus.TooDeep;
        }
    }

    private sealed class TooDeepException : Exception;

    private sealed class Reader(string text)
    {
        public int Pos;

        private static FormatException Bad() => new();

        public void SkipSpace()
        {
            while (Pos < text.Length && (text[Pos] == ' ' || text[Pos] == '\t' || text[Pos] == '\n' || text[Pos] == '\r')) Pos++;
        }

        public JsonNode? ReadValue(int depth)
        {
            if (depth > MaxDepth) throw new TooDeepException();
            if (Pos >= text.Length) throw Bad();
            switch (text[Pos])
            {
                case '{':
                    return ReadObject(depth);
                case '[':
                    return ReadArray(depth);
                case '"':
                    return JsonValue.Create(ReadString());
                case 't':
                    Expect("true");
                    return JsonValue.Create(true);
                case 'f':
                    Expect("false");
                    return JsonValue.Create(false);
                case 'n':
                    Expect("null");
                    return null;
                default:
                    return JsonValue.Create(ReadNumber());
            }
        }

        private void Expect(string word)
        {
            if (string.CompareOrdinal(text, Pos, word, 0, word.Length) != 0) throw Bad();
            Pos += word.Length;
        }

        private JsonObject ReadObject(int depth)
        {
            Pos++;
            var obj = new JsonObject();
            SkipSpace();
            if (Pos < text.Length && text[Pos] == '}')
            {
                Pos++;
                return obj;
            }
            for (; ; )
            {
                SkipSpace();
                if (Pos >= text.Length || text[Pos] != '"') throw Bad();
                var key = ReadString();
                SkipSpace();
                if (Pos >= text.Length || text[Pos] != ':') throw Bad();
                Pos++;
                SkipSpace();
                obj[key] = ReadValue(depth + 1);
                SkipSpace();
                if (Pos >= text.Length) throw Bad();
                if (text[Pos] == ',')
                {
                    Pos++;
                    continue;
                }
                if (text[Pos] == '}')
                {
                    Pos++;
                    return obj;
                }
                throw Bad();
            }
        }

        private JsonArray ReadArray(int depth)
        {
            Pos++;
            var array = new JsonArray();
            SkipSpace();
            if (Pos < text.Length && text[Pos] == ']')
            {
                Pos++;
                return array;
            }
            for (; ; )
            {
                SkipSpace();
                array.Add(ReadValue(depth + 1));
                SkipSpace();
                if (Pos >= text.Length) throw Bad();
                if (text[Pos] == ',')
                {
                    Pos++;
                    continue;
                }
                if (text[Pos] == ']')
                {
                    Pos++;
                    return array;
                }
                throw Bad();
            }
        }

        private string ReadString()
        {
            Pos++;
            var sb = new StringBuilder();
            while (Pos < text.Length)
            {
                var c = text[Pos++];
                if (c == '"') return sb.ToString();
                if (c < 0x20) throw Bad();
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                if (Pos >= text.Length) throw Bad();
                var e = text[Pos++];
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
                        {
                            if (Pos + 4 > text.Length) throw Bad();
                            var code = 0;
                            for (var k = 0; k < 4; k++)
                            {
                                var h = text[Pos + k];
                                int d = h is >= '0' and <= '9' ? h - '0' : h is >= 'a' and <= 'f' ? h - 'a' + 10 : h is >= 'A' and <= 'F' ? h - 'A' + 10 : -1;
                                if (d < 0) throw Bad();
                                code = code * 16 + d;
                            }
                            sb.Append((char)code);
                            Pos += 4;
                            break;
                        }
                    default:
                        throw Bad();
                }
            }
            throw Bad();
        }

        private double ReadNumber()
        {
            var start = Pos;
            var i = Pos;
            var n = text.Length;
            if (i < n && text[i] == '-') i++;
            if (i < n && text[i] == '0') i++;
            else if (i < n && text[i] >= '1' && text[i] <= '9')
            {
                i++;
                while (i < n && JsText.IsAsciiDigit(text[i])) i++;
            }
            else throw Bad();
            if (i < n && text[i] == '.')
            {
                i++;
                if (i >= n || !JsText.IsAsciiDigit(text[i])) throw Bad();
                while (i < n && JsText.IsAsciiDigit(text[i])) i++;
            }
            if (i < n && (text[i] == 'e' || text[i] == 'E'))
            {
                i++;
                if (i < n && (text[i] == '+' || text[i] == '-')) i++;
                if (i >= n || !JsText.IsAsciiDigit(text[i])) throw Bad();
                while (i < n && JsText.IsAsciiDigit(text[i])) i++;
            }
            Pos = i;
            return double.Parse(text.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
    }
}
