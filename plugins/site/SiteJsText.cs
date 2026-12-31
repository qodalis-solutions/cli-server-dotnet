using System.Text;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The pieces of JavaScript text handling the engine's checks rely on, where .NET differs: <c>\s</c> (U+FEFF is white space, U+0085 is not), <c>toLowerCase</c> (U+0130 becomes <c>i</c> and a combining dot,
/// the Kelvin sign becomes <c>k</c>, whatever the platform's ICU says) and <c>/i</c> without the <c>u</c> flag (ASCII letters only, for the names the engine compares).
/// </summary>
internal static class SiteJsText
{
    /// <summary>The characters of JavaScript's <c>\s</c>, to put inside a regular expression character class.</summary>
    public const string WsChars = "\\t\\n\\v\\f\\r \\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000\\ufeff";

    /// <summary>JavaScript's <c>\s</c> as a class.</summary>
    public const string Ws = "[" + WsChars + "]";

    /// <summary>JavaScript's <c>\S</c> as a class.</summary>
    public const string NotWs = "[^" + WsChars + "]";

    public static bool IsWs(char c) => c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u00a0' or '\u1680' or (>= '\u2000' and <= '\u200a') or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000' or '\ufeff';

    /// <summary>JavaScript's <c>toLowerCase</c> as far as the checks compare it with ASCII names: A-Z, the Kelvin sign (to <c>k</c>) and U+0130 (to <c>i</c> and U+0307); other characters stay.</summary>
    public static string Lower(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c is >= 'A' and <= 'Z') sb.Append((char)(c + 32));
            else if (c == '\u212A') sb.Append('k');
            else if (c == '\u0130') sb.Append("i\u0307");
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>A pattern that matches the text with ASCII letters in either case (and nothing else folded), as the <c>i</c> flag does for ASCII.</summary>
    public static string Ci(string s) => string.Concat(s.Select(c => char.IsAsciiLetter(c) ? $"[{char.ToLowerInvariant(c)}{char.ToUpperInvariant(c)}]" : System.Text.RegularExpressions.Regex.Escape(c.ToString())));
}
