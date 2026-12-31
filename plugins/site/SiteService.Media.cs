using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Qodalis.Server.Plugin.Site;

public sealed partial class SiteService
{
    // ---------------------------------------------------------------- media (links to files of Files)

    /// <summary>The permission of the filesystem plugin a caller needs to link a file of Files (an upload needs only <c>site:edit</c>: the folder is the site's own, set by a site admin).</summary>
    public const string FilesReadPermission = "files:read";

    /// <summary>The Console's Site page (the file usage links point at its media tab).</summary>
    private const string ConsolePrefix = "/qd/modules/site";

    private static string BaseName(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>A path as Files holds it: a leading <c>/</c>, no trailing <c>/</c> (except the root), <c>//</c> collapsed, <c>\</c> read as <c>/</c>, <c>.</c> segments dropped.</summary>
    internal static string NormalizeFilePath(string path) => "/" + string.Join('/', path.Replace('\\', '/').Split('/').Where(p => p != "" && p != "."));

    /// <summary>The <c>v</c> of a media address: the first 8 letters and digits of the file's etag.</summary>
    internal static string EtagPrefix(string etag)
    {
        var letters = new string(etag.Where(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9').ToArray());
        return letters.Length > 8 ? letters[..8] : letters;
    }

    /// <summary>The last part of the public address: the file name made safe (<c>[A-Za-z0-9._-]</c>), with the extension of the type.</summary>
    internal static string UrlName(MediaRecord m)
    {
        var type = SiteMediaType.OfContentType(m.ContentType);
        if (type != null) return SiteMediaType.SafeFileName(m.FileName, type);
        var clean = Regex.Replace(m.FileName, "[^A-Za-z0-9._-]+", "-");
        return clean == "" ? "file" : clean;
    }

    private static string MediaUrl(MediaRecord m, bool versioned = false) =>
        $"{SiteConstants.PublicPrefix}/media/{m.Id}/{UrlName(m)}{(versioned && m.Etag != "" ? $"?v={EtagPrefix(m.Etag)}" : "")}";

    private Qodalis.Server.FileSystem.FileService FileApi() =>
        _options.Files() ?? throw new SiteException("the filesystem plugin is not loaded: the media of a site are files of Files", 503, null, "files_unavailable");

    /// <summary>True for a failure of the file service that says what is wrong with a path (not found, outside the roots, not a file).</summary>
    private static bool IsFileError(Exception ex) => ex is Qodalis.Server.Plugin.FileSystem.FileStorageNotFoundError or Qodalis.Server.Plugin.FileSystem.FileStoragePermissionError
        or Qodalis.Server.Plugin.FileSystem.FileStorageNotADirectoryError or Qodalis.Server.Plugin.FileSystem.FileStorageIsADirectoryError
        || ex is Qodalis.Server.FileSystem.FsApiException { Code: "not_found" or "forbidden" or "is_a_directory" or "not_a_directory" };

    /// <summary>A failure of the file service as a site error (a missing file is 404 <c>not_found</c>, a path outside the roots 403 <c>forbidden</c>, a folder 400 <c>not_a_file</c>); a site error stays; any other error of the file API keeps its status and code.</summary>
    private static Exception FileError(Exception ex, string field = "path") => ex switch
    {
        SiteException => ex,
        Qodalis.Server.Plugin.FileSystem.FileStorageNotFoundError or Qodalis.Server.FileSystem.FsApiException { Code: "not_found" } => new SiteException("the file does not exist", 404, field, "not_found"),
        Qodalis.Server.Plugin.FileSystem.FileStoragePermissionError or Qodalis.Server.FileSystem.FsApiException { Code: "forbidden" } => new SiteException("the path is outside the folders Files serves", 403, field, "forbidden"),
        Qodalis.Server.Plugin.FileSystem.FileStorageNotADirectoryError or Qodalis.Server.Plugin.FileSystem.FileStorageIsADirectoryError
            or Qodalis.Server.FileSystem.FsApiException { Code: "is_a_directory" or "not_a_directory" } => new SiteException("the path is not a file", 400, field, "not_a_file"),
        Qodalis.Server.FileSystem.FsApiException api when api.Status < 500 => new SiteException(api.Message, api.Status, field, api.Code),
        _ => ex,
    };

    /// <summary>The JSON of a link: <c>status</c> is <c>ok</c>, <c>changed</c> (the file was overwritten; the link has just been refreshed) or <c>missing</c>.</summary>
    private JsonObject MediaJson(MediaRecord m, string status) => new()
    {
        ["id"] = m.Id, ["siteId"] = m.SiteId, ["path"] = m.Path, ["name"] = m.FileName, ["mime"] = m.ContentType, ["size"] = m.Size, ["width"] = m.Width, ["height"] = m.Height,
        ["alt"] = m.Alt, ["decorative"] = m.Decorative, ["etag"] = m.Etag, ["status"] = status, ["url"] = MediaUrl(m), ["createdAt"] = m.CreatedAt, ["createdBy"] = m.CreatedBy,
    };

    private sealed record CheckedFile(SiteMediaType Type, long Size, string Etag);

    /// <summary>An SVG with a script, an event handler, an external address or a <c>foreignObject</c> (the engine's <c>svgProblem</c>, <see cref="SiteSvgCheck"/>) is 400 <c>unsafe_svg</c> with the engine's message.</summary>
    private static void CheckSvg(byte[] bytes, string field)
    {
        if (SiteSvgCheck.Problem(System.Text.Encoding.UTF8.GetString(bytes)) is { } problem) throw new SiteException(problem, 400, field, "unsafe_svg");
    }

    private static readonly Regex TextStart = new("^" + SiteJsText.Ws + "*<", RegexOptions.Compiled, SiteRegex.Timeout);

    /// <summary>The file at <paramref name="path"/> as a site accepts it (type by its content, size limits); throws a site error otherwise. <paramref name="strictSvg"/> false: an SVG that fails the check is not refused (a link refreshed after the file was replaced).</summary>
    private async Task<CheckedFile> CheckFileAsync(string path, bool strictSvg = true)
    {
        var files = FileApi();
        try
        {
            var stat = await files.StatAsync(path);
            if (stat.Type != "file") throw new SiteException("the path is a folder", 400, "path", "not_a_file");
            if (stat.Size > MaxUploadBytes) throw new SiteException($"the file is larger than {_options.MaxUploadMb.ToString(CultureInfo.InvariantCulture)} MB", 413, "path", "too_large");
            var head = await files.ReadBytesAsync(path, 512);
            // An SVG is decided by its root element, which a long comment or doctype can push past the first bytes: a file that starts like text is read whole (it is at most the upload limit)
            var bytes = TextStart.IsMatch(System.Text.Encoding.UTF8.GetString(head)) && stat.Size > head.Length ? await files.ReadBytesAsync(path, stat.Size) : head;
            var type = SiteMediaType.Sniff(bytes) ?? throw new SiteException($"the file is not one of: {string.Join(", ", SiteMediaType.All)}", 415, "path", "unsupported_type");
            if (strictSvg && type == SiteMediaType.Svg) CheckSvg(bytes, "path");
            if (type == SiteMediaType.Woff2 && stat.Size > SiteMediaType.MaxFontBytes) throw new SiteException("a font is at most 2 MB", 413, "path", "too_large");
            return new CheckedFile(type, stat.Size, stat.Etag ?? "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw FileError(ex);
        }
    }

    /// <summary>
    /// The state of a link against the file now: <c>missing</c> (gone, a folder, outside the roots, no longer accepted, or the storage failing: nothing is changed), <c>ok</c>
    /// (same etag) or <c>changed</c> (the etag differs: the link is refreshed with the new etag, size and type; the dimensions stay only when size and type are the same).
    /// </summary>
    private async Task<(MediaRecord Media, string Status)> RefreshLinkAsync(MediaRecord m)
    {
        var files = _options.Files();
        if (files == null) return (m, "missing");
        // A link of before the media lived in Files (migration step 6) has no file: Files is not asked about its placeholder path
        if (m.Path.StartsWith(SiteMediaType.UnlinkedFolder, StringComparison.Ordinal)) return (m, "missing");
        try
        {
            var stat = await files.StatAsync(m.Path);
            if (stat.Type != "file") return (m, "missing");
            if ((stat.Etag ?? "") == m.Etag) return (m, "ok");
            // A file whose content changed is not refused when it is an SVG that no longer passes the check: it reads `changed`, and is served only sandboxed
            var file = await CheckFileAsync(m.Path, false);
            var same = file.Size == m.Size && file.Type.ContentType == m.ContentType;
            var patch = new MediaPatch { Etag = file.Etag, Size = file.Size, ContentType = file.Type.ContentType, SetDimensions = true, Width = same ? m.Width : null, Height = same ? m.Height : null };
            await Store.PatchMediaAsync(m.Id, patch);
            return (patch.Apply(m), "changed");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex is not SiteException && !IsFileError(ex)) _logger?.LogWarning("site: reading the media file {Path} failed: {Message}", m.Path, ex.Message);
            return (m, "missing");
        }
    }

    private async Task<List<(MediaRecord Media, string Status)>> RefreshLinksAsync(IReadOnlyList<MediaRecord> media)
    {
        var result = new List<(MediaRecord, string)>();
        for (var i = 0; i < media.Count; i += 8) result.AddRange(await Task.WhenAll(media.Skip(i).Take(8).Select(RefreshLinkAsync)));
        return result;
    }

    /// <summary>The links of a site whose file is there (<c>ok</c> or <c>changed</c>, refreshed), by id: what a document, the theme or the site fields may point at. A missing file is an unknown id.</summary>
    private async Task<Dictionary<string, MediaRecord>> UsableMediaAsync(string siteId) =>
        (await RefreshLinksAsync(await Store.AllMediaAsync(siteId))).Where(c => c.Status != "missing").ToDictionary(c => c.Media.Id, c => c.Media);

    public async Task<JsonObject> ListMediaAsync(string siteId, IReadOnlyDictionary<string, string?>? query)
    {
        await RequireSiteAsync(siteId);
        var (_, size, skip) = SiteValidation.PageParams(query);
        var result = await Store.ListMediaAsync(siteId, SiteValidation.QueryString(query, "q"), skip, size);
        var checkedLinks = await RefreshLinksAsync(result.Items);
        return new JsonObject { ["items"] = Arr(checkedLinks.Select(c => (JsonNode?)MediaJson(c.Media, c.Status))), ["total"] = result.Total };
    }

    private async Task<MediaRecord> RequireMediaAsync(string id)
    {
        var m = ValidId(id) ? await Store.GetMediaAsync(id) : null;
        return m ?? throw new SiteException("media not found", 404);
    }

    public async Task<JsonObject> GetMediaAsync(string id)
    {
        var refreshed = await RefreshLinkAsync(await RequireMediaAsync(id));
        return MediaJson(refreshed.Media, refreshed.Status);
    }

    private static string ReadAlt(JsonObject fields)
    {
        var alt = SiteValidation.AsString(fields["alt"]) is { } a ? SiteValidation.JsTrim(SiteValidation.StripNul(a)) : "";
        if (SiteValidation.CodePoints(alt) > 500) throw new SiteException("alt is longer than 500 characters", 400, "alt");
        return alt;
    }

    /// <summary><c>decorative: true</c> marks a picture the page needs no description for: its alt text must be empty (<c>decorative_with_alt</c> otherwise). Absent: null (an update leaves it as it is). A multipart upload sends the text "true" or "false".</summary>
    private static bool? ReadDecorative(JsonObject fields, string alt)
    {
        if (!fields.ContainsKey("decorative")) return null;
        var raw = fields["decorative"];
        bool? value = raw is JsonValue v && v.TryGetValue<bool>(out var b) ? b : SiteValidation.AsString(raw) switch { "true" => true, "false" => false, _ => null };
        if (value == null) throw new SiteException("decorative must be true or false", 400, "decorative");
        if (value == true && alt != "") throw new SiteException("a decorative picture has no alt text: send an empty alt or leave it out", 400, "alt", "decorative_with_alt");
        return value;
    }

    private const string AltRequired = "alt is required for images (or mark the picture decorative)";

    private static int? ReadDimension(JsonObject fields, string name, SiteMediaType type)
    {
        var raw = fields[name];
        if (raw == null || SiteValidation.AsString(raw) == "" || !type.Image) return null;
        var n = SiteValidation.AsNumber(raw);
        if (n == null && SiteValidation.AsString(raw) is { } s && s.Length > 0 && s.All(c => c is >= '0' and <= '9')) n = double.Parse(s, CultureInfo.InvariantCulture);
        if (n == null || n != Math.Floor(n.Value) || n < 1 || n > 20000) throw new SiteException($"{name} must be a whole number from 1 to 20000", 400, name);
        return (int)n.Value;
    }

    /// <summary><c>mediaFolder</c> of a site request: null (not sent), "" (the default folder) or an absolute path of Files without <c>..</c>.</summary>
    private static string? ReadMediaFolder(JsonObject body)
    {
        var value = SiteValidation.Text(body, "mediaFolder", SiteLimits.MaxMediaPathLength);
        if (value == null) return null;
        if (value == "") return "";
        if (!value.StartsWith('/') && !value.StartsWith('\\')) throw new SiteException("mediaFolder must be an absolute path in Files, like /data/site-media", 400, "mediaFolder");
        if (value.Split('/', '\\').Contains("..")) throw new SiteException("mediaFolder must not contain ..", 400, "mediaFolder");
        return NormalizeFilePath(value);
    }

    /// <summary>The folder uploads of the site go to: its <c>mediaFolder</c>, else <c>&lt;first writable root&gt;/site-media/&lt;slug of the name&gt;</c>.</summary>
    private async Task<string> MediaFolderOfAsync(SiteRecord site)
    {
        if (site.MediaFolder != "") return site.MediaFolder;
        var root = (await FileApi().RootsAsync()).FirstOrDefault(r => r.Writable)
            ?? throw new SiteException("Files has no writable folder: set the mediaFolder of the site or make a folder of Files writable", 409, "mediaFolder", "no_writable_root");
        var slug = SiteSlug.Slugify(site.Name);
        return NormalizeFilePath($"{root.Path}/site-media/{(slug == "" ? site.Id : slug)}");
    }

    /// <summary>The folder uploads go to right now (read-only, for <c>GET /sites/{id}</c>): null without the Files service or a writable root.</summary>
    private async Task<string?> MediaFolderResolvedAsync(SiteRecord site)
    {
        if (site.MediaFolder != "") return site.MediaFolder;
        try
        {
            return await MediaFolderOfAsync(site);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Links a file of Files to a site: <c>{ path, alt?, width?, height? }</c>. The caller needs <c>site:edit</c> and <c>files:read</c> (403 before anything else); the path must be a file the site
    /// accepts (type by its first bytes, size limits). Idempotent per <c>(site, path)</c>: the same file gives the same link (<c>Created</c> false, and <c>alt</c> is updated when given).
    /// </summary>
    public async Task<(JsonObject Item, bool Created)> LinkMediaAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Edit);
        Require(caller, FilesReadPermission);
        var body = Body(bodyNode);
        await RequireSiteAsync(siteId);
        var raw = SiteValidation.Text(body, "path", SiteLimits.MaxMediaPathLength, required: true)!;
        if (!raw.StartsWith('/') && !raw.StartsWith('\\')) throw new SiteException("path must be an absolute path in Files, like /data/site-media/logo.png", 400, "path");
        if (raw.Split('/', '\\').Contains("..")) throw new SiteException("path must not contain ..", 400, "path");
        var path = NormalizeFilePath(raw);
        if (path == "/") throw new SiteException("path must name a file", 400, "path");
        if (path.Length > SiteLimits.MaxMediaPathLength) throw new SiteException($"path is longer than {SiteLimits.MaxMediaPathLength} characters", 400, "path");
        var altGiven = body.ContainsKey("alt");
        var alt = ReadAlt(body);
        var decorative = ReadDecorative(body, alt);
        return await LockSiteAsync(siteId, async () =>
        {
            var file = await CheckFileAsync(path);
            var existing = await Store.GetMediaByPathAsync(siteId, path);
            if (existing != null)
            {
                var media = (await RefreshLinkAsync(existing)).Media;
                if ((altGiven && alt != media.Alt) || (decorative != null && decorative != media.Decorative))
                {
                    var nowDecorative = decorative ?? (alt != "" ? false : media.Decorative);
                    if (file.Type.Image && alt == "" && !nowDecorative) throw new SiteException(AltRequired, 400, "alt");
                    media = media with { Alt = alt, Decorative = nowDecorative };
                    await Store.SaveMediaAsync(media, false);
                    await AuditAsync("site.media.update", caller, $"media:{media.Id}", $"File \"{media.FileName}\" changed", new() { ["siteId"] = siteId });
                }
                return (MediaJson(media, "ok"), false);
            }
            if (file.Type.Image && alt == "" && decorative != true) throw new SiteException(AltRequired, 400, "alt");
            var created = new MediaRecord
            {
                Id = NewId(), SiteId = siteId, Path = path, FileName = BaseName(path), ContentType = file.Type.ContentType, Etag = file.Etag, Size = file.Size,
                Width = ReadDimension(body, "width", file.Type), Height = ReadDimension(body, "height", file.Type), Alt = alt, Decorative = decorative == true, CreatedAt = Iso(), CreatedBy = ActorName(caller),
            };
            await Store.SaveMediaAsync(created, true);
            await AuditAsync("site.media.link", caller, $"media:{created.Id}", $"File \"{path}\" linked", new() { ["siteId"] = siteId });
            AfterCommit(() => EmitMediaAddedAsync(siteId, created, "link"));
            return (MediaJson(created, "ok"), true);
        });
    }

    /// <summary>
    /// The upload form of the site editor, a convenience over <see cref="LinkMediaAsync"/>: the file is stored in the site's media folder through the file service (a name clash is renamed, <c> (2)</c>)
    /// and linked. The type is the one the first bytes say (the declared type and the extension are ignored). Needs <c>site:edit</c> (not <c>files:write</c>: the folder is the site's own, set by a site admin).
    /// An upload onto a path the site already links refreshes that link (<c>Created</c> false, the same id).
    /// </summary>
    public async Task<(JsonObject Item, bool Created)> UploadMediaAsync(string siteId, SiteUpload? file, JsonObject? fields, SiteCaller caller, string? subfolder = null)
    {
        fields ??= new JsonObject();
        Require(caller, SitePermissions.Edit);
        await RequireSiteAsync(siteId);
        if (file == null) throw new SiteException("send the file as multipart/form-data in the field \"file\"", 400, "file");
        if (file.Bytes.Length > MaxUploadBytes) throw new SiteException($"the file is larger than {_options.MaxUploadMb.ToString(CultureInfo.InvariantCulture)} MB", 413, "file", "too_large");
        var type = SiteMediaType.Sniff(file.Bytes) ?? throw new SiteException($"the file is not one of: {string.Join(", ", SiteMediaType.All)}", 415, "file", "unsupported_type");
        if (type == SiteMediaType.Svg) CheckSvg(file.Bytes, "file");
        if (type == SiteMediaType.Woff2 && file.Bytes.Length > SiteMediaType.MaxFontBytes) throw new SiteException("a font is at most 2 MB", 413, "file", "too_large");
        var alt = ReadAlt(fields);
        var decorative = ReadDecorative(fields, alt);
        if (type.Image && alt == "" && decorative != true) throw new SiteException(AltRequired, 400, "alt");
        var width = ReadDimension(fields, "width", type);
        var height = ReadDimension(fields, "height", type);
        var name = SiteMediaType.SafeFileName(string.IsNullOrEmpty(file.FileName) ? "file" : file.FileName, type);
        return await LockSiteAsync(siteId, async () =>
        {
            var files = FileApi();
            var folder = await MediaFolderOfAsync(await RequireSiteAsync(siteId));
            if (!string.IsNullOrEmpty(subfolder)) folder = $"{folder}/{subfolder}";
            if (folder.Length + name.Length + 8 > SiteLimits.MaxMediaPathLength) throw new SiteException("the media folder path is too long", 400, "mediaFolder", "path_too_long");
            Qodalis.Server.FileSystem.FsBatchItem? stored;
            var status = 400;
            try
            {
                await files.MkdirAsync(folder);
                var outcome = await files.UploadAsync(folder, [new Qodalis.Server.FileSystem.FsUploadFile { Name = name, Size = file.Bytes.Length, Open = () => new MemoryStream(file.Bytes, false) }], Qodalis.Server.FileSystem.FsConflictPolicy.Rename);
                stored = outcome.Results.FirstOrDefault();
                status = outcome.Status;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw FileError(ex, "mediaFolder");
            }
            if (stored?.Path == null) throw new SiteException(stored?.Error ?? "the file could not be stored", status >= 400 ? status : 400, "file", stored?.Code);
            var path = NormalizeFilePath(stored.Path);
            string etag;
            try
            {
                etag = stored.Etag ?? (await files.StatAsync(path)).Etag ?? "";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw FileError(ex, "file");
            }
            // The path may already have a link of this site (its file was gone, so Files did not rename): that link is refreshed, as when an existing path is linked
            var existing = await Store.GetMediaByPathAsync(siteId, path);
            if (existing != null)
            {
                var refreshed = existing with { ContentType = type.ContentType, Etag = etag, Size = file.Bytes.Length, Width = width, Height = height, Alt = fields["alt"] is { } a && SiteValidation.AsString(a) != null || decorative != null ? alt : existing.Alt,
                    Decorative = decorative ?? (fields["alt"] is { } a2 && SiteValidation.AsString(a2) != null && alt != "" ? false : existing.Decorative) };
                await Store.SaveMediaAsync(refreshed, false);
                OnUndo(() => Store.SaveMediaAsync(existing, false));
                await AuditAsync("site.media.upload", caller, $"media:{refreshed.Id}", $"File \"{refreshed.FileName}\" uploaded over its link", new() { ["siteId"] = siteId });
                return (MediaJson(refreshed, "ok"), false);
            }
            var media = new MediaRecord
            {
                Id = NewId(), SiteId = siteId, Path = path, FileName = BaseName(path), ContentType = type.ContentType, Etag = etag, Size = file.Bytes.Length, Width = width, Height = height,
                Alt = alt, Decorative = decorative == true, CreatedAt = Iso(), CreatedBy = ActorName(caller),
            };
            await Store.SaveMediaAsync(media, true);
            OnUndo(() => Store.DeleteMediaAsync(media.Id));
            OnUndoFile(async () => await FileApi().Provider.RemoveAsync(media.Path));
            await AuditAsync("site.media.upload", caller, $"media:{media.Id}", $"File \"{media.FileName}\" uploaded", new() { ["siteId"] = siteId });
            AfterCommit(() => EmitMediaAddedAsync(siteId, media, "upload"));
            return (MediaJson(media, "ok"), true);
        });
    }

    /// <summary><c>site:media-added</c> for a file that was linked or uploaded (<paramref name="how"/>).</summary>
    private async Task EmitMediaAddedAsync(string siteId, MediaRecord media, string how)
    {
        var site = await Store.GetSiteAsync(siteId);
        if (site != null) await EmitAsync(SiteConstants.MediaAddedEvent, site, new JsonObject { ["mediaId"] = media.Id, ["path"] = media.Path, ["name"] = media.FileName, ["contentType"] = media.ContentType, ["how"] = how });
    }

    public async Task<JsonObject> UpdateMediaAsync(string id, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Edit);
        var media = await RequireMediaAsync(id);
        var alt = body.ContainsKey("alt") ? SiteValidation.Text(body, "alt", 500) ?? "" : null;
        var decorative = ReadDecorative(body, alt ?? "");
        if (alt == null && decorative == null)
        {
            var current = await RefreshLinkAsync(media);
            return MediaJson(current.Media, current.Status);
        }
        var nowDecorative = decorative ?? (!string.IsNullOrEmpty(alt) ? false : media.Decorative);
        var nextAlt = nowDecorative ? "" : alt ?? media.Alt;
        if (media.ContentType.StartsWith("image/", StringComparison.Ordinal) && nextAlt == "" && !nowDecorative) throw new SiteException(AltRequired, 400, "alt");
        var next = media with { Alt = nextAlt, Decorative = nowDecorative };
        await Store.SaveMediaAsync(next, false);
        await AuditAsync("site.media.update", caller, $"media:{id}", $"File \"{media.FileName}\" changed", new() { ["siteId"] = media.SiteId });
        var refreshed = await RefreshLinkAsync(next);
        return MediaJson(refreshed.Media, refreshed.Status);
    }

    /// <summary>Removes the link of a file to the site (never the file). 409 <c>in_use</c> while a page, a part or a site field uses it.</summary>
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
            await AuditAsync("site.media.delete", caller, $"media:{id}", $"File \"{media.FileName}\" unlinked", new() { ["siteId"] = media.SiteId });
        });
    }

    /// <summary>A link for the public route: refreshed against the file now, with a reader of a byte range of the file.</summary>
    public sealed record SiteMediaOpen(MediaRecord Media, Func<long, long, CancellationToken, Task<Stream>> Read);

    /// <summary>The link of the public route: refreshed against the file now; null when the id is unknown or the file is missing.</summary>
    public async Task<SiteMediaOpen?> OpenMediaAsync(string id)
    {
        var found = ValidId(id) ? await Store.GetMediaAsync(id) : null;
        if (found == null) return null;
        var (media, status) = await RefreshLinkAsync(found);
        if (status == "missing") return null;
        var files = FileApi();
        return new SiteMediaOpen(media, (start, end, ct) => files.Provider.ReadRangeAsync(media.Path, start, end, ct));
    }

    /// <summary>The bytes of a link for the zip export (null when the file is gone).</summary>
    private async Task<byte[]?> MediaBytesAsync(MediaRecord m)
    {
        try
        {
            return await FileApi().ReadBytesAsync(m.Path, m.Size + 1);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- file usage (the filesystem plugin's registry)

    private static string FileUsageLink(string siteId) => $"{ConsolePrefix}?site={Uri.EscapeDataString(siteId)}&tab=media";

    private async Task<Dictionary<string, IReadOnlyList<Qodalis.Server.Plugin.FileSystem.FileUsage>>> DescribeLinksAsync(IReadOnlyList<MediaRecord> links)
    {
        var result = new Dictionary<string, List<Qodalis.Server.Plugin.FileSystem.FileUsage>>(StringComparer.Ordinal);
        var sites = new Dictionary<string, SiteRecord?>();
        foreach (var m in links)
        {
            if (!sites.TryGetValue(m.SiteId, out var site)) sites[m.SiteId] = site = await Store.GetSiteAsync(m.SiteId);
            if (site == null) continue;
            var count = (await MediaUsageCoreAsync(m.Id)).Pages.Count;
            if (!result.TryGetValue(m.Path, out var list)) result[m.Path] = list = [];
            list.Add(new Qodalis.Server.Plugin.FileSystem.FileUsage("site", $"Site {site.Name}: {count} {(count == 1 ? "page" : "pages")}", FileUsageLink(site.Id)));
        }
        return result.ToDictionary(p => p.Key, p => (IReadOnlyList<Qodalis.Server.Plugin.FileSystem.FileUsage>)p.Value);
    }

    /// <summary>Where the files at <paramref name="paths"/> are linked (every link counts, also one no page uses yet).</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<Qodalis.Server.Plugin.FileSystem.FileUsage>>> FileUsagesAsync(IReadOnlyList<string> paths) =>
        await DescribeLinksAsync(await Store.MediaAtPathsAsync(paths));

    /// <summary>Where the files below <paramref name="folder"/> are linked (a prefix query).</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<Qodalis.Server.Plugin.FileSystem.FileUsage>>> FileUsagesUnderAsync(string folder) =>
        await DescribeLinksAsync(await Store.MediaUnderAsync(folder));

    /// <summary>A linked file was moved or renamed: every link to <paramref name="from"/> follows it (<c>path</c>, <c>name</c>; the public address of the id stays valid).</summary>
    public async Task FileMovedAsync(string from, string to)
    {
        var target = NormalizeFilePath(to);
        foreach (var m in await Store.MediaAtPathsAsync([NormalizeFilePath(from)]))
        {
            // a link already at the new path of the same site is left alone
            if (await Store.GetMediaByPathAsync(m.SiteId, target) is { } there && there.Id != m.Id) continue;
            await Store.PatchMediaAsync(m.Id, new MediaPatch { Path = target, FileName = BaseName(target) });
            InvalidateRouting();
        }
    }

    /// <summary>A linked file was overwritten: every link to it is refreshed.</summary>
    public async Task FileChangedAsync(string path)
    {
        foreach (var m in await Store.MediaAtPathsAsync([NormalizeFilePath(path)])) await RefreshLinkAsync(m);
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

    private static readonly Regex UnsafeInternalPath = new(@"[\\" + SiteValidation.JsWhitespaceClass + @"\u0000-\u001f\u007f]", RegexOptions.Compiled, SiteRegex.Timeout);

    /// <summary>An external redirect target starts with <c>http://</c> or <c>https://</c> as written (rule 16f): <c>http:evil.com</c>, <c>//evil.com</c>, <c>ftp://</c> and <c>javascript:</c> are refused at save.</summary>
    private static readonly Regex ExternalTarget = new(@"^https?://", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant, SiteRegex.Timeout);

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
