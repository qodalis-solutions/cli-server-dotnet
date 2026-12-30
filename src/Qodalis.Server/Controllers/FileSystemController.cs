using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.FileSystem;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Secrets;
using Qodalis.Server.Security;

namespace Qodalis.Server.Controllers;

/// <summary>Stops MVC from reading the multipart form before the action: the upload route streams the body itself, so the limits count the bytes while they arrive.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DisableFormValueModelBindingAttribute : Attribute, IResourceFilter
{
    /// <inheritdoc />
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        for (var i = context.ValueProviderFactories.Count - 1; i >= 0; i--)
        {
            if (context.ValueProviderFactories[i] is Microsoft.AspNetCore.Mvc.ModelBinding.FormValueProviderFactory
                or Microsoft.AspNetCore.Mvc.ModelBinding.FormFileValueProviderFactory
                or Microsoft.AspNetCore.Mvc.ModelBinding.JQueryFormValueProviderFactory)
                context.ValueProviderFactories.RemoveAt(i);
        }
    }

    /// <inheritdoc />
    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}

/// <summary>
/// The filesystem API (roots, list, read, stat, write, download, upload, mkdir, rename, move, copy, delete, zip, search, usage, tickets).
/// The logic is <see cref="FileService"/>'s (shared with the MCP tools and the commands); the contract is the plugin's <c>CONTRACT.md</c>.
/// Access is restricted to the paths the storage allows. Without <c>AddFileSystem()</c> every route answers 404.
/// </summary>
[ApiController]
[Route("api/qd/fs")]
public class FileSystemController : ControllerBase, IActionFilter
{
    private const int InMemoryWriteBytes = 8 * 1024 * 1024;
    private const int MaxFieldBytes = 4096;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private readonly FileService? _files;
    private readonly FsDownloadTickets? _tickets;
    private readonly ILogger<FileSystemController> _logger;
    private readonly bool _enabled;

    /// <summary>Initializes a new instance.</summary>
    public FileSystemController(ILogger<FileSystemController> logger, FileService? files = null, FileSystemOptions? options = null, FsDownloadTickets? tickets = null)
    {
        _files = files;
        _logger = logger;
        _tickets = tickets;
        _enabled = options != null && files != null;
    }

    /// <summary>Answers 404 when the filesystem API is not enabled.</summary>
    [NonAction]
    public void OnActionExecuting(ActionExecutingContext context)
    {
        // No "error": the Console reads a 404 without one as "the filesystem plugin is not installed" (its Files page then says so)
        if (!_enabled)
            context.Result = NotFound(new { detail = "The filesystem API is not enabled", code = "FS_DISABLED" });
    }

    /// <inheritdoc />
    [NonAction]
    public void OnActionExecuted(ActionExecutedContext context)
    {
    }

    private FileService Files => _files!;

    // ----- helpers
    /// <summary>Headers set for a download (type, disposition, etag, the ticket's caching) do not belong to an error.</summary>
    private void StripDownloadHeaders()
    {
        foreach (var name in new[] { "Content-Disposition", "Content-Length", "Content-Range", "ETag", "Last-Modified", "Accept-Ranges", "X-Content-Type-Options", "Content-Security-Policy", "Cache-Control", "Referrer-Policy" })
            Response.Headers.Remove(name);
    }

    private IActionResult Fail(string op, Exception error)
    {
        var info = FsErrorInfo.Of(error);
        if (info.Status >= 500) _logger.LogError("Failed to {Op}: {Failure}", op, QdLogSafe.Failure(error));
        else _logger.LogWarning("Failed to {Op}: {Message}", op, info.Message);
        if (!Response.HasStarted)
        {
            StripDownloadHeaders();
        }
        var body = new Dictionary<string, object?> { ["error"] = info.Message, ["code"] = info.Code };
        foreach (var (key, value) in info.Extra) body[key] = value;
        return new JsonResult(body, Json) { StatusCode = info.Status };
    }

    private static string? Text(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private string? Query(string name) => Text(Request.Query[name].FirstOrDefault());

    private string RequiredQuery(string name) =>
        Query(name) ?? throw new FsApiException(400, "invalid_request", $"Missing required query parameter: {name}", new Dictionary<string, object?> { ["field"] = name });

    private static bool Flag(string? value, bool fallback) => string.IsNullOrEmpty(value) ? fallback : value is "1" or "true";

    private static bool Flag(JsonNode? value, bool fallback)
    {
        if (value == null) return fallback;
        if (value is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s)) return Flag(s, fallback);
        }
        return fallback;
    }

    private static string? StringOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private async Task<JsonObject> ReadObjectAsync(CancellationToken ct)
    {
        try
        {
            var bytes = await ReadBodyAsync(2 * 1024 * 1024, ct);
            var node = bytes.Length == 0 ? null : JsonNode.Parse(bytes);
            return node as JsonObject ?? (bytes.Length == 0 ? [] : throw FsApiException.BadRequest("The request body must be a JSON object"));
        }
        catch (JsonException)
        {
            throw FsApiException.BadRequest("The request body is not valid JSON");
        }
    }

    private async Task<byte[]> ReadBodyAsync(long limit, CancellationToken ct)
    {
        if (Request.ContentLength > limit) throw FsApiException.TooLarge($"File too large: at most {limit} bytes", limit);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await Request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > limit) throw FsApiException.TooLarge($"File too large: at most {limit} bytes", limit);
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static List<string> Sources(JsonNode? node, string field)
    {
        if (node is JsonArray array && array.Count is >= 1 and <= FileService.MaxBatchItems
            && array.All(n => n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0))
            return [.. array.Select(n => n!.GetValue<string>())];
        throw FsApiException.BadRequest($"{field} must be a list of 1 to {FileService.MaxBatchItems} paths", field);
    }

    private void LiftBodyLimit()
    {
        var feature = HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = null;
    }

    private async Task AuditAsync(string eventName, string details)
    {
        try
        {
            var store = HttpContext.RequestServices.GetService(typeof(IAuditStore)) as IAuditStore;
            if (store == null) return;
            var principal = HttpContext.GetQdPrincipal();
            await store.LogAsync(new AuditEntry
            {
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Event = eventName, Username = principal?.UserName ?? "anonymous", UserId = principal?.UserId,
                Actor = principal?.UserName ?? "anonymous", ActorId = principal?.UserId, Details = details.Length > 500 ? details[..497] + "..." : details,
            });
        }
        catch (Exception ex)
        {
            // an audit that fails never fails the call
            _logger.LogWarning("Audit of {Event} failed: {Message}", eventName, ex.Message);
        }
    }

    private static string Worked(FsBatchOutcome outcome, bool byFrom = false) => string.Join(", ", outcome.Worked(byFrom));

    private IActionResult Batch(FsBatchOutcome outcome) => new JsonResult(new { results = outcome.Results }, Json) { StatusCode = outcome.Status };

    // ----- reading
    /// <summary>The top-level folders and whether they can be written.</summary>
    [HttpGet("roots")]
    public async Task<IActionResult> Roots(CancellationToken ct)
    {
        try
        {
            return Ok(new { items = await Files.RootsAsync(ct) });
        }
        catch (Exception ex)
        {
            return Fail("roots", ex);
        }
    }

    private static string Choose(string? value, string key, string[] values)
    {
        if (value != null && !values.Contains(value)) throw new FsApiException(400, "invalid_request", $"{key} must be one of {string.Join(", ", values)}", new Dictionary<string, object?> { ["field"] = key });
        return value!;
    }

    /// <summary>Lists the entries of a folder (<c>{ entries }</c>, or <c>{ items, total }</c> with <c>page</c>).</summary>
    [HttpGet("ls")]
    public async Task<IActionResult> ListDirectory(CancellationToken ct)
    {
        try
        {
            var path = RequiredQuery("path");
            var paged = QdListPage.TryRead(Request.Query, out var page, out var size, out var bad);
            if (bad != null) return BadPaging(bad);
            var hiddenText = Query("hidden");
            if (hiddenText != null && hiddenText is not ("0" or "1")) throw new FsApiException(400, "invalid_request", "hidden must be 0 or 1", new Dictionary<string, object?> { ["field"] = "hidden" });
            var query = new FsListQuery
            {
                Q = Query("q"),
                Sort = Choose(Query("sort"), "sort", FsListValues.Sorts),
                Dir = Choose(Query("dir"), "dir", FsListValues.Dirs),
                Kind = Choose(Query("kind"), "kind", FsListValues.Kinds),
                Hidden = hiddenText == null ? null : hiddenText == "1",
            };
            // Without a page the answer is the one of before: every entry (dot names included) unless a filter or an order is asked for
            var entries = await Files.ListAsync(path, query, defaultHidden: !paged, defaultOrder: paged, ct);
            if (!paged) return Ok(new { entries });
            return new JsonResult(QdListPage.Of(entries, page, size), Json);
        }
        catch (Exception ex)
        {
            return Fail("ls", ex);
        }
    }

    private static IActionResult BadPaging(IActionResult bad)
    {
        // the paging helper answers { error, field }; the contract adds the code
        if (bad is BadRequestObjectResult { Value: { } value })
        {
            var node = JsonSerializer.SerializeToNode(value, Json) as JsonObject ?? [];
            node["code"] = "invalid_request";
            return new JsonResult(node) { StatusCode = 400 };
        }
        return bad;
    }

    /// <summary>Reads a text file as <c>{ content }</c> with its ETag.</summary>
    [HttpGet("cat")]
    public async Task<IActionResult> ReadFile(CancellationToken ct)
    {
        try
        {
            var (content, etag) = await Files.CatAsync(RequiredQuery("path"), ct);
            Response.Headers.ETag = $"\"{etag}\"";
            return new JsonResult(new { content }, Json);
        }
        catch (Exception ex)
        {
            return Fail("cat", ex);
        }
    }

    /// <summary>Returns the metadata of a file or folder.</summary>
    [HttpGet("stat")]
    public async Task<IActionResult> GetFileInfo(CancellationToken ct)
    {
        try
        {
            var stat = await Files.StatAsync(RequiredQuery("path"), ct);
            if (stat.Etag != null) Response.Headers.ETag = $"\"{stat.Etag}\"";
            return new JsonResult(stat, Json);
        }
        catch (Exception ex)
        {
            return Fail("stat", ex);
        }
    }

    // ----- write
    /// <summary>Writes a file, JSON <c>{ content }</c> or the raw body; needs <c>If-Match</c> or <c>If-None-Match: *</c>.</summary>
    [HttpPut("write")]
    public async Task<IActionResult> Write(CancellationToken ct)
    {
        string? spool = null;
        try
        {
            var path = RequiredQuery("path");
            LiftBodyLimit();
            var limit = Files.MaxUploadBytes;
            string? Tag(string header)
            {
                var list = FsHttp.EtagList(Request.Headers[header].FirstOrDefault());
                if (Request.Headers[header].Count > 1 || list.Count > 1) throw new FsApiException(400, "invalid_request", $"{header} takes one value", new Dictionary<string, object?> { ["field"] = header });
                return list.FirstOrDefault();
            }
            var precondition = new FsWritePrecondition { IfMatch = Tag("If-Match"), IfNoneMatch = Tag("If-None-Match") };
            (string Etag, long Size, string Modified) result;
            if (Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
            {
                // the content is a JSON string held in memory twice: capped at the text limit, not the upload limit
                var jsonLimit = Math.Min(limit, Files.MaxTextBytes);
                JsonNode? body;
                try
                {
                    body = JsonNode.Parse(await ReadBodyAsync(jsonLimit + 1024, ct));
                }
                catch (FsApiException ex) when (ex.Code == "too_large")
                {
                    throw FsApiException.TooLarge($"File too large: a JSON write takes at most {jsonLimit} bytes", jsonLimit);
                }
                catch (JsonException)
                {
                    throw FsApiException.BadRequest("The request body is not valid");
                }
                if ((body as JsonObject)?["content"] is not JsonValue cv || !cv.TryGetValue<string>(out var content))
                    throw FsApiException.BadRequest("Missing required field: content", "content");
                var bytes = Encoding.UTF8.GetBytes(content);
                if (bytes.Length > jsonLimit) throw FsApiException.TooLarge($"File too large: a JSON write takes at most {jsonLimit} bytes", jsonLimit);
                result = await Files.WriteAsync(path, bytes, precondition, ct);
            }
            else
            {
                if (Request.ContentLength > limit) throw FsApiException.TooLarge($"File too large: the upload limit is {limit} bytes", limit);
                // Checked before the body is read, so a refused request does not upload
                if (precondition.IfMatch == null && precondition.IfNoneMatch == null)
                    throw new FsApiException(428, "precondition_required", "Send If-Match with the etag you read, or If-None-Match: * to create a file");
                var spooled = await SpoolAsync(Request.Body, limit, ct);
                spool = spooled.Path;
                result = spooled.Size <= InMemoryWriteBytes
                    ? await Files.WriteAsync(path, await System.IO.File.ReadAllBytesAsync(spooled.Path, ct), precondition, ct)
                    : await Files.WriteStreamedAsync(path, spooled.Size, () => System.IO.File.OpenRead(spooled.Path), precondition, ct);
            }
            await AuditAsync("fs.write", $"{path} ({result.Size} bytes)");
            Response.Headers.ETag = $"\"{result.Etag}\"";
            return new JsonResult(new { etag = result.Etag, size = result.Size, modified = result.Modified }, Json);
        }
        catch (Exception ex)
        {
            return Fail("write", ex);
        }
        finally
        {
            DeleteQuietly(spool);
        }
    }

    private static string TempFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "qd-fs-uploads");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static void DeleteQuietly(string? path)
    {
        if (path == null) return;
        try
        {
            System.IO.File.Delete(path);
        }
        catch (IOException)
        {
            // gone or locked; the temp folder is the OS's to clean
        }
    }

    /// <summary>A read-only view of a stream that fails with <c>limit</c> (an <see cref="InvalidOperationException"/>) once more than <c>limit</c> bytes were read.</summary>
    private sealed class LimitedReadStream(Stream inner, long limit) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        private int Count(int n)
        {
            _read += n;
            if (_read > limit) throw new InvalidOperationException("limit");
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => Count(await inner.ReadAsync(buffer, cancellationToken));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Copies a body to a temporary file, counting the bytes while they arrive; more than <paramref name="limit"/> is 413.</summary>
    private static async Task<(string Path, long Size)> SpoolAsync(Stream source, long limit, CancellationToken ct, Func<long, bool>? onBytes = null)
    {
        var path = Path.Combine(TempFolder(), $"{Guid.NewGuid():N}.tmp");
        long size = 0;
        try
        {
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                size += read;
                if (size > limit) throw FsApiException.TooLarge($"File too large: the upload limit is {limit} bytes", limit);
                if (onBytes != null && !onBytes(read)) throw new InvalidOperationException("limit");
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        catch
        {
            DeleteQuietly(path);
            throw;
        }
        return (path, size);
    }

    // ----- download
    /// <summary>Downloads a file: ETag, ranges, 304; <c>inline=1</c> or <c>attachment=1</c>; a <c>ticket</c> in place of the sign-in.</summary>
    [HttpGet("download")]
    [HttpHead("download")]
    public async Task<IActionResult> DownloadFile(CancellationToken ct)
    {
        Stream? stream = null;
        try
        {
            var rawPath = RequiredQuery("path");
            var ticketed = Query("ticket") != null;
            var inline = Query("inline") == "1";
            var attachment = Query("attachment") == "1";
            // checked before the file is looked up: a refused request touches no file (also on a server without sign-in)
            if (ticketed && inline == attachment)
                throw FsApiException.BadRequest("A download ticket needs exactly one of inline=1 or attachment=1");
            var path = FsPaths.Canonical(rawPath);
            var stat = await Files.StatFileAsync(path, ct);
            var etag = stat.Etag!;
            var quoted = $"\"{etag}\"";
            var hasModified = DateTime.TryParse(stat.Modified, null, System.Globalization.DateTimeStyles.RoundtripKind, out var modified);
            var lastModified = hasModified ? modified.ToUniversalTime().ToString("R", System.Globalization.CultureInfo.InvariantCulture) : null;
            var filename = FsPaths.BaseNameOf(path) is { Length: > 0 } name ? name : "download";
            var mime = stat.Mime ?? FileMime.Of(filename);
            Response.Headers.ETag = quoted;
            Response.Headers.AcceptRanges = "bytes";
            if (lastModified != null) Response.Headers.LastModified = lastModified;
            Response.ContentType = FsHttp.ContentTypeOf(mime);
            // `attachment=1` forces a download even when `inline=1` is also sent on a signed-in request
            if (inline && !attachment)
                foreach (var (header, value) in FsHttp.InlineHeadersFor(mime)) Response.Headers[header] = value;
            else
                Response.Headers.ContentDisposition = FsHttp.AttachmentHeader(filename);
            // Loaded through a ticket URL (an <img>, <video>, PDF viewer, a plain link): cacheable for the ticket's life, never leaks the URL
            if (ticketed)
            {
                Response.Headers.CacheControl = "private, max-age=300";
                Response.Headers["Referrer-Policy"] = "no-referrer";
            }

            var noneMatch = Request.Headers.IfNoneMatch.FirstOrDefault();
            if (noneMatch != null && FsHttp.EtagMatches(noneMatch, etag))
            {
                Response.ContentType = null;
                return StatusCode(304);
            }

            string? rangeHeader = Request.Headers.Range.FirstOrDefault();
            var ifRange = Request.Headers.IfRange.FirstOrDefault();
            // If-Range: the range applies only while the file is the one the caller has (a strong etag, or the exact Last-Modified)
            if (rangeHeader != null && ifRange != null && ifRange != quoted && ifRange != lastModified) rangeHeader = null;
            var range = FsHttp.ParseRange(rangeHeader, stat.Size);
            if (range.Kind == "unsatisfiable")
            {
                StripDownloadHeaders();
                Response.Headers["Content-Range"] = $"bytes */{stat.Size}";
                return new JsonResult(new { error = "Range not satisfiable", code = "range_not_satisfiable" }, Json) { StatusCode = 416 };
            }
            long length;
            if (range.Kind == "range")
            {
                length = range.End - range.Start + 1;
                Response.StatusCode = 206;
                Response.Headers["Content-Range"] = $"bytes {range.Start}-{range.End}/{stat.Size}";
                if (HttpMethods.IsHead(Request.Method)) { Response.ContentLength = length; return new EmptyResult(); }
                stream = await Files.Provider.ReadRangeAsync(path, range.Start, range.End, ct);
            }
            else
            {
                length = stat.Size;
                if (HttpMethods.IsHead(Request.Method)) { Response.ContentLength = length; return new EmptyResult(); }
                stream = await Files.Provider.GetDownloadStreamAsync(path, ct);
            }
            Response.ContentLength = length;
            await using (stream)
                await stream.CopyToAsync(Response.Body, ct);
            return new EmptyResult();
        }
        catch (Exception ex) when (Response.HasStarted)
        {
            _logger.LogError("Download failed: {Failure}", QdLogSafe.Failure(ex));
            HttpContext.Abort();
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            return Fail("download", ex);
        }
    }

    // ----- upload
    /// <summary><c>POST /upload</c>: one file (the form of before: <c>path</c> is the file's own path) or several, optionally with <c>relativePath</c> and <c>conflict</c>.</summary>
    [HttpPost("upload")]
    [DisableFormValueModelBinding]
    public async Task<IActionResult> Upload(CancellationToken ct)
    {
        var spooled = new List<(string Name, string Path, long Size)>();
        try
        {
            LiftBodyLimit();
            var limit = Files.MaxUploadBytes;
            var total = Files.MaxUploadTotalBytes;
            if (Request.ContentLength > total + 1024 * 1024) throw FsApiException.TooLarge($"The upload is larger than {total} bytes", total);
            if (!Request.HasFormContentType || !MediaTypeHeaderValue.TryParse(Request.ContentType, out var media) || media.Boundary.Value is not { Length: > 0 } boundary)
                throw FsApiException.BadRequest("The multipart body is not valid");
            var fields = new Dictionary<string, List<string>>();
            long sum = 0;
            var fieldCount = 0;
            var maxFields = 2 * Files.MaxUploadFiles + 10;
            try
            {
                // Every byte of the body counts (the file bytes below count again against the total of the files): a chunked body has no Content-Length to check
                var counted = new LimitedReadStream(Request.Body, total + 1024 * 1024);
                var reader = new MultipartReader(HeaderUtilities.RemoveQuotes(media.Boundary).Value!, counted) { BodyLengthLimit = null, HeadersLengthLimit = 16 * 1024 };
                MultipartSection? section;
                while ((section = await reader.ReadNextSectionAsync(ct)) != null)
                {
                    if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition))
                        throw FsApiException.BadRequest("The multipart body is not valid");
                    var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value ?? "";
                    var fileName = disposition.FileName.HasValue ? HeaderUtilities.RemoveQuotes(disposition.FileName).Value : disposition.FileNameStar.HasValue ? HeaderUtilities.RemoveQuotes(disposition.FileNameStar).Value : null;
                    if (fileName == null)
                    {
                        if (++fieldCount > maxFields) throw new FsApiException(400, "invalid_request", "Invalid upload: too many fields");
                        // the field is measured in bytes: at most MaxFieldBytes, read into a buffer that holds one more
                        var buffer = new byte[MaxFieldBytes + 1];
                        var read = 0;
                        int n;
                        while (read < buffer.Length && (n = await section.Body.ReadAsync(buffer.AsMemory(read), ct)) > 0) read += n;
                        if (read > MaxFieldBytes) throw new FsApiException(400, "invalid_request", "Invalid upload: a form field is too long");
                        // only the fields the upload takes are kept; any other is read (and counted) and dropped
                        if (name is "path" or "conflict" or "relativePath")
                        {
                            if (!fields.TryGetValue(name, out var list)) fields[name] = list = [];
                            list.Add(Encoding.UTF8.GetString(buffer, 0, read));
                        }
                        continue;
                    }
                    if (name != "file") throw new FsApiException(400, "invalid_request", "Invalid upload: a file part is named file");
                    if (fileName.Any(c => c <= '\u001f' || (c >= '\u007f' && c <= '\u009f')))
                        throw new FsApiException(400, "invalid_name", "Invalid name: a file name has a control character");
                    if (spooled.Count >= Files.MaxUploadFiles) throw new FsApiException(400, "too_many_files", "Too many files in one upload");
                    var (path, size) = await SpoolAsync(section.Body, limit, ct, bytes =>
                    {
                        sum += bytes;
                        return sum <= total;
                    });
                    spooled.Add((fileName, path, size));
                }
            }
            catch (InvalidOperationException ex) when (ex.Message == "limit")
            {
                throw FsApiException.TooLarge($"The upload is larger than {total} bytes", total);
            }
            catch (IOException ex) when (ex is not FileNotFoundException)
            {
                _logger.LogDebug("Multipart read failed: {Message}", ex.Message);
                throw FsApiException.BadRequest("The multipart body is not valid");
            }
            string? Field(string key) => fields.TryGetValue(key, out var list) ? Text(list.FirstOrDefault()) : null;
            var target = Field("path") ?? Query("path");
            if (target == null) throw FsApiException.BadRequest("Missing required field: path", "path");
            if (spooled.Count == 0) throw FsApiException.BadRequest("Missing required file upload");
            var conflictValue = Field("conflict") ?? Query("conflict");
            // relativePath is also accepted in the query (contract); the body's wins
            var relative = fields.TryGetValue("relativePath", out var rel) ? rel : Request.Query["relativePath"].Where(v => v != null).Select(v => v!).ToList();
            if (conflictValue == null && relative.Count == 0 && spooled.Count == 1)
            {
                // the form of before: `path` is the file's own path
                var single = spooled[0];
                var (stored, size) = await Files.UploadAtAsync(target, single.Size, () => System.IO.File.OpenRead(single.Path), ct);
                await AuditAsync("fs.upload", $"{target} ({single.Size} bytes)");
                return new JsonResult(new { path = stored, size }, Json);
            }
            if (conflictValue != null && conflictValue is not ("fail" or "replace" or "rename"))
                throw new FsApiException(400, "invalid_request", "conflict must be one of fail, replace, rename", new Dictionary<string, object?> { ["field"] = "conflict" });
            if (relative.Count > 0 && relative.Count != spooled.Count)
                throw new FsApiException(400, "invalid_request", "relativePath must be given once for every file, in the order of the files", new Dictionary<string, object?> { ["field"] = "relativePath" });
            var uploads = spooled.Select((p, i) => new FsUploadFile
            {
                Name = p.Name,
                RelativePath = relative.Count > 0 ? relative[i] : null,
                Size = p.Size,
                Open = () => System.IO.File.OpenRead(p.Path),
            }).ToList();
            var policy = conflictValue switch { "replace" => FsConflictPolicy.Replace, "rename" => FsConflictPolicy.Rename, _ => FsConflictPolicy.Fail };
            var outcome = await Files.UploadAsync(target, uploads, policy, ct);
            var stored2 = outcome.Worked();
            if (stored2.Count > 0) await AuditAsync("fs.upload", $"{stored2.Count} of {outcome.Results.Count} files into {target}: {string.Join(", ", stored2)}");
            return Batch(outcome);
        }
        catch (Exception ex)
        {
            return Fail("upload", ex);
        }
        finally
        {
            foreach (var file in spooled) DeleteQuietly(file.Path);
        }
    }

    // ----- structure
    /// <summary>Creates a folder (and its missing parents).</summary>
    [HttpPost("mkdir")]
    public async Task<IActionResult> CreateDirectory(CancellationToken ct)
    {
        try
        {
            var body = await ReadObjectAsync(ct);
            var path = StringOf(body["path"]) ?? throw FsApiException.BadRequest("Missing required field: path", "path");
            await Files.MkdirAsync(path, ct);
            await AuditAsync("fs.mkdir", path);
            return new JsonResult(new { path }, Json);
        }
        catch (Exception ex)
        {
            return Fail("mkdir", ex);
        }
    }

    /// <summary>Gives a file or folder a new name in its own folder.</summary>
    [HttpPost("rename")]
    public async Task<IActionResult> Rename(CancellationToken ct)
    {
        try
        {
            var body = await ReadObjectAsync(ct);
            var path = StringOf(body["path"]) ?? throw FsApiException.BadRequest("Missing required field: path", "path");
            if (body["name"] is not JsonValue nv || !nv.TryGetValue<string>(out var name)) throw FsApiException.BadRequest("Missing required field: name", "name");
            var (renamed, warning) = await Files.RenameAsync(path, name, ct);
            await AuditAsync("fs.rename", $"{path} -> {renamed}");
            return new JsonResult(new { path = renamed, warning }, Json);
        }
        catch (Exception ex)
        {
            return Fail("rename", ex);
        }
    }

    /// <summary>Moves files and folders into a folder (per item results).</summary>
    [HttpPost("move")]
    public async Task<IActionResult> Move(CancellationToken ct)
    {
        try
        {
            var body = await ReadObjectAsync(ct);
            var to = StringOf(body["to"]);
            var from = Sources(body["from"], "from");
            var outcome = await Files.MoveAsync(from, to ?? "", Flag(body["overwrite"], false), ct);
            if (outcome.Worked().Count > 0) await AuditAsync("fs.move", $"{outcome.Worked().Count} of {outcome.Results.Count} into {to}: {Worked(outcome, true)}");
            return Batch(outcome);
        }
        catch (Exception ex)
        {
            return Fail("move", ex);
        }
    }

    /// <summary>Copies files and folders into a folder (per item results).</summary>
    [HttpPost("copy")]
    public async Task<IActionResult> Copy(CancellationToken ct)
    {
        try
        {
            var body = await ReadObjectAsync(ct);
            var to = StringOf(body["to"]);
            var from = Sources(body["from"], "from");
            var outcome = await Files.CopyAsync(from, to ?? "", Flag(body["overwrite"], false), ct);
            if (outcome.Worked().Count > 0) await AuditAsync("fs.copy", $"{outcome.Worked().Count} of {outcome.Results.Count} into {to}: {Worked(outcome, true)}");
            return Batch(outcome);
        }
        catch (Exception ex)
        {
            return Fail("copy", ex);
        }
    }

    /// <summary>Streams a zip of the given paths.</summary>
    [HttpPost("zip")]
    public async Task<IActionResult> Zip(CancellationToken ct)
    {
        try
        {
            var body = await ReadObjectAsync(ct);
            var plan = await Files.PlanZipAsync(Sources(body["paths"], "paths"), StringOf(body["name"]), ct);
            Response.ContentType = "application/zip";
            Response.Headers.ContentDisposition = FsHttp.AttachmentHeader(plan.Name);
            Response.Headers.CacheControl = "no-store";
            await FsZipWriter.WriteAsync(plan, Response.Body, plan.TotalBytes, ct);
            return new EmptyResult();
        }
        catch (Exception ex) when (Response.HasStarted)
        {
            _logger.LogError("Zip failed: {Failure}", QdLogSafe.Failure(ex));
            HttpContext.Abort();
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            return Fail("zip", ex);
        }
    }

    /// <summary>Searches names below a folder (always paged).</summary>
    [HttpGet("search")]
    public async Task<IActionResult> Search(CancellationToken ct)
    {
        try
        {
            var root = RequiredQuery("path");
            QdListPage.TryRead(Request.Query, out var page, out var size, out var bad);
            if (bad != null) return BadPaging(bad);
            var found = await Files.SearchAsync(root, Query("q"), ct);
            var paged = QdListPage.Of(found.Items, page, size);
            return new JsonResult(new { items = paged.Items, total = paged.Total, truncated = found.Truncated }, Json);
        }
        catch (Exception ex)
        {
            return Fail("search", ex);
        }
    }

    /// <summary>Issues a download ticket for <c>GET /download?...&amp;ticket=</c>.</summary>
    [HttpPost("ticket")]
    public async Task<IActionResult> Ticket(CancellationToken ct)
    {
        try
        {
            if (_tickets == null) return new JsonResult(new { ticket = "", expiresIn = 0 }, Json);
            var (ticket, expiresIn) = await _tickets.IssueAsync(HttpContext.GetQdPrincipal(), ct);
            return new JsonResult(new { ticket, expiresIn }, Json);
        }
        catch (Exception ex)
        {
            return Fail("ticket", ex);
        }
    }

    /// <summary>Where files are used by other plugins.</summary>
    [HttpPost("usage")]
    public async Task<IActionResult> Usage(CancellationToken ct)
    {
        try
        {
            var body = await ReadObjectAsync(ct);
            var (items, warning) = await Files.UsagesAsync(Sources(body["paths"], "paths"), ct);
            return new JsonResult(new { items, warning }, Json);
        }
        catch (Exception ex)
        {
            return Fail("usage", ex);
        }
    }

    // ----- delete
    /// <summary>Deletes a file or folder.</summary>
    [HttpDelete("rm")]
    public async Task<IActionResult> Delete(CancellationToken ct)
    {
        try
        {
            var path = RequiredQuery("path");
            var result = await Files.RemoveAsync(path, Flag(Query("recursive"), true), Flag(Query("force"), false), ct);
            await AuditAsync("fs.delete", path);
            return new JsonResult(new { deleted = path, warning = result.Warning }, Json);
        }
        catch (Exception ex)
        {
            return Fail("rm", ex);
        }
    }

    /// <summary>Deletes several (per item results).</summary>
    [HttpPost("rm")]
    public async Task<IActionResult> DeleteMany(CancellationToken ct)
    {
        try
        {
            var body = await ReadObjectAsync(ct);
            var outcome = await Files.RemoveManyAsync(Sources(body["paths"], "paths"), Flag(body["recursive"], true), Flag(body["force"], false), ct);
            var removed = outcome.Worked(true);
            if (removed.Count > 0) await AuditAsync("fs.delete", $"{removed.Count} of {outcome.Results.Count}: {string.Join(", ", removed)}");
            return Batch(outcome);
        }
        catch (Exception ex)
        {
            return Fail("rm", ex);
        }
    }
}
