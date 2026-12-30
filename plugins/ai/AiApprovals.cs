using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Secrets;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>What the turn does with a tool call, given its class (spec section 5.1).</summary>
public readonly record struct AiApprovalDecision(string Action, bool CanGrant);

/// <summary>When a tool call asks the person first (spec section 5.1) and what an approval is bound to (5.2). Pure; the vectors file holds the cases.</summary>
public static class AiApprovals
{
    /// <summary>The shell tools that always ask and can never be granted for a conversation (<c>shell_read</c> only reads).</summary>
    public static readonly IReadOnlyList<string> ShellAskTools = ["shell_run", "shell_start", "shell_stop"];

    /// <summary>
    /// The six rules, in order: the shell tools ask; destructive asks; <c>alwaysAsk</c> asks; read runs; a granted change runs; otherwise ask. <c>CanGrant</c>: the person may approve it for
    /// the rest of the conversation (only in rules 3 and 6).
    /// </summary>
    public static AiApprovalDecision Decide(string tool, string cls, IEnumerable<string> alwaysAsk, IEnumerable<string> grants)
    {
        if (ShellAskTools.Contains(tool)) return new("ask", false);
        if (cls == "destructive") return new("ask", false);
        if (AiToolList.Matches(tool, alwaysAsk)) return new("ask", true);
        if (cls == "read") return new("run", false);
        if (cls == "change" && grants.Contains(tool)) return new("run", false);
        return new("ask", true);
    }

    /// <summary>Whether the person may approve this tool for the rest of the conversation: the one expression the decision, the <c>approval</c> event and the conversation view all use.</summary>
    public static bool CanGrant(string tool, string cls, IEnumerable<string> alwaysAsk) => Decide(tool, cls, alwaysAsk, []).CanGrant;

    /// <summary>An approval as a client sees it, in the stream's <c>approval</c> event and in the conversation view: the arguments redacted, never the hash or the owner.</summary>
    public static JsonObject View(AiApproval approval, bool canGrant)
    {
        var view = new JsonObject
        {
            ["id"] = approval.Id,
            ["callId"] = approval.CallId,
            ["tool"] = approval.Tool,
            ["args"] = AiResults.RedactDeep(approval.Args),
            ["class"] = approval.Class,
        };
        if (approval.Preview is not null) view["preview"] = approval.Preview.DeepClone();
        view["canGrant"] = canGrant;
        view["status"] = approval.Status;
        return view;
    }

    // ---- the hash ----------------------------------------------------------------------------------------------------------------------------------

    /// <summary>A number as <c>JSON.stringify</c> prints it in JavaScript (<c>1.0</c> is <c>1</c>; <c>1e-7</c> and <c>1e+21</c> are exponents), so every server hashes the same text.</summary>
    internal static string JsNumber(double value)
    {
        if (!double.IsFinite(value)) return "null";
        if (value == 0) return "0";
        var sign = value < 0 ? "-" : "";
        var text = Math.Abs(value).ToString("E16", CultureInfo.InvariantCulture);
        // The shortest text that reads back as the same double: try the shortest first
        var shortest = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        text = shortest;
        string digits;
        int n;
        var e = text.IndexOfAny(['E', 'e']);
        var mantissa = e >= 0 ? text[..e] : text;
        var exp = e >= 0 ? int.Parse(text[(e + 1)..], CultureInfo.InvariantCulture) : 0;
        var dot = mantissa.IndexOf('.');
        var intPart = dot >= 0 ? mantissa[..dot] : mantissa;
        var frac = dot >= 0 ? mantissa[(dot + 1)..] : "";
        var all = intPart + frac;
        var lead = all.Length - all.TrimStart('0').Length;
        digits = all.TrimStart('0').TrimEnd('0');
        if (digits.Length == 0) digits = "0";
        // value = 0.digits x 10^n
        n = intPart.Length - lead + exp;
        var k = digits.Length;
        if (k <= n && n <= 21) return sign + digits + new string('0', n - k);
        if (0 < n && n <= 21) return sign + digits[..n] + "." + digits[n..];
        if (-6 < n && n <= 0) return sign + "0." + new string('0', -n) + digits;
        var x = n - 1;
        var m = digits[0] + (k > 1 ? "." + digits[1..] : "");
        return $"{sign}{m}e{(x >= 0 ? "+" : "-")}{Math.Abs(x)}";
    }

    /// <summary><c>JSON.stringify</c> of a string: the same escapes, a lone surrogate written as <c>\udXXX</c> (never raw).</summary>
    internal static string JsString(string value)
    {
        var sb = new StringBuilder(value.Length + 2).Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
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
                    else if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) sb.Append(c).Append(value[++i]);
                    else if (char.IsSurrogate(c)) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    /// <summary>The canonical JSON of a value: object keys sorted (by UTF-16 code unit) at every depth, arrays in order, no whitespace, numbers as JavaScript prints them.</summary>
    public static string CanonicalJson(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(sb, node);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null: sb.Append("null"); break;
            case JsonArray a:
                sb.Append('[');
                for (var i = 0; i < a.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    Write(sb, a[i]);
                }
                sb.Append(']');
                break;
            case JsonObject o:
                sb.Append('{');
                var first = true;
                foreach (var key in o.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(JsString(key)).Append(':');
                    Write(sb, o[key]);
                }
                sb.Append('}');
                break;
            case JsonValue text when text.TryGetValue<string>(out var str):
                sb.Append(JsString(str));
                break;
            default:
                var element = JsonSerializer.SerializeToElement(node);
                switch (element.ValueKind)
                {
                    case JsonValueKind.True: sb.Append("true"); break;
                    case JsonValueKind.False: sb.Append("false"); break;
                    case JsonValueKind.String: sb.Append(JsString(element.GetString()!)); break;
                    case JsonValueKind.Number:
                        // JavaScript numbers are doubles: an integer above 2^53 prints as the nearest double
                        if (element.TryGetInt64(out var l)) sb.Append(Math.Abs(l) < (1L << 53) ? l.ToString(CultureInfo.InvariantCulture) : JsNumber(l));
                        else sb.Append(JsNumber(element.GetDouble()));
                        break;
                    default: sb.Append("null"); break;
                }
                break;
        }
    }

    /// <summary>SHA-256 (lowercase hex) of the canonical JSON of the arguments: what an approval is bound to.</summary>
    public static string ArgsHash(JsonNode? args) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalJson(args))));
}
