using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Identity;

/// <summary>Where a browser may be sent back to after a sign-in: the rules of <c>returnTo</c> and the redirect URLs (contract 12.14, 12.15, A5, decision 36).</summary>
public static partial class IdentityReturnTo
{
    /// <summary>Where a sign-in returns to when the caller says nothing: the Console.</summary>
    public const string Default = "/qd/admin/";
    private const int MaxLength = 2048;

    // control characters, space, DEL and backslash
    [GeneratedRegex(@"[\u0000- \u007f\\]")]
    private static partial Regex Unsafe();

    // scheme, host (no ':'), port, the rest (path, query, fragment)
    [GeneratedRegex(@"^(https?)://([^/?#@\\:]+)(?::(\d{1,5}))?([/?#].*)?$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Absolute();

    /// <summary>The names the flow adds to the return address: only these are removed from its own query.</summary>
    private static readonly string[] OwnParameters = ["identityError", "provider", "identity", "code"];

    /// <summary>The origin (<c>scheme://host[:port]</c>, lower-case, default port dropped) of an absolute http(s) address (a path is ignored); null for anything else.</summary>
    public static string? OriginOf(string? value) => Parse(value)?.Origin;

    private static (string Origin, string Tail)? Parse(string? value)
    {
        if (value == null) return null;
        var m = Absolute().Match(value);
        if (!m.Success) return null;
        var scheme = m.Groups[1].Value.ToLowerInvariant();
        var host = m.Groups[2].Value.ToLowerInvariant();
        var port = 0;
        if (m.Groups[3].Success && (!int.TryParse(m.Groups[3].Value, out port) || port is < 1 or > 65535)) return null;
        var isDefault = m.Groups[3].Success && ((scheme == "http" && port == 80) || (scheme == "https" && port == 443));
        var origin = m.Groups[3].Success && !isDefault ? $"{scheme}://{host}:{port}" : $"{scheme}://{host}";
        return (origin, m.Groups[4].Success ? m.Groups[4].Value : "");
    }

    /// <summary>The origins of <c>allowedReturnOrigins</c> in their canonical form (a path in an entry is ignored); invalid entries are dropped.</summary>
    public static List<string> NormalizeOrigins(IEnumerable<string>? origins) =>
        (origins ?? []).Select(o => OriginOf(o?.Trim())).Where(o => o != null).Select(o => o!).Distinct().ToList();

    /// <summary>
    /// The value when it is a safe place to send a browser back to, else null: a root-relative path (<c>/x</c>, never <c>//x</c>, no spaces,
    /// control characters or backslashes), or an absolute http(s) address without credentials whose origin is allowed. Never a path under
    /// <c>/api</c> and never one with a <c>.</c> or <c>..</c> segment (also written <c>%2e</c>).
    /// </summary>
    public static string? Validate(string? value, IReadOnlyCollection<string> allowedOrigins)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength || Unsafe().IsMatch(value)) return null;
        string rest;
        if (value.StartsWith('/'))
        {
            if (value.StartsWith("//", StringComparison.Ordinal)) return null;
            rest = value;
        }
        else
        {
            var parsed = Parse(value);
            if (parsed == null || !allowedOrigins.Contains(parsed.Value.Origin)) return null;
            rest = parsed.Value.Tail;
        }
        var end = rest.IndexOfAny(['?', '#']);
        var path = end >= 0 ? rest[..end] : rest;
        if (path.Equals("/api", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var segment in path.Split('/'))
        {
            var decoded = segment.Replace("%2e", ".", StringComparison.OrdinalIgnoreCase);
            if (decoded is "." or "..") return null;
        }
        return value;
    }

    /// <summary>
    /// Adds query parameters before the fragment, first removing the parameters the flow itself adds (named exactly <c>identityError</c>, <c>provider</c>,
    /// <c>identity</c>, <c>code</c>); empty pairs are dropped, everything else is kept as it was.
    /// </summary>
    public static string WithQuery(string returnTo, params (string Key, string Value)[] parameters)
    {
        var hash = returnTo.IndexOf('#');
        var fragment = hash >= 0 ? returnTo[hash..] : "";
        var rest = hash >= 0 ? returnTo[..hash] : returnTo;
        var q = rest.IndexOf('?');
        var path = q >= 0 ? rest[..q] : rest;
        var kept = (q >= 0 ? rest[(q + 1)..] : "").Split('&').Where(pair => pair.Length > 0 && Array.IndexOf(OwnParameters, pair.Split('=')[0]) < 0);
        var added = parameters.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}");
        return AsciiOnly($"{path}?{string.Join('&', kept.Concat(added))}{fragment}");
    }

    /// <summary>The return address with the fragment <c>#token=&lt;session token&gt;</c> (any fragment of its own is replaced).</summary>
    public static string WithToken(string returnTo, string token)
    {
        var hash = returnTo.IndexOf('#');
        return AsciiOnly($"{(hash >= 0 ? returnTo[..hash] : returnTo)}#token={token}");
    }

    /// <summary>
    /// The address with every character above U+007F percent-encoded as UTF-8 (existing <c>%XX</c> are left alone), so it is a valid
    /// <c>Location</c> header value (A14). A lone surrogate becomes U+FFFD.
    /// </summary>
    public static string AsciiOnly(string value)
    {
        if (value.All(c => c <= 0x7F)) return value;
        var sb = new System.Text.StringBuilder(value.Length + 16);
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Value <= 0x7F) { sb.Append((char)rune.Value); continue; }
            Span<byte> bytes = stackalloc byte[4];
            var n = rune.EncodeToUtf8(bytes);
            for (var i = 0; i < n; i++) sb.Append('%').Append(bytes[i].ToString("X2"));
        }
        return sb.ToString();
    }
}
