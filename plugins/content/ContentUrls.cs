using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Content;

/// <summary>One article per address: the canonical form of a <c>sourceUrl</c> (spec web-cli <c>2026-12-17-content-url-identity-design.md</c>).</summary>
public static partial class ContentUrls
{
    [GeneratedRegex("/{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex Slashes();

    /// <summary>
    /// The canonical form of an http(s) address: scheme <c>https</c>, lower-case host, default port dropped, runs of <c>/</c> in the
    /// path collapsed (an empty path is <c>/</c>), query kept, fragment dropped. Anything that is not an absolute http(s) URL is returned unchanged.
    /// </summary>
    public static string Canonical(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return url;
        var sb = new StringBuilder("https://").Append(uri.Host.ToLowerInvariant());
        if (!uri.IsDefaultPort) sb.Append(':').Append(uri.Port);
        var path = Slashes().Replace(uri.AbsolutePath, "/");
        sb.Append(path.Length == 0 ? "/" : path).Append(uri.Query);
        return sb.ToString();
    }

    /// <summary>The addresses an article for <paramref name="url"/> may be stored under: the address itself, its canonical form and the <c>http</c>/<c>https</c> twin of each.</summary>
    internal static IReadOnlyList<string> Variants(string url)
    {
        var list = new List<string>();
        foreach (var u in new[] { url, Canonical(url) })
        {
            list.Add(u);
            if (u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) list.Add("http://" + u[8..]);
            else if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) list.Add("https://" + u[7..]);
        }
        return [.. list.Distinct(StringComparer.Ordinal)];
    }
}
