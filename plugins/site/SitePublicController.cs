using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.WebUtilities;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The public routes at <c>/api/qd/site/public</c> (anonymous: <c>AddPublicRoute</c>): the uploads of a site and the form posts of its pages.
/// <c>GET|HEAD /media/{id}/{fileName}</c>: the linked file, read from the file storage by id (the file name is only for the address): <c>ETag</c>, <c>Accept-Ranges</c>, one range (206), <c>nosniff</c>, <c>Content-Security-Policy: default-src 'none'; sandbox</c>, <c>Cache-Control: public, max-age=31536000, immutable</c> only when <c>?v=</c> is the first 8 letters and digits of the file's current etag, else <c>max-age=300</c>; 404 when the id is unknown or the file is missing.
/// <c>POST /forms/{formId}</c>: <c>application/x-www-form-urlencoded</c> or JSON, at most 64 KB. A browser form gets <c>303</c> back to the page (<c>#&lt;block&gt;-sent</c> or <c>#&lt;block&gt;-error</c>);
/// a request with <c>Accept: application/json</c> gets <c>201 { "ok": true }</c> or <c>{ error, code, field? }</c> with 400 / 429.
/// </summary>
[ApiController]
[Route(Prefix)]
[SiteErrors]
[SiteRawBody]
[SitePublicCors]
public sealed class SitePublicController(SiteService site) : ControllerBase
{
    public const string Prefix = SiteConstants.PublicPrefix;

    private const int MaxFormParameters = 200;

    private static readonly System.Text.RegularExpressions.Regex BlockId = new(@"^[A-Za-z0-9_-]{1,32}\z", System.Text.RegularExpressions.RegexOptions.Compiled, SiteRegex.Timeout);

    [AcceptVerbs("GET", "HEAD", Route = "media/{id}/{fileName}")]
    public async Task<IActionResult> Media(string id, string fileName, CancellationToken ct)
    {
        // the visitor going away ends the wait (the lookup itself takes no token)
        var found = await site.OpenMediaAsync(id).WaitAsync(ct);
        if (found == null) return SiteHttp.Json(new JsonObject { ["error"] = "not found", ["code"] = "not_found" }, 404);
        var media = found.Media;
        var quoted = $"\"{media.Etag}\"";
        // `?v=` names the version of the file the address was built for: only then may it be cached for good
        var current = Request.Query.TryGetValue("v", out var v) && v.Count == 1 && v[0] == SiteService.EtagPrefix(media.Etag);
        Response.ContentType = media.ContentType;
        Response.Headers.AcceptRanges = "bytes";
        Response.Headers.CacheControl = current ? "public, max-age=31536000, immutable" : "public, max-age=300";
        Response.Headers.XContentTypeOptions = "nosniff";
        // An SVG is a document that can hold scripts and styles: it is shown only in an image, and as a page of its own it is sandboxed and empty (what the file holds now may differ from what was checked)
        Response.Headers.ContentSecurityPolicy = media.ContentType == "image/svg+xml" ? "sandbox; default-src 'none'; style-src 'unsafe-inline'" : "default-src 'none'; sandbox";
        Response.Headers.ETag = quoted;
        if (Qodalis.Server.FileSystem.FsHttp.EtagMatches(Request.Headers.IfNoneMatch.FirstOrDefault(), media.Etag)) return StatusCode(StatusCodes.Status304NotModified);
        // If-Range: the range applies only while the file is the one the caller has
        var ifRange = Request.Headers.IfRange.FirstOrDefault();
        var rangeHeader = ifRange != null && ifRange != quoted ? null : Request.Headers.Range.FirstOrDefault();
        var range = Qodalis.Server.FileSystem.FsHttp.ParseRange(rangeHeader, media.Size);
        if (range.Kind == "unsatisfiable")
        {
            Response.Headers["Content-Range"] = $"bytes */{media.Size}";
            return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
        }
        long start = 0, end = media.Size - 1;
        if (range.Kind == "range")
        {
            (start, end) = (range.Start, range.End);
            Response.StatusCode = StatusCodes.Status206PartialContent;
            Response.Headers["Content-Range"] = $"bytes {start}-{end}/{media.Size}";
        }
        Response.ContentLength = media.Size == 0 ? 0 : end - start + 1;
        if (HttpMethods.IsHead(Request.Method) || media.Size == 0) return new EmptyResult();
        await using var stream = await found.Read(start, end, ct);
        await stream.CopyToAsync(Response.Body, ct);
        return new EmptyResult();
    }

    /// <summary>
    /// A press of a button that starts a flow: a browser form gets 303 back (the message in a short-lived cookie), a script gets JSON <c>{ ok, message, redirect }</c>; a refusal that is not the visitor's mistake
    /// is the one generic body <c>{ ok: false, message, redirect: null, code: "refused" }</c>. A site in maintenance answers 503 with <c>Retry-After</c>.
    /// </summary>
    [HttpPost("sites/{siteId}/actions/{actionId}")]
    public async Task<IActionResult> PressAction(string siteId, string actionId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (await site.InMaintenanceAsync(siteId, ct))
        {
            Response.Headers.RetryAfter = "300";
            return SiteHttp.Json(new JsonObject { ["error"] = "the site is in maintenance; try again later", ["code"] = "maintenance" }, 503);
        }
        var body = await ReadFormAsync(ct);
        // the scheme and host as the host application sees them (a forged X-Forwarded-Host is ignored), as the page policy takes them
        var (askedScheme, askedHost) = await SiteServing.ResolveOriginAsync(HttpContext);
        var outcome = await site.PressAsync(siteId, actionId, body, new PressRequest
        {
            Ip = HttpContext.Connection.RemoteIpAddress?.ToString(),
            Origin = Request.Headers.Origin.ToString(),
            Referer = Request.Headers.Referer.ToString(),
            Host = askedHost,
            Scheme = askedScheme,
            UserAgent = Request.Headers.UserAgent.ToString(),
            Language = Request.Headers.AcceptLanguage.ToString(),
            ForwardedUntrusted = Request.Headers.ContainsKey("X-Forwarded-For") && !SiteHttp.TrustsProxy(HttpContext),
        }, ct);
        if (Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            var json = new JsonObject { ["ok"] = outcome.Ok, ["message"] = outcome.Message, ["redirect"] = outcome.Redirect };
            if (!outcome.Ok) json["code"] = outcome.Code;
            return SiteHttp.Json(json, outcome.Status);
        }
        // without a script the message travels in a cookie the page may show (30 seconds, the site's own path)
        Response.Headers.Append("Set-Cookie", $"qs_action={(outcome.Ok ? "ok" : "fail")}:{Uri.EscapeDataString(outcome.Message)}; Path={(outcome.Site.PathPrefix.Length > 0 ? outcome.Site.PathPrefix : "/")}; Max-Age=30; SameSite=Lax{(Request.IsHttps ? "; Secure" : "")}");
        // the browser goes to a page of this site the live version has (or the front page), never anywhere else
        return See(outcome.Ok && outcome.Redirect != null ? outcome.Redirect : SiteService.BackTo(outcome));
    }

    [HttpPost("forms/{formId}")]
    public async Task<IActionResult> SubmitForm(string formId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var wantsJson = Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);
        // A site in maintenance takes no posts: 503 with Retry-After whatever the client accepts (a browser form is not sent back to the page), nothing stored
        if (await site.Store.GetFormAsync(formId, ct) is { } known && await site.InMaintenanceAsync(known.SiteId, ct))
        {
            Response.Headers.RetryAfter = "300";
            return SiteHttp.Json(new JsonObject { ["error"] = "the site is in maintenance; try again later", ["code"] = "maintenance" }, 503);
        }
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var body = await ReadFormAsync(ct);
        SiteFormResult outcome;
        try
        {
            outcome = await site.SubmitFormAsync(formId, body, ip, ct);
        }
        catch (SiteException ex) when (ex.Status != 404 && !wantsJson)
        {
            // a browser form goes back to the page with the error message shown
            var form = await site.Store.GetFormAsync(formId, ct);
            var found = form != null ? await site.Store.GetSiteAsync(form.SiteId, ct) : null;
            if (found == null) throw;
            var block = SiteValidation.AsString(body["_block"]) ?? "";
            var page = SiteValidation.AsString(body["_page"]) ?? "";
            return See(await site.RedirectAfterFormAsync(found, page, BlockId.IsMatch(block) ? block : null, false, ct));
        }
        if (wantsJson) return SiteHttp.Json(new JsonObject { ["ok"] = true }, 201);
        return See(await site.RedirectAfterFormAsync(outcome.Site, outcome.PagePath, outcome.BlockId, true, ct));
    }

    /// <summary>303 to an address of this server: a path that could mean another host is sent as <c>/</c>.</summary>
    private IActionResult See(string location)
    {
        var hash = location.IndexOf('#');
        var path = hash < 0 ? location : location[..hash];
        if (!SiteServing.IsSafeInternalLocation(path)) location = "/" + (hash < 0 ? "" : location[hash..]);
        Response.Headers.Location = SiteLocation.Encode(location);
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    /// <summary>
    /// The posted fields, as Node reads them: a declared <c>Content-Length</c> over 64 KB is 413 <c>too_large</c> before the body is read; a JSON object (64 KB) or
    /// <c>application/x-www-form-urlencoded</c> (64 KB, 200 parameters; more is 413). Any other body leaves the fields empty. The service reads only the form's declared fields.
    /// </summary>
    private async Task<JsonObject> ReadFormAsync(CancellationToken ct)
    {
        if (Request.ContentLength > SiteLimits.MaxFormBodyBytes) throw new SiteException("the body is too large", 413, null, "too_large");
        var type = Request.ContentType ?? "";
        var json = type.Contains("json", StringComparison.OrdinalIgnoreCase);
        var urlencoded = type.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);
        var multipart = type.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase);
        if (!json && !urlencoded && !multipart) return new JsonObject();
        var bytes = await SiteHttp.ReadBodyAsync(Request, SiteLimits.MaxFormBodyBytes, ct);
        if (bytes.Length == 0) return new JsonObject();
        if (json)
        {
            // a script posting JSON: an object, values as sent (null is an empty value); the body parser only takes an object or an array
            try { return SiteDocuments.Parse(Encoding.UTF8.GetString(bytes)) as JsonObject ?? new JsonObject(); }
            catch (System.Text.Json.JsonException) { throw new SiteException("the body is not valid JSON", 400, null, "invalid"); }
        }
        if (multipart) return await ReadMultipartAsync(bytes, ct);
        // body-parser counts parameters as one more than the `&` signs, however many names are alike
        if (bytes.Count(b => b == (byte)'&') + 1 > MaxFormParameters) throw new SiteException("the body is too large", 413, null, "too_large");
        var parsed = QueryHelpers.ParseQuery(Encoding.UTF8.GetString(bytes));
        return SiteService.FormBody(parsed.Select(p => new KeyValuePair<string, string[]>(p.Key, p.Value.Select(v => v ?? "").ToArray())));
    }

    /// <summary>
    /// A <c>multipart/form-data</c> body (the page's script posts <c>FormData</c> with <c>fetch</c>): its text fields are read like the urlencoded ones (the same 64 KB, 200 fields, as Node's <c>multer().none()</c>);
    /// a part with a file is refused 400 <c>invalid</c>.
    /// </summary>
    private async Task<JsonObject> ReadMultipartAsync(byte[] bytes, CancellationToken ct)
    {
        var boundary = Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(Request.ContentType, out var media) ? Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(media.Boundary).ToString() : "";
        if (boundary.Length == 0) throw new SiteException("the body is not valid multipart", 400, null, "invalid");
        var fields = new List<KeyValuePair<string, string[]>>();
        try
        {
            var reader = new Microsoft.AspNetCore.WebUtilities.MultipartReader(boundary, new MemoryStream(bytes));
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (fields.Count >= MaxFormParameters) throw new SiteException("the body is too large", 413, null, "too_large");
                var disposition = Microsoft.Net.Http.Headers.ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var d) ? d : null;
                if (disposition == null || !disposition.DispositionType.Equals("form-data")) continue;
                if (disposition.FileName.HasValue || disposition.FileNameStar.HasValue) throw new SiteException("files are not accepted here", 400, null, "invalid");
                using var text = new StreamReader(section.Body, Encoding.UTF8);
                fields.Add(new(Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(disposition.Name).ToString(), [await text.ReadToEndAsync(ct)]));
            }
        }
        catch (InvalidDataException) { throw new SiteException("the body is not valid multipart", 400, null, "invalid"); }
        return SiteService.FormBody(fields.GroupBy(f => f.Key).Select(g => new KeyValuePair<string, string[]>(g.Key, g.SelectMany(f => f.Value).ToArray())));
    }

    [AcceptVerbs("GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", Route = "{**rest}")]
    public IActionResult NotFoundRoute() => SiteHttp.Json(new JsonObject { ["error"] = "not found", ["code"] = "not_found" }, 404);
}

/// <summary>The anonymous routes carry no credentials, so a sandboxed page of a site (no origin of its own) may read them: <c>Access-Control-Allow-Origin: *</c>.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class SitePublicCorsAttribute : ActionFilterAttribute
{
    public override void OnActionExecuting(ActionExecutingContext context) => context.HttpContext.Response.Headers.AccessControlAllowOrigin = "*";
}
