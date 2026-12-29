using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Definitions;

/// <summary>What a plain scalar reads as.</summary>
public enum PlainKind { Null, Boolean, Number, String, Invalid }

/// <summary>A plain scalar resolved by the reading rule: its kind and, but for <see cref="PlainKind.Invalid"/>, its value.</summary>
public readonly record struct PlainValue(PlainKind Kind, JsonNode? Value);

/// <summary>The YAML core shared by the readers and writers of definitions (flows, runtime jobs): how a plain scalar reads and when the writer must quote a string: one source of truth for both (contract section 8). No culture is involved.</summary>
public static class YamlScalars
{
    private static readonly HashSet<string> Nulls = new(["null", "Null", "NULL", "~", ""], StringComparer.Ordinal);
    private static readonly HashSet<string> Trues = new(["true", "True", "TRUE"], StringComparer.Ordinal);
    private static readonly HashSet<string> Falses = new(["false", "False", "FALSE"], StringComparer.Ordinal);
    private const RegexOptions Opts = RegexOptions.CultureInvariant;
    private static readonly Regex Decimal = new(@"^[-+]?[0-9]+\z", Opts);
    private static readonly Regex Octal = new(@"^0o[0-7]+\z", Opts);
    private static readonly Regex Hex = new(@"^0x[0-9a-fA-F]+\z", Opts);
    private static readonly Regex Float = new(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?\z", Opts);
    private static readonly Regex InfNan = new(@"^[-+]?\.(inf|Inf|INF)\z|^\.(nan|NaN|NAN)\z", Opts);
    // Any of the spellings the writer quotes although the reader takes them as strings: 0X1F, 0O17, signed .inf, .NaN in any case
    private static readonly Regex NumberLookalike = new(@"^0[xX][0-9a-fA-F]+\z|^0[oO][0-7]+\z|^[-+]?\.(inf|nan)\z", Opts | RegexOptions.IgnoreCase);

    /// <summary>Resolves an unquoted scalar: null, booleans, integers (decimal, <c>0o</c>, <c>0x</c>), floats; <c>.inf</c> and <c>.nan</c> are invalid; else a string.</summary>
    public static PlainValue ResolvePlain(string text)
    {
        if (Nulls.Contains(text)) return new(PlainKind.Null, null);
        if (Trues.Contains(text)) return new(PlainKind.Boolean, JsonValue.Create(true));
        if (Falses.Contains(text)) return new(PlainKind.Boolean, JsonValue.Create(false));
        if (Decimal.IsMatch(text)) return new(PlainKind.Number, Number(double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)));
        if (Octal.IsMatch(text)) return new(PlainKind.Number, Number(Radix(text.AsSpan(2), 8)));
        if (Hex.IsMatch(text)) return new(PlainKind.Number, Number(Radix(text.AsSpan(2), 16)));
        if (InfNan.IsMatch(text)) return new(PlainKind.Invalid, null);
        if (Float.IsMatch(text)) return new(PlainKind.Number, Number(double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)));
        return new(PlainKind.String, JsonValue.Create(text));
    }

    private static double Radix(ReadOnlySpan<char> digits, int radix)
    {
        BigInteger value = 0;
        foreach (var c in digits) value = value * radix + Convert.ToInt32(c.ToString(), 16);
        return (double)value;
    }

    /// <summary>A number as the model keeps it: whole numbers up to 2^53 as integers, anything else as a double.</summary>
    public static JsonNode Number(double value)
    {
        if (value == Math.Floor(value) && Math.Abs(value) <= 9007199254740992d) return JsonValue.Create((long)value);
        return JsonValue.Create(value);
    }

    private const string Starts = "-?:,[]{}#&*!|>'\"%@`";
    private static readonly HashSet<string> Keywords = new(["null", "~", "true", "false", "yes", "no", "on", "off"], StringComparer.Ordinal);

    /// <summary>True when <paramref name="c"/> is a control character the writer escapes (below U+0020, U+007F to U+009F, U+2028, U+2029, U+FEFF).</summary>
    public static bool IsControl(char c) => c < 0x20 || (c >= 0x7f && c <= 0x9f) || c == 0x2028 || c == 0x2029 || c == 0xfeff;

    private static bool HasControl(string s)
    {
        foreach (var c in s) if (IsControl(c)) return true;
        return false;
    }

    /// <summary>True when a string must be double-quoted: it would not read back as the same string, or is awkward to read plain (rule 5).</summary>
    public static bool NeedsQuotes(string s, bool inFlowList = false)
    {
        if (s.Length == 0) return true;
        if (s[0] == ' ' || s[^1] == ' ') return true;
        if (Starts.Contains(s[0])) return true;
        if (s.Contains(": ", StringComparison.Ordinal) || s.Contains(" #", StringComparison.Ordinal) || s.EndsWith(':')) return true;
        if (HasControl(s)) return true;
        if (Keywords.Contains(LowerJs(s))) return true;
        if (ResolvePlain(s).Kind != PlainKind.String || NumberLookalike.IsMatch(s)) return true;
        if (inFlowList && s.IndexOfAny([',', '[', ']', '{', '}']) >= 0) return true;
        return false;
    }

    // Only the ASCII letters matter: no keyword has any other letter, and the other characters never lower-case into one
    private static string LowerJs(string s)
    {
        if (s.Length > 5) return s;
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) sb.Append(c is >= 'A' and <= 'Z' ? (char)(c + 32) : c);
        return sb.ToString();
    }

    /// <summary>A string in double quotes: <c>\\</c>, <c>\"</c>, <c>\n</c>, <c>\r</c>, <c>\t</c> and <c>\uXXXX</c> (lower-case hexadecimal) for the other control characters.</summary>
    public static string DoubleQuoted(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
        foreach (var c in s)
        {
            if (c == '\\') sb.Append("\\\\");
            else if (c == '"') sb.Append("\\\"");
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else if (IsControl(c)) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        return sb.Append('"').ToString();
    }
}
