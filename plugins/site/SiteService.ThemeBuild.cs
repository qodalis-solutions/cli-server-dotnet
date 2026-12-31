using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// What a site builds with and what a build a client uploads may hold (the Node plugin's <c>bundleTheme</c>, <c>knownSiteScripts</c> and <c>pagePolicy</c>; rules in "Themes rules" of its <c>CHOICES.md</c>).
/// This server never renders, so it verifies an uploaded build by form: every script must be one it knows byte for byte, every built asset must carry the hash of its bytes in its name, and every page
/// goes through the engine's built-page scan with the plan the bundle makes for it.
/// </summary>
public sealed partial class SiteService
{
    /// <summary>A file a theme or a block pack brought, as built: <c>/assets/theme.&lt;hash20&gt;.&lt;ext&gt;</c> or <c>/assets/pack.&lt;id&gt;.&lt;hash20&gt;.&lt;ext&gt;</c>, and the engine's own <c>/assets/site.&lt;hash20&gt;.js</c> files.</summary>
    internal static readonly Regex ThemeAsset = new(@"^/assets/(?:(?:theme|pack\.[a-z][a-z0-9-]{1,39})\.[0-9a-f]{20}\.(js|css|png|jpg|jpeg|webp|gif|avif|svg|woff2)|site\.[0-9a-f]{20}\.(js))\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> AssetTypes = new(StringComparer.Ordinal)
    {
        ["js"] = "text/javascript", ["css"] = "text/css", ["png"] = "image/png", ["jpg"] = "image/jpeg", ["jpeg"] = "image/jpeg", ["webp"] = "image/webp", ["gif"] = "image/gif",
        ["avif"] = "image/avif", ["svg"] = "image/svg+xml", ["woff2"] = "font/woff2",
    };

    /// <summary>Built files that hold bytes, not text: sent and stored as base64.</summary>
    private static bool IsBinaryType(string type) => type is "image/png" or "image/jpeg" or "image/webp" or "image/gif" or "image/avif" or "font/woff2";

    private static string Hash20(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes))[..20];

    private static string Hash20(string text) => Hash20(Encoding.UTF8.GetBytes(text));

    // ---------------------------------------------------------------- the theme of a bundle

    private readonly Dictionary<string, (string Key, SiteBundleTheme Theme)> _builtThemes = [];

    /// <summary>
    /// What <c>bundle.theme</c> takes for an installed theme: its stylesheets, scripts (none when the server does not run them), templates, pictures and fonts, read again from the stored files (so a
    /// build never trusts what was checked at install time alone). Kept per id until the theme is replaced. Null for <c>base</c>; 409 <c>theme_missing</c> when the id is not installed.
    /// </summary>
    internal async Task<(SiteBundleTheme Theme, ThemeRecord Record)?> BundleThemeAsync(string id)
    {
        if (id == BaseThemeId) return null;
        await StartBundledThemesAsync();
        var record = await Store.GetThemeAsync(id) ?? throw new SiteException($"the theme \"{id}\" is not installed", 409, "themeId", "theme_missing");
        var scripts = ThemeScriptsActive(record);
        var key = $"{record.Integrity}:{record.Version}:{scripts}";
        lock (_builtThemes)
            if (_builtThemes.TryGetValue(id, out var hit) && hit.Key == key) return (hit.Theme, record);
        var files = (await Store.ReadThemeFilesAsync(id)).Select(f => ThemePackageFile.OfBytes(f.Path, Convert.FromBase64String(f.Content))).ToList();
        var read = SiteThemePackage.Read(files);
        if (read.Theme == null) throw new SiteException($"the installed theme \"{id}\" is not valid any more: {(read.Errors.Count > 0 ? read.Errors[0].Message : "unknown error")}", 409, "themeId", "theme_invalid");
        var theme = scripts ? read.Theme : read.Theme with { Js = [] };
        // a replace between the two reads would cache the new files under the old key: cache only when the record is still the one the files were read for
        if ((await Store.GetThemeAsync(id))?.Integrity == record.Integrity)
            lock (_builtThemes) _builtThemes[id] = (key, theme);
        return (theme, record);
    }

    /// <summary>The wire form of <c>bundle.theme</c> (the engine's <c>BundleTheme</c>): the binary files are <c>{ path, content: &lt;base64&gt;, encoding: "base64" }</c>, a client turns them back into bytes before it builds.</summary>
    internal static JsonObject BundleThemeJson(SiteBundleTheme t)
    {
        var json = new JsonObject
        {
            ["id"] = t.Id, ["version"] = t.Version,
            ["css"] = new JsonArray(t.Css.Select(c => (JsonNode?)c).ToArray()),
            ["js"] = new JsonArray(t.Js.Select(j => (JsonNode?)new JsonObject { ["path"] = j.Path, ["content"] = j.Text ?? Encoding.UTF8.GetString(j.Bytes ?? []) }).ToArray()),
            ["files"] = new JsonArray(t.Files.Select(f => f.Text != null
                ? (JsonNode?)new JsonObject { ["path"] = f.Path, ["content"] = f.Text }
                : new JsonObject { ["path"] = f.Path, ["content"] = Convert.ToBase64String(f.Bytes ?? []), ["encoding"] = "base64" }).ToArray()),
            ["blocks"] = new JsonArray(t.Blocks.Select(b => (JsonNode?)b.DeepClone()).ToArray()),
            ["blockStyles"] = t.BlockStyles.DeepClone(),
        };
        if (t.Fonts != null) json["fonts"] = t.Fonts.DeepClone();
        return json;
    }

    // ---------------------------------------------------------------- the catalogue of a site

    /// <summary><c>GET /catalog?site=</c>: the catalogue with the site's theme (its block styles as <c>variants</c>, its own blocks); the plain catalogue for a site on the built-in look. 404 for an unknown site.</summary>
    public async Task<JsonNode> CatalogOfSiteAsync(string siteId)
    {
        var site = await RequireSiteAsync(siteId);
        if (site.ThemeId == null) return Catalog();
        var manifest = await ManifestOfAsync(site.ThemeId) ?? throw new SiteException($"the theme \"{site.ThemeId}\" is not installed", 409, "themeId", "theme_missing");
        return SiteThemeBlocks.CatalogJsonFor(site.ThemeId, CatalogJson.Value, manifest["blocks"] as JsonArray, manifest["blockStyles"] as JsonObject);
    }

    // ---------------------------------------------------------------- what a build a client uploads may hold

    private static readonly Regex SafePath = new(@"^/(?![/\\])[^" + SiteJsText.WsChars + @"\u0000-\u001f\u007f\\]*\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string EscapeText(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#39;");

    private static IEnumerable<(string Name, string Address, string Body)> EngineScripts() => SiteScripts.EngineScripts();

    /// <summary>
    /// The scripts this server knows for a site, by built address (<c>/assets/theme.&lt;hash20&gt;.js</c>) with their exact body: those of the site's theme as the bundle carries them (none when the
    /// server's <c>themeScripts</c> does not run them), and the two files of the engine (forms, consent). A build a client uploads may hold no other script.
    /// </summary>
    internal static Dictionary<string, string> KnownSiteScripts(JsonObject bundle)
    {
        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        if (bundle["theme"]?["js"] is JsonArray js)
            foreach (var script in js.OfType<JsonObject>())
                if (SiteValidation.AsString(script["content"]) is { } body) known[$"/assets/theme.{Hash20(body)}.js"] = body;
        // the owner's own scripts (one file per script with code, exactly its body) and the two files of the engine (consent banner, forms)
        foreach (var (address, body) in SiteScripts.Bodies(bundle["site"]?["scripts"])) known[address] = body;
        return known;
    }

    /// <summary>The paths a <c>&lt;form&gt;</c> of the site's pages may post to: the action of every form of the bundle that is a safe path (the engine's <c>siteFormTargets</c>; this server has no site actions).</summary>
    internal static List<string> SiteFormTargets(JsonObject bundle)
    {
        var targets = new SortedSet<string>(StringComparer.Ordinal);
        if (bundle["forms"] is JsonArray forms)
            foreach (var form in forms.OfType<JsonObject>())
                if (SiteValidation.AsString(form["action"]) is { } action && SafePath.IsMatch(action)) targets.Add(action);
        return targets.ToList();
    }

    /// <summary>What the site plans for one built page (the engine's <c>siteBuiltPlan</c>): the exact tags of its own scripts and the engine's forms file, and the paths its forms post to.</summary>
    internal static SiteBuiltPlan BuiltPlanOf(JsonObject bundle, string pageId)
    {
        var tags = SiteScripts.PlanOf(bundle["site"]).PageTags(pageId);
        return new SiteBuiltPlan(tags.Head, tags.BodyEnd, SiteFormTargets(bundle));
    }

    // ---------------------------------------------------------------- the policy of a page, decided when it is served

    private readonly Dictionary<string, (string? ThemeId, IReadOnlyList<string> Hosts)> _versionThemes = [];

    /// <summary>
    /// The Content-Security-Policy of an HTML page of a version, decided when it is served (from the themes as they are then; the mode <c>themeScripts</c> itself is read when the server starts), or null for the plain site policy.
    /// The scripts the page links are sorted: the engine's own files (forms) always run; a pack's too (server plugin code); a theme's only while its setting lets it run. A page that runs
    /// an untrusted theme's script (one that is not bundled or from the Plugin store) is sandboxed: see <see cref="SiteServing.ScriptPageCsp"/>; a trusted one gets <see cref="SiteServing.TrustedPageCsp"/>.
    /// </summary>
    internal async Task<string?> PagePolicyAsync(RoutingEntry site, string versionId, string html, string origin)
    {
        if (!html.Contains("<script", StringComparison.Ordinal)) return null;
        var linked = new List<string>();
        foreach (Match tag in ScriptTag.Matches(html))
            if (ScriptSrc.Match(tag.Groups[1].Value) is { Success: true } m) linked.Add(SiteCharRefs.DecodeWritten(m.Groups[1].Value));
        if (linked.Count == 0) return null;
        var engineAddresses = EngineScripts().Select(s => s.Address).ToHashSet(StringComparer.Ordinal);
        var assets = $"{site.PathPrefix}/assets/";
        var own = new List<string>();
        var engine = new List<string>();
        var packs = new List<string>();
        var themed = new List<string>();
        foreach (var address in linked)
        {
            if (address.StartsWith("https://", StringComparison.Ordinal)) own.Add(address);
            else if (address.StartsWith(assets, StringComparison.Ordinal))
            {
                var name = address[assets.Length..];
                if (SiteOwnScript.IsMatch(name)) (engineAddresses.Contains($"/assets/{name}") ? engine : own).Add(address);
                else if (name.StartsWith("pack.", StringComparison.Ordinal)) packs.Add(address);
                else if (name.StartsWith("theme.", StringComparison.Ordinal)) themed.Add(address);
            }
        }
        // what the version was built with, recorded at publish: its theme and the outside hosts of its scripts
        (string? ThemeId, IReadOnlyList<string> Hosts) built;
        bool cached;
        lock (_versionThemes) cached = _versionThemes.TryGetValue(versionId, out built);
        if (!cached)
        {
            var stored = await Store.GetVersionAsync(versionId);
            built = (stored?.ThemeId, stored?.ScriptHosts ?? []);
            lock (_versionThemes)
            {
                if (_versionThemes.Count > 500) _versionThemes.Clear();
                _versionThemes[versionId] = built;
            }
        }
        var themeId = built.ThemeId;
        var record = themeId != null ? await Store.GetThemeAsync(themeId) : null;
        var themeRuns = record != null && ThemeScriptsActive(record);
        var trusted = record is { Source: ThemeSources.Bundled or ThemeSources.Store };
        var runThemed = themeRuns && (own.Count == 0 || trusted) ? themed : [];
        var runPacks = _options.ThemeScripts == "deny" ? [] : packs;
        var scripts = engine.Concat(runPacks).Concat(runThemed).Concat(own.Where(a => !a.StartsWith("https:", StringComparison.Ordinal))).ToList();
        var exact = scripts.Select(a => $"{origin}{a}").ToList();
        if (exact.Count == 0 && own.Count == 0) return null;
        if (runThemed.Count > 0 && !trusted && own.Count == 0) return SiteServing.ScriptPageCsp(origin, site.PathPrefix, scripts);
        // an address that cannot be read is skipped (the page then cannot load that script): serving a page never throws
        var ownHosts = own.Where(a => a.StartsWith("https:", StringComparison.Ordinal)).Select(SiteScripts.HostOf).OfType<string>();
        return SiteServing.TrustedPageCsp(exact, built.Hosts.Concat(ownHosts).Distinct(StringComparer.Ordinal).ToList());
    }

    private static readonly Regex ScriptTag = new(@"<script\b([^>]*)>", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ScriptSrc = new(@"\b(?:data-)?src=""([^""]+)""", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SiteOwnScript = new(@"^site\.[0-9a-f]{20}\.js\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
}
