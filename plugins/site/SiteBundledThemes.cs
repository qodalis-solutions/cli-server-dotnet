using System.Reflection;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A packed theme (<c>&lt;id&gt;-&lt;version&gt;.zip</c>) that the server installs at start when it has none or an older one.</summary>
public sealed record SiteBundledPack(string Name, byte[] Bytes);

/// <summary>The themes embedded in this package: the engine's ten, packed by <c>scripts/sync-site-engine.sh</c> into <c>bundled-themes/</c>.</summary>
public static class SiteBundledThemes
{
    private const string Prefix = "site.theme.";

    /// <summary>The names of the embedded packs (no bytes): the ids of the bundled themes are known from them before anything is read or installed.</summary>
    public static IReadOnlyList<SiteBundledPack> EmbeddedNames() =>
        typeof(SiteService).Assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".zip", StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal)
            .Select(n => new SiteBundledPack(n[Prefix.Length..], [])).ToList();

    /// <summary>The embedded packs, by name; none when the package was built without them.</summary>
    public static IReadOnlyList<SiteBundledPack> Embedded()
    {
        var assembly = typeof(SiteService).Assembly;
        var packs = new List<SiteBundledPack>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".zip", StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            packs.Add(new SiteBundledPack(resource[Prefix.Length..], buffer.ToArray()));
        }
        return packs;
    }
}
