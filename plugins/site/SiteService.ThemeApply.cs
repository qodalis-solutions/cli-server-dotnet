using System.Text;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// Putting a theme on a site (the Node plugin's <c>applyTheme</c>, <c>addFromTheme</c>, <c>startFromTheme</c> and <c>suggestMenus</c>; the rules are in "Themes rules" of its <c>CHOICES.md</c>). Every change that writes several things
/// is all or nothing (<see cref="StagedAsync{T}"/>): what it made is taken back and nothing is audited when it fails. This server does not render, so a preview answers 409 <c>render_on_client</c>.
/// </summary>
public sealed partial class SiteService
{
    private const string RenderOnClientMessage = "this server does not render sites: the previews and the build are made where the engine runs (the Console, or a host that has the engine)";

    // ---------------------------------------------------------------- manifests, catalogue, locks

    /// <summary>The manifest of the built-in look: the engine's default tokens and its eight presets as colour schemes (the engine's <c>baseTheme</c>).</summary>
    private static JsonObject BaseManifest()
    {
        var schemes = new JsonArray();
        foreach (var preset in SiteTheme.Presets)
            schemes.Add(new JsonObject { ["id"] = preset["id"]?.DeepClone(), ["name"] = preset["name"]?.DeepClone(), ["tokens"] = preset["theme"]?.DeepClone() });
        return new JsonObject
        {
            ["api"] = 1, ["id"] = BaseThemeId, ["name"] = "Base", ["version"] = SiteCatalog.EngineVersion(), ["author"] = "Qodalis Solutions",
            ["description"] = "The built-in look of the site builder: clean and neutral, with eight colour schemes.", ["engine"] = ">=3.1.0",
            ["tokens"] = SiteTheme.DefaultTheme(), ["schemes"] = schemes,
        };
    }

    /// <summary>The manifest of an installed theme, or <c>base</c>'s (the built-in look); null when the id is not installed.</summary>
    internal async Task<JsonObject?> ManifestOfAsync(string id)
    {
        if (id == BaseThemeId) return BaseManifest();
        await StartBundledThemesAsync();
        return ThemeIdPattern.IsMatch(id) ? (await Store.GetThemeAsync(id))?.Manifest : null;
    }

    /// <summary>Runs <paramref name="fn"/> holding the lock of a theme id (nothing for the built-in look): the lock a removal takes.</summary>
    private async Task<T> WithThemeLockAsync<T>(string? themeId, Func<Task<T>> fn)
    {
        // The start installs the bundled themes, each under its own theme lock: waiting for it while holding one (every read of a theme waits for it) would deadlock, so it is waited for first
        await StartBundledThemesAsync();
        return themeId is { Length: > 0 and <= 40 } && themeId != BaseThemeId ? await LockedAsync($"theme:{themeId}", fn) : await fn();
    }

    /// <summary>The catalogue a site on this theme is validated with: the engine's blocks, the own blocks of the theme and those of the block packs that are on (the engine's <c>catalogFor</c>). 409 <c>theme_missing</c> when the theme is not installed. A null theme or <c>base</c> is the built-in look.</summary>
    internal async Task<SiteCatalog> CatalogOfThemeAsync(string? themeId)
    {
        string? id = null;
        JsonArray blocks = [];
        if (themeId != null && themeId != BaseThemeId)
        {
            var manifest = await ManifestOfAsync(themeId) ?? throw new SiteException($"the theme \"{themeId}\" is not installed", 409, "themeId", "theme_missing");
            id = themeId;
            blocks = manifest["blocks"] as JsonArray ?? [];
        }
        return SiteThemeBlocks.CatalogFor(id, blocks, Blocks.CatalogPacks().Select(p => (p.Id, p.Blocks)));
    }

    internal Task<SiteCatalog> CatalogOfAsync(SiteRecord site) => CatalogOfThemeAsync(site.ThemeId);

    private static SiteCaller Everyone(SiteCaller caller) => new()
    {
        Name = caller.Name, UserId = caller.UserId, SignedIn = caller.SignedIn, Ip = caller.Ip, Explorer = caller.Explorer, Can = _ => true,
    };

    // ---------------------------------------------------------------- the menus a theme's chrome shows

    /// <summary>The menu ids of a body that names <c>headerMenuId</c> / <c>footerMenuId</c>: each must be a menu of this site (400 <c>unknown_menu</c>).</summary>
    private async Task<(string? Header, string? Footer)> ReadMenuChoiceAsync(SiteRecord site, JsonObject body)
    {
        string? header = null, footer = null;
        foreach (var (key, field) in new[] { ("header", "headerMenuId"), ("footer", "footerMenuId") })
        {
            var value = body[field];
            if (value == null || SiteValidation.AsString(value) == "") continue;
            if (SiteValidation.AsString(value) is not { } id || (await Store.GetMenuAsync(id))?.SiteId != site.Id)
                throw new SiteException($"{field} must be a menu of this site", 400, field, "unknown_menu");
            if (key == "header") header = id; else footer = id;
        }
        return (header, footer);
    }

    /// <summary>
    /// The menus a theme's header and footer menu blocks are bound to: for the header the menu asked for, else the menu the site's current header uses, else the site's setting, else its first menu;
    /// for the footer the one asked for, else the menu of the current footer, else the setting, else the header's. Null only for a site with no menu at all.
    /// </summary>
    public async Task<(string? HeaderMenuId, string? FooterMenuId)> SuggestMenusAsync(SiteRecord site, (string? Header, string? Footer) asked = default)
    {
        var menus = await Store.ListMenusAsync(site.Id);
        var ids = menus.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        async Task<string?> UsedBy(string? partId)
        {
            var part = partId != null ? await Store.GetPartAsync(partId) : null;
            string? found = null;
            if (part != null)
                SiteThemeApply.Walk(part.Document["blocks"] as JsonArray, b =>
                {
                    var menu = SiteValidation.AsString(b["type"]) == "menu" ? SiteValidation.AsString((b["settings"] as JsonObject)?["menu"]) : null;
                    if (found == null && menu != null && ids.Contains(menu)) found = menu;
                    return b;
                });
            return found;
        }
        var header = asked.Header ?? await UsedBy(site.Header) ?? (site.HeaderMenuId != null && ids.Contains(site.HeaderMenuId) ? site.HeaderMenuId : null) ?? menus.FirstOrDefault()?.Id;
        var footer = asked.Footer ?? await UsedBy(site.Footer) ?? (site.FooterMenuId != null && ids.Contains(site.FooterMenuId) ? site.FooterMenuId : null) ?? header;
        return (header, footer);
    }

    private static JsonObject SuggestedJson((string? HeaderMenuId, string? FooterMenuId) menus) => new() { ["headerMenuId"] = menus.HeaderMenuId, ["footerMenuId"] = menus.FooterMenuId };

    /// <summary><c>GET /sites/{id}/theme/suggest</c> (<c>site:read</c>): the menus a theme's header and footer menu blocks would show on this site.</summary>
    public async Task<JsonObject> SuggestThemeMenusAsync(string siteId) =>
        new() { ["suggested"] = SuggestedJson(await SuggestMenusAsync(await RequireSiteAsync(siteId))) };

    /// <summary>The first path segments a page at the root of this site cannot take: the fixed ones, the server's own (Console, other plugins' mounts and public prefixes) and, for a site at <c>/</c>, the prefixes of the other sites.</summary>
    internal async Task<HashSet<string>> ReservedRootsAsync(SiteRecord site)
    {
        var output = new HashSet<string>(SiteConstants.ReservedRootSlugs.Concat(ServerSegments()), StringComparer.Ordinal);
        if (site.PathPrefix == "")
            foreach (var other in await Store.ListSitesAsync())
                if (other.Id != site.Id && other.PathPrefix != "") output.Add(other.PathPrefix.Split('/')[1].ToLowerInvariant());
        return output;
    }

    /// <summary>Palette colour ids that a page, a published revision or a part of the site still uses.</summary>
    private async Task<HashSet<string>> UsedPaletteAsync(SiteRecord site)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var catalog = await CatalogOfAsync(site);
        foreach (var d in await DocumentsOfAsync(site.Id))
            foreach (var doc in d.Documents)
                foreach (var id in SiteBundles.CollectRefs(doc, catalog).Palettes) used.Add(id);
        return used;
    }

    /// <summary>A free name for a part a theme adds: <c>&lt;Theme&gt;: &lt;Part&gt;</c>, numbered when taken.</summary>
    private static string FreePartName(IReadOnlyList<PartRecord> all, string kind, string baseName)
    {
        static string Clip(string text, int reserved) => string.Concat(text.Normalize(NormalizationForm.FormC).EnumerateRunes().Take(100 - reserved).Select(r => r.ToString()));
        for (var i = 1; i < 50; i++)
        {
            var name = i == 1 ? Clip(baseName, 0) : $"{Clip(baseName, i.ToString().Length + 3)} ({i})";
            if (!all.Any(p => p.Kind == kind && NameKey(p.Name) == NameKey(name))) return name;
        }
        throw new SiteException("too many parts with this name", 409, "name", "name_taken");
    }

    private static string ThemeString(JsonObject o, string key) => SiteValidation.AsString(o[key]) ?? "";

    // ---------------------------------------------------------------- the chrome of a theme

    private sealed record AddedPart(string Id, string Kind, string Name);

    private sealed record ChromeResult(string? Header, string? Footer, List<AddedPart> Added, List<ThemeWarning> Warnings);

    /// <summary>
    /// The default header and footer of a theme as new parts of a site (the old parts stay in the library). They take the site's own header and footer menus, never the demo ones: a menu block whose menu the site
    /// has not got is left out, with a warning. A theme without a default header or footer (and <c>base</c>) leaves the built-in one.
    /// </summary>
    private async Task<ChromeResult> AddThemeChromeAsync(SiteRecord site, string themeId, JsonObject manifest, SiteCaller caller, (string? Header, string? Footer) asked = default)
    {
        var warnings = new List<ThemeWarning>();
        var added = new List<AddedPart>();
        var defaults = manifest["defaults"] as JsonObject;
        var pageLinks = new Dictionary<string, string>(StringComparer.Ordinal);
        // A link to a page of the theme goes to the page of the site that has the same address (the home page for `/`); any other link becomes `#`
        if (themeId != BaseThemeId && (SiteValidation.AsString(defaults?["header"]) != null || SiteValidation.AsString(defaults?["footer"]) != null))
        {
            var sitePages = await Store.ListPagesAsync(site.Id);
            foreach (var id in (manifest["pages"] as JsonArray)?.Select(SiteValidation.AsString).OfType<string>() ?? [])
            {
                var slug = SiteValidation.AsString(((await ReadThemeJsonAsync(themeId, "pages", id)) as JsonObject)?["slug"]);
                var found = slug == null ? null : slug == "/" ? site.HomePageId : sitePages.FirstOrDefault(p => p.ParentId == "" && p.Slug == (slug.StartsWith('/') ? slug[1..] : slug))?.Id;
                if (found != null) pageLinks[id] = found;
            }
        }
        var prepared = new List<PartRecord>();
        var catalog = await CatalogOfThemeAsync(themeId);
        // Both parts are read and checked before either is written, so a footer that fails leaves no header behind
        async Task<PartRecord?> Make(string kind, string? name)
        {
            if (name == null || themeId == BaseThemeId) return null;
            var json = await ReadThemeJsonAsync(themeId, "parts", name) as JsonObject;
            if (json?["document"] is not JsonObject document || SiteValidation.AsString(json["kind"]) != kind)
            {
                warnings.Add(ThemeWarning.Of("part_missing", $"the theme has no {kind} \"{name}\"", ("kind", kind), ("name", name)));
                return null;
            }
            var bound = await SuggestMenusAsync(site, asked);
            var mapped = SiteThemeApply.MapMenus(SiteThemeApply.RemapDocument(document, new Dictionary<string, string>(), pageLinks), bound.HeaderMenuId, bound.FooterMenuId);
            if (mapped.Dropped > 0)
                warnings.Add(ThemeWarning.Of("menu_missing", $"the {kind} of the theme has {mapped.Dropped} menu block(s) that were left out because the site has no menu", ("kind", kind), ("count", mapped.Dropped)));
            var all = (await Store.ListPartsAsync(site.Id)).Concat(prepared).ToList();
            if (all.Count >= SiteLimits.MaxParts) throw new SiteException($"a site has at most {SiteLimits.MaxParts} parts", 409, null, "too_many_parts");
            var now = Iso();
            var part = new PartRecord
            {
                Id = NewId(), SiteId = site.Id, Kind = kind, Name = FreePartName(all, kind, $"{ThemeString(manifest, "name")}: {SiteValidation.AsString(json["name"]) ?? name}"),
                Document = await CheckPartDocumentAsync(site.Id, kind, mapped.Document, catalog), Revision = 1, CreatedAt = now, UpdatedAt = now, CreatedBy = ActorName(caller), UpdatedBy = ActorName(caller),
            };
            prepared.Add(part);
            return part;
        }
        var header = await Make("header", SiteValidation.AsString(defaults?["header"]));
        var footer = await Make("footer", SiteValidation.AsString(defaults?["footer"]));
        foreach (var part in prepared)
        {
            await WritePartAsync(part, true);
            await AuditAsync("site.part.create", caller, $"part:{part.Id}", $"Part \"{part.Name}\" ({part.Kind}) created from theme {themeId}", new() { ["siteId"] = site.Id, ["partId"] = part.Id, ["kind"] = part.Kind, ["themeId"] = themeId });
            added.Add(new AddedPart(part.Id, part.Kind, part.Name));
        }
        return new ChromeResult(header?.Id, footer?.Id, added, warnings);
    }

    // ---------------------------------------------------------------- apply

    private static JsonObject UndoJson(SiteRecord site) => new()
    {
        ["themeId"] = site.ThemeId ?? BaseThemeId, ["themeVersion"] = site.ThemeVersion, ["scheme"] = site.ThemeScheme, ["tokens"] = site.Theme.DeepClone(), ["header"] = site.Header, ["footer"] = site.Footer,
    };

    private sealed record ApplyOutcome(SiteRecord Before, SiteRecord Next, JsonObject Undo, List<ThemeWarning> Warnings, List<AddedPart> Added, bool TokensChanged, bool ChromeChanged, bool Restored);

    /// <summary>
    /// <c>POST /sites/{id}/theme</c>: puts a theme on a site. <c>{ themeId, scheme?, tokens: theme|keep, chrome: theme|keep, headerMenuId?, footerMenuId?, revision? }</c> (<c>tokens</c> and <c>chrome</c> default to <c>theme</c>), or
    /// <c>{ restore: &lt;the undo of an earlier answer&gt;, revision? }</c>. Needs <c>site:design</c> (403 first). Nothing is published; the site shows unpublished changes. The answer has the site, what changed, the warnings, and
    /// <c>undo</c>, which the same route takes back as <c>restore</c>.
    /// </summary>
    public async Task<JsonObject> ApplyThemeAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Design);
        var body = Body(bodyNode);
        await RequireSiteAsync(siteId);
        // All or nothing: the parts it adds, the site and their audit entries go together (a failure takes the parts back and audits nothing).
        // The theme is held while the site takes it, so that removing it cannot slip in between (lock order: the site, then the theme)
        // A body with a restore is a restore (themeId is ignored): the theme it puts back is the one to hold
        // A body with a restore is a restore (its themeId is ignored): the theme it puts back is the one to hold
        var target = body.ContainsKey("restore") ? (body["restore"] is JsonObject r0 ? SiteValidation.AsString(r0["themeId"]) : null) : SiteValidation.AsString(body["themeId"]);
        var outcome = await StagedAsync(() => LockSiteAsync(siteId, () => WithThemeLockAsync(target, () => ApplyUnlockedAsync(siteId, body, caller))));
        var next = outcome.Next;
        await ThemeAppliedAsync(next, outcome.Restored ? "restore" : "apply", caller);
        return new JsonObject
        {
            ["site"] = await SiteJsonAsync(next),
            ["changes"] = new JsonObject
            {
                ["theme"] = outcome.Before.ThemeId != next.ThemeId || outcome.Before.ThemeVersion != next.ThemeVersion || outcome.Before.ThemeScheme != next.ThemeScheme,
                ["tokens"] = outcome.TokensChanged, ["chrome"] = outcome.ChromeChanged,
            },
            ["addedParts"] = new JsonArray(outcome.Added.Select(a => (JsonNode?)new JsonObject { ["id"] = a.Id, ["kind"] = a.Kind, ["name"] = a.Name }).ToArray()),
            ["warnings"] = ThemeWarning.ToJson(outcome.Warnings),
            ["unpublished"] = true,
            ["undo"] = outcome.Undo,
        };
    }

    private async Task<ApplyOutcome> ApplyUnlockedAsync(string siteId, JsonObject body, SiteCaller caller)
    {
        var site = await RequireSiteAsync(siteId);
        var expected = body.ContainsKey("revision") ? SiteValidation.Integer(body, "revision", 1, 2_000_000_000) : null;
        if (expected != null && expected != site.Revision) throw new SiteException("the site was changed by someone else", 409, "revision", "conflict");
        var undo = UndoJson(site);
        var warnings = new List<ThemeWarning>();
        var added = new List<AddedPart>();
        bool tokensChanged = false, chromeChanged = false, restored = false;
        var next = site;
        if (body.ContainsKey("restore"))
        {
            restored = true;
            if (body["restore"] is not JsonObject r || SiteValidation.AsString(r["themeId"]) is not { } restoreId)
                throw new SiteException("restore must be the undo of an earlier answer", 400, "restore", "invalid_restore");
            var record = restoreId == BaseThemeId ? null : (ThemeIdPattern.IsMatch(restoreId) ? await Store.GetThemeAsync(restoreId) : null);
            if (restoreId != BaseThemeId && record == null) throw new SiteException($"the theme \"{restoreId}\" is not installed any more", 409, "restore", "theme_missing");
            var tokens = await ReadThemeAsync(new JsonObject { ["theme"] = r["tokens"]?.DeepClone() }, site.Id)
                ?? throw new SiteException("restore needs the tokens of the earlier look", 400, "restore", "invalid_restore");
            // The undo is held by the client: every value is checked as a request would be
            string? wanted = null;
            if (r["scheme"] != null && SiteValidation.AsString(r["scheme"]) != "")
            {
                wanted = SiteValidation.AsString(r["scheme"]);
                var shown = wanted ?? r["scheme"]!.ToJsonString();
                var manifest = await ManifestOfAsync(restoreId);
                if (wanted == null || wanted.Length > 40 || !((manifest?["schemes"] as JsonArray)?.OfType<JsonObject>().Any(x => SiteValidation.AsString(x["id"]) == wanted) ?? false))
                    throw new SiteException($"the theme \"{restoreId}\" has no colour scheme \"{(shown.Length > 40 ? shown[..40] : shown)}\"", 400, "restore", "invalid_restore");
            }
            var header = site.Header;
            var footer = site.Footer;
            foreach (var key in new[] { "header", "footer" })
            {
                var given = r[key];
                if (given != null && SiteValidation.AsString(given) != "" && (SiteValidation.AsString(given) is not { } text || text.Length > 40))
                    throw new SiteException($"restore.{key} must be a part id or null", 400, "restore", "invalid_restore");
                var id = SiteValidation.AsString(given) is { Length: > 0 } t ? t : null;
                var part = id != null ? await Store.GetPartAsync(id) : null;
                if (id != null && part == null) warnings.Add(ThemeWarning.Of("part_missing", $"the earlier {key} no longer exists; the built-in one is used", ("kind", key)));
                // a part of another site, or of the wrong kind, would stop the site from publishing
                if (part != null)
                {
                    var message = part.SiteId == site.Id
                        ? SiteParts.ValidateChrome(new JsonObject { [key] = part.Id }, await PartsMapAsync(site.Id), site: true).FirstOrDefault()?.Message
                        : "the part belongs to another site";
                    if (message != null) throw new SiteException($"restore.{key}: {message}", 400, "restore", "invalid_restore");
                }
                if (key == "header") header = part?.Id; else footer = part?.Id;
            }
            next = site with { ThemeId = restoreId == BaseThemeId ? null : restoreId, ThemeVersion = record?.Version, ThemeScheme = wanted, Theme = (JsonObject)tokens.DeepClone(), Header = header, Footer = footer };
            tokensChanged = SiteBundles.CanonicalJson(next.Theme) != SiteBundles.CanonicalJson(site.Theme);
            // as an edit of the theme: a palette colour that pages added after the apply still use is not dropped silently
            if (tokensChanged) await CheckPaletteRemovalAsync(site, next.Theme);
            chromeChanged = next.Header != site.Header || next.Footer != site.Footer;
        }
        else
        {
            var themeId = SiteValidation.Text(body, "themeId", 40, required: true)!;
            var manifest = await ManifestOfAsync(themeId) ?? throw new SiteException($"the theme \"{themeId}\" is not installed", 400, "themeId", "unknown_theme");
            string? scheme = null;
            if (body["scheme"] != null && SiteValidation.AsString(body["scheme"]) != "")
            {
                scheme = SiteValidation.AsString(body["scheme"]);
                if (scheme == null || !((manifest["schemes"] as JsonArray)?.OfType<JsonObject>().Any(x => SiteValidation.AsString(x["id"]) == scheme) ?? false))
                    throw new SiteException($"the theme \"{themeId}\" has no colour scheme \"{body["scheme"]!.ToJsonString().Trim('"')}\"", 400, "scheme", "unknown_scheme");
            }
            var tokensMode = SiteValidation.OneOf(body, "tokens", ["theme", "keep"]) ?? "theme";
            var chromeMode = SiteValidation.OneOf(body, "chrome", ["theme", "keep"]) ?? "theme";
            next = site with { ThemeId = themeId == BaseThemeId ? null : themeId, ThemeVersion = themeId == BaseThemeId ? null : ThemeString(manifest, "version"), ThemeScheme = scheme };
            if (tokensMode == "theme")
            {
                var used = await UsedPaletteAsync(site);
                var kept = SiteThemeApply.KeepSiteOwn(SiteThemeApply.TokensOf(manifest, scheme), site.Theme, used);
                var fonts = (await UsableMediaAsync(site.Id)).Values.Where(m => m.ContentType == "font/woff2").Select(m => m.Id).ToList();
                var errors = SiteTheme.Validate(kept.Tokens, fonts);
                if (errors.Count > 0)
                    throw new SiteException($"the tokens of the theme are not valid for this site: {errors[0].Message}", 409, "themeId", "invalid_theme", new Dictionary<string, JsonNode?> { ["errors"] = SiteTheme.ErrorsJson(errors) });
                if (kept.KeptColours.Count > 0)
                    warnings.Add(ThemeWarning.Of("palette_kept", $"the palette colour(s) {string.Join(", ", kept.KeptColours)} are still used by pages and were kept next to the theme's", ("colours", ThemeWarning.Strings(kept.KeptColours))));
                next = next with { Theme = kept.Tokens };
                tokensChanged = SiteBundles.CanonicalJson(next.Theme) != SiteBundles.CanonicalJson(site.Theme);
            }
            if (chromeMode == "theme")
            {
                var chrome = await AddThemeChromeAsync(site, themeId, manifest, caller, await ReadMenuChoiceAsync(site, body));
                next = next with { Header = chrome.Header, Footer = chrome.Footer };
                added = chrome.Added;
                warnings.AddRange(chrome.Warnings);
                chromeChanged = next.Header != site.Header || next.Footer != site.Footer;
            }
            // Own blocks of the old theme that this one does not have become placeholders; a block style it does not have falls back to the default look
            if (site.ThemeId != null && site.ThemeId != next.ThemeId)
            {
                var own = ((await ManifestOfAsync(site.ThemeId))?["blocks"] as JsonArray)?.OfType<JsonObject>().Select(b => SiteValidation.AsString(b["type"])).OfType<string>().ToList() ?? [];
                if (own.Count > 0)
                {
                    var count = 0;
                    foreach (var d in await DocumentsOfAsync(site.Id))
                        foreach (var doc in d.Documents)
                            count += doc.ToJsonString().Split("\"type\":\"").Count(t => own.Any(o => t.StartsWith(o + "\"", StringComparison.Ordinal)));
                    if (count > 0)
                        warnings.Add(ThemeWarning.Of("blocks_unavailable", $"{count} block(s) of the earlier theme \"{site.ThemeId}\" are not in \"{themeId}\"; they show a placeholder and are left out of the built pages", ("count", count), ("from", site.ThemeId), ("to", themeId)));
                }
            }
        }
        next = next with { Revision = site.Revision + 1, UpdatedAt = Iso() };
        try
        {
            await Store.SaveSiteAsync(next, false, site.Revision);
        }
        catch (SiteRevisionConflictException)
        {
            throw new SiteException("the site was changed by someone else", 409, "revision", "conflict");
        }
        return new ApplyOutcome(site, next, undo, warnings, added, tokensChanged, chromeChanged, restored);
    }

    /// <summary>Called after a theme was applied or restored (audit <c>site.theme.apply</c>) or a site was made from a theme (<c>create</c>: its own audit entry is <c>site.site.create</c>); raises <c>site:theme-applied</c>.</summary>
    private async Task ThemeAppliedAsync(SiteRecord site, string change, SiteCaller caller)
    {
        if (change != "create")
            await AuditAsync("site.theme.apply", caller, $"site:{site.Id}", $"Theme \"{site.ThemeId ?? BaseThemeId}\" {(change == "restore" ? "restored on" : "applied to")} \"{site.Name}\"",
                new() { ["siteId"] = site.Id, ["themeId"] = site.ThemeId ?? BaseThemeId, ["themeVersion"] = site.ThemeVersion, ["scheme"] = site.ThemeScheme });
        await EmitThemeAppliedAsync(site, change);
    }

    // ---------------------------------------------------------------- pictures and forms of a theme's pages

    /// <summary>The pictures of the package that the documents name, copied into the site's media folder <c>theme/&lt;id&gt;/</c> with the alt text of the package; a picture the media refuse is skipped (<c>media_skipped</c>).</summary>
    private async Task<(Dictionary<string, string> Media, List<ThemeWarning> Warnings)> ImportThemePicturesAsync(string siteId, string themeId, IEnumerable<JsonObject> docs, SiteCaller everyone)
    {
        var wanted = new List<(string Path, string? Alt)>();
        foreach (var doc in docs)
            foreach (var (path, alt) in SiteThemeApply.PackagePathsOf(doc))
                if (!wanted.Any(w => w.Path == path)) wanted.Add((path, alt));
        // `<field>Alt: ""` in the package marks the picture decorative: it stays so (a file name as alt text is worse than none for a screen reader); no alt at all falls back to the file name
        var media = new Dictionary<string, string>(StringComparer.Ordinal);
        var skipped = new List<string>();
        foreach (var (path, alt) in wanted)
        {
            var file = await Store.GetThemeFileAsync(themeId, path);
            var bytes = file == null ? null : Convert.FromBase64String(file.Content);
            if (bytes == null || SiteMediaType.Sniff(bytes) == null)
            {
                skipped.Add(path);
                continue;
            }
            var name = path[(path.LastIndexOf('/') + 1)..];
            try
            {
                var fields = new JsonObject { ["alt"] = alt ?? name };
                if (alt == "") fields["decorative"] = true;
                var stored = await UploadMediaAsync(siteId, new SiteUpload(bytes, name), fields, everyone, $"theme/{themeId}");
                media[path] = stored.Item["id"]!.GetValue<string>();
            }
            catch (SiteException ex) when (ex.Status < 500)
            {
                // a picture the site media refuses leaves its field empty; the rest is still made
                skipped.Add(path);
            }
        }
        var warnings = new List<ThemeWarning>();
        if (skipped.Count > 0)
            warnings.Add(ThemeWarning.Of("media_skipped",
                $"{skipped.Count} picture(s) of the theme are not a kind of file the site media takes and were left empty: {string.Join(", ", skipped.Take(5))}{(skipped.Count > 5 ? ", ..." : "")}",
                ("count", skipped.Count), ("files", ThemeWarning.Strings(skipped.Take(5)))));
        return (media, warnings);
    }

    /// <summary>A form block of a theme page names no form: the blocks use one form, the site's first when <paramref name="reuse"/> (adding to a site that has forms), else a new "Contact" (name, email, message).</summary>
    private async Task<(string? FormId, List<ThemeWarning> Warnings)> ThemeFormAsync(string siteId, IEnumerable<JsonObject> docs, SiteCaller everyone, bool reuse)
    {
        if (!docs.Any(SiteThemeApply.HasOpenForm)) return (null, []);
        if (reuse && (await Store.ListFormsAsync(siteId)).FirstOrDefault() is { } existing)
            return (existing.Id, [ThemeWarning.Of("form_reused", $"the form blocks of the theme use the form \"{existing.Name}\" of the site", ("form", existing.Name))]);
        var fields = new JsonArray
        {
            new JsonObject { ["name"] = "name", ["label"] = "Name", ["type"] = "text", ["required"] = true },
            new JsonObject { ["name"] = "email", ["label"] = "Email", ["type"] = "email", ["required"] = true },
            new JsonObject { ["name"] = "message", ["label"] = "Message", ["type"] = "textarea", ["required"] = true },
        };
        var form = await CreateFormAsync(siteId, new JsonObject { ["name"] = "Contact", ["fields"] = fields }, everyone);
        return (form["id"]!.GetValue<string>(), [ThemeWarning.Of("form_created", "the form blocks of the theme use a new form \"Contact\" (name, email, message)", ("form", "Contact"))]);
    }

    private sealed record ThemePageJson(string Id, JsonObject Json)
    {
        public JsonObject Document => (JsonObject)Json["document"]!;
        public string? Name => SiteValidation.AsString(Json["name"]);
        public string? Slug => SiteValidation.AsString(Json["slug"]);
        public string SeoTitle => SiteValidation.AsString((Json["seo"] as JsonObject)?["title"]) ?? "";
        public string SeoDescription => SiteValidation.AsString((Json["seo"] as JsonObject)?["description"]) ?? "";
    }

    private async Task<ThemePageJson> ReadThemePageAsync(string themeId, JsonObject manifest, string id, string field)
    {
        var listed = (manifest["pages"] as JsonArray)?.Any(p => SiteValidation.AsString(p) == id) ?? false;
        var json = listed ? await ReadThemeJsonAsync(themeId, "pages", id) as JsonObject : null;
        if (json?["document"] is not JsonObject) throw new SiteException($"the theme \"{themeId}\" has no page \"{id}\"", 400, field, "unknown_theme_page");
        return new ThemePageJson(id, json);
    }

    // ---------------------------------------------------------------- a new site from a theme

    private sealed record NewSiteTheme(string ThemeId, JsonObject Manifest, string? Scheme, List<ThemePageJson> Pages);

    /// <summary><c>themeId</c>, <c>scheme</c> and <c>pages</c> of a new site's request: the theme is installed and the pages are pages of it (400 otherwise); null without a <c>themeId</c>.</summary>
    private async Task<NewSiteTheme?> ReadNewSiteThemeAsync(JsonObject body)
    {
        if (body["themeId"] == null)
        {
            if (body.ContainsKey("pages") || body.ContainsKey("scheme")) throw new SiteException("pages and scheme need a themeId", 400, "themeId", "required");
            return null;
        }
        var themeId = SiteValidation.Text(body, "themeId", 40, required: true)!;
        var manifest = await ManifestOfAsync(themeId) ?? throw new SiteException($"the theme \"{themeId}\" is not installed", 400, "themeId", "unknown_theme");
        var scheme = SiteValidation.AsString(body["scheme"]) is { Length: > 0 } s ? s : null;
        if (body["scheme"] != null && SiteValidation.AsString(body["scheme"]) != "" && (SiteValidation.AsString(body["scheme"]) == null || !((manifest["schemes"] as JsonArray)?.OfType<JsonObject>().Any(x => SiteValidation.AsString(x["id"]) == scheme) ?? false)))
            throw new SiteException($"the theme \"{themeId}\" has no colour scheme \"{body["scheme"]!.ToJsonString().Trim('"')}\"", 400, "scheme", "unknown_scheme");
        var ids = ReadStringList(body, "pages", "pages must be a list of page ids of the theme");
        var pages = new List<ThemePageJson>();
        foreach (var id in ids) pages.Add(await ReadThemePageAsync(themeId, manifest, id, "pages"));
        return new NewSiteTheme(themeId, manifest, scheme, pages);
    }

    /// <summary>A list of distinct strings (absent or null: none), at most the pages a site may have.</summary>
    private static List<string> ReadStringList(JsonObject body, string field, string message)
    {
        var value = body[field];
        if (value == null) return [];
        if (value is not JsonArray list || list.Count > SiteLimits.MaxPagesPerSite || list.Any(x => SiteValidation.AsString(x) == null)) throw new SiteException(message, 400, field);
        var ids = list.Select(x => SiteValidation.AsString(x)!).ToList();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count) throw new SiteException(message, 400, field);
        return ids;
    }

    /// <summary>
    /// The pages and the header and footer of a theme on a site that was just made. The page <c>/</c> of the theme becomes the home page, the others top-level pages (drafts); links between them follow, and the pictures of
    /// the package are brought into the site's media folder <c>theme/&lt;id&gt;/</c> (a picture whose type media does not take is left empty, with the warning <c>media_skipped</c>). Header and footer are the theme's defaults, added as parts.
    /// </summary>
    private async Task<(SiteRecord Site, List<ThemeWarning> Warnings)> StartFromThemeAsync(SiteRecord site, NewSiteTheme from, SiteCaller caller)
    {
        var warnings = new List<ThemeWarning>();
        var now = Iso();
        var home = (await Store.ListPagesAsync(site.Id))[0];
        var catalog = await CatalogOfThemeAsync(from.ThemeId);
        var everyone = Everyone(caller);
        var docs = from.Pages.Select(p => p.Document).ToList();
        var (media, pictureWarnings) = await ImportThemePicturesAsync(site.Id, from.ThemeId, docs, everyone);
        warnings.AddRange(pictureWarnings);
        var form = await ThemeFormAsync(site.Id, docs, everyone, false);
        warnings.AddRange(form.Warnings);
        // The pages: `/` is the home page; the ids are made first so that links between them resolve
        var ids = from.Pages.ToDictionary(p => p.Id, p => p.Slug == "/" ? home.Id : NewId(), StringComparer.Ordinal);
        var position = 1;
        var roots = await ReservedRootsAsync(site);
        foreach (var p in from.Pages)
        {
            var id = ids[p.Id];
            var isHome = id == home.Id;
            var written = p.Slug ?? p.Id;
            var slug = isHome ? "" : written.StartsWith('/') ? written[1..] : written;
            if (!isHome)
            {
                CheckSlug(slug, "", "");
                if (roots.Contains(slug)) throw new SiteException($"\"{slug}\" is the first part of an address this server answers itself or another site uses", 400, "slug", "reserved_slug");
            }
            var document = await CheckDocumentAsync(site.Id, SiteThemeApply.RemapDocument(p.Document, media, ids, form.FormId), new SitePageContext("page", ""), null, catalog, ids.Values);
            var record = isHome
                ? home with { Title = p.Name ?? home.Title, Document = document, SeoTitle = p.SeoTitle, SeoDescription = p.SeoDescription, Revision = home.Revision + 1, UpdatedAt = now }
                : new PageRecord
                {
                    Id = id, SiteId = site.Id, ParentId = "", Slug = slug, Title = p.Name ?? slug, Position = position++, Layout = "default", Document = document, SeoTitle = p.SeoTitle, SeoDescription = p.SeoDescription,
                    Header = "default", Footer = "default", Kind = "page", Status = "draft", Revision = 1, CreatedAt = now, UpdatedAt = now, CreatedBy = ActorName(caller), UpdatedBy = ActorName(caller),
                };
            await WritePageAsync(record, !isHome, new RevisionRecord(id, record.Revision, record.Snapshot(), now, ActorName(caller)), isHome ? home.Revision : null);
        }
        var chrome = await AddThemeChromeAsync(site, from.ThemeId, from.Manifest, caller);
        warnings.AddRange(chrome.Warnings);
        var next = site with { Header = chrome.Header, Footer = chrome.Footer, Revision = site.Revision + 1, UpdatedAt = now };
        await Store.SaveSiteAsync(next, false, site.Revision);
        return (next, warnings);
    }

    // ---------------------------------------------------------------- adding pages and sections of a theme to a site

    /// <summary>
    /// <c>POST /sites/{id}/theme/add</c> <c>{ themeId?, pages?: [theme page id], sections?: [theme section id] }</c>: adds ready pages (top-level drafts, a free address from the page's own) and sections (shared parts named
    /// <c>&lt;Theme&gt;: &lt;Section&gt;</c>) of an installed theme to a site, as "From the theme" does in the Console. Pictures come into the media folder <c>theme/&lt;id&gt;/</c> with their alt text; links between the pages added,
    /// and to pages of the site with the same address, are kept, any other becomes <c>#</c>. Needs <c>site:edit</c>; nothing is published.
    /// </summary>
    public async Task<JsonObject> AddFromThemeAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var body = Body(bodyNode);
        var site = await RequireSiteAsync(siteId);
        var themeId = body["themeId"] == null ? site.ThemeId : SiteValidation.Text(body, "themeId", 40, required: true)!;
        if (themeId == null || themeId == BaseThemeId) throw new SiteException("the site is on the built-in look: name a themeId", 400, "themeId", "required");
        var manifest = await ManifestOfAsync(themeId) ?? throw new SiteException($"the theme \"{themeId}\" is not installed", 400, "themeId", "unknown_theme");
        var pageIds = ReadStringList(body, "pages", "pages must be a list of ids of the theme");
        var sectionIds = ReadStringList(body, "sections", "sections must be a list of ids of the theme");
        if (pageIds.Count == 0 && sectionIds.Count == 0) throw new SiteException("name at least one page or section of the theme", 400, "pages", "required");
        var pages = new List<ThemePageJson>();
        foreach (var id in pageIds) pages.Add(await ReadThemePageAsync(themeId, manifest, id, "pages"));
        var sections = new List<(string Id, JsonObject Json)>();
        foreach (var id in sectionIds)
        {
            var listed = (manifest["sections"] as JsonArray)?.Any(p => SiteValidation.AsString(p) == id) ?? false;
            var json = listed ? await ReadThemeJsonAsync(themeId, "sections", id) as JsonObject : null;
            if (json?["blocks"] is not JsonArray) throw new SiteException($"the theme \"{themeId}\" has no section \"{id}\"", 400, "sections", "unknown_theme_section");
            sections.Add((id, json));
        }
        var sectionDocs = sections.Select(s => new JsonObject { ["version"] = 1, ["blocks"] = s.Json["blocks"]!.DeepClone() }).ToList();
        // The site's lock is held for the whole (the pictures and the form are made through code that asks for it again, which a flow that holds it may): the transaction opens inside it, never before
        return await StagedAsync(() => LockSiteAsync(siteId, async () =>
        {
            var everyone = Everyone(caller);
            var existing = await Store.ListPagesAsync(siteId);
            if (existing.Count + pages.Count > SiteLimits.MaxPagesPerSite) throw new SiteException($"a site has at most {SiteLimits.MaxPagesPerSite} pages", 409, null, "too_many_pages");
            var catalog = await CatalogOfThemeAsync(themeId);
            var docs = pages.Select(p => p.Document).Concat(sectionDocs).ToList();
            var (media, warnings) = await ImportThemePicturesAsync(siteId, themeId, docs, everyone);
            var form = await ThemeFormAsync(siteId, docs, everyone, true);
            warnings.AddRange(form.Warnings);
            // links: the pages added, then the pages of the site that have the address of a page of the theme
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var id in (manifest["pages"] as JsonArray)?.Select(SiteValidation.AsString).OfType<string>() ?? [])
            {
                var slug = SiteValidation.AsString((await ReadThemeJsonAsync(themeId, "pages", id) as JsonObject)?["slug"]) ?? "";
                var found = slug == "/" ? site.HomePageId : existing.FirstOrDefault(p => p.ParentId == "" && p.Slug == (slug.StartsWith('/') ? slug[1..] : slug))?.Id;
                if (found != null) ids[id] = found;
            }
            var taken = existing.Where(p => p.ParentId == "").Select(p => p.Slug).ToHashSet(StringComparer.Ordinal);
            var roots = await ReservedRootsAsync(site);
            var newSlugs = new List<string>();
            foreach (var p in pages)
            {
                var wanted = (p.Slug ?? p.Id).StartsWith('/') ? (p.Slug ?? p.Id)[1..] : (p.Slug ?? p.Id);
                if (wanted == "") wanted = "home";
                var slug = SiteSlug.Unique(SiteSlug.Slugify(wanted), s => taken.Contains(s) || roots.Contains(s));
                taken.Add(slug);
                newSlugs.Add(slug);
                ids[p.Id] = NewId();
            }
            var position = existing.Where(p => p.ParentId == "").Aggregate(0, (m, p) => Math.Max(m, p.Position)) + 1;
            var made = new List<PageRecord>();
            for (var i = 0; i < pages.Count; i++)
            {
                var p = pages[i];
                var id = ids[p.Id];
                var slug = newSlugs[i];
                var document = await CheckDocumentAsync(siteId, SiteThemeApply.RemapDocument(p.Document, media, ids, form.FormId), new SitePageContext("page", ""), null, catalog, ids.Values);
                var now = Iso();
                var record = new PageRecord
                {
                    Id = id, SiteId = siteId, ParentId = "", Slug = slug, Title = p.Name ?? slug, Position = position++, Layout = "default", Document = document, SeoTitle = p.SeoTitle, SeoDescription = p.SeoDescription,
                    Header = "default", Footer = "default", Kind = "page", Status = "draft", Revision = 1, CreatedAt = now, UpdatedAt = now, CreatedBy = ActorName(caller), UpdatedBy = ActorName(caller),
                };
                await WritePageAsync(record, true, new RevisionRecord(id, 1, record.Snapshot(), now, ActorName(caller)));
                OnUndo(() => Store.DeletePageAsync(id));
                await AuditAsync("site.page.create", caller, $"page:{id}", $"Page \"{record.Title}\" added from the theme \"{themeId}\"", new() { ["siteId"] = siteId, ["pageId"] = id, ["themeId"] = themeId });
                made.Add(record);
            }
            var addedParts = new List<JsonNode?>();
            for (var i = 0; i < sections.Count; i++)
            {
                var s = sections[i];
                var all = await Store.ListPartsAsync(siteId);
                if (all.Count >= SiteLimits.MaxParts) throw new SiteException($"a site has at most {SiteLimits.MaxParts} parts", 409, null, "too_many_parts");
                var name = FreePartName(all, "shared", $"{ThemeString(manifest, "name")}: {SiteValidation.AsString(s.Json["name"]) ?? s.Id}");
                var document = await CheckPartDocumentAsync(siteId, "shared", SiteThemeApply.RemapDocument(sectionDocs[i], media, ids, form.FormId), catalog);
                var now = Iso();
                var part = new PartRecord { Id = NewId(), SiteId = siteId, Kind = "shared", Name = name, Document = document, Revision = 1, CreatedAt = now, UpdatedAt = now, CreatedBy = ActorName(caller), UpdatedBy = ActorName(caller) };
                await WritePartAsync(part, true);
                await AuditAsync("site.part.create", caller, $"part:{part.Id}", $"Part \"{name}\" (shared) added from the theme \"{themeId}\"", new() { ["siteId"] = siteId, ["partId"] = part.Id, ["kind"] = "shared", ["themeId"] = themeId });
                addedParts.Add(new JsonObject { ["id"] = part.Id, ["name"] = name });
            }
            return new JsonObject
            {
                ["pages"] = new JsonArray(made.Select(p => (JsonNode?)new JsonObject { ["id"] = p.Id, ["title"] = p.Title, ["slug"] = p.Slug }).ToArray()),
                ["parts"] = new JsonArray(addedParts.ToArray()),
                ["warnings"] = ThemeWarning.ToJson(warnings),
            };
        }));
    }

    // ---------------------------------------------------------------- previews (made where the engine runs)

    /// <summary><c>POST /sites/{id}/preview</c> (<c>site:read</c>): this server does not render, so after the site and the body are checked the answer is 409 <c>render_on_client</c>.</summary>
    public async Task<JsonObject> PreviewSiteAsync(string siteId, JsonNode? bodyNode)
    {
        await RequireSiteAsync(siteId);
        Body(bodyNode);
        throw new SiteException(RenderOnClientMessage, 409, null, "render_on_client");
    }

    /// <summary><c>POST /themes/{id}/preview</c> (<c>site:read</c>): 409 <c>render_on_client</c> once the theme is known (404 otherwise).</summary>
    public async Task<JsonObject> PreviewThemeAsync(string themeId, JsonNode? bodyNode)
    {
        await RequireThemeAsync(themeId);
        Body(bodyNode);
        throw new SiteException(RenderOnClientMessage, 409, null, "render_on_client");
    }
}
