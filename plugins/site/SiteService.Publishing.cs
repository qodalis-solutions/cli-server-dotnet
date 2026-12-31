using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

public sealed partial class SiteService
{
    private static readonly Regex BuildPath = new(@"^/[A-Za-z0-9._~/-]*\z", RegexOptions.Compiled);
    private static readonly string[] BuildTypes = ["text/html", "text/css", "application/xml", "text/plain", "text/javascript", "image/png", "image/jpeg", "image/webp", "image/gif", "image/avif", "image/svg+xml", "font/woff2"];

    private sealed record BundleResult(JsonObject Bundle, HashSet<string> PageIds, Dictionary<string, int> Revisions, Dictionary<string, PageRecord> Pages, Dictionary<string, string> PagePaths, SiteBundleTheme? Theme = null);

    private sealed record Chosen(PageRecord Page, PageSnapshot Snapshot, string UpdatedAt, int Revision);

    private sealed record BuildFile(string Path, string ContentType, string Content, JsonNode? Status, string? Encoding = null);

    private static List<string> ReadIdList(JsonObject body, string field)
    {
        var value = body[field];
        if (value == null) return [];
        if (value is not JsonArray list || list.Any(x => SiteValidation.AsString(x) == null)) throw new SiteException($"{field} must be a list of page ids", 400, field);
        if (list.Count > SiteLimits.MaxPagesPerSite) throw new SiteException($"{field} has too many pages", 400, field);
        return list.Select(x => SiteValidation.AsString(x)!).Distinct().ToList();
    }

    /// <summary><c>{ "&lt;source&gt;/&lt;collection&gt;": info }</c> of what the site may use (the bundle's <c>collections</c>; its keys are sorted by the canonical JSON of the stamp).</summary>
    private static JsonObject BundleCollections(IReadOnlyDictionary<string, OfferedCollection> allowed)
    {
        var result = new JsonObject();
        foreach (var c in allowed.Values.OrderBy(c => c.Id, StringComparer.Ordinal)) result[c.Id] = SiteData.Info(c);
        return result;
    }

    /// <summary>A page link to a page that is not published is left out of a menu.</summary>
    private static JsonArray KeepMenuItems(JsonArray items, HashSet<string> chosen)
    {
        var result = new JsonArray();
        foreach (var node in items)
        {
            if (node is not JsonObject item) continue;
            var link = item["link"] as JsonObject;
            if (SiteValidation.AsString(link?["type"]) == "page" && !chosen.Contains(SiteValidation.AsString(link?["pageId"]) ?? "")) continue;
            var copy = (JsonObject)item.DeepClone();
            if (item["children"] is JsonArray children) copy["children"] = KeepMenuItems(children, chosen);
            result.Add(copy);
        }
        return result;
    }

    /// <summary>
    /// The bundle of a site (the engine's input) for a publish: the pages published after the change (the ones in <c>publish</c> at their current
    /// revision, the other published ones at their published revision), or with <c>draft</c> every page at its current revision. Menus, forms, the
    /// theme and uploads are taken as they are. The revision recorded for a page is the one it was bundled at.
    /// </summary>
    private async Task<BundleResult> MakeBundleAsync(SiteRecord site, IReadOnlyList<string> publish, IReadOnlyList<string> unpublish, bool draft)
    {
        var pages = await Store.ListPagesAsync(site.Id);
        var known = pages.Select(p => p.Id).ToHashSet();
        foreach (var (field, ids) in new[] { ("publish", publish), ("unpublish", unpublish) })
            if (ids.FirstOrDefault(id => !known.Contains(id)) is { } unknown)
                throw new SiteException($"{field}: the page {unknown} does not exist in this site", 400, field, "unknown_page");
        if (publish.Any(unpublish.Contains)) throw new SiteException("a page cannot be in both publish and unpublish", 400, "unpublish");
        var publishSet = publish.ToHashSet();
        var unpublishSet = unpublish.ToHashSet();
        var chosen = new Dictionary<string, Chosen>();
        bool IsCurrent(PageRecord p) => draft || publishSet.Contains(p.Id) || p.PublishedRevision == null || p.PublishedRevision == p.Revision;
        bool Included(PageRecord p) => draft || publishSet.Contains(p.Id) || (p.Status == "published" && !unpublishSet.Contains(p.Id));
        // the published revisions are read in batches, never one query per page
        var olds = await PublishedRevisionsAsync(pages.Where(p => Included(p) && !IsCurrent(p)));
        foreach (var p in pages)
        {
            if (!Included(p)) continue;
            var revision = IsCurrent(p) ? null : olds.GetValueOrDefault(p.Id);
            chosen[p.Id] = revision != null ? new Chosen(p, revision.Snapshot, revision.CreatedAt, p.PublishedRevision!.Value) : new Chosen(p, p.Snapshot(), p.UpdatedAt, p.Revision);
        }
        if (!draft && !chosen.ContainsKey(site.HomePageId)) throw new SiteException("the home page must be published", 409, null, "home_not_published");
        var paths = PathsOf(pages, p => chosen.TryGetValue(p.Id, out var c) ? c.Snapshot.Slug : p.Slug);
        var seen = new Dictionary<string, string>();
        foreach (var id in chosen.Keys)
        {
            var path = paths[id];
            if (!seen.TryAdd(path, id)) throw new SiteException($"two pages would have the path {path}", 409, null, "path_conflict");
        }
        var menus = await Store.ListMenusAsync(site.Id);
        var forms = await Store.ListFormsAsync(site.Id);
        var media = (await UsableMediaAsync(site.Id)).Values.ToList();
        var allParts = await Store.ListPartsAsync(site.Id);
        var partIndex = allParts.ToDictionary(p => p.Id);
        var partKinds = allParts.Where(p => SiteConstants.BundlePartKinds.Contains(p.Kind)).ToDictionary(p => p.Id, p => p.Kind);
        // what the site may use is worked out once: the validation and the bundle see the same collections
        var allowed = await Data.AllowedAsync(site);
        var refs = new SiteRefs(media.Select(m => m.Id).ToList(), forms.Select(f => f.Id).ToList(), pages.Select(p => p.Id).ToList(), RefCollections(allowed.Values), ItemPagesOf(pages),
            menus.Select(m => m.Id).ToList(), partKinds, SiteTheme.PaletteIds(site.Theme), ActionIds: SiteActionRules.IdsOf(site.Actions).ToList());
        // The look the site builds with: its theme's styles, scripts, own blocks and pictures; the catalogue then has the theme's own blocks
        var bundleTheme = site.ThemeId != null ? (await BundleThemeAsync(site.ThemeId))?.Theme : null;
        var catalog = await CatalogOfAsync(site);
        var errors = new JsonArray();
        var usedMedia = new HashSet<string>(new[] { site.LogoMediaId, site.FaviconMediaId }.Where(x => !string.IsNullOrEmpty(x))!);
        // The parts the build reaches: the site's header and footer, the header and footer pages choose and the `shared` blocks of those pages and parts
        var reached = new HashSet<string>(StringComparer.Ordinal);
        void Reach(string? id)
        {
            if (id == null || id is "default" or "none" || !partIndex.TryGetValue(id, out var part) || !reached.Add(id)) return;
            foreach (var shared in SiteBundles.CollectRefs(SiteDocuments.Normalize(part.Document, catalog), catalog).Parts) Reach(shared);
        }
        Reach(site.Header);
        Reach(site.Footer);
        foreach (var e in SiteParts.ValidateChrome(new JsonObject { ["header"] = site.Header, ["footer"] = site.Footer }, partKinds, site: true))
        {
            var o = SiteTheme.ErrorJson(e with { Path = $"site.{e.Path}" });
            errors.Add(o);
        }
        var normalizedDocs = new Dictionary<string, JsonObject>();
        foreach (var c in chosen.Values)
        {
            // Stored documents are normalized when they are built (rows of before Phase 4 are not migrated)
            var document = (JsonObject)SiteDocuments.Normalize(c.Snapshot.Document, catalog)!;
            normalizedDocs[c.Page.Id] = document;
            foreach (var e in SiteDocuments.Validate(document, catalog, refs, new SitePageContext(c.Page.Kind, c.Page.ItemCollection == "" ? null : c.Page.ItemCollection)))
            {
                var o = SiteTheme.ErrorJson(e);
                o["pageId"] = c.Page.Id;
                errors.Add(o);
            }
            foreach (var e in SiteParts.ValidateChrome(new JsonObject { ["header"] = c.Snapshot.Header ?? "default", ["footer"] = c.Snapshot.Footer ?? "default" }, partKinds))
            {
                var o = SiteTheme.ErrorJson(e);
                o["pageId"] = c.Page.Id;
                errors.Add(o);
            }
            var docRefs = SiteBundles.CollectRefs(document, catalog);
            foreach (var m in docRefs.Media) usedMedia.Add(m);
            foreach (var id in docRefs.Parts) Reach(id);
            Reach(c.Snapshot.Header);
            Reach(c.Snapshot.Footer);
            if (!string.IsNullOrEmpty(c.Snapshot.SeoOgImageMediaId)) usedMedia.Add(c.Snapshot.SeoOgImageMediaId);
        }
        var bundleParts = new JsonArray();
        foreach (var id in reached.Order(StringComparer.Ordinal))
        {
            var part = partIndex[id];
            var document = (JsonObject)SiteDocuments.Normalize(part.Document, catalog)!;
            foreach (var e in SiteDocuments.Validate(document, catalog, refs, SitePageContext.OfPart(part.Kind)))
            {
                var o = SiteTheme.ErrorJson(e);
                o["partId"] = part.Id;
                errors.Add(o);
            }
            foreach (var m in SiteBundles.CollectRefs(document, catalog).Media) usedMedia.Add(m);
            bundleParts.Add(new JsonObject { ["id"] = part.Id, ["kind"] = part.Kind, ["name"] = part.Name, ["document"] = document });
        }
        if (site.Theme["fonts"]?["custom"] is JsonArray customFonts)
            foreach (var font in customFonts)
                if (SiteValidation.AsString((font as JsonObject)?["media"]) is { Length: > 0 } fontMedia) usedMedia.Add(fontMedia);
        if (errors.Count > 0) throw new SiteException("a page document is not valid", 400, null, "invalid_document", new Dictionary<string, JsonNode?> { ["errors"] = errors });
        var chosenIds = chosen.Keys.ToHashSet();
        var bundleMedia = new JsonObject();
        foreach (var m in media.Where(m => usedMedia.Contains(m.Id)))
            bundleMedia[m.Id] = new JsonObject { ["url"] = MediaUrl(m, true), ["alt"] = m.Alt, ["width"] = m.Width, ["height"] = m.Height, ["contentType"] = m.ContentType };
        var bundlePages = chosen.Values.Select(c => new
        {
            c.Page.Id, Path = paths[c.Page.Id],
            Json = new JsonObject
            {
                ["id"] = c.Page.Id, ["path"] = paths[c.Page.Id], ["title"] = c.Snapshot.Title, ["layout"] = c.Snapshot.Layout, ["document"] = normalizedDocs[c.Page.Id].DeepClone(),
                ["seo"] = c.Snapshot.SeoJson(), ["inSitemap"] = c.Snapshot.InSitemap, ["updatedAt"] = c.UpdatedAt,
                ["kind"] = c.Page.Kind, ["itemCollection"] = c.Page.Kind == "item" ? c.Page.ItemCollection : null,
                ["header"] = c.Snapshot.Header ?? "default", ["footer"] = c.Snapshot.Footer ?? "default",
            },
        }).OrderBy(p => p.Path, StringComparer.Ordinal).ToList();
        var bundle = new JsonObject
        {
            ["engine"] = 1,
            ["site"] = new JsonObject
            {
                ["id"] = site.Id, ["name"] = site.Name, ["language"] = site.Language, ["baseUrl"] = site.BaseUrl, ["basePath"] = site.PathPrefix, ["title"] = site.Title,
                ["description"] = site.Description, ["logoMediaId"] = site.LogoMediaId, ["faviconMediaId"] = site.FaviconMediaId, ["headerMenuId"] = site.HeaderMenuId,
                ["footerMenuId"] = site.FooterMenuId, ["footerText"] = site.FooterText, ["indexable"] = site.Indexable, ["theme"] = Clone(site.Theme), ["homePageId"] = site.HomePageId, ["header"] = site.Header, ["footer"] = site.Footer,
            },
            ["pages"] = Arr(bundlePages.Select(p => (JsonNode?)p.Json)),
            ["menus"] = Arr(menus.Select(m => (JsonNode?)new JsonObject { ["id"] = m.Id, ["name"] = m.Name, ["items"] = KeepMenuItems(m.Items, chosenIds) })),
            ["parts"] = bundleParts,
            ["forms"] = Arr(forms.Select(f => (JsonNode?)new JsonObject
            {
                ["id"] = f.Id, ["action"] = $"{SiteConstants.PublicPrefix}/forms/{f.Id}", ["fields"] = BundleFormFields(f.Fields), ["submitLabel"] = f.SubmitLabel,
                ["successMessage"] = f.SuccessMessage, ["errorMessage"] = f.ErrorMessage, ["consentLabel"] = f.ConsentLabel,
            })),
            ["media"] = bundleMedia,
            ["collections"] = BundleCollections(allowed),
        };
        if (bundleTheme != null) bundle["theme"] = BundleThemeJson(bundleTheme);
        // the blocks other plugins add (block packs that are on): the client's engine renders them, links the styles and scripts of a pack only on the pages that use one of its blocks
        var bundlePacks = Blocks.BundlePacks();
        if (bundlePacks.Count > 0) bundle["packs"] = new JsonArray(bundlePacks.Select(p => (JsonNode?)p).ToArray());
        // the owner's own scripts and the consent texts (the client's engine writes them); absent when the site has none
        if (site.Scripts.Count > 0) ((JsonObject)bundle["site"]!)["scripts"] = site.Scripts.DeepClone();
        if (site.Consent.Count > 0) ((JsonObject)bundle["site"]!)["consent"] = site.Consent.DeepClone();
        // the things buttons start (the engine writes a button with an action as a small form) and whether this server has flows; absent without actions
        if (site.Actions.Count > 0) ((JsonObject)bundle["site"]!)["actions"] = site.Actions.DeepClone();
        ((JsonObject)bundle["site"]!)["flows"] = FlowsAvailable;
        // the named texts of the site (blocks bind to them); absent when the site has none
        if (site.Texts.Count > 0)
        {
            var texts = new JsonObject();
            foreach (var (name, value) in site.Texts.OrderBy(t => t.Key, StringComparer.Ordinal)) texts[name] = value;
            ((JsonObject)bundle["site"]!)["texts"] = texts;
        }
        // an item page's own path (its name in the tree, which the bundle holds) is in no address: its route is <parent path>/[key]
        return new BundleResult(bundle, chosenIds, chosen.ToDictionary(c => c.Key, c => c.Value.Revision), pages.ToDictionary(p => p.Id),
            bundlePages.ToDictionary(p => p.Id, p => chosen[p.Id].Page.Kind == "item" ? ItemAddress(p.Path) : p.Path), bundleTheme);
    }

    /// <summary>The fields a visitor sees: the ones a flow sets are not in the bundle (the engine does not render them), and the marker is not either.</summary>
    private static JsonArray BundleFormFields(JsonArray fields) =>
        Arr(fields.OfType<JsonObject>().Where(f => SiteValidation.AsBool(f["setByFlow"]) != true).Select(f => { var c = (JsonObject)f.DeepClone(); c.Remove("setByFlow"); return (JsonNode?)c; }));

    /// <summary><c>POST /sites/{id}/bundle</c>: the bundle a client renders (with its stamp), or with <c>draft</c> the whole site at the current revisions (no stamp).</summary>
    public async Task<JsonObject> BundleAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = bodyNode as JsonObject ?? new JsonObject();
        var site = await RequireSiteAsync(siteId);
        if (SiteValidation.Boolean(body, "draft") == true)
        {
            Require(caller, SitePermissions.Read);
            return new JsonObject { ["bundle"] = (await MakeBundleAsync(site, [], [], true)).Bundle };
        }
        Require(caller, SitePermissions.Publish);
        // the counter is read (with the site) before the bundle is made and goes into the stamp: a change that feeds the pages after this, whatever it is, makes the stamp stale
        var made = await MakeBundleAsync(site, ReadIdList(body, "publish"), ReadIdList(body, "unpublish"), false);
        return new JsonObject { ["bundle"] = made.Bundle, ["stamp"] = SiteBundles.StampOf(made.Bundle, site.SourceRevision) };
    }

    /// <summary><c>POST /sites/{id}/publish</c>: the .NET server does not render, so after the permission check this is always 409 <c>render_on_client</c>.</summary>
    public async Task<JsonObject> PublishAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        Body(bodyNode);
        Require(caller, SitePermissions.Publish);
        await RequireSiteAsync(siteId);
        throw new SiteException("this server does not render sites; build in the Console or with site-engine publish and upload with /versions", 409, null, "render_on_client");
    }

    /// <summary><c>POST /sites/{id}/versions</c> (client render): the stamp must match the bundle the server makes again now.</summary>
    public async Task<JsonObject> CreateVersionAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Publish);
        var stamp = SiteValidation.Text(body, "stamp", 100, required: true)!;
        return await PublishWithAsync(siteId, body, caller, (bundle, sourceRevision) =>
        {
            if (SiteBundles.StampOf(bundle, sourceRevision) != stamp) throw new SiteException("the site changed since the bundle was made; make the bundle again", 409, "stamp", "stale");
            return (ReadUploadedFiles(body["files"]), ReadUploadedRoutes(body["routes"]), ReadUploadedWarnings(body["warnings"]), ReadUploadedHosts(body["scriptHosts"], bundle));
        });
    }

    /// <summary>
    /// The <c>scriptHosts</c> of a client's build: absent means none. A host is accepted only when the site's own scripts name it (the host of an <c>external</c> address, a preset's hosts, or the host of an address
    /// a preset is given), so that a person with <c>site:publish</c> cannot widen the Content-Security-Policy of the site.
    /// </summary>
    private static List<string> ReadUploadedHosts(JsonNode? value, JsonObject bundle)
    {
        if (value == null) return [];
        if (value is not JsonArray list || list.Any(h => SiteValidation.AsString(h) == null)) throw new SiteException("scriptHosts must be a list of host names", 400, "scriptHosts", "invalid_build");
        var known = SiteScripts.HostsOf(bundle["site"]?["scripts"]);
        var hosts = list.Select(h => SiteValidation.AsString(h)!).ToList();
        if (hosts.FirstOrDefault(h => !known.Contains(h)) is { } unknown)
            throw new SiteException($"the host {(unknown.Length <= 100 ? unknown : unknown[..100])} is not used by the site's scripts", 400, "scriptHosts", "invalid_build");
        return hosts.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>The warnings of the client's build (the engine's <c>warnings</c>): kept on the version, cleaned; absent or null: none.</summary>
    private static List<string> ReadUploadedWarnings(JsonNode? value)
    {
        if (value == null) return [];
        if (value is not JsonArray list || list.Any(w => SiteValidation.AsString(w) == null)) throw new SiteException("warnings must be a list of texts", 400, "warnings", "invalid_warnings");
        return SiteWarnings.Clean(list.Select(w => SiteValidation.AsString(w)!));
    }

    private static List<BuildFile> ReadUploadedFiles(JsonNode? value)
    {
        if (value is not JsonArray list) throw new SiteException("files must be a list", 400, "files", "invalid_build");
        return list.Select(node =>
        {
            if (node is not JsonObject f || SiteValidation.AsString(f["path"]) is not { } path || SiteValidation.AsString(f["contentType"]) is not { } type || SiteValidation.AsString(f["content"]) is not { } content)
                throw new SiteException("every file needs a path, contentType and content (text)", 400, "files", "invalid_build");
            var encoding = f["encoding"] == null ? null : SiteValidation.AsString(f["encoding"]);
            if (f["encoding"] != null && encoding != "base64") throw new SiteException("the encoding of a file is absent or base64", 400, "files", "invalid_build");
            return new BuildFile(path, type, content, f["status"], encoding);
        }).ToList();
    }

    private static List<SiteRoute> ReadUploadedRoutes(JsonNode? value)
    {
        if (value is not JsonArray list) throw new SiteException("routes must be a list", 400, "routes", "invalid_build");
        return list.Select(node =>
        {
            if (node is not JsonObject r || SiteValidation.AsString(r["pageId"]) is not { } pageId || SiteValidation.AsString(r["path"]) is not { } path)
                throw new SiteException("every route needs a pageId and a path", 400, "routes", "invalid_build");
            return new SiteRoute(pageId, path);
        }).ToList();
    }

    /// <summary>The content type a build file path implies: <c>.css</c>, <c>.xml</c> and <c>.txt</c> files by extension, any path without an extension is a page (HTML); another extension has none (null).</summary>
    internal static string? ImpliedContentType(string path)
    {
        var asset = ThemeAsset.Match(path);
        if (asset.Success) return AssetTypes[asset.Groups[1].Success ? asset.Groups[1].Value : asset.Groups[2].Value];
        var last = path[(path.LastIndexOf('/') + 1)..];
        var dot = last.LastIndexOf('.');
        if (dot < 0) return "text/html";
        return last[dot..] switch { ".css" => "text/css", ".xml" => "application/xml", ".txt" => "text/plain", _ => null };
    }

    /// <summary>What is stored and served as a build file's content type: the one its path implies with <c>; charset=utf-8</c> (every file of a site is text read as UTF-8); the parameters of the claimed type are ignored (rule 14c).</summary>
    internal static string StoredContentType(string path, string claimed)
    {
        var type = ImpliedContentType(path) ?? SiteValidation.JsTrim(claimed.Split(';')[0]).ToLowerInvariant();
        // a picture, a font and an SVG are no text: no charset
        return IsBinaryType(type) || type == "image/svg+xml" ? type : $"{type}; charset=utf-8";
    }

    /// <summary>
    /// The checks of a build ("Publishing" in the spec): files, paths, types, content of HTML, statuses, routes. Every build is a client's, so every script and built asset is checked against what the server knows:
    /// a script must be one it knows byte for byte (<see cref="KnownSiteScripts"/>), a built picture, font or stylesheet carries the hash of its bytes in its name, and every page goes through the engine's
    /// built-page scan with the plan the bundle makes for it.
    /// </summary>
    private static void CheckBuild(IReadOnlyList<BuildFile> files, IReadOnlyList<SiteRoute> routes, BundleResult bundle)
    {
        static SiteException Bad(string message, string field = "files") => new(message, 400, field, "invalid_build");
        if (files.Count > SiteLimits.MaxBuildFiles) throw Bad($"a build has at most {SiteLimits.MaxBuildFiles} files");
        long bytes = 0;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var known = KnownSiteScripts(bundle.Bundle);
        // a site whose only scripts are external (an https address, no file) has script tags too: every page of such a build is checked against the plan
        var builtScripts = files.Any(f => BuiltScript.IsMatch(f.Path)) || (bundle.Bundle["site"]?["scripts"] as JsonArray ?? []).OfType<JsonObject>().Any(s => SiteValidation.AsBool(s["enabled"]) == true);
        foreach (var f in files)
        {
            // an item page's file ends in the segment [key] (and only that segment may hold brackets)
            var shown = f.Path.EndsWith("/[key]", StringComparison.Ordinal) ? (f.Path[..^"/[key]".Length] is { Length: > 0 } head ? head : "/") : f.Path;
            if (!BuildPath.IsMatch(shown) || f.Path.Contains("//") || f.Path.Length > SiteLimits.MaxPathLength || f.Path.Split('/').Contains("..")) throw Bad($"the file path \"{f.Path}\" is not allowed");
            if (!paths.Add(f.Path)) throw Bad($"the file path \"{f.Path}\" appears twice");
            var type = SiteValidation.JsTrim(f.ContentType.Split(';')[0]).ToLowerInvariant();
            if (!BuildTypes.Contains(type)) throw Bad($"the content type of {f.Path} must be one of: {string.Join(", ", BuildTypes)}");
            var implied = ImpliedContentType(f.Path);
            if (implied == null) throw Bad($"the file {f.Path} is not a kind of file a site has (a page, /404, .css, .xml or .txt)");
            if (type != implied) throw Bad($"the content type of {f.Path} must be {implied}");
            if (ScriptFile.IsMatch(f.Path))
            {
                // a client may upload only a script this server knows, byte for byte, under the hash of its body
                if (!known.TryGetValue(f.Path, out var body) || body != f.Content)
                    throw new SiteException($"the script {f.Path} is not one this server knows for the site (a script of its theme, under the hash of its body)", 400, "files", "script_unknown", new Dictionary<string, JsonNode?> { ["path"] = f.Path });
            }
            else if (ThemeAsset.IsMatch(f.Path))
            {
                // a built picture, font or stylesheet: the name holds the hash of the bytes
                byte[] content;
                try
                {
                    content = f.Encoding == "base64" ? Convert.FromBase64String(f.Content) : Encoding.UTF8.GetBytes(f.Content);
                }
                catch (FormatException)
                {
                    throw Bad($"the file {f.Path} cannot be sent as base64: it is not base64");
                }
                if (Hash20(content) != ThemeHash.Match(f.Path).Groups[1].Value) throw Bad($"the name of {f.Path} is not the hash of its content");
            }
            else if (SiteStylesheet.Match(f.Path) is { Success: true } sheet)
            {
                // the engine's own stylesheet: the first 12 hex of the SHA-256 of its text
                if (Hash20(f.Content)[..12] != sheet.Groups[1].Value) throw Bad($"the name of {f.Path} is not the hash of its content");
            }
            else if (HashedAssetName.IsMatch(f.Path)) throw Bad($"the name of {f.Path} carries a hash, but not one the engine makes for this kind of file");
            if (f.Encoding == "base64")
            {
                if (!IsBinaryType(implied) || !Base64Text.IsMatch(f.Content) || f.Content.Length % 4 != 0) throw Bad($"the file {f.Path} cannot be sent as base64: only the pictures and fonts of a theme are binary");
            }
            else if (IsBinaryType(implied)) throw Bad($"the file {f.Path} holds bytes: send it with encoding base64");
            if (implied != "text/html")
            {
                // only an HTML page and the engine's own sitemap are ever filled: a region marker in any other file is an attempt to make it a page, and an XML document is a type a browser may render as XHTML or SVG
                if (f.Encoding != "base64" && f.Content.Contains("<!--qs:", StringComparison.Ordinal) && !(f.Path == SitemapPath && SitemapMarkersOnly(f.Content))) throw Bad($"the file {f.Path} holds a region marker, which only a page may have");
                if (f.Path.EndsWith(".xml", StringComparison.Ordinal) && !EngineXmlFiles.Contains(f.Path)) throw Bad($"the file {f.Path} is an XML document, which a site does not have (only {string.Join(", ", EngineXmlFiles.Order(StringComparer.Ordinal))})");
                if (f.Path == SitemapPath && SitemapHoldsMarkup(f.Content)) throw Bad($"the file {f.Path} holds markup a sitemap never has (a script, an HTML or SVG document)");
            }
            if (f.Status != null && (SiteValidation.AsNumber(f.Status) != 404 || f.Path != "/404")) throw Bad($"status is only allowed as 404 on /404 ({f.Path})");
            if (type == "text/html") CheckHtml(f, builtScripts);
            // a binary file counts by its bytes, not by the length of its base64 text (a theme may hold up to 40 MB, a build at most 20)
            bytes += f.Encoding == "base64" ? f.Content.Length * 3L / 4 : SiteValidation.Utf8Length(f.Content);
        }
        if (bytes > SiteLimits.MaxBuildBytes) throw Bad("a build is at most 20 MB");
        // The one script form a page may have: <script src="<built theme or pack script>" defer></script>, and the engine's own tags as the plan of the page says; anything else (an inline script,
        // an event attribute, javascript:, a form that posts elsewhere, ...) fails the build
        var allowed = files.Where(f => ThemeScriptFile.IsMatch(f.Path) && known.ContainsKey(f.Path)).Select(f => $"{SiteValidation.AsString(bundle.Bundle["site"]?["basePath"]) ?? ""}{f.Path}").ToList();
        var homePageId = SiteValidation.AsString(bundle.Bundle["site"]?["homePageId"]) ?? "";
        foreach (var f in files)
        {
            if (ImpliedContentType(f.Path) != "text/html") continue;
            // what the site plans for this page: the tags of its own scripts and the paths its forms post to
            var plan = BuiltPlanOf(bundle.Bundle, routes.FirstOrDefault(r => r.Path == f.Path)?.PageId ?? homePageId);
            var checkedPage = SiteBuiltChecks.CheckBuiltScripts(f.Content, allowed, plan);
            if (!checkedPage.Ok)
                throw new SiteException($"the page {f.Path} is not allowed: {checkedPage.Message ?? checkedPage.Code}", 400, "files", "invalid_build", new Dictionary<string, JsonNode?> { ["finding"] = checkedPage.Code ?? "script_not_allowed", ["path"] = f.Path });
        }
        var routePages = new HashSet<string>(StringComparer.Ordinal);
        var routePaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in routes)
        {
            if (!routePages.Add(r.PageId) || !routePaths.Add(r.Path)) throw Bad($"the routes name the page {r.PageId} or the path {r.Path} twice", "routes");
            if (!bundle.PagePaths.TryGetValue(r.PageId, out var pagePath)) throw Bad($"the route of {r.PageId} names a page that is not in the bundle", "routes");
            if (pagePath != r.Path || !paths.Contains(r.Path)) throw Bad($"the route {r.Path} has no file or is not the page's path", "routes");
        }
    }

    /// <summary>The <c>.xml</c> files the engine builds (<c>site-engine</c> <c>site.ts</c>: <c>sitemap.xml</c>; <c>robots.txt</c>, <c>/404</c>, the pages and the files under <c>/assets/</c> are the rest of its output). Any other <c>.xml</c> is never in a build.</summary>
    internal const string SitemapPath = "/sitemap.xml";

    /// <summary>The markers the engine writes into the sitemap for the pages of a collection (<c>site.ts</c>): <c>qs:list</c> with <c>qs:each</c> inside. No other marker (an item marker, a condition) is the sitemap's.</summary>
    private static readonly Regex SitemapMarker = new(@"<!--/?qs:([A-Za-z]*)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool SitemapMarkersOnly(string content) =>
        SitemapMarker.Matches(content).All(m => m.Groups[1].Value is "list" or "each") && content.Split("<!--qs:").Skip(1).All(part => part.StartsWith("list ", StringComparison.Ordinal) || part.StartsWith("each-->", StringComparison.Ordinal));

    private static bool SitemapHoldsMarkup(string content) =>
        content.Contains("<script", StringComparison.OrdinalIgnoreCase) || content.Contains("<html", StringComparison.OrdinalIgnoreCase)
        || content.Contains("w3.org/1999/xhtml", StringComparison.OrdinalIgnoreCase) || content.Contains("w3.org/2000/svg", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> EngineXmlFiles = new(StringComparer.Ordinal) { SitemapPath };

    /// <summary>The engine's stylesheet (<c>site-engine</c> <c>site.ts</c>): <c>/assets/site.&lt;first 12 hex of the SHA-256 of the CSS&gt;.css</c>.</summary>
    internal static readonly Regex SiteStylesheet = new(@"^/assets/site\.([0-9a-f]{12})\.css\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A name under <c>/assets/</c> that carries a hash (<c>name.&lt;8 or more hex&gt;.ext</c>): checked against the bytes at upload, or refused. Only files whose hash was checked are sent <c>immutable</c>.</summary>
    private static readonly Regex HashedAssetName = new(@"^/assets/.*\.[0-9a-f]{8,}\.[A-Za-z0-9]+\z", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex BuiltScript = new(@"^/assets/(theme|pack\.[a-z0-9-]+|site)\.[0-9a-f]+\.js\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ThemeScriptFile = new(@"^/assets/(theme|pack\.[a-z0-9-]+)\.[0-9a-f]+\.js\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ScriptFile = new(@"\.(m?js|cjs)\z", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ThemeHash = new(@"\.([0-9a-f]{20})\.[a-z0-9]+\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Base64Text = new(@"^[A-Za-z0-9+/]*={0,2}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A page of a site holds no script, meta refresh, base tag or javascript: link, and no frame beyond the two video hosts of the CSP (linear time, see <see cref="SiteHtmlChecks"/>).</summary>
    private static void CheckHtml(BuildFile f, bool scriptsChecked)
    {
        // With theme or pack scripts in the build, the pages are checked by the built-page scan instead (the one script form there is), which is stricter than this pattern
        var problem = SiteHtmlChecks.UnsafeHtml(f.Content, scriptsChecked);
        if (problem != null) throw new SiteException($"the page {f.Path} contains {problem}, which a site never has", 400, "files", "invalid_build");
        if (f.Content.Contains("<!--qs:", StringComparison.Ordinal))
        {
            SiteServing.RegionJsons(f.Content, out var error);
            if (error != null) throw new SiteException($"the page {f.Path}: {error}", 400, "files", "invalid_build");
        }
    }

    /// <summary>A build or a commit that did not work raises <c>site:publish-failed</c> (a refused request, a 403 or a bad body, is not a failed publish) and the error goes on.</summary>
    private async Task<T> WithPublishFailureAsync<T>(string siteId, Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !(ex is SiteException { Status: 403 } or SiteException { Code: "invalid_body" }))
        {
            SiteRecord? site = null;
            try { site = ValidId(siteId) ? await Store.GetSiteAsync(siteId) : null; }
            catch (Exception) { /* the original error is the one to report */ }
            if (site != null) await EmitAsync(SiteConstants.PublishFailedEvent, site, new JsonObject { ["error"] = ex.Message, ["code"] = ex is SiteException se ? se.Code : "error" });
            throw;
        }
    }

    private async Task<JsonObject> PublishWithAsync(string siteId, JsonObject body, SiteCaller caller, Func<JsonObject, int, (List<BuildFile> Files, List<SiteRoute> Routes, List<string> Warnings, List<string> ScriptHosts)> produce)
    {
        var publish = ReadIdList(body, "publish");
        var unpublish = ReadIdList(body, "unpublish");
        var note = SiteValidation.Text(body, "note", 500) ?? "";
        var (site, version, published, unpublished) = await WithPublishFailureAsync(siteId, () => LockedAsync($"publish:{siteId}", async () =>
        {
            var site = await RequireSiteAsync(siteId);
            // the counter is read before the bundle is made again; the version records it (the stamp matched it) and a client never supplies it
            var sourceRevision = site.SourceRevision;
            var made = await MakeBundleAsync(site, publish, unpublish, false);
            var (files, routes, warnings, scriptHosts) = produce(made.Bundle, sourceRevision);
            CheckBuild(files, routes, made);
            warnings = [.. warnings, .. await PackOriginTextsAsync(made.Bundle)];
            // what the theme was when the version was built: trusted or not, and which scripts it had (a later theme with that id decides nothing about trust)
            var builtTheme = made.Theme != null ? await Store.GetThemeAsync(made.Theme.Id) : null;
            var now = Iso();
            var previous = site.ActiveVersionId != null ? await Store.GetVersionAsync(site.ActiveVersionId) : null;
            var redirects = await Store.AllRedirectsAsync(siteId);
            var livePaths = files.Select(f => f.Path).ToHashSet();
            var oldPath = new Dictionary<string, string>();
            foreach (var r in previous?.Routes ?? []) oldPath[r.PageId] = r.Path;
            var toSave = new Dictionary<string, RedirectRecord>();
            var toDelete = redirects.Where(r => livePaths.Contains(r.FromPath)).Select(r => r.Id).ToHashSet();
            var moved = new Dictionary<string, string>();
            foreach (var r in routes)
                if (oldPath.TryGetValue(r.PageId, out var was) && was != "" && was != r.Path && !was.EndsWith("/[key]", StringComparison.Ordinal) && !r.Path.EndsWith("/[key]", StringComparison.Ordinal)) moved[was] = r.Path;
            foreach (var (from, to) in moved)
            {
                if (livePaths.Contains(from)) continue;
                var existing = redirects.FirstOrDefault(r => r.FromPath == from);
                if (existing is { Auto: false }) continue;
                toSave[from] = new RedirectRecord(existing?.Id ?? NewId(), siteId, from, to, true, existing?.CreatedAt ?? now);
            }
            // An automatic redirect that pointed at a path that moved follows it, so a visitor makes one hop
            foreach (var r in redirects)
            {
                if (!r.Auto || toDelete.Contains(r.Id) || toSave.ContainsKey(r.FromPath)) continue;
                if (!moved.TryGetValue(r.ToPath, out var to)) continue;
                if (to == r.FromPath) toDelete.Add(r.Id);
                else toSave[r.FromPath] = r with { ToPath = to };
            }
            var number = await Store.LastVersionNumberAsync(siteId) + 1;
            var version = new VersionRecord
            {
                Id = NewId(), SiteId = siteId, Number = number, CreatedAt = now, CreatedBy = ActorName(caller), EngineVersion = SiteCatalog.EngineVersion(),
                SourceRevision = sourceRevision,
                Routes = routes.OrderBy(r => r.Path, StringComparer.Ordinal).ToList(), FileCount = files.Count, Note = note, Warnings = SiteWarnings.Clean(warnings), SiteRevision = site.Revision,
                ThemeId = made.Theme?.Id, ThemeVersion = made.Theme?.Version,
                ThemeTrusted = builtTheme != null && IsTrustedTheme(builtTheme),
                ThemeScripts = (made.Theme?.Js ?? []).Select(j => ScriptHash(j.Text ?? Encoding.UTF8.GetString(j.Bytes ?? []))).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
                ScriptHosts = scriptHosts, ScriptIds = SiteScripts.EnabledIds(made.Bundle["site"]?["scripts"]),
                ScriptLabels = (made.Bundle["site"]?["scripts"] as JsonArray ?? []).OfType<JsonObject>().Where(s => SiteValidation.AsBool(s["enabled"]) == true)
                    .GroupBy(SiteScripts.Identity).ToDictionary(g => g.Key, g => new ScriptLabel(SiteValidation.AsString(g.First()["id"]) ?? "", SiteValidation.AsString(g.First()["name"]) ?? "", SiteValidation.AsString(g.First()["kind"]) ?? "")),
            };
            var saved = toSave.Values.ToList();
            try
            {
                await Store.CommitPublishAsync(new PublishCommit
                {
                    SiteId = siteId,
                    Version = version,
                    Files = files.Select(f => new VersionFileRecord(f.Path, StoredContentType(f.Path, f.ContentType), f.Status != null ? 404 : 200, f.Content, $"\"{SiteBundles.Sha256(f.Content)[..32]}\"", f.Encoding)).ToList(),
                    // The revision a page is published at is the one its bundle held, never a later read of the page
                    Publish = publish.Where(id => made.PageIds.Contains(id) && made.Pages[id].PublishedRevision != made.Revisions[id])
                        .Select(id => new PublishPageChange(id, made.Revisions[id], now)).ToList(),
                    Unpublish = unpublish.Where(id => made.Pages.TryGetValue(id, out var p) && p.Status == "published").ToList(),
                    RedirectsToSave = saved,
                    RedirectIdsToDelete = toDelete.Where(id => !saved.Any(r => r.Id == id)).ToList(),
                    KeepVersions = Math.Max(1, _options.KeepVersions),
                });
            }
            catch (SiteStoreConflictException ex)
            {
                // the store says what failed: the number (another publish at the same moment) or the files of the commit
                if (ex.What == "version number") throw new SiteException("another publish was made at the same moment; try again", 409, null, "conflict");
                throw new SiteException($"the version could not be saved: a {ex.What} exists already", 409, null, "conflict");
            }
            var pathOf = routes.GroupBy(r => r.PageId).ToDictionary(g => g.Key, g => g.First().Path);
            var published = publish.Where(id => made.PageIds.Contains(id) && made.Pages[id].PublishedRevision != made.Revisions[id])
                .Select(id => (PageId: id, made.Pages[id].Title, Path: pathOf.GetValueOrDefault(id), Revision: made.Revisions[id])).ToList();
            var unpublished = unpublish.Where(id => made.Pages.TryGetValue(id, out var p) && p.Status == "published")
                .Select(id => (PageId: id, made.Pages[id].Title, Path: oldPath.GetValueOrDefault(id))).ToList();
            return (site, version, published, unpublished);
        }));
        await AuditAsync("site.publish", caller, $"site:{siteId}", $"Site \"{site.Name}\" published as version {version.Number}",
            new() { ["siteId"] = siteId, ["versionId"] = version.Id, ["number"] = version.Number });
        await EmitAsync(SiteConstants.PublishedEvent, site, new JsonObject { ["versionId"] = version.Id, ["number"] = version.Number, ["note"] = version.Note, ["cause"] = CauseNow() });
        foreach (var page in published)
            await EmitAsync(SiteConstants.PagePublishedEvent, site, new JsonObject { ["pageId"] = page.PageId, ["title"] = page.Title, ["path"] = page.Path, ["revision"] = page.Revision, ["versionId"] = version.Id });
        foreach (var page in unpublished)
            await EmitAsync(SiteConstants.PageUnpublishedEvent, site, new JsonObject { ["pageId"] = page.PageId, ["title"] = page.Title, ["path"] = page.Path, ["versionId"] = version.Id });
        return VersionJson(version, version.Id);
    }

    private static JsonObject VersionJson(VersionRecord v, string? activeId)
    {
        var json = new JsonObject
        {
            ["id"] = v.Id, ["siteId"] = v.SiteId, ["number"] = v.Number, ["createdAt"] = v.CreatedAt, ["createdBy"] = v.CreatedBy, ["engineVersion"] = v.EngineVersion,
            ["fileCount"] = v.FileCount, ["note"] = v.Note, ["warnings"] = Arr(v.Warnings), ["active"] = v.Id == activeId,
            ["routes"] = Arr(v.Routes.Select(r => (JsonNode?)new JsonObject { ["pageId"] = r.PageId, ["path"] = r.Path })),
        };
        // a version of before the field has no value: the key is left out
        if (v.SiteRevision is { } revision) json["siteRevision"] = revision;
        if (v.ThemeId != null) { json["themeId"] = v.ThemeId; json["themeVersion"] = v.ThemeVersion ?? ""; }
        return json;
    }

    public async Task<JsonObject> ListVersionsAsync(string siteId, IReadOnlyDictionary<string, string?>? query)
    {
        var site = await RequireSiteAsync(siteId);
        var (_, size, skip) = SiteValidation.PageParams(query);
        var result = await Store.ListVersionsAsync(siteId, skip, size);
        return new JsonObject { ["items"] = Arr(result.Items.Select(x => (JsonNode?)VersionJson(x, site.ActiveVersionId))), ["total"] = result.Total };
    }

    private async Task<(VersionRecord Version, SiteRecord Site)> RequireVersionAsync(string id)
    {
        var version = ValidId(id) ? await Store.GetVersionAsync(id) : null;
        if (version == null) throw new SiteException("version not found", 404);
        return (version, await RequireSiteAsync(version.SiteId));
    }

    public async Task<JsonObject> GetVersionAsync(string id)
    {
        var (version, site) = await RequireVersionAsync(id);
        return VersionJson(version, site.ActiveVersionId);
    }

    public async Task<JsonObject> ActivateVersionAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Publish);
        var first = await RequireVersionAsync(id);
        // serialised with publish (and other activations) of the same site; the version is read again inside the lock, so a publish that pruned it is a 404, not a dangling active version
        var (version, site) = await LockedAsync($"publish:{first.Site.Id}", async () =>
        {
            var current = await RequireVersionAsync(id);
            // A version that carries scripts the site does not have now (removed on purpose, maybe because they were compromised) comes back only with site:scripts
            var extra = ScriptsOnlyIn(current.Version, current.Site);
            if (extra.Count > 0 && !caller.Can(SitePermissions.Scripts))
                throw new SiteException($"this version runs scripts the site no longer has ({string.Join(", ", extra.Select(x => $"{SiteValidation.AsString(x["name"])} ({SiteValidation.AsString(x["change"])})"))}); activating it needs {SitePermissions.Scripts}", 403, null, "scripts_differ",
                    new Dictionary<string, JsonNode?> { ["scripts"] = Arr(extra) });
            await Store.SetActiveVersionAsync(current.Site.Id, current.Version.Id, Iso());
            return current;
        });
        await AuditAsync("site.version.activate", caller, $"version:{id}", $"Version {version.Number} of \"{site.Name}\" activated", new() { ["siteId"] = site.Id, ["versionId"] = id, ["number"] = version.Number });
        return VersionJson(version, version.Id);
    }

    public async Task DeleteVersionAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Admin);
        var (version, site) = await RequireVersionAsync(id);
        if (site.ActiveVersionId == id) throw new SiteException("the active version cannot be deleted; activate another one first", 409, null, "active_version");
        await Store.DeleteVersionAsync(id);
        await AuditAsync("site.version.delete", caller, $"version:{id}", $"Version {version.Number} of \"{site.Name}\" deleted", new() { ["siteId"] = site.Id, ["versionId"] = id });
    }

    private static readonly Regex MediaInFile = new(@"/api/qd/site/public/media/([0-9A-Z]{26})/([A-Za-z0-9._-]+)", RegexOptions.Compiled);

    /// <summary>The version as a zip (pages as <c>&lt;path&gt;/index.html</c>) with the uploads its files use at <c>api/qd/site/public/media/&lt;id&gt;/&lt;fileName&gt;</c>.</summary>
    public async Task<SiteExport> ExportVersionAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Admin);
        var (version, site) = await RequireVersionAsync(id);
        var files = await Store.ListVersionFilesAsync(id);
        var entries = new List<SiteZipEntry>();
        var used = new List<string>();
        foreach (var f in files)
        {
            var type = SiteValidation.JsTrim(f.ContentType.Split(';')[0]);
            var name = f.Path == "/" ? "index.html" : f.Path == "/404" ? "404.html" : type == "text/html" ? $"{f.Path[1..]}/index.html" : f.Path[1..];
            entries.Add(new SiteZipEntry(name, f.Encoding == "base64" ? Convert.FromBase64String(f.Content) : System.Text.Encoding.UTF8.GetBytes(f.Content)));
            if (f.Encoding != "base64")
            foreach (Match m in MediaInFile.Matches(f.Content))
                if (!used.Contains(m.Groups[1].Value)) used.Add(m.Groups[1].Value);
        }
        foreach (var mediaId in used)
        {
            var media = await Store.GetMediaAsync(mediaId);
            var bytes = media != null && media.SiteId == site.Id ? await MediaBytesAsync(media) : null;
            if (media != null && bytes != null) entries.Add(new SiteZipEntry($"{SiteConstants.PublicPrefix[1..]}/media/{media.Id}/{UrlName(media)}", bytes));
        }
        var slug = SiteSlug.Slugify(site.Name);
        return new SiteExport($"{(slug == "" ? "site" : slug)}-v{version.Number.ToString(CultureInfo.InvariantCulture)}.zip", SiteZip.Zip(entries, DateTimeOffset.Parse(version.CreatedAt, CultureInfo.InvariantCulture)));
    }
}
