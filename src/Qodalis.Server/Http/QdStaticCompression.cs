using System.IO.Compression;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;
using Qodalis.Server.Abstractions.Http;

namespace Qodalis.Server.Http;

/// <summary>
/// Brotli and gzip for the Console's static files (the Console, the Console modules, the portal's assets): one helper for the server and
/// its plugins, for static files only, never for API responses or sockets. A text file of at least 1 KiB (<c>.js .mjs .css .html .json .svg
/// .map .txt .wasm</c>) is sent compressed to a client that accepts <c>br</c> (first) or <c>gzip</c>, with <c>Vary: Accept-Encoding</c>, its
/// own <c>ETag</c> per encoding (the plain ETag with <c>-br</c> or <c>-gz</c> inside the quotes) and <c>Content-Length</c>; the compressed bytes are
/// kept in a <see cref="QdCompressionCache"/>. A request with <c>Range</c>, a file over 8 MiB and any other file are sent as before.
/// Brotli runs at quality 6, gzip at level 6.
/// </summary>
public static class QdStaticCompression
{
    /// <summary>The smallest file that is compressed.</summary>
    public const int MinLength = 1024;

    /// <summary>The largest file that is compressed.</summary>
    public const int MaxLength = 8 * 1024 * 1024;

    /// <summary>The size of the default cache: 64 MB.</summary>
    public const long DefaultCacheBytes = 64L * 1024 * 1024;

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".js", ".mjs", ".css", ".html", ".json", ".svg", ".map", ".txt", ".wasm" };
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    /// <summary>The cache the helpers use unless they are given another.</summary>
    public static QdCompressionCache Cache { get; } = new();

    /// <summary>True for a file that is compressed: one of the listed extensions, at least <see cref="MinLength"/> bytes (and at most <see cref="MaxLength"/> to be compressed, but the answer still varies).</summary>
    public static bool IsCompressible(string name, long length) => length >= MinLength && Extensions.Contains(Path.GetExtension(name));

    /// <summary>
    /// The encoding to answer an <c>Accept-Encoding</c> value with: <c>br</c>, else <c>gzip</c>, else null (send the file as it is). <c>q=0</c>
    /// refuses an encoding; <c>*</c> stands for the ones not named.
    /// </summary>
    public static string? Negotiate(string? acceptEncoding)
    {
        if (string.IsNullOrWhiteSpace(acceptEncoding)) return null;
        var weights = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in acceptEncoding.Split(','))
        {
            var pieces = part.Split(';');
            var coding = pieces[0].Trim();
            if (coding.Length == 0) continue;
            var q = 1.0;
            foreach (var parameter in pieces.Skip(1))
            {
                var kv = parameter.Split('=', 2);
                if (kv.Length == 2 && kv[0].Trim().Equals("q", StringComparison.OrdinalIgnoreCase))
                    q = double.TryParse(kv[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
            }
            weights[coding] = q;
        }
        double Weight(string coding) => weights.TryGetValue(coding, out var q) ? q : weights.TryGetValue("*", out var star) ? star : 0;
        if (Weight("br") > 0) return "br";
        if (Weight("gzip") > 0) return "gzip";
        return null;
    }

    /// <summary>
    /// Answers a GET or HEAD for <paramref name="file"/> with its compressed bytes when the client accepts an encoding, true, else false (after
    /// <c>Vary: Accept-Encoding</c> when the file is compressible): the caller sends the file as it does today. Sets the status, content type,
    /// <c>Content-Encoding</c>, <c>Content-Length</c>, <c>ETag</c> and <c>Last-Modified</c>, and answers 304 to a matching <c>If-None-Match</c>; every other header (such as
    /// <c>Cache-Control</c>) is the caller's, set before the call. <paramref name="sourceId"/> names the provider of the file (two files with the same path in
    /// two providers must not share cache entries); <paramref name="contentType"/> defaults to the one of the file's extension (a file with an unknown
    /// type is left to the caller).
    /// </summary>
    public static Task<bool> TryServeAsync(HttpContext context, IFileInfo file, string sourceId, string? contentType = null, QdCompressionCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!file.Exists || file.IsDirectory) return Task.FromResult(false);
        var modified = TruncateToSeconds(file.LastModified);
        var etag = $"\"{Convert.ToString(modified.ToFileTime() ^ file.Length, 16)}\"";
        var key = file.PhysicalPath ?? $"{sourceId}:{file.Name}";
        return ServeAsync(context, file.Name, key, file.Length, modified, etag, () =>
        {
            using var stream = file.CreateReadStream();
            using var buffer = new MemoryStream(file.Length > 0 && file.Length < int.MaxValue ? (int)file.Length : 0);
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }, contentType, cache ?? Cache);
    }

    /// <summary>
    /// The same for content the caller holds (<paramref name="content"/>, named <paramref name="name"/>): <paramref name="etag"/> is the quoted ETag of the plain
    /// bytes, <paramref name="sourceId"/> identifies the content (it must change when the content does).
    /// </summary>
    public static Task<bool> TryServeAsync(HttpContext context, string name, byte[] content, string sourceId, string etag, string? contentType = null, DateTimeOffset? modified = null, QdCompressionCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        return ServeAsync(context, name, sourceId, content.Length, modified is { } m ? TruncateToSeconds(m) : DateTimeOffset.UnixEpoch, etag, () => content, contentType, cache ?? Cache, modified.HasValue);
    }

    /// <summary>
    /// Middleware for the files of <paramref name="files"/> under <paramref name="requestPath"/>: add it right before <c>UseStaticFiles</c> with the same provider and path.
    /// A compressible file goes out compressed when the client accepts it; everything else falls through to the static file middleware. <paramref name="prepare"/> sets the
    /// headers the static files' <c>OnPrepareResponse</c> sets (<c>Cache-Control</c>), run before the answer.
    /// </summary>
    public static IApplicationBuilder UseQdStaticCompression(this IApplicationBuilder app, string requestPath, IFileProvider files, string sourceId, Action<HttpContext, IFileInfo>? prepare = null, QdCompressionCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(files);
        return app.Use(async (context, next) =>
        {
            var method = context.Request.Method;
            if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
                && context.Request.Path.StartsWithSegments(requestPath, out var rest)
                && rest.Value is { Length: > 1 } sub && !sub.Contains("..", StringComparison.Ordinal) && !sub.Contains('\\'))
            {
                var file = files.GetFileInfo(sub);
                if (file.Exists && !file.IsDirectory && IsCompressible(file.Name, file.Length))
                {
                    prepare?.Invoke(context, file);
                    if (await TryServeAsync(context, file, sourceId, null, cache)) return;
                }
            }
            await next();
        });
    }

    private static async Task<bool> ServeAsync(HttpContext context, string name, string source, long length, DateTimeOffset modified, string etag, Func<byte[]> load, string? contentType, QdCompressionCache cache, bool hasModified = true)
    {
        var request = context.Request;
        var response = context.Response;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) return false;
        if (!IsCompressible(name, length)) return false;
        if (contentType == null && !ContentTypes.TryGetContentType(name, out contentType)) return false;

        response.Headers.Append(HeaderNames.Vary, "Accept-Encoding");
        if (request.Headers.ContainsKey(HeaderNames.Range) || length > MaxLength) return false;
        var encoding = Negotiate(request.Headers.AcceptEncoding.ToString());
        if (encoding == null) return false;

        var suffix = encoding == "br" ? "-br" : "-gz";
        var encodedEtag = etag.EndsWith('"') ? etag[..^1] + suffix + "\"" : etag + suffix;
        if (request.IsNotModified(new QdValidators(encodedEtag, hasModified ? modified : null)))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            response.Headers.ETag = encodedEtag;
            if (hasModified) response.Headers.LastModified = modified.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }

        byte[] bytes;
        try
        {
            bytes = cache.GetOrAdd(source, encoding, length, modified, () => Compress(load(), encoding));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = contentType;
        response.Headers.ContentEncoding = encoding;
        response.Headers.ETag = encodedEtag;
        if (hasModified) response.Headers.LastModified = modified.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        response.ContentLength = bytes.Length;
        if (HttpMethods.IsGet(request.Method)) await response.Body.WriteAsync(bytes, context.RequestAborted);
        return true;
    }

    private static byte[] Compress(byte[] content, string encoding)
    {
        using var output = new MemoryStream();
        if (encoding == "br")
        {
            using var brotli = new BrotliStream(output, new BrotliCompressionOptions { Quality = 6 }, leaveOpen: true);
            brotli.Write(content);
        }
        else
        {
            using var gzip = new GZipStream(output, new ZLibCompressionOptions { CompressionLevel = 6 }, leaveOpen: true);
            gzip.Write(content);
        }
        return output.ToArray();
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) => new(value.Ticks - value.Ticks % TimeSpan.TicksPerSecond, value.Offset);
}
