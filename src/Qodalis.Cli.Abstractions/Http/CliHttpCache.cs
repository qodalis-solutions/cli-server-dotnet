using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Qodalis.Cli.Abstractions.Http;

/// <summary>The <c>Cache-Control</c> values the server uses (contract section 12).</summary>
public static class CliCacheControl
{
    /// <summary>For public content: a minute, then a revalidation in the background for five.</summary>
    public const string PublicShort = "public, max-age=60, stale-while-revalidate=300";

    /// <summary>Every use revalidates (a 304 is cheap).</summary>
    public const string Revalidate = "private, max-age=0, must-revalidate";

    public const string NoStore = "private, no-store";
    public const string Immutable = "public, max-age=31536000, immutable";
}

/// <summary>What a conditional request is compared with: an ETag and/or the time of the last change.</summary>
public sealed record CliValidators(string? ETag = null, DateTimeOffset? LastModified = null);

/// <summary>HTTP caching helpers (contract section 12): validators and conditional answers.</summary>
public static class CliHttpCache
{
    /// <summary><c>"</c> + base64url of the first 16 bytes of the SHA-256 of the body + <c>"</c>.</summary>
    public static string Etag(ReadOnlySpan<byte> body) => $"\"{Convert.ToBase64String(SHA256.HashData(body)[..16]).TrimEnd('=').Replace('+', '-').Replace('/', '_')}\"";

    /// <inheritdoc cref="Etag(ReadOnlySpan{byte})"/>
    public static string Etag(string body) => Etag(Encoding.UTF8.GetBytes(body));

    /// <summary><c>W/"&lt;version&gt;"</c>.</summary>
    public static string WeakEtag(string version) => $"W/\"{version}\"";

    private static string StripWeak(string tag) => tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..] : tag;

    private static long? Seconds(DateTimeOffset? value) => value?.ToUnixTimeSeconds();

    /// <summary>
    /// True when the request's validators say the client has the current representation: <c>If-None-Match</c> matches (weak comparison, a list, or <c>*</c>);
    /// <c>If-Modified-Since</c> is looked at only without <c>If-None-Match</c>, in whole seconds.
    /// </summary>
    /// <param name="requestHeader">Reads a request header by its lower-case name.</param>
    /// <param name="validators">The current representation's validators.</param>
    public static bool NotModified(Func<string, string?> requestHeader, CliValidators validators)
    {
        var none = requestHeader("if-none-match");
        if (none != null)
        {
            var given = none.Trim();
            if (given == "*") return true;
            if (string.IsNullOrEmpty(validators.ETag)) return false;
            var mine = StripWeak(validators.ETag);
            return given.Split(',').Any(t => StripWeak(t.Trim()) == mine);
        }
        var since = requestHeader("if-modified-since");
        if (since != null && validators.LastModified != null)
        {
            if (!DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var asked)) return false;
            return Seconds(validators.LastModified) <= Seconds(asked);
        }
        return false;
    }
}

/// <summary>The response cache's rules that need no server (contract 12.1 and 20.2); the shared vectors run against them.</summary>
public static class CliResponseCacheRules
{
    private static readonly string[] NeverHeaders = ["authorization", "cookie", "x-api-key"];

    /// <summary>True when the request must pass through: another method, or credentials of any kind.</summary>
    /// <param name="method">The request method.</param>
    /// <param name="hasHeader">Whether the request has the header (lower-case name).</param>
    /// <param name="hasPrincipal">A principal was resolved for the request.</param>
    /// <param name="afterGuard">The route sits behind a guard that already authenticated the request: only <c>Cookie</c> keeps it out.</param>
    public static bool Uncacheable(string method, Func<string, bool> hasHeader, bool hasPrincipal = false, bool afterGuard = false)
    {
        if (method != "GET" && method != "HEAD") return true;
        if (afterGuard) return hasHeader("cookie");
        if (hasPrincipal) return true;
        return NeverHeaders.Any(hasHeader);
    }

    private static string Encode(string text)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '!' or '~' or '*' or '\'' or '(' or ')')) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>The name and value pairs of a query string, decoded as a browser does (<c>+</c> is a space).</summary>
    public static IEnumerable<(string Name, string Value)> ParseQuery(string? query)
    {
        foreach (var part in (query ?? "").TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = part.IndexOf('=');
            var name = i < 0 ? part : part[..i];
            var value = i < 0 ? "" : part[(i + 1)..];
            yield return (Uri.UnescapeDataString(name.Replace('+', ' ')), Uri.UnescapeDataString(value.Replace('+', ' ')));
        }
    }

    /// <summary>
    /// <c>http:GET:&lt;host&gt;:&lt;path&gt;?&lt;query&gt;|&lt;vary values&gt;[|&lt;scope&gt;]</c> (contract 20.2): <c>host</c> lower case; every query name and value and every
    /// vary value is percent-encoded (so <c>&amp;</c>, <c>=</c>, <c>|</c> and <c>?</c> inside a value cannot collide with the separators); parameters sorted by encoded name, then value.
    /// </summary>
    public static string Key(string host, string path, string? query, Func<string, string?> header, IReadOnlyList<string>? vary = null, string? scope = null)
    {
        var pairs = ParseQuery(query).Select(p => (Name: Encode(p.Name), Value: Encode(p.Value)))
            .OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal);
        var q = string.Join('&', pairs.Select(p => $"{p.Name}={p.Value}"));
        var names = (vary ?? ["accept-language"]).Where(h => !h.Equals("accept-encoding", StringComparison.OrdinalIgnoreCase));
        var values = string.Join('|', names.Select(h => Encode((header(h.ToLowerInvariant()) ?? "").ToLowerInvariant())));
        return $"http:GET:{host.ToLowerInvariant()}:{path}?{q}|{values}{(string.IsNullOrEmpty(scope) ? "" : "|" + scope)}";
    }

    /// <summary>
    /// Whether a response is stored: status 200, no <c>Set-Cookie</c>, a <c>Cache-Control</c> without <c>private</c>, <c>no-store</c> or <c>no-cache</c>, a body within the limit.
    /// Answers the reason it is not, or null when it is.
    /// </summary>
    public static string? NotStoredReason(int status, bool hasSetCookie, string? cacheControl, long bytes, long maxEntryBytes = 1_048_576)
    {
        if (status != 200) return "status";
        if (hasSetCookie) return "set-cookie";
        var control = (cacheControl ?? "").ToLowerInvariant();
        if (System.Text.RegularExpressions.Regex.IsMatch(control, @"(^|[\s,])(private|no-store|no-cache)(?=[\s,=]|$)")) return "cache-control";
        if (bytes > maxEntryBytes) return "size";
        return null;
    }
}
