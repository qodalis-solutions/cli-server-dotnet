using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

public sealed partial class SiteService
{
    /// <summary>Paths of every page of a site, from the slugs given by <paramref name="slugOf"/> (the current ones by default).</summary>
    private static Dictionary<string, string> PathsOf(IReadOnlyList<PageRecord> pages, Func<PageRecord, string>? slugOf = null)
    {
        slugOf ??= p => p.Slug;
        var byId = pages.ToDictionary(p => p.Id);
        var paths = new Dictionary<string, string>();
        string Resolve(PageRecord p, int depth)
        {
            if (paths.TryGetValue(p.Id, out var known)) return known;
            byId.TryGetValue(p.ParentId, out var parent);
            var path = p.ParentId == "" || parent == null || depth > SiteLimits.MaxDepth + 2
                ? SiteIds.JoinPath("/", slugOf(p))
                : SiteIds.JoinPath(Resolve(parent, depth + 1), slugOf(p));
            paths[p.Id] = path;
            return path;
        }
        foreach (var p in pages) Resolve(p, 0);
        return paths;
    }

    /// <summary>After a move or a rename no page of the site (the moved one and its descendants) may have a path over the limit (400 <c>path_too_long</c>).</summary>
    private static void CheckPathLengths(IReadOnlyList<PageRecord> pages, string field)
    {
        foreach (var path in PathsOf(pages).Values)
            if (path.Length > SiteLimits.MaxPathLength)
                throw new SiteException($"the page path {path[..40]}... would be longer than {SiteLimits.MaxPathLength} characters", 400, field, "path_too_long");
    }

    /// <summary>The pages in tree order (a parent, then its children by position).</summary>
    private static List<PageRecord> TreeOrder(IReadOnlyList<PageRecord> pages)
    {
        var children = new Dictionary<string, List<PageRecord>>();
        foreach (var p in pages)
        {
            if (!children.TryGetValue(p.ParentId, out var list)) children[p.ParentId] = list = [];
            list.Add(p);
        }
        foreach (var list in children.Values) list.Sort((a, b) => a.Position != b.Position ? a.Position.CompareTo(b.Position) : string.CompareOrdinal(a.Slug, b.Slug) < 0 ? -1 : 1);
        var result = new List<PageRecord>();
        void Walk(string parent)
        {
            if (!children.TryGetValue(parent, out var list)) return;
            foreach (var p in list)
            {
                result.Add(p);
                Walk(p.Id);
            }
        }
        Walk("");
        return result;
    }

    private static int DepthOf(Dictionary<string, PageRecord> pages, PageRecord page)
    {
        var depth = 1;
        for (var p = page; p.ParentId != "" && depth < 20; depth++)
        {
            if (!pages.TryGetValue(p.ParentId, out var parent)) break;
            p = parent;
        }
        return depth;
    }

    /// <summary>The address pattern of an item page named <paramref name="path"/> in the tree: its parent's path and <c>[key]</c> (<c>/blog/post</c> is <c>/blog/[key]</c>, <c>/post</c> is <c>/[key]</c>).</summary>
    public static string ItemAddress(string path) => $"{path[..path.LastIndexOf('/')]}/[key]";

    private static JsonObject Summary(PageRecord p, string path, int childCount) => new()
    {
        ["id"] = p.Id, ["siteId"] = p.SiteId, ["parentId"] = p.ParentId == "" ? null : p.ParentId, ["slug"] = p.Slug, ["path"] = p.Kind == "item" ? ItemAddress(path) : path, ["title"] = p.Title,
        ["position"] = p.Position, ["layout"] = p.Layout, ["kind"] = p.Kind, ["itemCollection"] = p.ItemCollection == "" ? null : p.ItemCollection, ["state"] = p.State(), ["publishedAt"] = p.PublishedAt,
        ["updatedAt"] = p.UpdatedAt, ["updatedBy"] = p.UpdatedBy, ["childCount"] = childCount,
    };

    private static JsonObject PageJson(PageRecord p, string path, int childCount)
    {
        var o = Summary(p, path, childCount);
        o["document"] = SiteDocuments.Normalize(p.Document, SiteCatalog.Load())!.DeepClone();
        o["header"] = p.Header;
        o["footer"] = p.Footer;
        o["seo"] = p.Snapshot().SeoJson();
        o["inSitemap"] = p.InSitemap;
        o["revision"] = p.Revision;
        o["publishedRevision"] = p.PublishedRevision;
        o["createdAt"] = p.CreatedAt;
        o["createdBy"] = p.CreatedBy;
        return o;
    }

    private async Task<JsonObject> PageViewAsync(PageRecord page)
    {
        var pages = await Store.ListPagesAsync(page.SiteId);
        var paths = PathsOf(pages);
        var fresh = pages.FirstOrDefault(p => p.Id == page.Id) ?? page;
        return PageJson(fresh, paths.TryGetValue(page.Id, out var path) ? path : SiteIds.JoinPath("/", page.Slug), pages.Count(p => p.ParentId == page.Id));
    }

    public async Task<JsonObject> ListPagesAsync(string siteId, IReadOnlyDictionary<string, string?>? query)
    {
        await RequireSiteAsync(siteId);
        var parent = SiteValidation.QueryString(query, "parent");
        var state = SiteValidation.QueryString(query, "state");
        if (state != null && state is not ("draft" or "published" or "changed")) throw new SiteException("state must be one of: draft, published, changed", 400, "state");
        var q = SiteValidation.QueryString(query, "q") is { } qText ? Qodalis.Server.Plugin.FileSystem.JsText.Lower(qText) : null;
        var (_, size, skip) = SiteValidation.PageParams(query);
        var pages = await Store.ListPagesAsync(siteId);
        var paths = PathsOf(pages);
        var counts = new Dictionary<string, int>();
        foreach (var p in pages) counts[p.ParentId] = counts.GetValueOrDefault(p.ParentId) + 1;
        var filtered = TreeOrder(pages).Where(p =>
            (parent == null || (parent == "root" ? p.ParentId == "" : p.ParentId == parent))
            && (state == null || p.State() == state)
            && (q == null || Qodalis.Server.Plugin.FileSystem.JsText.Lower(p.Title).Contains(q, StringComparison.Ordinal) || Qodalis.Server.Plugin.FileSystem.JsText.Lower(paths.GetValueOrDefault(p.Id, "")).Contains(q, StringComparison.Ordinal))).ToList();
        return new JsonObject
        {
            ["items"] = Arr(filtered.Skip(skip).Take(size).Select(p => (JsonNode?)Summary(p, paths.GetValueOrDefault(p.Id, "/"), counts.GetValueOrDefault(p.Id)))),
            ["total"] = filtered.Count,
        };
    }

    public async Task<JsonObject> GetPageAsync(string id) => await PageViewAsync((await RequirePageAsync(id)).Page);

    /// <summary>The slug is checked against the reserved names at the root, the pattern, and the path length.</summary>
    private static void CheckSlug(string slug, string parentId, string parentPath)
    {
        if (!SiteSlug.IsValid(slug)) throw new SiteException("slug must be 1 to 100 characters from a-z, 0-9 and hyphens", 400, "slug");
        if (parentId == "" && SiteConstants.ReservedRootSlugs.Contains(slug)) throw new SiteException($"\"{slug}\" is reserved at the root of a site", 400, "slug", "reserved_slug");
        if (SiteIds.JoinPath(parentPath, slug).Length > SiteLimits.MaxPathLength)
            throw new SiteException($"the page path is longer than {SiteLimits.MaxPathLength} characters", 400, "slug", "path_too_long");
    }

    /// <summary><c>kind</c> (<c>page</c> or <c>item</c>) and <c>itemCollection</c> (<c>&lt;source&gt;/&lt;collection&gt;</c>, only for an item page) of a request; absent: the current values.</summary>
    private static (string Kind, string ItemCollection) ReadPageKind(JsonObject body, (string Kind, string ItemCollection)? current = null)
    {
        var kind = SiteValidation.OneOf(body, "kind", ["page", "item"]) ?? current?.Kind ?? "page";
        var itemCollection = current?.ItemCollection ?? "";
        if (body.ContainsKey("itemCollection"))
        {
            var raw = body["itemCollection"];
            if (raw != null && SiteValidation.AsString(raw) == null) throw new SiteException("itemCollection must be a collection like content/articles or null", 400, "itemCollection");
            itemCollection = SiteValidation.AsString(raw) ?? "";
            if (itemCollection.Length > 100) throw new SiteException("itemCollection is at most 100 characters", 400, "itemCollection");
        }
        return (kind, kind == "item" ? itemCollection : "");
    }

    /// <summary>A parent has at most one item page (its children's keys are what its address <c>&lt;parent path&gt;/&lt;key&gt;</c> shows): 409 <c>item_page_exists</c>.</summary>
    private static void CheckOneItemPage(IReadOnlyList<PageRecord> pages, string parentId, string exceptId, string field)
    {
        if (pages.Any(p => p.Kind == "item" && p.ParentId == parentId && p.Id != exceptId)) throw new SiteException("this place already has an item page", 409, field, "item_page_exists");
    }

    /// <summary>The collections a site may use as the validator knows them (id to key field and public fields).</summary>
    public static Dictionary<string, SiteRefCollection> RefCollections(IEnumerable<OfferedCollection> allowed) =>
        allowed.ToDictionary(c => c.Id, c => new SiteRefCollection(string.IsNullOrEmpty(c.KeyField) ? null : c.KeyField, c.Fields.Select(f => new SiteRefField(f.Name, Qodalis.Server.Abstractions.Site.SiteFieldTypes.Name(f.Type))).ToList()), StringComparer.Ordinal);

    /// <summary>The item pages of a list of pages: page id to the collection.</summary>
    public static Dictionary<string, string> ItemPagesOf(IEnumerable<PageRecord> pages) =>
        pages.Where(p => p.Kind == "item" && p.ItemCollection != "").ToDictionary(p => p.Id, p => p.ItemCollection, StringComparer.Ordinal);

    /// <summary>What the validator needs to know of a site: its media, forms and pages, the collections it may use and its item pages (the engine's <c>refs</c>).</summary>
    public async Task<SiteRefs> DataRefsOfAsync(SiteRecord site, IReadOnlyList<PageRecord>? pages = null)
    {
        var media = (await UsableMediaAsync(site.Id)).Values;
        var forms = await Store.ListFormsAsync(site.Id);
        pages ??= await Store.ListPagesAsync(site.Id);
        var allowed = await Data.AllowedAsync(site);
        var menus = await Store.ListMenusAsync(site.Id);
        return new SiteRefs(media.Select(m => m.Id).ToList(), forms.Select(f => f.Id).ToList(), pages.Select(p => p.Id).ToList(), RefCollections(allowed.Values), ItemPagesOf(pages),
            menus.Select(m => m.Id).ToList(), await PartsMapAsync(site.Id), SiteTheme.PaletteIds(site.Theme), ActionIds: SiteActionRules.IdsOf(site.Actions).ToList());
    }

    private static Dictionary<string, JsonNode?> ErrorsExtra(IEnumerable<SiteValidationError> errors) => new() { ["errors"] = SiteTheme.ErrorsJson(errors) };

    /// <summary>Normalizes a document and checks it against the catalogue and the site's own references (400 <c>invalid_document</c> with <c>errors</c>).</summary>
    private async Task<JsonObject> CheckDocumentAsync(string siteId, JsonNode? value, SitePageContext? page = null, string? part = null, SiteCatalog? catalogOfTheme = null, IEnumerable<string>? extraPageIds = null)
    {
        if (value is not JsonObject)
            throw new SiteException("document must be an object", 400, "document", "invalid_document",
                ErrorsExtra([new SiteValidationError("", null, "invalid_document", "document must be an object")]));
        var site = await Store.GetSiteAsync(siteId);
        // The catalogue of the site's theme (its own blocks); the engine's own for the built-in look
        var catalog = catalogOfTheme ?? (site?.ThemeId != null ? await CatalogOfThemeAsync(site.ThemeId) : SiteCatalog.Load());
        var doc = SiteDocuments.Normalize(value, catalog)!;
        var refs = site == null ? new SiteRefs([], [], []) : await DataRefsOfAsync(site);
        if (extraPageIds != null) refs = refs with { PageIds = refs.PageIds.Concat(extraPageIds).ToList() };
        var errors = SiteDocuments.Validate(doc, catalog, refs, part != null ? SitePageContext.OfPart(part) : page);
        if (errors.Count > 0) throw new SiteException("the document is not valid", 400, "document", "invalid_document", ErrorsExtra(errors));
        return (JsonObject)doc;
    }

    private sealed record Seo(string Title, string Description, string? OgImageMediaId, string CanonicalUrl, bool Noindex);

    private async Task<Seo> ReadSeoAsync(string siteId, JsonObject body, Seo current)
    {
        if (!body.ContainsKey("seo")) return current;
        if (body["seo"] is not JsonObject s) throw new SiteException("seo must be an object", 400, "seo");
        var seo = current;
        var title = SiteValidation.Text(s, "title", 200);
        if (s.ContainsKey("title")) seo = seo with { Title = title ?? "" };
        var description = SiteValidation.Text(s, "description", 500);
        if (s.ContainsKey("description")) seo = seo with { Description = description ?? "" };
        var canonical = SiteValidation.Text(s, "canonicalUrl", 700);
        if (s.ContainsKey("canonicalUrl"))
        {
            if (!string.IsNullOrEmpty(canonical) && !SiteValidation.IsAbsoluteHttpUrl(canonical)) throw new SiteException("canonicalUrl must be an absolute http or https URL", 400, "seo.canonicalUrl");
            seo = seo with { CanonicalUrl = canonical ?? "" };
        }
        var noindex = SiteValidation.Boolean(s, "noindex");
        if (noindex != null) seo = seo with { Noindex = noindex.Value };
        if (s.ContainsKey("ogImageMediaId"))
        {
            var raw = s["ogImageMediaId"];
            if (raw != null && SiteValidation.AsString(raw) == null) throw new SiteException("seo.ogImageMediaId must be an id or null", 400, "seo.ogImageMediaId");
            var id = SiteValidation.AsString(raw);
            if (id == "") id = null;
            if (id != null)
            {
                if (!(await UsableMediaAsync(siteId)).TryGetValue(id, out var media) || !media.ContentType.StartsWith("image/", StringComparison.Ordinal))
                    throw new SiteException("seo.ogImageMediaId must be an image of this site", 400, "seo.ogImageMediaId", "unknown_media");
            }
            seo = seo with { OgImageMediaId = id };
        }
        return seo;
    }

    private static string? ReadLayout(JsonObject body) => SiteValidation.OneOf(body, "layout", SiteConstants.PageLayouts);

    /// <summary>
    /// Page writes that look at the item pages of a parent run one at a time per site in this process (read the pages, check, write), so two concurrent creates, moves, copies or
    /// kind changes cannot both pass <see cref="CheckOneItemPage"/>. The entry is dropped when nobody uses it (see <see cref="LockedAsync{T}"/>).
    /// </summary>
    private async Task<JsonObject> PageWriteAsync(string pageId, SiteCaller caller, Func<Task<JsonObject>> fn)
    {
        // the permission comes first: before any lookup, and outside the lock
        Require(caller, SitePermissions.Edit);
        var page = ValidId(pageId) ? await Store.GetPageAsync(pageId) : null;
        return page == null ? await fn() : await LockedAsync($"pages:{page.SiteId}", fn);
    }

    public async Task<JsonObject> CreatePageAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        // permission, the site (404), then the lock; the site is read again under it
        Require(caller, SitePermissions.Edit);
        await RequireSiteAsync(siteId);
        return await LockedAsync($"pages:{siteId}", () => CreatePageUnlockedAsync(siteId, bodyNode, caller));
    }

    private async Task<JsonObject> CreatePageUnlockedAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Edit);
        var site = await RequireSiteAsync(siteId);
        var title = SiteValidation.Text(body, "title", 200, required: true)!;
        var pages = await Store.ListPagesAsync(siteId);
        if (pages.Count >= SiteLimits.MaxPagesPerSite) throw new SiteException($"a site has at most {SiteLimits.MaxPagesPerSite} pages", 409, null, "too_many_pages");
        var byId = pages.ToDictionary(p => p.Id);
        var parentRaw = body["parentId"];
        if (parentRaw != null && SiteValidation.AsString(parentRaw) == null) throw new SiteException("parentId must be a page id or null", 400, "parentId");
        var parentId = SiteValidation.AsString(parentRaw) ?? "";
        PageRecord? parent = null;
        if (parentId != "") byId.TryGetValue(parentId, out parent);
        if (parentId != "" && parent == null) throw new SiteException("the parent page does not exist in this site", 400, "parentId", "unknown_page");
        if (parent != null && parent.Id == site.HomePageId) throw new SiteException("the home page cannot have child pages", 400, "parentId", "home_page");
        if (parent != null && DepthOf(byId, parent) + 1 > SiteLimits.MaxDepth) throw new SiteException($"pages are at most {SiteLimits.MaxDepth} levels deep", 400, "parentId", "too_deep");
        var paths = PathsOf(pages);
        var parentPath = parent != null ? paths[parent.Id] : "/";
        var siblings = pages.Where(p => p.ParentId == parentId).ToList();
        string slug;
        var slugNode = body["slug"];
        if (slugNode != null && SiteValidation.AsString(slugNode) != "")
        {
            slug = SiteValidation.Text(body, "slug", 100, required: true)!;
            CheckSlug(slug, parentId, parentPath);
            if (siblings.Any(p => p.Slug == slug)) throw new SiteException("another page in this place has this slug", 409, "slug", "slug_taken");
        }
        else
        {
            slug = SiteSlug.Unique(SiteSlug.Slugify(title), s => siblings.Any(p => p.Slug == s) || (parentId == "" && SiteConstants.ReservedRootSlugs.Contains(s)));
            CheckSlug(slug, parentId, parentPath);
        }
        var layout = ReadLayout(body) ?? "default";
        var (kind, itemCollection) = ReadPageKind(body);
        if (kind == "item") CheckOneItemPage(pages, parentId, "", "kind");
        if (parent?.Kind == "item") throw new SiteException("an item page has no child pages", 400, "parentId", "invalid_parent");
        var context = new SitePageContext(kind, itemCollection == "" ? null : itemCollection);
        JsonObject document;
        if (body.ContainsKey("document")) document = await CheckDocumentAsync(siteId, body["document"], context);
        else
        {
            var templateId = SiteValidation.Text(body, "template", 50) ?? "blank";
            var template = SiteTheme.Templates.FirstOrDefault(t => t.Id == (templateId == "" ? "blank" : templateId))
                ?? throw new SiteException($"template must be one of: {string.Join(", ", SiteTheme.Templates.Select(t => t.Id))}", 400, "template");
            document = await CheckDocumentAsync(siteId, template.Document.DeepClone(), context);
        }
        var seo = await ReadSeoAsync(siteId, body, new Seo("", "", null, "", false));
        var inSitemap = SiteValidation.Boolean(body, "inSitemap") ?? true;
        var chrome = await ReadPageChromeAsync(siteId, body, ("default", "default"));
        var now = Iso();
        var page = new PageRecord
        {
            Id = NewId(), SiteId = siteId, ParentId = parentId, Slug = slug, Title = title, Position = siblings.Aggregate(0, (m, p) => Math.Max(m, p.Position + 1)), Layout = layout,
            Document = document, SeoTitle = seo.Title, SeoDescription = seo.Description, SeoOgImageMediaId = seo.OgImageMediaId, SeoCanonicalUrl = seo.CanonicalUrl,
            SeoNoindex = seo.Noindex, InSitemap = inSitemap, Header = chrome.Header, Footer = chrome.Footer, Kind = kind, ItemCollection = itemCollection, Status = "draft", Revision = 1, CreatedAt = now, UpdatedAt = now,
            CreatedBy = ActorName(caller), UpdatedBy = ActorName(caller),
        };
        await WritePageAsync(page, true, new RevisionRecord(page.Id, 1, page.Snapshot(), now, ActorName(caller)));
        await AuditAsync("site.page.create", caller, $"page:{page.Id}", $"Page \"{title}\" created", new() { ["siteId"] = siteId, ["pageId"] = page.Id });
        EmitPageSaved(site, page, "create");
        return await PageViewAsync(page);
    }

    private async Task WritePageAsync(PageRecord page, bool create, RevisionRecord? revision, int? expectedRevision = null)
    {
        try
        {
            await Store.SavePageAsync(page, create, revision, SiteLimits.MaxRevisions, expectedRevision);
        }
        catch (SiteRevisionConflictException)
        {
            throw new SiteException("the page was changed by someone else; reload it", 409, "revision", "conflict");
        }
        catch (SiteStoreConflictException ex)
        {
            throw ex.What == "page slug"
                ? new SiteException("another page in this place has this slug", 409, "slug", "slug_taken")
                : new SiteException($"the page could not be saved: a {ex.What} exists already", 409, null, "conflict");
        }
    }

    public async Task<JsonObject> UpdatePageAsync(string id, JsonNode? bodyNode, SiteCaller caller) => await UpdatePageCoreAsync(id, bodyNode, caller, "update");

    private Task<JsonObject> UpdatePageCoreAsync(string id, JsonNode? bodyNode, SiteCaller caller, string action) => PageWriteAsync(id, caller, () => UpdatePageUnlockedAsync(id, bodyNode, caller, action));

    private async Task<JsonObject> UpdatePageUnlockedAsync(string id, JsonNode? bodyNode, SiteCaller caller, string action)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Edit);
        var (page, site) = await RequirePageAsync(id);
        var expected = SiteValidation.Integer(body, "revision", 1, 2_000_000_000) ?? throw new SiteException("revision is required", 400, "revision");
        if (expected != page.Revision) throw new SiteException("the page was changed by someone else; reload it", 409, "revision", "conflict");
        var next = page with { Document = (JsonObject)page.Document.DeepClone() };
        var title = SiteValidation.Text(body, "title", 200, required: body.ContainsKey("title"));
        if (!string.IsNullOrEmpty(title)) next = next with { Title = title };
        if (body["slug"] != null)
        {
            var slug = SiteValidation.Text(body, "slug", 100)!;
            if (page.Id == site.HomePageId)
            {
                if (slug != "") throw new SiteException("the slug of the home page cannot be changed", 400, "slug", "home_page");
            }
            else if (slug != page.Slug)
            {
                var pages = await Store.ListPagesAsync(site.Id);
                var paths = PathsOf(pages);
                var parentPath = page.ParentId != "" ? paths.GetValueOrDefault(page.ParentId, "/") : "/";
                CheckSlug(slug, page.ParentId, parentPath);
                if (pages.Any(p => p.Id != page.Id && p.ParentId == page.ParentId && p.Slug == slug)) throw new SiteException("another page in this place has this slug", 409, "slug", "slug_taken");
                CheckPathLengths(pages.Select(p => p.Id == page.Id ? p with { Slug = slug } : p).ToList(), "slug");
                next = next with { Slug = slug };
            }
        }
        var layout = ReadLayout(body);
        if (layout != null) next = next with { Layout = layout };
        var pageKind = ReadPageKind(body, (page.Kind, page.ItemCollection));
        var kindChanged = pageKind.Kind != page.Kind || pageKind.ItemCollection != page.ItemCollection;
        if (kindChanged && pageKind.Kind == "item")
        {
            if (page.Id == site.HomePageId) throw new SiteException("the home page cannot be an item page", 400, "kind", "home_page");
            var all = await Store.ListPagesAsync(site.Id);
            if (all.Any(p => p.ParentId == page.Id)) throw new SiteException("a page with child pages cannot be an item page", 409, "kind", "has_children");
            if (page.Kind != "item") CheckOneItemPage(all, page.ParentId, page.Id, "kind");
        }
        next = next with { Kind = pageKind.Kind, ItemCollection = pageKind.ItemCollection };
        // A changed kind or collection checks the (possibly unchanged) document again: data-text and data-image belong to item pages, tokens to their collection
        if (body.ContainsKey("document") || kindChanged)
            next = next with { Document = await CheckDocumentAsync(site.Id, body.ContainsKey("document") ? body["document"] : next.Document, new SitePageContext(pageKind.Kind, pageKind.ItemCollection == "" ? null : pageKind.ItemCollection)) };
        var seo = await ReadSeoAsync(site.Id, body, new Seo(page.SeoTitle, page.SeoDescription, page.SeoOgImageMediaId, page.SeoCanonicalUrl, page.SeoNoindex));
        next = next with { SeoTitle = seo.Title, SeoDescription = seo.Description, SeoOgImageMediaId = seo.OgImageMediaId, SeoCanonicalUrl = seo.CanonicalUrl, SeoNoindex = seo.Noindex };
        var inSitemap = SiteValidation.Boolean(body, "inSitemap");
        if (inSitemap != null) next = next with { InSitemap = inSitemap.Value };
        var chrome = await ReadPageChromeAsync(site.Id, body, (page.Header, page.Footer));
        next = next with { Header = chrome.Header, Footer = chrome.Footer };
        var now = Iso();
        next = next with { Revision = page.Revision + 1, UpdatedAt = now, UpdatedBy = ActorName(caller) };
        await WritePageAsync(next, false, new RevisionRecord(id, next.Revision, next.Snapshot(), now, ActorName(caller)), page.Revision);
        await AuditAsync($"site.page.{action}", caller, $"page:{id}", $"Page \"{next.Title}\" {(action == "restore" ? "restored" : "saved")} (revision {next.Revision})",
            new() { ["siteId"] = site.Id, ["pageId"] = id, ["revision"] = next.Revision });
        EmitPageSaved(site, next, action);
        return await PageViewAsync(next);
    }

    public async Task DeletePageAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var first = await RequirePageAsync(id);
        await LockSiteAsync(first.Site.Id, async () =>
        {
            var (page, site) = await RequirePageAsync(id);
            if (page.Id == site.HomePageId) throw new SiteException("the home page cannot be deleted", 409, null, "home_page");
            var pages = await Store.ListPagesAsync(site.Id);
            if (pages.Any(p => p.ParentId == id)) throw new SiteException("the page has child pages; move or delete them first", 409, null, "has_children");
            if (page.Status == "published") throw new SiteException("the page is published; unpublish it first", 409, null, "published");
            await Store.DeletePageAsync(id);
            await AuditAsync("site.page.delete", caller, $"page:{id}", $"Page \"{page.Title}\" deleted", new() { ["siteId"] = site.Id, ["pageId"] = id });
        });
    }

    public Task<JsonObject> MovePageAsync(string id, JsonNode? bodyNode, SiteCaller caller) => PageWriteAsync(id, caller, () => MovePageUnlockedAsync(id, bodyNode, caller));

    private async Task<JsonObject> MovePageUnlockedAsync(string id, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Edit);
        var (page, site) = await RequirePageAsync(id);
        if (page.Id == site.HomePageId) throw new SiteException("the home page cannot be moved", 400, null, "home_page");
        var parentRaw = body["parentId"];
        if (parentRaw != null && SiteValidation.AsString(parentRaw) == null) throw new SiteException("parentId must be a page id or null", 400, "parentId");
        var parentId = SiteValidation.AsString(parentRaw) ?? "";
        var position = SiteValidation.Integer(body, "position", 0, 100_000) ?? int.MaxValue;
        var pages = await Store.ListPagesAsync(site.Id);
        var byId = pages.ToDictionary(p => p.Id);
        PageRecord? parent = null;
        if (parentId != "") byId.TryGetValue(parentId, out parent);
        if (parentId != "" && parent == null) throw new SiteException("the parent page does not exist in this site", 400, "parentId", "unknown_page");
        if (parent != null && parent.Id == site.HomePageId) throw new SiteException("the home page cannot have child pages", 400, "parentId", "home_page");
        if (parent?.Kind == "item") throw new SiteException("an item page has no child pages", 400, "parentId", "invalid_parent");
        for (var p = parent; p != null; p = p.ParentId != "" ? byId.GetValueOrDefault(p.ParentId) : null)
            if (p.Id == page.Id) throw new SiteException("a page cannot be moved into itself or its own descendants", 400, "parentId", "invalid_parent");
        int Height(PageRecord p, int depth) => pages.Where(c => c.ParentId == p.Id).Aggregate(depth, (m, c) => Math.Max(m, Height(c, depth + 1)));
        if ((parent != null ? DepthOf(byId, parent) : 0) + Height(page, 1) > SiteLimits.MaxDepth) throw new SiteException($"pages are at most {SiteLimits.MaxDepth} levels deep", 400, "parentId", "too_deep");
        if (page.Kind == "item") CheckOneItemPage(pages, parentId, page.Id, "parentId");
        var paths = PathsOf(pages);
        var parentPath = parent != null ? paths[parent.Id] : "/";
        CheckSlug(page.Slug, parentId, parentPath);
        if (pages.Any(p => p.Id != page.Id && p.ParentId == parentId && p.Slug == page.Slug)) throw new SiteException("another page in the new place has this slug", 409, "slug", "slug_taken");
        CheckPathLengths(pages.Select(p => p.Id == page.Id ? p with { ParentId = parentId } : p).ToList(), "parentId");
        static List<PageRecord> Order(IEnumerable<PageRecord> list) => list.OrderBy(p => p.Position).ThenBy(p => p.Slug, StringComparer.Ordinal).ToList();
        var target = Order(pages.Where(p => p.ParentId == parentId && p.Id != page.Id));
        target.Insert(Math.Min(position, target.Count), page);
        var moves = target.Select((p, i) => new PageMove(p.Id, parentId, i, p.Id == page.Id && page.ParentId != parentId)).ToList();
        if (page.ParentId != parentId)
        {
            var i = 0;
            foreach (var p in Order(pages.Where(p => p.ParentId == page.ParentId && p.Id != page.Id))) moves.Add(new PageMove(p.Id, page.ParentId, i++, false));
        }
        try
        {
            await Store.MovePagesAsync(moves, Iso(), ActorName(caller));
        }
        catch (SiteStoreConflictException)
        {
            throw new SiteException("another page in the new place has this slug", 409, "slug", "slug_taken");
        }
        await AuditAsync("site.page.move", caller, $"page:{id}", $"Page \"{page.Title}\" moved",
            new() { ["siteId"] = site.Id, ["pageId"] = id, ["parentId"] = parentId == "" ? null : parentId, ["position"] = Math.Min(position, target.Count - 1) });
        return await PageViewAsync(page);
    }

    public Task<JsonObject> DuplicatePageAsync(string id, SiteCaller caller) => PageWriteAsync(id, caller, () => DuplicatePageUnlockedAsync(id, caller));

    private async Task<JsonObject> DuplicatePageUnlockedAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var (page, site) = await RequirePageAsync(id);
        if (page.Id == site.HomePageId) throw new SiteException("the home page cannot be duplicated", 400, null, "home_page");
        var pages = await Store.ListPagesAsync(site.Id);
        if (pages.Count >= SiteLimits.MaxPagesPerSite) throw new SiteException($"a site has at most {SiteLimits.MaxPagesPerSite} pages", 409, null, "too_many_pages");
        // Node does not check this (a copy of an item page is a second one under the same parent: suspected bug); here the copy is refused like a second item page anywhere else
        if (page.Kind == "item") CheckOneItemPage(pages, page.ParentId, "", "kind");
        var siblings = pages.Where(p => p.ParentId == page.ParentId).ToList();
        var slug = SiteSlug.Unique(page.Slug, s => siblings.Any(p => p.Slug == s));
        var now = Iso();
        var copy = page with
        {
            Document = (JsonObject)page.Document.DeepClone(), Id = NewId(), Slug = slug, Title = WithSuffix(page.Title, " (copy)", 200),
            Position = siblings.Aggregate(0, (m, p) => Math.Max(m, p.Position + 1)), Status = "draft", PublishedRevision = null, PublishedAt = null, Revision = 1,
            CreatedAt = now, UpdatedAt = now, CreatedBy = ActorName(caller), UpdatedBy = ActorName(caller),
        };
        var paths = PathsOf(pages);
        CheckSlug(slug, page.ParentId, page.ParentId != "" ? paths.GetValueOrDefault(page.ParentId, "/") : "/");
        await WritePageAsync(copy, true, new RevisionRecord(copy.Id, 1, copy.Snapshot(), now, ActorName(caller)));
        await AuditAsync("site.page.create", caller, $"page:{copy.Id}", $"Page \"{copy.Title}\" created by duplicating \"{page.Title}\"", new() { ["siteId"] = site.Id, ["pageId"] = copy.Id, ["from"] = id });
        EmitPageSaved(site, copy, "create");
        return await PageViewAsync(copy);
    }

    public async Task<JsonObject> ListRevisionsAsync(string id, IReadOnlyDictionary<string, string?>? query)
    {
        await RequirePageAsync(id);
        var (_, size, skip) = SiteValidation.PageParams(query);
        var result = await Store.ListRevisionsAsync(id, skip, size);
        return new JsonObject
        {
            ["items"] = Arr(result.Items.Select(r => (JsonNode?)new JsonObject { ["revision"] = r.Revision, ["createdAt"] = r.CreatedAt, ["createdBy"] = r.CreatedBy })),
            ["total"] = result.Total,
        };
    }

    public async Task<JsonObject> GetRevisionAsync(string id, int revision)
    {
        await RequirePageAsync(id);
        var r = await Store.GetRevisionAsync(id, revision) ?? throw new SiteException("revision not found", 404);
        var s = r.Snapshot;
        return new JsonObject
        {
            ["revision"] = r.Revision, ["createdAt"] = r.CreatedAt, ["createdBy"] = r.CreatedBy,
            ["snapshot"] = new JsonObject
            {
                ["title"] = s.Title, ["slug"] = s.Slug, ["layout"] = s.Layout, ["document"] = SiteDocuments.Normalize(s.Document, SiteCatalog.Load())!.DeepClone(), ["seo"] = s.SeoJson(), ["inSitemap"] = s.InSitemap,
                // An old snapshot has no header and footer (`default`) and may hold a document of before normalization: both are answered in today's shape
                ["header"] = s.Header ?? "default", ["footer"] = s.Footer ?? "default",
            },
        };
    }

    /// <summary>A restore is an update from the snapshot (a new revision).</summary>
    public async Task<JsonObject> RestoreRevisionAsync(string id, int revision, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var (page, _) = await RequirePageAsync(id);
        var r = await Store.GetRevisionAsync(id, revision) ?? throw new SiteException("revision not found", 404);
        var s = r.Snapshot;
        return await UpdatePageCoreAsync(id, new JsonObject
        {
            ["revision"] = page.Revision, ["title"] = s.Title, ["slug"] = s.Slug, ["layout"] = s.Layout, ["document"] = Clone(s.Document), ["seo"] = s.SeoJson(), ["inSitemap"] = s.InSitemap,
            ["header"] = s.Header ?? "default", ["footer"] = s.Footer ?? "default",
        }, caller, "restore");
    }
}
