using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// Phase 4: parts (headers, footers, shared sections, snippets, templates), the <c>header</c> / <c>footer</c> choices of a site and its pages, the palette and the usage of a
/// reference (CHOICES.md, "Phase 4 rules"). Every write that can break a reference of a site's documents takes <see cref="LockSiteAsync{T}"/>.
/// </summary>
public sealed partial class SiteService
{
    /// <summary>The lock of every write that can break a reference of the site's documents (pages, parts, the theme, header and footer, menus, media, forms).</summary>
    private Task<T> LockSiteAsync<T>(string siteId, Func<Task<T>> fn) => LockedAsync($"pages:{siteId}", fn);

    private async Task LockSiteAsync(string siteId, Func<Task> fn) => await LockedAsync($"pages:{siteId}", async () => { await fn(); return 0; });

    private static bool IsChromeKind(string kind) => kind is "header" or "footer";

    /// <summary><c>&lt;base&gt;&lt;suffix&gt;</c> within <paramref name="max"/> code points: the base is cut by code points (never inside a surrogate pair), the suffix is kept whole.</summary>
    public static string WithSuffix(string text, string suffix, int max)
    {
        var room = max - SiteValidation.CodePoints(suffix);
        if (SiteValidation.CodePoints(text) <= room) return text + suffix;
        var take = Math.Max(0, room);
        var i = 0;
        for (var n = 0; n < take && i < text.Length; n++) i += char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
        return text[..i] + suffix;
    }

    /// <summary>What two names are compared by: trimmed, NFC, JavaScript's <c>toLowerCase</c> (<c>JsText.Lower</c>: the Unicode default lower-casing with the final sigma, so <c>ΟΔΟΣ</c> and <c>οδος</c> are one name; no case folding: <c>Straße</c> and <c>STRASSE</c> differ).</summary>
    public static string NameKey(string name) => Qodalis.Server.Plugin.FileSystem.JsText.Lower(SiteValidation.JsTrim(name).Normalize(System.Text.NormalizationForm.FormC));

    // ---------------------------------------------------------------- header and footer choices

    /// <summary><c>header</c> / <c>footer</c> of a site request: absent null (unchanged: see <paramref name="present"/>), null or '' means the built-in one, else the part id.</summary>
    private static string? ReadSiteChrome(JsonObject body, string key, out bool present)
    {
        present = body.ContainsKey(key);
        if (!present) return null;
        var value = body[key];
        if (value == null) return null;
        var text = SiteValidation.AsString(value) ?? throw new SiteException($"{key} must be a part id or null", 400, key, "invalid_type");
        return text == "" ? null : text;
    }

    /// <summary>The parts the engine knows (header, footer, shared) of a site as id to kind: what the document and chrome checks take as <c>parts</c>.</summary>
    private async Task<Dictionary<string, string>> PartsMapAsync(string siteId)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in await Store.ListPartsAsync(siteId)) if (SiteConstants.BundlePartKinds.Contains(p.Kind)) map[p.Id] = p.Kind;
        return map;
    }

    /// <summary><c>header</c> / <c>footer</c> of a page request (<c>default</c>, <c>none</c>, a part id; null and '' are <c>default</c>); absent: the current value.</summary>
    private async Task<(string Header, string Footer)> ReadPageChromeAsync(string siteId, JsonObject body, (string Header, string Footer) current)
    {
        var header = current.Header;
        var footer = current.Footer;
        var given = new JsonObject();
        foreach (var key in new[] { "header", "footer" })
        {
            if (!body.ContainsKey(key)) continue;
            var raw = body[key];
            JsonNode? value = raw == null || SiteValidation.AsString(raw) == "" ? "default" : raw.DeepClone();
            given[key] = value;
            if (SiteValidation.AsString(value) is { } text)
            {
                if (key == "header") header = text; else footer = text;
            }
        }
        if (given.Count > 0)
        {
            var errors = SiteParts.ValidateChrome(given, await PartsMapAsync(siteId));
            if (errors.Count > 0) throw new SiteException(errors[0].Message, 400, errors[0].Path == "" ? "header" : errors[0].Path, errors[0].Code);
        }
        return (header, footer);
    }

    // ---------------------------------------------------------------- parts

    private static JsonObject PartSummary(PartRecord p) => new()
    {
        ["id"] = p.Id, ["siteId"] = p.SiteId, ["kind"] = p.Kind, ["name"] = p.Name, ["revision"] = p.Revision, ["createdAt"] = p.CreatedAt, ["updatedAt"] = p.UpdatedAt,
        ["createdBy"] = p.CreatedBy, ["updatedBy"] = p.UpdatedBy,
    };

    private static JsonObject PartJson(PartRecord p)
    {
        var o = PartSummary(p);
        o["document"] = SiteDocuments.Normalize(p.Document, SiteCatalog.Load())!.DeepClone();
        return o;
    }

    private async Task<(PartRecord Part, SiteRecord Site)> RequirePartAsync(string id)
    {
        var part = ValidId(id) && !id.StartsWith(SiteConstants.BuiltinPartPrefix, StringComparison.Ordinal) ? await Store.GetPartAsync(id) : null;
        if (part == null) throw new SiteException("part not found", 404);
        return (part, await RequireSiteAsync(part.SiteId));
    }

    /// <summary>The published revisions of pages whose published revision is not the current one: one batched read, by page id.</summary>
    private async Task<Dictionary<string, RevisionRecord>> PublishedRevisionsAsync(IEnumerable<PageRecord> pages)
    {
        var wanted = pages.Where(p => p.PublishedRevision != null && p.PublishedRevision != p.Revision).ToList();
        var found = await Store.GetRevisionsAsync(wanted.Select(p => new RevisionKey(p.Id, p.PublishedRevision!.Value)).ToList());
        var byKey = found.ToDictionary(r => (r.PageId, r.Revision));
        var result = new Dictionary<string, RevisionRecord>(StringComparer.Ordinal);
        foreach (var p in wanted)
            if (byKey.TryGetValue((p.Id, p.PublishedRevision!.Value), out var r)) result[p.Id] = r;
        return result;
    }

    /// <summary>A document of a site and where it is: a page (the draft and, when it differs, the published revision) or a part.</summary>
    private sealed record SiteDocument(UsageRef? Page, PartRecord? Part, List<JsonObject> Documents, List<(string Where, string Value)> Chrome, List<string?> Og);

    private sealed record UsageRef(string Id, string Title, string Path);

    /// <summary>The documents of a site and where each is used: pages (draft and published revision) and parts.</summary>
    private async Task<List<SiteDocument>> DocumentsOfAsync(string siteId)
    {
        var pages = await Store.ListPagesAsync(siteId);
        var paths = PathsOf(pages);
        var olds = await PublishedRevisionsAsync(pages);
        var result = new List<SiteDocument>();
        foreach (var p in pages)
        {
            var documents = new List<JsonObject> { p.Document };
            var og = new List<string?> { p.SeoOgImageMediaId };
            var chrome = new List<(string, string)> { ("header", p.Header), ("footer", p.Footer) };
            if (olds.TryGetValue(p.Id, out var r))
            {
                documents.Add(r.Snapshot.Document);
                og.Add(r.Snapshot.SeoOgImageMediaId);
                chrome.Add(("header", r.Snapshot.Header ?? "default"));
                chrome.Add(("footer", r.Snapshot.Footer ?? "default"));
            }
            result.Add(new SiteDocument(new UsageRef(p.Id, p.Title, paths.GetValueOrDefault(p.Id, "/")), null, documents, chrome, og));
        }
        foreach (var part in await Store.ListPartsAsync(siteId)) result.Add(new SiteDocument(null, part, [part.Document], [], []));
        return result;
    }

    /// <summary>Where a part is used: the site's header and footer, the header and footer of pages (draft and published), <c>shared</c> blocks of pages and parts.</summary>
    public async Task<JsonObject> PartUsageAsync(string id)
    {
        var (part, site) = await RequirePartAsync(id);
        return (await PartUsageOfAsync(site, part.Id)).ToJson();
    }

    private async Task<Usage> PartUsageOfAsync(SiteRecord site, string partId)
    {
        var pages = new List<UsageEntry>();
        var parts = new List<PartUse>();
        foreach (var d in await DocumentsOfAsync(site.Id))
        {
            var uses = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var (where, value) in d.Chrome) if (value == partId) uses.Add(where);
            if (d.Documents.Any(doc => SiteBundles.CollectRefs(doc).Parts.Contains(partId))) uses.Add("block");
            if (uses.Count == 0) continue;
            if (d.Page != null) pages.Add(new UsageEntry(d.Page.Id, d.Page.Title, d.Page.Path, uses.ToList()));
            else if (d.Part != null && d.Part.Id != partId) parts.Add(new PartUse(d.Part.Id, d.Part.Name, d.Part.Kind));
        }
        var fields = new List<string>();
        if (site.Header == partId) fields.Add("header");
        if (site.Footer == partId) fields.Add("footer");
        return new Usage(pages, parts, fields);
    }

    /// <summary>A theme that no longer has a palette colour some page or part still uses is refused (409 <c>in_use</c>, the usage lists them): nothing is broken silently.</summary>
    private async Task CheckPaletteRemovalAsync(SiteRecord site, JsonObject theme)
    {
        var kept = SiteTheme.PaletteIds(theme).ToHashSet(StringComparer.Ordinal);
        var removed = SiteTheme.PaletteIds(site.Theme).Where(id => !kept.Contains(id)).ToHashSet(StringComparer.Ordinal);
        if (removed.Count == 0) return;
        var pages = new List<UsageEntry>();
        var parts = new List<PartUse>();
        var palette = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var d in await DocumentsOfAsync(site.Id))
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var doc in d.Documents) foreach (var id in SiteBundles.CollectRefs(doc).Palettes) if (removed.Contains(id)) used.Add(id);
            if (used.Count == 0) continue;
            foreach (var id in used) palette.Add(id);
            if (d.Page != null) pages.Add(new UsageEntry(d.Page.Id, d.Page.Title, d.Page.Path, null));
            else if (d.Part != null) parts.Add(new PartUse(d.Part.Id, d.Part.Name, d.Part.Kind));
        }
        if (palette.Count == 0) return;
        var usage = new Usage(pages, parts, []).ToJson();
        usage["palette"] = Arr(palette);
        throw new SiteException("a palette colour in use cannot be removed from the theme", 409, "theme", "in_use", new Dictionary<string, JsonNode?> { ["usage"] = usage });
    }

    public async Task<JsonObject> ListPartsAsync(string siteId, IReadOnlyDictionary<string, string?>? query)
    {
        await RequireSiteAsync(siteId);
        var kind = SiteValidation.QueryString(query, "kind");
        if (kind != null && !SiteConstants.PartKinds.Contains(kind))
            throw new SiteException($"kind must be one of: {string.Join(", ", SiteConstants.PartKinds)}", 400, "kind", "invalid_kind");
        var qText = SiteValidation.QueryString(query, "q");
        var q = qText == null ? null : NameKey(qText);
        // The order is the same on every store: the stored name in code unit order, then the id
        var all = (await Store.ListPartsAsync(siteId))
            .Where(p => (kind == null || p.Kind == kind) && (q == null || NameKey(p.Name).Contains(q, StringComparison.Ordinal)))
            .OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        return Paged(all, query, p => PartSummary(p));
    }

    public async Task<JsonObject> GetPartAsync(string id) => PartJson((await RequirePartAsync(id)).Part);

    /// <summary>A part's document, validated as the document of a part of its kind (a snippet and a template as page documents).</summary>
    private Task<JsonObject> CheckPartDocumentAsync(string siteId, string kind, JsonNode? value, SiteCatalog? catalogOfTheme = null) =>
        CheckDocumentAsync(siteId, value, null, SiteConstants.BundlePartKinds.Contains(kind) ? kind : null, catalogOfTheme);

    /// <summary>A part's name: trimmed, NFC, at most 100 code points (required on create; on update absent means unchanged, null and '' are 400).</summary>
    private static string? ReadPartName(JsonObject body, bool create)
    {
        var name = SiteValidation.Text(body, "name", 100, required: create || body.ContainsKey("name"));
        if (string.IsNullOrEmpty(name)) return null;
        var nfc = name.Normalize(System.Text.NormalizationForm.FormC);
        if (SiteValidation.CodePoints(nfc) > 100) throw new SiteException("name is longer than 100 characters", 400, "name");
        return nfc;
    }

    /// <summary>Names are unique per site and kind, compared with <see cref="NameKey"/>.</summary>
    private static void CheckPartName(IReadOnlyList<PartRecord> all, string kind, string name, string exceptId)
    {
        var key = NameKey(name);
        if (all.Any(p => p.Id != exceptId && p.Kind == kind && NameKey(p.Name) == key)) throw new SiteException($"a {kind} part named \"{name}\" exists already", 409, "name", "name_taken");
    }

    private async Task WritePartAsync(PartRecord part, bool create, int? expectedRevision = null)
    {
        try
        {
            await Store.SavePartAsync(part, create, expectedRevision);
            if (create) OnUndo(() => Store.DeletePartAsync(part.Id));
        }
        catch (SiteRevisionConflictException)
        {
            throw new SiteException("the part was changed by someone else; reload it", 409, "revision", "conflict");
        }
        catch (SiteStoreConflictException ex)
        {
            throw new SiteException($"the part could not be saved: a {ex.What} exists already", 409, null, "conflict");
        }
    }

    public async Task<JsonObject> CreatePartAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        await RequireSiteAsync(siteId);
        return await LockSiteAsync(siteId, async () =>
        {
            var body = Body(bodyNode);
            if (SiteValidation.AsString(body["kind"]) is not { } kind || !SiteConstants.PartKinds.Contains(kind))
                throw new SiteException($"kind is required: one of {string.Join(", ", SiteConstants.PartKinds)}", 400, "kind", "invalid_kind");
            // A header or footer is the site's design; the other kinds are content
            if (IsChromeKind(kind)) Require(caller, SitePermissions.Design);
            var name = ReadPartName(body, true)!;
            var all = await Store.ListPartsAsync(siteId);
            if (all.Count >= SiteLimits.MaxParts) throw new SiteException($"a site has at most {SiteLimits.MaxParts} parts", 409, null, "too_many_parts");
            CheckPartName(all, kind, name, "");
            var document = await CheckPartDocumentAsync(siteId, kind, body.ContainsKey("document") ? body["document"] : new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray() });
            var now = Iso();
            var part = new PartRecord { Id = NewId(), SiteId = siteId, Kind = kind, Name = name, Document = document, Revision = 1, CreatedAt = now, UpdatedAt = now, CreatedBy = ActorName(caller), UpdatedBy = ActorName(caller) };
            await WritePartAsync(part, true);
            await AuditAsync("site.part.create", caller, $"part:{part.Id}", $"Part \"{name}\" ({kind}) created", new() { ["siteId"] = siteId, ["partId"] = part.Id, ["kind"] = kind });
            return PartJson(part);
        });
    }

    public async Task<JsonObject> UpdatePartAsync(string id, JsonNode? bodyNode, SiteCaller caller)
    {
        // The permission first, before anything about the part is looked up
        Require(caller, SitePermissions.Edit);
        var first = await RequirePartAsync(id);
        // A header or footer is the site's design (the kind of a part never changes, so this needs no second look inside the lock)
        if (IsChromeKind(first.Part.Kind)) Require(caller, SitePermissions.Design);
        return await LockSiteAsync(first.Site.Id, async () =>
        {
            var body = Body(bodyNode);
            var (part, site) = await RequirePartAsync(id);
            var expected = SiteValidation.Integer(body, "revision", 1, 2_000_000_000) ?? throw new SiteException("revision is required", 400, "revision", "revision_required");
            if (body.ContainsKey("kind") && SiteValidation.AsString(body["kind"]) != part.Kind) throw new SiteException("the kind of a part cannot be changed", 400, "kind", "immutable");
            var next = part with { Document = (JsonObject)part.Document.DeepClone() };
            var name = ReadPartName(body, false);
            if (name != null)
            {
                CheckPartName(await Store.ListPartsAsync(site.Id), part.Kind, name, part.Id);
                next = next with { Name = name };
            }
            if (body.ContainsKey("document")) next = next with { Document = await CheckPartDocumentAsync(site.Id, part.Kind, body["document"]) };
            next = next with { Revision = part.Revision + 1, UpdatedAt = Iso(), UpdatedBy = ActorName(caller) };
            await WritePartAsync(next, false, expected);
            await AuditAsync("site.part.update", caller, $"part:{id}", $"Part \"{next.Name}\" saved (revision {next.Revision})",
                new() { ["siteId"] = site.Id, ["partId"] = id, ["kind"] = part.Kind, ["revision"] = next.Revision });
            return PartJson(next);
        });
    }

    public async Task<JsonObject> DuplicatePartAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var first = await RequirePartAsync(id);
        if (IsChromeKind(first.Part.Kind)) Require(caller, SitePermissions.Design);
        return await LockSiteAsync(first.Site.Id, async () =>
        {
            var (part, site) = await RequirePartAsync(id);
            var all = await Store.ListPartsAsync(site.Id);
            if (all.Count >= SiteLimits.MaxParts) throw new SiteException($"a site has at most {SiteLimits.MaxParts} parts", 409, null, "too_many_parts");
            // `<name> (copy)`, then `<name> (copy 2)`, ...: the name is cut by code points, the suffix never
            var taken = all.Where(p => p.Kind == part.Kind).Select(p => NameKey(p.Name)).ToHashSet(StringComparer.Ordinal);
            var name = WithSuffix(part.Name, " (copy)", 100);
            for (var n = 2; taken.Contains(NameKey(name)); n++) name = WithSuffix(part.Name, $" (copy {n})", 100);
            var now = Iso();
            var copy = part with { Document = (JsonObject)part.Document.DeepClone(), Id = NewId(), Name = name, Revision = 1, CreatedAt = now, UpdatedAt = now, CreatedBy = ActorName(caller), UpdatedBy = ActorName(caller) };
            await WritePartAsync(copy, true);
            await AuditAsync("site.part.create", caller, $"part:{copy.Id}", $"Part \"{name}\" created by duplicating \"{part.Name}\"",
                new() { ["siteId"] = site.Id, ["partId"] = copy.Id, ["from"] = id, ["kind"] = part.Kind });
            return PartJson(copy);
        });
    }

    public async Task DeletePartAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var first = await RequirePartAsync(id);
        if (IsChromeKind(first.Part.Kind)) Require(caller, SitePermissions.Design);
        await LockSiteAsync(first.Site.Id, async () =>
        {
            var (part, site) = await RequirePartAsync(id);
            var usage = await PartUsageOfAsync(site, id);
            if (!usage.IsEmpty) throw new SiteException("the part is in use", 409, null, "in_use", new Dictionary<string, JsonNode?> { ["usage"] = usage.ToJson() });
            await Store.DeletePartAsync(id);
            await AuditAsync("site.part.delete", caller, $"part:{id}", $"Part \"{part.Name}\" deleted", new() { ["siteId"] = site.Id, ["partId"] = id, ["kind"] = part.Kind });
        });
    }

    /// <summary>
    /// A menu is part of the site's design when the site uses it as its header or footer menu or a <c>menu</c> block of a header or footer part shows it (any such part, active or not).
    /// </summary>
    private async Task<bool> MenuIsDesignAsync(SiteRecord site, string menuId)
    {
        if (site.HeaderMenuId == menuId || site.FooterMenuId == menuId) return true;
        return (await Store.ListPartsAsync(site.Id)).Any(p => IsChromeKind(p.Kind) && SiteBundles.CollectRefs(p.Document).Menus.Contains(menuId));
    }
}
