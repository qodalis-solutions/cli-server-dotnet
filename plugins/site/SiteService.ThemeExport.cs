using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

public sealed partial class SiteService
{
    private static readonly Regex SemanticVersion = new(@"^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?\z", RegexOptions.Compiled);

    /// <summary>Packs files made by the server (an export of a site), reads them back through the same checks as an upload and installs them: a package that fails is 409 <c>export_invalid</c>.</summary>
    internal async Task<(JsonObject Theme, bool Created)> InstallThemePackageAsync(IReadOnlyList<ThemePackageFile> files, SiteCaller caller, ThemeInstallFlags flags)
    {
        await StartBundledThemesAsync();
        var bytes = SiteZip.Zip(files.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => new SiteZipEntry(f.Path, BytesOf(f))).ToList());
        var read = EvaluateTheme(bytes);
        if (read.Errors.Count > 0 || read.Manifest == null)
            throw new SiteException($"the theme made from the site is not valid ({read.Errors.Count} problem{(read.Errors.Count == 1 ? "" : "s")}): {(read.Errors.Count > 0 ? read.Errors[0].Message : "no theme.json")}", 409, null, "export_invalid",
                new Dictionary<string, JsonNode?> { ["errors"] = IssuesJson(read.Errors), ["warnings"] = IssuesJson(read.Warnings) });
        return await InstallThemeAsync(read.Manifest, read.Files, bytes, caller, flags, read.Warnings);
    }

    /// <summary>
    /// <c>POST /sites/{id}/theme/export</c> <c>{ id, name, version, author, description?, pages?: [pageId], sections?: [partId], licence?, replace? }</c>: the site as a theme package, installed with source <c>export</c>
    /// (download it like any theme). Needs <c>site:design</c> and <c>site:themes</c> (403 first). The answer is the installed theme with the <c>warnings</c> of the export.
    /// </summary>
    public async Task<(JsonObject Theme, bool Created)> ExportThemeAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Design);
        Require(caller, SitePermissions.Themes);
        var body = Body(bodyNode);
        var site = await RequireSiteAsync(siteId);
        var id = SiteValidation.Text(body, "id", 40, required: true)!;
        if (!ThemeIdPattern.IsMatch(id) || id == BaseThemeId)
            throw new SiteException("id must be 2 to 40 characters from a-z, 0-9 and hyphens, starting with a letter, and not \"base\"", 400, "id", "invalid_id");
        var name = SiteValidation.Text(body, "name", 100, required: true)!;
        var version = SiteValidation.Text(body, "version", 40, required: true)!;
        if (!SemanticVersion.IsMatch(version)) throw new SiteException("version must be a semantic version like 1.0.0", 400, "version", "invalid_version");
        var author = SiteValidation.Text(body, "author", 100, required: true)!;
        var descriptionText = SiteValidation.Text(body, "description", 500);
        var description = string.IsNullOrEmpty(descriptionText) ? $"{name}, made from the site \"{site.Name}\"." : descriptionText;
        var pageIds = ReadIdList(body, "pages");
        var sectionIds = ReadIdList(body, "sections");
        var replace = SiteValidation.Boolean(body, "replace") ?? false;
        var pages = await Store.ListPagesAsync(siteId);
        var parts = await Store.ListPartsAsync(siteId);
        foreach (var pageId in pageIds)
            if (!pages.Any(p => p.Id == pageId)) throw new SiteException($"the page {pageId} does not exist in this site", 400, "pages", "unknown_page");
        foreach (var partId in sectionIds)
            if (!parts.Any(p => p.Id == partId && p.Kind == "shared")) throw new SiteException($"the shared part {partId} does not exist in this site", 400, "sections", "unknown_part");
        var catalog = await CatalogOfAsync(site);
        var paths = PathsOf(pages);
        var chosenPages = pageIds.Select(pageId => pages.First(p => p.Id == pageId)).ToList();
        var ids = SiteThemeExport.UniqueIds(chosenPages.Select(p => p.Id == site.HomePageId ? "home" : p.Slug != "" ? p.Slug : p.Title), "page");
        var sections = sectionIds.Select(partId => parts.First(p => p.Id == partId)).ToList();
        var sectionNames = SiteThemeExport.UniqueIds(sections.Select(p => p.Name), "section");
        var header = site.Header != null ? parts.FirstOrDefault(p => p.Id == site.Header) : null;
        var footer = site.Footer != null ? parts.FirstOrDefault(p => p.Id == site.Footer) : null;
        // an exported document carries no action of the site: its action links become placeholders named after the actions
        JsonObject Normalized(JsonObject doc) => (JsonObject)SiteActionRules.PlaceholderLinks(SiteDocuments.Normalize(doc, catalog), site.Actions)!;
        var documents = chosenPages.Select(p => p.Document).Concat(sections.Select(p => p.Document)).Concat(parts.Where(p => p.Kind == "shared").Select(p => p.Document))
            .Concat(header != null ? [header.Document] : []).Concat(footer != null ? [footer.Document] : []).ToList();
        var media = new Dictionary<string, ExportMedia>(StringComparer.Ordinal);
        foreach (var doc in documents)
        {
            foreach (var mediaId in SiteBundles.CollectRefs(Normalized(doc), catalog).Media)
            {
                if (media.ContainsKey(mediaId)) continue;
                var record = await Store.GetMediaAsync(mediaId);
                var bytes = record != null && record.SiteId == siteId && record.ContentType.StartsWith("image/", StringComparison.Ordinal) ? await MediaBytesAsync(record) : null;
                // an SVG that no longer passes the check (the file was replaced in Files) is not put into a package
                if (bytes != null && record!.ContentType == "image/svg+xml" && SiteSvgCheck.Problem(System.Text.Encoding.UTF8.GetString(bytes)) != null) continue;
                if (record != null && bytes != null) media[mediaId] = new ExportMedia(bytes, record.Alt, record.FileName, record.ContentType);
            }
        }
        // The documents of every shared part (a `shared` block becomes a copy of its part) and the site's own fonts the tokens use
        var sharedParts = parts.Where(p => p.Kind == "shared").ToDictionary(p => p.Id, p => Normalized(p.Document), StringComparer.Ordinal);
        var customFonts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var font in ((site.Theme["fonts"] as JsonObject)?["custom"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var mediaId = SiteValidation.AsString(font["media"]);
            var fontId = SiteValidation.AsString(font["id"]);
            if (mediaId == null || fontId == null) continue;
            var record = await Store.GetMediaAsync(mediaId);
            var bytes = record != null && record.SiteId == siteId && record.ContentType == "font/woff2" ? await MediaBytesAsync(record) : null;
            if (bytes != null) customFonts[fontId] = bytes;
        }
        var licence = SiteValidation.Text(body, "licence", 8000);
        var current = site.ThemeId != null ? await Store.GetThemeAsync(site.ThemeId) : null;
        if (site.ThemeId != null && current == null) throw new SiteException($"the theme \"{site.ThemeId}\" is not installed", 409, "themeId", "theme_missing");
        var currentFiles = current != null ? (await Store.ReadThemeFilesAsync(current.Id)).Select(f => (f.Path, Convert.FromBase64String(f.Content))).ToList() : [];
        var engine = SiteCatalog.EngineVersion().Split('.');
        var (packageFiles, warnings) = SiteThemeExport.Build(new ExportInput
        {
            Id = id, Name = name, Version = version, Author = author, Description = description, EngineRange = $"^{engine[0]}.{engine[1]}.0", Tokens = site.Theme,
            HeaderMenuId = site.HeaderMenuId, FooterMenuId = site.FooterMenuId, CurrentManifest = current?.Manifest, CurrentFiles = currentFiles,
            Header = header != null ? (header.Name, Normalized(header.Document)) : null, Footer = footer != null ? (footer.Name, Normalized(footer.Document)) : null,
            Pages = chosenPages.Select((p, i) => new ExportPage(ids[i], p.Title, "", p.Id == site.HomePageId ? "/" : (paths.GetValueOrDefault(p.Id) ?? $"/{p.Slug}")[1..].Replace('/', '-'), p.SeoTitle, p.SeoDescription, Normalized(p.Document))).ToList(),
            Sections = sections.Select((p, i) => new ExportSection(sectionNames[i], p.Name, Normalized(p.Document))).ToList(),
            Media = media, SharedParts = sharedParts, CustomFonts = customFonts, Licence = string.IsNullOrEmpty(licence) ? null : licence, Catalog = catalog,
        });
        var (theme, created) = await InstallThemePackageAsync(packageFiles, caller, new ThemeInstallFlags { Source = ThemeSources.Export, Replace = replace });
        await ThemeExportedAsync(site, id, version, chosenPages.Count, sections.Count, caller);
        var all = ThemeWarning.ToJson(warnings);
        if (theme["warnings"] is JsonArray installed) foreach (var w in installed) all.Add(w?.DeepClone());
        theme["warnings"] = all;
        return (theme, created);
    }

    /// <summary>Called after a site was exported as a theme: audits <c>site.theme.export</c> (the install of the package has its own entry and event).</summary>
    private Task ThemeExportedAsync(SiteRecord site, string themeId, string version, int pages, int sections, SiteCaller caller) =>
        AuditAsync("site.theme.export", caller, $"site:{site.Id}", $"Site \"{site.Name}\" exported as theme \"{themeId}\" {version}",
            new() { ["siteId"] = site.Id, ["themeId"] = themeId, ["version"] = version, ["pages"] = pages, ["sections"] = sections });
}
