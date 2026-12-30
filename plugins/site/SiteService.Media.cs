using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

public sealed partial class SiteService
{
    private JsonObject MediaJson(MediaRecord m) => new()
    {
        ["id"] = m.Id, ["siteId"] = m.SiteId, ["fileName"] = m.FileName, ["contentType"] = m.ContentType, ["size"] = m.Size, ["width"] = m.Width, ["height"] = m.Height,
        ["alt"] = m.Alt, ["url"] = MediaUrl(m), ["createdAt"] = m.CreatedAt, ["createdBy"] = m.CreatedBy,
    };

    public async Task<JsonObject> ListMediaAsync(string siteId, IReadOnlyDictionary<string, string?>? query)
    {
        await RequireSiteAsync(siteId);
        var (_, size, skip) = SiteValidation.PageParams(query);
        var result = await Store.ListMediaAsync(siteId, SiteValidation.QueryString(query, "q"), skip, size);
        return new JsonObject { ["items"] = Arr(result.Items.Select(m => (JsonNode?)MediaJson(m))), ["total"] = result.Total };
    }

    private async Task<MediaRecord> RequireMediaAsync(string id)
    {
        var m = ValidId(id) ? await Store.GetMediaAsync(id) : null;
        return m ?? throw new SiteException("media not found", 404);
    }

    public async Task<JsonObject> GetMediaAsync(string id) => MediaJson(await RequireMediaAsync(id));

    /// <summary>One upload: the type is the one the first bytes say (the declared type and the extension are ignored). <paramref name="fields"/>: the form fields next to the file (<c>alt</c>, <c>width</c>, <c>height</c>).</summary>
    public async Task<JsonObject> UploadMediaAsync(string siteId, SiteUpload? file, JsonObject? fields, SiteCaller caller)
    {
        fields ??= new JsonObject();
        Require(caller, SitePermissions.Edit);
        await RequireSiteAsync(siteId);
        if (file == null) throw new SiteException("send the file as multipart/form-data in the field \"file\"", 400, "file");
        if (file.Bytes.Length > MaxUploadBytes) throw new SiteException($"the file is larger than {_options.MaxUploadMb.ToString(CultureInfo.InvariantCulture)} MB", 413, "file", "too_large");
        var type = SiteMediaType.Sniff(file.Bytes) ?? throw new SiteException($"the file is not one of: {string.Join(", ", SiteMediaType.All)}", 415, "file", "unsupported_type");
        if (type == SiteMediaType.Woff2 && file.Bytes.Length > SiteMediaType.MaxFontBytes) throw new SiteException("a font is at most 2 MB", 413, "file", "too_large");
        var alt = SiteValidation.AsString(fields["alt"]) is { } a ? SiteValidation.JsTrim(SiteValidation.StripNul(a)) : "";
        if (SiteValidation.CodePoints(alt) > 500) throw new SiteException("alt is longer than 500 characters", 400, "alt");
        if (type.Image && alt == "") throw new SiteException("alt is required for images", 400, "alt");
        int? Dimension(string name)
        {
            var raw = fields[name];
            if (raw == null || SiteValidation.AsString(raw) == "" || !type.Image) return null;
            var n = SiteValidation.AsNumber(raw);
            if (n == null && SiteValidation.AsString(raw) is { } s && s.Length > 0 && s.All(c => c is >= '0' and <= '9')) n = double.Parse(s, CultureInfo.InvariantCulture);
            if (n == null || n != Math.Floor(n.Value) || n < 1 || n > 20000) throw new SiteException($"{name} must be a whole number from 1 to 20000", 400, name);
            return (int)n.Value;
        }
        var media = new MediaRecord
        {
            Id = NewId(), SiteId = siteId, FileName = SiteMediaType.SafeFileName(string.IsNullOrEmpty(file.FileName) ? "file" : file.FileName, type), ContentType = type.ContentType,
            Size = file.Bytes.Length, Width = Dimension("width"), Height = Dimension("height"), Alt = alt, CreatedAt = Iso(), CreatedBy = ActorName(caller),
        };
        await Files.PutAsync(media.Id, file.Bytes);
        try
        {
            await Store.SaveMediaAsync(media, true);
        }
        catch (Exception)
        {
            try { await Files.DeleteAsync(media.Id); } catch (Exception) { /* nothing more to do */ }
            throw;
        }
        await AuditAsync("site.media.upload", caller, $"media:{media.Id}", $"File \"{media.FileName}\" uploaded", new() { ["siteId"] = siteId });
        return MediaJson(media);
    }

    public async Task<JsonObject> UpdateMediaAsync(string id, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Edit);
        var media = await RequireMediaAsync(id);
        var alt = SiteValidation.Text(body, "alt", 500);
        if (!body.ContainsKey("alt")) return MediaJson(media);
        if (media.ContentType.StartsWith("image/", StringComparison.Ordinal) && string.IsNullOrEmpty(alt)) throw new SiteException("alt is required for images", 400, "alt");
        var next = media with { Alt = alt ?? "" };
        await Store.SaveMediaAsync(next, false);
        await AuditAsync("site.media.update", caller, $"media:{id}", $"File \"{media.FileName}\" changed", new() { ["siteId"] = media.SiteId });
        return MediaJson(next);
    }

    public async Task DeleteMediaAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        var first = await RequireMediaAsync(id);
        await LockSiteAsync(first.SiteId, async () =>
        {
            var media = await RequireMediaAsync(id);
            var usage = await MediaUsageCoreAsync(id);
            if (!usage.IsEmpty) throw new SiteException("the file is in use", 409, null, "in_use", new Dictionary<string, JsonNode?> { ["usage"] = usage.ToJson() });
            await Store.DeleteMediaAsync(id);
            try { await Files.DeleteAsync(id); } catch (Exception) { /* a file that cannot be removed is left behind */ }
            await AuditAsync("site.media.delete", caller, $"media:{id}", $"File \"{media.FileName}\" deleted", new() { ["siteId"] = media.SiteId });
        });
    }

    /// <summary>The record and bytes of an upload for the public route.</summary>
    public async Task<SiteMediaFile?> MediaFileAsync(string id)
    {
        var media = ValidId(id) ? await Store.GetMediaAsync(id) : null;
        var bytes = media != null ? await Files.GetAsync(id) : null;
        return media != null && bytes != null ? new SiteMediaFile(media, bytes) : null;
    }

    // ---------------------------------------------------------------- redirects

    private static JsonObject RedirectJson(RedirectRecord r) => new()
    {
        ["id"] = r.Id, ["siteId"] = r.SiteId, ["fromPath"] = r.FromPath, ["toPath"] = r.ToPath, ["auto"] = r.Auto, ["createdAt"] = r.CreatedAt,
    };

    public async Task<JsonObject> ListRedirectsAsync(string siteId, IReadOnlyDictionary<string, string?>? query)
    {
        await RequireSiteAsync(siteId);
        var (_, size, skip) = SiteValidation.PageParams(query);
        var result = await Store.ListRedirectsAsync(siteId, skip, size);
        return new JsonObject { ["items"] = Arr(result.Items.Select(r => (JsonNode?)RedirectJson(r))), ["total"] = result.Total };
    }

    private static readonly Regex UnsafeInternalPath = new(@"[\\" + SiteValidation.JsWhitespaceClass + @"\u0000-\u001f\u007f]", RegexOptions.Compiled);

    /// <summary>An external redirect target starts with <c>http://</c> or <c>https://</c> as written (rule 16f): <c>http:evil.com</c>, <c>//evil.com</c>, <c>ftp://</c> and <c>javascript:</c> are refused at save.</summary>
    private static readonly Regex ExternalTarget = new(@"^https?://", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task<JsonObject> CreateRedirectAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Publish);
        await RequireSiteAsync(siteId);
        var fromPath = SiteValidation.Text(body, "fromPath", SiteLimits.MaxPathLength, required: true)!;
        var toPath = SiteValidation.Text(body, "toPath", 700, required: true)!;
        if (!BuildPath.IsMatch(fromPath) || fromPath == "/" || fromPath.Contains("//") || fromPath.EndsWith('/') || fromPath.Split('/').Contains(".."))
            throw new SiteException("fromPath must be a path like /old-page", 400, "fromPath");
        // An internal target follows the rule of a build path: no backslash, no //, no control character
        var internalPath = toPath.StartsWith('/') && !toPath.Contains("//") && !UnsafeInternalPath.IsMatch(toPath);
        if (!internalPath && !(ExternalTarget.IsMatch(toPath) && SiteValidation.IsAbsoluteHttpUrl(toPath))) throw new SiteException("toPath must be a path starting with / or an absolute http(s) URL", 400, "toPath");
        if (toPath == fromPath) throw new SiteException("a redirect cannot point at itself", 400, "toPath");
        var redirect = new RedirectRecord(NewId(), siteId, fromPath, toPath, false, Iso());
        try
        {
            await Store.SaveRedirectAsync(redirect);
        }
        catch (SiteStoreConflictException)
        {
            throw new SiteException("there is a redirect from this path already", 409, "fromPath", "conflict");
        }
        await AuditAsync("site.redirect.create", caller, $"redirect:{redirect.Id}", $"Redirect {fromPath} to {toPath} created", new() { ["siteId"] = siteId });
        return RedirectJson(redirect);
    }

    public async Task DeleteRedirectAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Publish);
        var r = (ValidId(id) ? await Store.GetRedirectAsync(id) : null) ?? throw new SiteException("redirect not found", 404);
        await Store.DeleteRedirectAsync(id);
        await AuditAsync("site.redirect.delete", caller, $"redirect:{id}", $"Redirect {r.FromPath} deleted", new() { ["siteId"] = r.SiteId });
    }
}
