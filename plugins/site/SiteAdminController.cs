using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The site admin API at <c>/api/v1/qd/site</c>: sites, pages and revisions, publishing and versions, menus, forms and submissions, uploads and redirects.
/// A protected server's route gate needs <c>site:read</c> for every route (reads and writes alike); <see cref="SiteService"/> then checks the finer permission of each
/// action (<c>site:edit</c>, <c>site:publish</c>, <c>site:design</c>, <c>site:forms</c>, <c>site:admin</c>). Errors answer <c>{ "error", "code", "field"?, ... }</c>.
/// Bodies are JSON of at most 2 MB, except a build upload (<c>POST /sites/{id}/versions</c>, up to 26 MB, read only after <c>site:publish</c> was checked) and an
/// upload (multipart, up to <c>maxUploadMb</c>).
/// </summary>
[ApiController]
[Route(Prefix)]
[SiteErrors]
[SiteRawBody]
public sealed class SiteAdminController(SiteService site) : ControllerBase
{
    public const string Prefix = SiteConstants.AdminPrefix;

    private const long BodyLimit = 2 * 1024 * 1024;
    private const long BuildLimit = 26L * 1024 * 1024;

    private SiteCaller Caller => SiteHttp.CallerOf(HttpContext);

    /// <summary>The hosts this request counts as made to, as the gate isolates them (the Host header, every X-Forwarded-Host value and the resolved host): a change that would put the Console out of reach of this very request is refused.</summary>
    private Task<List<string>> RequestHostsAsync() => SiteServing.RequestHostsAsync(HttpContext);
    private Dictionary<string, string?> Q => SiteHttp.Query(Request.Query);
    private Task<JsonNode?> Body(CancellationToken ct) => SiteHttp.ReadJsonAsync(Request, BodyLimit, ct);

    private static IActionResult Json(JsonNode node, int status = 200) => SiteHttp.Json(node, status);

    private static int RevisionNumber(string value) =>
        value.Length > 0 && value.All(c => c is >= '0' and <= '9') ? (int.TryParse(value, out var n) ? n : int.MaxValue) : throw new SiteException("revision must be a whole number", 400, "revision");

    [HttpGet("info")]
    public IActionResult Info() => Json(site.Info());

    /// <summary><c>GET /catalog</c>: the engine's catalogue; with <c>?site=</c> the one of that site's theme (its block styles and own blocks).</summary>
    [HttpGet("catalog")]
    public async Task<IActionResult> Catalog() => Json(Request.Query.TryGetValue("site", out var siteId) && siteId.Count == 1 && !string.IsNullOrEmpty(siteId[0]) ? await site.CatalogOfSiteAsync(siteId[0]!) : site.Catalog());

    [HttpGet("stats")]
    public async Task<IActionResult> Stats(CancellationToken ct) => Json(await site.StatsAsync(ct));

    // ---------------------------------------------------------------- sites

    [HttpGet("sites")]
    public async Task<IActionResult> ListSites() => Json(await site.ListSitesAsync(Q));

    [HttpPost("sites")]
    public async Task<IActionResult> CreateSite(CancellationToken ct) => Json(await site.CreateSiteAsync(await Body(ct), Caller, await RequestHostsAsync()), 201);

    /// <summary>Checks an address without saving it (registered before <c>sites/{id}</c>).</summary>
    [HttpPost("sites/address-check")]
    public async Task<IActionResult> CheckAddress(CancellationToken ct) => Json(await site.CheckSiteAddressAsync(await Body(ct), await SiteServing.RequestOriginAsync(HttpContext, [], "", "http://localhost")));

    [HttpGet("sites/{id}")]
    public async Task<IActionResult> GetSite(string id) => Json(await site.GetSiteAsync(id));

    [HttpPut("sites/{id}")]
    public async Task<IActionResult> UpdateSite(string id, CancellationToken ct) => Json(await site.UpdateSiteAsync(id, await Body(ct), Caller, await RequestHostsAsync()));

    [HttpDelete("sites/{id}")]
    public async Task<IActionResult> DeleteSite(string id)
    {
        // 204, or 200 with how many flows scoped to the site were disabled (only when there were some)
        var disabledFlows = await site.DeleteSiteAsync(id, Caller);
        return disabledFlows > 0 ? Json(new JsonObject { ["disabledFlows"] = disabledFlows }) : NoContent();
    }

    // ---------------------------------------------------------------- texts and maintenance

    [HttpGet("script-presets")]
    public IActionResult ScriptPresets() => Json(site.ScriptPresets());

    [HttpGet("sites/{id}/scripts")]
    public async Task<IActionResult> ListScripts(string id) => Json(await site.ListScriptsAsync(id));

    [HttpGet("sites/{id}/texts")]
    public async Task<IActionResult> ListTexts(string id) => Json(await site.ListTextsAsync(id, Q, Caller));

    [HttpPut("sites/{id}/texts/{name}")]
    public async Task<IActionResult> SetText(string id, string name, CancellationToken ct) => Json(await site.SetTextAsync(id, name, await Body(ct), Caller));

    [HttpDelete("sites/{id}/texts/{name}")]
    public async Task<IActionResult> DeleteText(string id, string name)
    {
        var force = Request.Query.TryGetValue("force", out var f) && f.Count > 0 && f[0] is { } v && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
        await site.DeleteTextAsync(id, name, Caller, force);
        return NoContent();
    }

    [HttpPost("sites/{id}/maintenance")]
    public async Task<IActionResult> SetMaintenance(string id, CancellationToken ct) => Json(await site.SetMaintenanceAsync(id, await Body(ct), Caller));

    // ---------------------------------------------------------------- pages and revisions

    [HttpGet("sites/{id}/pages")]
    public async Task<IActionResult> ListPages(string id) => Json(await site.ListPagesAsync(id, Q));

    [HttpPost("sites/{id}/pages")]
    public async Task<IActionResult> CreatePage(string id, CancellationToken ct) => Json(await site.CreatePageAsync(id, await Body(ct), Caller), 201);

    [HttpGet("pages/{id}")]
    public async Task<IActionResult> GetPage(string id) => Json(await site.GetPageAsync(id));

    [HttpPut("pages/{id}")]
    public async Task<IActionResult> UpdatePage(string id, CancellationToken ct) => Json(await site.UpdatePageAsync(id, await Body(ct), Caller));

    [HttpDelete("pages/{id}")]
    public async Task<IActionResult> DeletePage(string id)
    {
        await site.DeletePageAsync(id, Caller);
        return NoContent();
    }

    [HttpPost("pages/{id}/move")]
    public async Task<IActionResult> MovePage(string id, CancellationToken ct) => Json(await site.MovePageAsync(id, await Body(ct), Caller));

    [HttpPost("pages/{id}/duplicate")]
    public async Task<IActionResult> DuplicatePage(string id) => Json(await site.DuplicatePageAsync(id, Caller), 201);

    [HttpGet("pages/{id}/revisions")]
    public async Task<IActionResult> ListRevisions(string id) => Json(await site.ListRevisionsAsync(id, Q));

    [HttpGet("pages/{id}/revisions/{rev}")]
    public async Task<IActionResult> GetRevision(string id, string rev) => Json(await site.GetRevisionAsync(id, RevisionNumber(rev)));

    [HttpPost("pages/{id}/revisions/{rev}/restore")]
    public async Task<IActionResult> RestoreRevision(string id, string rev) => Json(await site.RestoreRevisionAsync(id, RevisionNumber(rev), Caller));

    // ---------------------------------------------------------------- publishing and versions

    [HttpPost("sites/{id}/bundle")]
    public async Task<IActionResult> Bundle(string id, CancellationToken ct) => Json(await site.BundleAsync(id, await Body(ct), Caller));

    [HttpPost("sites/{id}/publish")]
    public async Task<IActionResult> Publish(string id, CancellationToken ct) => Json(await site.PublishAsync(id, await Body(ct), Caller), 201);

    /// <summary>
    /// A build upload: the largest body of the API. <c>site:publish</c> is checked before the body is read (a reader gets 403 for a 28 MB body, never 413 or a parse),
    /// and only this route may carry up to 26 MB.
    /// </summary>
    [HttpPost("sites/{id}/versions")]
    public async Task<IActionResult> CreateVersion(string id, CancellationToken ct)
    {
        var caller = Caller;
        site.RequirePublish(caller);
        // a host that lowered the server's own limit still accepts a build here
        RaiseBodyLimit(BuildLimit);
        var body = await SiteHttp.ReadJsonAsync(Request, BuildLimit, ct);
        return Json(await site.CreateVersionAsync(id, body, caller), 201);
    }

    [HttpGet("sites/{id}/versions")]
    public async Task<IActionResult> ListVersions(string id) => Json(await site.ListVersionsAsync(id, Q));

    [HttpGet("versions/{id}")]
    public async Task<IActionResult> GetVersion(string id) => Json(await site.GetVersionAsync(id));

    [HttpDelete("versions/{id}")]
    public async Task<IActionResult> DeleteVersion(string id)
    {
        await site.DeleteVersionAsync(id, Caller);
        return NoContent();
    }

    [HttpPost("versions/{id}/activate")]
    public async Task<IActionResult> ActivateVersion(string id) => Json(await site.ActivateVersionAsync(id, Caller));

    [HttpGet("versions/{id}/export")]
    public async Task<IActionResult> ExportVersion(string id)
    {
        var export = await site.ExportVersionAsync(id, Caller);
        Response.Headers.ContentDisposition = $"attachment; filename=\"{export.FileName}\"";
        return File(export.Bytes, "application/zip");
    }

    // ---------------------------------------------------------------- menus

    [HttpGet("sites/{id}/menus")]
    public async Task<IActionResult> ListMenus(string id) => Json(await site.ListMenusAsync(id, Q));

    [HttpPost("sites/{id}/menus")]
    public async Task<IActionResult> CreateMenu(string id, CancellationToken ct) => Json(await site.CreateMenuAsync(id, await Body(ct), Caller), 201);

    [HttpGet("menus/{id}")]
    public async Task<IActionResult> GetMenu(string id) => Json(await site.GetMenuAsync(id));

    [HttpPut("menus/{id}")]
    public async Task<IActionResult> UpdateMenu(string id, CancellationToken ct) => Json(await site.UpdateMenuAsync(id, await Body(ct), Caller));

    [HttpDelete("menus/{id}")]
    public async Task<IActionResult> DeleteMenu(string id)
    {
        await site.DeleteMenuAsync(id, Caller);
        return NoContent();
    }

    // ---------------------------------------------------------------- parts (headers, footers, shared sections, snippets, templates)

    [HttpGet("sites/{id}/parts")]
    public async Task<IActionResult> ListParts(string id) => Json(await site.ListPartsAsync(id, Q));

    [HttpPost("sites/{id}/parts")]
    public async Task<IActionResult> CreatePart(string id, CancellationToken ct) => Json(await site.CreatePartAsync(id, await Body(ct), Caller), 201);

    [HttpGet("parts/{id}")]
    public async Task<IActionResult> GetPart(string id) => Json(await site.GetPartAsync(id));

    [HttpPut("parts/{id}")]
    public async Task<IActionResult> UpdatePart(string id, CancellationToken ct) => Json(await site.UpdatePartAsync(id, await Body(ct), Caller));

    [HttpPost("parts/{id}/duplicate")]
    public async Task<IActionResult> DuplicatePart(string id) => Json(await site.DuplicatePartAsync(id, Caller), 201);

    [HttpGet("parts/{id}/usage")]
    public async Task<IActionResult> PartUsage(string id) => Json(await site.PartUsageAsync(id));

    [HttpDelete("parts/{id}")]
    public async Task<IActionResult> DeletePart(string id)
    {
        await site.DeletePartAsync(id, Caller);
        return NoContent();
    }

    // ---------------------------------------------------------------- forms and submissions

    [HttpGet("sites/{id}/forms")]
    public async Task<IActionResult> ListForms(string id) => Json(await site.ListFormsAsync(id, Q));

    [HttpPost("sites/{id}/forms")]
    public async Task<IActionResult> CreateForm(string id, CancellationToken ct) => Json(await site.CreateFormAsync(id, await Body(ct), Caller), 201);

    [HttpGet("forms/{id}")]
    public async Task<IActionResult> GetForm(string id) => Json(await site.GetFormAsync(id));

    [HttpPut("forms/{id}")]
    public async Task<IActionResult> UpdateForm(string id, CancellationToken ct) => Json(await site.UpdateFormAsync(id, await Body(ct), Caller));

    [HttpDelete("forms/{id}")]
    public async Task<IActionResult> DeleteForm(string id)
    {
        await site.DeleteFormAsync(id, Caller);
        return NoContent();
    }

    [HttpGet("forms/{id}/submissions/export")]
    public async Task<IActionResult> ExportSubmissions(string id)
    {
        var csv = await site.ExportSubmissionsAsync(id, Caller);
        Response.Headers.ContentDisposition = $"attachment; filename=\"submissions-{new string(id.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-').ToArray())}.csv\"";
        return Content(csv, "text/csv; charset=utf-8");
    }

    [HttpGet("forms/{id}/submissions")]
    public async Task<IActionResult> ListSubmissions(string id) => Json(await site.ListSubmissionsAsync(id, Q, Caller));

    [HttpPost("sites/{id}/forms/{formId}/submissions/status")]
    public async Task<IActionResult> SetSubmissionsStatus(string id, string formId, CancellationToken ct) => Json(await site.SetSubmissionsStatusAsync(id, formId, await Body(ct), Caller));

    [HttpPut("submissions/{id}/values")]
    public async Task<IActionResult> UpdateSubmissionValues(string id, CancellationToken ct) => Json(await site.UpdateSubmissionValuesAsync(id, await Body(ct), Caller));

    [HttpPatch("submissions/{id}")]
    public async Task<IActionResult> UpdateSubmission(string id, CancellationToken ct) => Json(await site.UpdateSubmissionAsync(id, await Body(ct), Caller));

    [HttpDelete("submissions/{id}")]
    public async Task<IActionResult> DeleteSubmission(string id)
    {
        await site.DeleteSubmissionAsync(id, Caller);
        return NoContent();
    }

    // ---------------------------------------------------------------- dynamic data

    [HttpGet("sites/{id}/data/collections")]
    public async Task<IActionResult> ListCollections(string id) => Json(await site.ListCollectionsAsync(id, Q, Caller));

    [HttpPost("sites/{id}/data/rows")]
    public async Task<IActionResult> SampleRows(string id, CancellationToken ct) => Json(await site.SampleRowsAsync(id, await Body(ct), Caller));

    [HttpGet("datasets")]
    public async Task<IActionResult> ListDatasets() => Json(await site.ListDatasetsAsync(Q, Caller));

    [HttpPost("datasets")]
    public async Task<IActionResult> CreateDataset(CancellationToken ct) => Json(await site.CreateDatasetAsync(await Body(ct), Caller), 201);

    [HttpPost("datasets/test")]
    public async Task<IActionResult> TestDataset(CancellationToken ct) => Json(await site.TestDatasetAsync(await Body(ct), Caller));

    [HttpGet("datasets/{id}")]
    public async Task<IActionResult> GetDataset(string id) => Json(await site.GetDatasetAsync(id, Caller));

    [HttpPut("datasets/{id}")]
    public async Task<IActionResult> UpdateDataset(string id, CancellationToken ct) => Json(await site.UpdateDatasetAsync(id, await Body(ct), Caller));

    [HttpDelete("datasets/{id}")]
    public async Task<IActionResult> DeleteDataset(string id)
    {
        await site.DeleteDatasetAsync(id, Caller);
        return NoContent();
    }

    // ---------------------------------------------------------------- media

    [HttpGet("sites/{id}/media")]
    public async Task<IActionResult> ListMedia(string id) => Json(await site.ListMediaAsync(id, Q));

    /// <summary>
    /// <c>application/json</c> <c>{ path, alt?, width?, height? }</c>: links a file of Files (201, or 200 with the existing link; needs <c>site:edit</c> and <c>files:read</c>). <c>multipart/form-data</c>
    /// with one file in the field <c>file</c> and the text fields <c>alt</c>, <c>width</c>, <c>height</c>: stores it in the site's media folder and links it (201, or 200 when the path already had a
    /// link of the site: that link is refreshed); 413 over <c>maxUploadMb</c>.
    /// </summary>
    [HttpPost("sites/{id}/media")]
    public async Task<IActionResult> LinkOrUploadMedia(string id, CancellationToken ct)
    {
        var caller = Caller;
        // The permissions first: a caller without them gets 403 and no body is read
        site.Require(caller, SitePermissions.Edit);
        if (Request.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) == true)
        {
            // Kestrel stops a body at 30 MB unless told otherwise: `maxUploadMb` decides (the file, and 2 MB for the fields and the multipart framing)
            RaiseBodyLimit(site.MaxUploadBytes + 2 * 1024 * 1024);
            var (file, fields) = await ReadUploadAsync(site.MaxUploadBytes, ct);
            var uploaded = await site.UploadMediaAsync(id, file, fields, caller);
            return Json(uploaded.Item, uploaded.Created ? 201 : 200);
        }
        site.Require(caller, SiteService.FilesReadPermission);
        var linked = await site.LinkMediaAsync(id, await Body(ct), caller);
        return Json(linked.Item, linked.Created ? 201 : 200);
    }

    /// <summary>Lets this request's body be at least <paramref name="bytes"/> long (the server's own limit stays when it is higher already).</summary>
    private void RaiseBodyLimit(long bytes)
    {
        if (HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature && feature.MaxRequestBodySize < bytes) feature.MaxRequestBodySize = bytes;
    }

    private async Task<(SiteUpload? File, JsonObject Fields)> ReadUploadAsync(long limit, CancellationToken ct)
    {
        var fields = new JsonObject();
        if (!Request.HasFormContentType && !(Request.ContentType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) ?? false)) return (null, fields);
        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var type) || HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 } boundary)
            throw new SiteException("the upload is not valid: missing boundary", 400);
        var reader = new MultipartReader(boundary, Request.Body) { HeadersLengthLimit = 16 * 1024, BodyLengthLimit = long.MaxValue };
        SiteUpload? file = null;
        var parts = 0;
        try
        {
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (++parts > 12) throw new SiteException("the upload is not valid: Too many parts", 400);
                var disposition = section.GetContentDispositionHeader();
                if (disposition == null || !disposition.IsFileDisposition() && !disposition.IsFormDisposition()) continue;
                var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value ?? "";
                if (disposition.IsFileDisposition() || disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
                {
                    if (name != "file") throw new SiteException($"the upload is not valid: Unexpected field", 400, name);
                    if (file != null) throw new SiteException("the upload is not valid: Too many files", 400);
                    using var buffer = new MemoryStream();
                    var chunk = new byte[64 * 1024];
                    int read;
                    while ((read = await section.Body.ReadAsync(chunk, ct)) > 0)
                    {
                        if (buffer.Length + read > limit) throw new SiteException("the file is too large", 413, "file", "too_large");
                        buffer.Write(chunk, 0, read);
                    }
                    var fileName = HeaderUtilities.RemoveQuotes(disposition.FileName).Value ?? HeaderUtilities.RemoveQuotes(disposition.FileNameStar).Value ?? "";
                    file = new SiteUpload(buffer.ToArray(), fileName);
                }
                else
                {
                    if (fields.Count >= 10 && !fields.ContainsKey(name)) throw new SiteException("the upload is not valid: Too many fields", 400);
                    using var text = new StreamReader(section.Body, System.Text.Encoding.UTF8, false, 1024, true);
                    var value = await text.ReadToEndAsync(ct);
                    if (value.Length > 1024 * 1024) throw new SiteException("the upload is not valid: Field value too long", 400, name);
                    fields[name] = value;
                }
            }
        }
        catch (InvalidDataException ex)
        {
            throw new SiteException($"the upload is not valid: {ex.Message}", 400);
        }
        return (file, fields);
    }

    [HttpGet("media/{id}/usage")]
    public async Task<IActionResult> MediaUsage(string id) => Json(await site.MediaUsageAsync(id));

    [HttpGet("media/{id}")]
    public async Task<IActionResult> GetMedia(string id) => Json(await site.GetMediaAsync(id));

    [HttpPut("media/{id}")]
    public async Task<IActionResult> UpdateMedia(string id, CancellationToken ct) => Json(await site.UpdateMediaAsync(id, await Body(ct), Caller));

    [HttpDelete("media/{id}")]
    public async Task<IActionResult> DeleteMedia(string id)
    {
        await site.DeleteMediaAsync(id, Caller);
        return NoContent();
    }

    // ---------------------------------------------------------------- themes

    /// <summary>
    /// Installed themes. Reading needs <c>site:read</c> (the route gate); check, upload, download and remove need <c>site:themes</c>, checked before a body is read (403 before 400 and 413).
    /// The one place the permission of these routes is named is <see cref="ThemesPermission"/>.
    /// </summary>
    private const string ThemesPermission = SitePermissions.Themes;

    private static bool Flag(IReadOnlyDictionary<string, string?> query, string name) =>
        query.TryGetValue(name, out var value) && value is not null && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    private async Task<SiteUpload?> ReadThemeUploadAsync(CancellationToken ct)
    {
        // The permission first: a caller without it gets 403 and no body is read
        site.Require(Caller, ThemesPermission);
        RaiseBodyLimit(SiteService.MaxThemeUploadBytes + 2 * 1024 * 1024);
        return (await ReadUploadAsync(SiteService.MaxThemeUploadBytes, ct)).File;
    }

    [HttpGet("themes")]
    public async Task<IActionResult> ListThemes() => Json(await site.ListThemesAsync(Q));

    [HttpPost("themes/check")]
    public async Task<IActionResult> CheckTheme(CancellationToken ct)
    {
        var file = await ReadThemeUploadAsync(ct);
        return Json(await site.CheckThemeAsync(file, Caller));
    }

    [HttpPost("themes/upload")]
    public async Task<IActionResult> UploadTheme(CancellationToken ct)
    {
        var file = await ReadThemeUploadAsync(ct);
        var query = Q;
        var (theme, created) = await site.UploadThemeAsync(file, Caller, Flag(query, "replace"), Flag(query, "downgrade"));
        return Json(theme, created ? 201 : 200);
    }

    // ---------------------------------------------------------------- themes from the Plugin store (site:themes; the trust call needs site:admin; the service checks)

    [HttpGet("themes/store")]
    public async Task<IActionResult> ListStoreThemes() => Json(await site.ThemeStore.ListAsync(Q, Caller));

    /// <summary>A picture of a store theme, fetched by the server from the address the store lists: sniffed (never SVG), sandboxed, never sniffed by the browser, kept by this person's browser only.</summary>
    [HttpGet("themes/store/pictures")]
    public async Task<IActionResult> StoreThemePicture()
    {
        var (bytes, type) = await site.ThemeStore.PictureAsync(Q, Caller);
        Response.Headers["Cache-Control"] = "private, max-age=3600";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'; style-src 'unsafe-inline'";
        return File(bytes, type);
    }

    [HttpPost("themes/store/install")]
    public async Task<IActionResult> InstallStoreTheme(CancellationToken ct)
    {
        site.Require(Caller, ThemesPermission);
        var (theme, created) = await site.ThemeStore.InstallAsync(await Body(ct) as JsonObject, Caller);
        return Json(theme, created ? 201 : 200);
    }

    [HttpPost("themes/{id}/update")]
    public async Task<IActionResult> UpdateStoreTheme(string id) => Json(await site.ThemeStore.UpdateAsync(id, Caller));

    [HttpPost("themes/{id}/trust")]
    public async Task<IActionResult> SetThemeTrust(string id, CancellationToken ct)
    {
        site.Require(Caller, SitePermissions.Admin);
        return Json(await site.SetThemeTrustAsync(id, await Body(ct) as JsonObject, Caller));
    }

    [HttpGet("themes/{id}/sites")]
    public async Task<IActionResult> ListThemeSites(string id) => Json(await site.ListThemeSitesAsync(id, Q));

    [HttpGet("themes/{id}")]
    public async Task<IActionResult> GetTheme(string id) => Json(await site.GetThemeAsync(id));

    /// <summary>A file of a package a browser may be sent: always sandboxed and never sniffed, so an SVG opened in a tab runs nothing, also on the Console's origin.</summary>
    [AcceptVerbs("GET", "HEAD", Route = "themes/{id}/files/{**path}")]
    public async Task<IActionResult> GetThemeFile(string id, string? path)
    {
        var file = await site.GetThemeFileAsync(id, path ?? "");
        var etag = $"\"{file.Hash[..32]}\"";
        Response.Headers.ContentType = file.ContentType;
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'; style-src 'unsafe-inline'";
        Response.Headers.CacheControl = "private, no-cache";
        Response.Headers.ETag = etag;
        if ((Request.Headers.IfNoneMatch.ToString()).Split(',').Any(t => (t.Trim().StartsWith("W/", StringComparison.Ordinal) ? t.Trim()[2..] : t.Trim()) == etag)) return StatusCode(304);
        Response.ContentLength = file.Bytes.Length;
        if (!HttpMethods.IsHead(Request.Method)) await Response.Body.WriteAsync(file.Bytes);
        return new EmptyResult();
    }

    // ---------------------------------------------------------------- block packs (blocks from other plugins)

    [HttpGet("block-packs")]
    public IActionResult ListBlockPacks() => Json(site.ListBlockPacks(Q));

    [HttpPut("block-packs/{id}/disabled")]
    public async Task<IActionResult> SetBlockPackDisabled(string id, CancellationToken ct)
    {
        var body = await Body(ct) as JsonObject;
        if (body?["disabled"] is not JsonValue v || v.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) throw new SiteException("disabled must be true or false", 400, "disabled");
        return Json(await site.SetBlockPackDisabledAsync(id, v.GetValue<bool>(), Caller));
    }

    [HttpPost("block-packs/{id}/disable")]
    public async Task<IActionResult> DisableBlockPack(string id) => Json(await site.SetBlockPackDisabledAsync(id, true, Caller));

    [HttpPost("block-packs/{id}/enable")]
    public async Task<IActionResult> EnableBlockPack(string id) => Json(await site.SetBlockPackDisabledAsync(id, false, Caller));

    [HttpGet("block-packs/{id}")]
    public IActionResult GetBlockPack(string id) => Json(site.GetBlockPack(id));

    /// <summary>A file of a pack a browser may be sent: sandboxed and never sniffed, like every file of a package; the templates are never sent.</summary>
    [AcceptVerbs("GET", "HEAD", Route = "block-packs/{id}/files/{**path}")]
    public async Task<IActionResult> GetBlockPackFile(string id, string? path)
    {
        var file = site.GetBlockPackFile(id, path ?? "");
        var etag = $"\"{file.Hash[..32]}\"";
        Response.Headers.ContentType = file.ContentType;
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = SiteServing.ThemeFileCsp;
        Response.Headers.CacheControl = "private, no-cache";
        Response.Headers.ETag = etag;
        if ((Request.Headers.IfNoneMatch.ToString()).Split(',').Any(t => (t.Trim().StartsWith("W/", StringComparison.Ordinal) ? t.Trim()[2..] : t.Trim()) == etag)) return StatusCode(304);
        Response.ContentLength = file.Bytes.Length;
        if (!HttpMethods.IsHead(Request.Method)) await Response.Body.WriteAsync(file.Bytes);
        return new EmptyResult();
    }

    [HttpGet("themes/{id}/download")]
    public async Task<IActionResult> DownloadTheme(string id)
    {
        site.Require(Caller, ThemesPermission);
        var export = await site.DownloadThemeAsync(id, Caller);
        Response.Headers.ContentDisposition = $"attachment; filename=\"{export.FileName}\"";
        return File(export.Bytes, "application/zip");
    }

    [HttpDelete("themes/{id}")]
    public async Task<IActionResult> DeleteTheme(string id)
    {
        site.Require(Caller, ThemesPermission);
        await site.RemoveThemeAsync(id, Caller);
        return NoContent();
    }

    // ---------------------------------------------------------------- a theme on a site

    /// <summary>Puts a theme on a site, or takes it back (<c>{ restore }</c>); <c>site:design</c> is checked before the body is read.</summary>
    [HttpPost("sites/{id}/theme")]
    public async Task<IActionResult> ApplyTheme(string id, CancellationToken ct)
    {
        site.Require(Caller, SitePermissions.Design);
        return Json(await site.ApplyThemeAsync(id, await Body(ct), Caller));
    }

    [HttpGet("sites/{id}/theme/suggest")]
    public async Task<IActionResult> SuggestThemeMenus(string id) => Json(await site.SuggestThemeMenusAsync(id));

    [HttpPost("sites/{id}/theme/add")]
    public async Task<IActionResult> AddFromTheme(string id, CancellationToken ct)
    {
        site.Require(Caller, SitePermissions.Edit);
        return Json(await site.AddFromThemeAsync(id, await Body(ct), Caller), 201);
    }

    /// <summary>The site as a theme package (<c>site:design</c> and <c>site:themes</c>, checked before the body is read): 201 for a new theme, 200 for a replaced one.</summary>
    [HttpPost("sites/{id}/theme/export")]
    public async Task<IActionResult> ExportTheme(string id, CancellationToken ct)
    {
        site.Require(Caller, SitePermissions.Design);
        site.Require(Caller, ThemesPermission);
        var (theme, created) = await site.ExportThemeAsync(id, await Body(ct), Caller);
        return Json(theme, created ? 201 : 200);
    }

    /// <summary>This server does not render: 409 <c>render_on_client</c> (the site and the body are checked first).</summary>
    [HttpPost("sites/{id}/preview")]
    public async Task<IActionResult> PreviewSite(string id, CancellationToken ct) => Json(await site.PreviewSiteAsync(id, await Body(ct)));

    [HttpPost("themes/{id}/preview")]
    public async Task<IActionResult> PreviewTheme(string id, CancellationToken ct) => Json(await site.PreviewThemeAsync(id, await Body(ct)));

    // ---------------------------------------------------------------- buttons that start a flow

    [HttpGet("action-recipes")]
    public IActionResult ActionRecipes() => Json(site.ActionRecipes(Caller));

    [HttpGet("sites/{id}/actions")]
    public async Task<IActionResult> ListActions(string id) => Json(await site.ListActionsAsync(id, Q, Caller));

    [HttpPost("sites/{id}/actions")]
    public async Task<IActionResult> CreateAction(string id, CancellationToken ct) => Json(await site.CreateActionAsync(id, await Body(ct), Caller), 201);

    [HttpPost("sites/{id}/actions/from-recipe")]
    public async Task<IActionResult> ActionFromRecipe(string id, CancellationToken ct) => Json(await site.ActionFromRecipeAsync(id, await Body(ct), Caller), 201);

    [HttpGet("sites/{id}/actions/{actionId}")]
    public async Task<IActionResult> GetAction(string id, string actionId) => Json(await site.GetActionAsync(id, actionId, Caller));

    [HttpPut("sites/{id}/actions/{actionId}")]
    public async Task<IActionResult> PutAction(string id, string actionId, CancellationToken ct) => Json(await site.PutActionAsync(id, actionId, await Body(ct), Caller));

    [HttpDelete("sites/{id}/actions/{actionId}")]
    public async Task<IActionResult> DeleteAction(string id, string actionId)
    {
        await site.RemoveActionAsync(id, actionId, Caller);
        return NoContent();
    }

    [HttpPut("sites/{id}/actions/{actionId}/enabled")]
    public async Task<IActionResult> SetActionEnabled(string id, string actionId, CancellationToken ct) => Json(await site.SetActionEnabledAsync(id, actionId, await Body(ct), Caller));

    [HttpPut("sites/{id}/actions/{actionId}/recipe")]
    public async Task<IActionResult> EditActionRecipe(string id, string actionId, CancellationToken ct) => Json(await site.EditActionRecipeAsync(id, actionId, await Body(ct), Caller));

    [HttpPost("sites/{id}/actions/{actionId}/test")]
    public async Task<IActionResult> TestAction(string id, string actionId) => Json(await site.TestActionAsync(id, actionId, Caller));

    [HttpGet("sites/{id}/actions/{actionId}/usage")]
    public async Task<IActionResult> ActionUsage(string id, string actionId) => Json(await site.ActionUsageAsync(id, actionId, Caller));

    [HttpGet("sites/{id}/automations")]
    public async Task<IActionResult> Automations(string id) => Json(await site.AutomationsAsync(id, Q, Caller));

    [HttpPut("sites/{id}/automations/{automationId}/recipe")]
    public async Task<IActionResult> EditAutomationRecipe(string id, string automationId, CancellationToken ct) => Json(await site.EditAutomationRecipeAsync(id, automationId, await Body(ct), Caller));

    [HttpDelete("sites/{id}/automations/{automationId}")]
    public async Task<IActionResult> DeleteAutomation(string id, string automationId)
    {
        await site.RemoveAutomationAsync(id, automationId, Caller);
        return NoContent();
    }

    [HttpPost("sites/{id}/forms/{formId}/flows/{flowId}/test")]
    public async Task<IActionResult> TestFormFlow(string id, string formId, string flowId, CancellationToken ct) => Json(await site.TestFormFlowAsync(id, formId, flowId, await Body(ct), Caller));

    // ---------------------------------------------------------------- redirects

    [HttpGet("sites/{id}/redirects")]
    public async Task<IActionResult> ListRedirects(string id) => Json(await site.ListRedirectsAsync(id, Q));

    [HttpPost("sites/{id}/redirects")]
    public async Task<IActionResult> CreateRedirect(string id, CancellationToken ct) => Json(await site.CreateRedirectAsync(id, await Body(ct), Caller), 201);

    [HttpDelete("redirects/{id}")]
    public async Task<IActionResult> DeleteRedirect(string id)
    {
        await site.DeleteRedirectAsync(id, Caller);
        return NoContent();
    }

    /// <summary>Anything else under the prefix.</summary>
    [AcceptVerbs("GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", Route = "{**rest}")]
    public IActionResult NotFoundRoute() => Json(new JsonObject { ["error"] = "not found", ["code"] = "not_found" }, 404);
}
