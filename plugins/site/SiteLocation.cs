using System.Globalization;
using System.Text;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The <c>Location</c> of a redirect as an HTTP header value: ASCII only (Kestrel refuses any other character in a header, which would answer 500 on every visit).
/// What Node's <c>res.redirect</c> sends (<c>encodeurl</c>): characters outside the URL character set are percent-encoded as UTF-8, a <c>%</c> that does not start an escape becomes
/// <c>%25</c>, escapes that are there stay; a non-ASCII host of an absolute address is sent as punycode (<c>https://例子.com/</c> as <c>https://xn--fsqu00a.com/</c>).
/// </summary>
internal static class SiteLocation
{
    public static string Encode(string location)
    {
        var ascii = true;
        foreach (var c in location)
            if (c > 0x7E || c < 0x21 || c is '"' or '<' or '>' or '\\' or '^' or '`' or '{' or '|' or '}') { ascii = false; break; }
        if (ascii && !location.Contains('%')) return location;
        return EncodeEscapes(PunycodeHost(location));
    }

    private static string PunycodeHost(string location)
    {
        var scheme = location.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8 : location.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
        if (scheme == 0) return location;
        var end = location.IndexOfAny(['/', '?', '#'], scheme);
        if (end < 0) end = location.Length;
        var authority = location[scheme..end];
        var at = authority.LastIndexOf('@');
        var hostStart = at + 1;
        var hostEnd = authority.Length;
        // a port ends the host (an IPv6 literal is in brackets)
        var colon = authority.LastIndexOf(':');
        if (colon > hostStart && !authority[colon..].Contains(']')) hostEnd = colon;
        var host = authority[hostStart..hostEnd];
        if (host.All(c => c < 0x80)) return location;
        try
        {
            host = new IdnMapping().GetAscii(host);
        }
        catch (ArgumentException)
        {
            return location;
        }
        return location[..scheme] + authority[..hostStart] + host + authority[hostEnd..] + location[end..];
    }

    private static bool IsHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

    private static string EncodeEscapes(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '%' && i + 2 < text.Length && IsHex(text[i + 1]) && IsHex(text[i + 2])) { sb.Append(c); continue; }
            // the characters encodeURI leaves alone (plus [ and ], which encodeurl keeps)
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '!' or '#' or '$' or '&' or '\'' or '(' or ')' or '*' or '+' or ',' or '-' or '.' or '/' or ':' or ';' or '=' or '?' or '@' or '_' or '~' or '[' or ']')
            {
                sb.Append(c);
                continue;
            }
            string chunk;
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) chunk = text.Substring(i++, 2);
            else if (char.IsSurrogate(c)) chunk = "\uFFFD";
            else chunk = c.ToString();
            foreach (var b in Encoding.UTF8.GetBytes(chunk)) sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
