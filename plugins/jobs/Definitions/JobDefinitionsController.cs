using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Plugin.Jobs.Definitions;

/// <summary>Answers a <see cref="JobDefinitionException"/> with its status and <c>{ error, message, field?, ...details }</c>.</summary>
internal sealed class JobDefinitionErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not JobDefinitionException ex) return;
        context.Result = new ContentResult { Content = ex.ToBody().ToJsonString(), ContentType = "application/json", StatusCode = ex.Status };
        context.ExceptionHandled = true;
    }
}

/// <summary>
/// The API of section 17 (<c>/api/v1/qcli/jobs/definitions</c>) over <see cref="JobDefinitionsService"/>: thin, every decision (permissions, limits, errors) is the service's. The
/// gate is <c>jobs:read</c>; the service checks <c>jobs:edit</c> for the writes and <c>jobs:manage</c> for a test. A caller without a sign-in (a server without authentication) is the system.
/// </summary>
[ApiController]
[Route(Prefix)]
[JobDefinitionErrors]
public sealed class JobDefinitionsController(JobDefinitionsService jobs) : ControllerBase
{
    public const string Prefix = "/api/v1/qcli/jobs/definitions";

    /// <summary>The most a body takes (2 MB).</summary>
    public const int BodyLimit = 2 * 1024 * 1024;

    /// <summary>The most the YAML routes take (256 KB).</summary>
    public const int YamlBodyLimit = 256 * 1024;

    private CliPrincipal Caller => HttpContext.GetCliPrincipal() ?? JobDefinitionsService.SystemCaller;

    private string? Q(string name) => Request.Query.TryGetValue(name, out var v) ? v.FirstOrDefault() : null;

    private JobQuery Query() => new() { Page = Q("page"), Size = Q("size"), Q = Q("q"), Origin = Q("origin") };

    private static ContentResult Json(JsonNode value, int status = 200) => new() { Content = value.ToJsonString(), ContentType = "application/json", StatusCode = status };

    /// <summary>The JSON object of the body: {} without one or for anything but an object (a body that is not JSON is 400, one over the limit 413).</summary>
    private async Task<JsonObject> BodyAsync(CancellationToken ct, int limit = BodyLimit)
    {
        if (!Request.HasJsonContentType()) return [];
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await Request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > limit)
                throw new JobDefinitionException(413, "too_large", limit == BodyLimit ? "the body is too large" : $"the body is at most {limit / 1024} KB");
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length == 0) return [];
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length).Span);
        }
        catch (JsonException)
        {
            throw new JobDefinitionException(400, "invalid_json", "the body is not valid JSON");
        }
        if (node is JsonValue) throw new JobDefinitionException(400, "invalid_json", "the body is not valid JSON");
        return node as JsonObject ?? [];
    }

    private static JsonNode? Take(JsonObject body, string name) => body[name]?.DeepClone();

    /// <summary>A version number of a path: a whole number, else -1 (there is no such version).</summary>
    private static int VersionOf(string value) => value.Length > 0 && value.All(char.IsAsciiDigit) && int.TryParse(value, out var n) ? n : -1;

    private bool NotModified(string etag)
    {
        var given = Request.Headers.IfNoneMatch.ToString();
        return given.Length > 0 && given.Split(',').Select(t => t.Trim()).Any(t => t == etag || t == $"W/{etag}" || t == "*");
    }

    // ---------------------------------------------------------------- literal segments first: they win over {id}

    /// <summary>The schema depends on the server (flows installed, their steps): the <c>ETag</c> follows its content.</summary>
    [HttpGet("schema")]
    public IActionResult Schema()
    {
        var text = jobs.Schema(Caller).ToJsonString();
        var etag = $"\"{Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..20]}\"";
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = "private, max-age=0, must-revalidate";
        if (NotModified(etag)) return StatusCode(StatusCodes.Status304NotModified);
        return Content(text, "application/json");
    }

    [HttpPost("yaml/check")]
    public async Task<IActionResult> YamlCheck(CancellationToken ct)
    {
        var body = await BodyAsync(ct, YamlBodyLimit);
        return Json(jobs.YamlCheck(Caller, Take(body, "yaml")));
    }

    [HttpPost("yaml")]
    public async Task<IActionResult> Yaml(CancellationToken ct)
    {
        var body = await BodyAsync(ct, YamlBodyLimit);
        return Json(new JsonObject { ["yaml"] = await jobs.ToYamlAsync(Caller, Take(body, "ids"), Take(body, "definition"), ct) });
    }

    [HttpPost("import")]
    public async Task<IActionResult> Import(CancellationToken ct)
    {
        var body = await BodyAsync(ct, YamlBodyLimit);
        return Json(await jobs.ImportYamlAsync(Caller, Take(body, "yaml"), Take(body, "overwrite"), ct), 201);
    }

    // ---------------------------------------------------------------- jobs

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) => Json(await jobs.ListAsync(Caller, Query(), ct));

    [HttpPost]
    public async Task<IActionResult> Create(CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        return Json((await jobs.CreateAsync(Caller, Take(body, "definition"), ct)).ToJson(), 201);
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken ct) => Json((await jobs.GetAsync(Caller, id, ct)).ToJson());

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(string id, CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        return Json((await jobs.UpdateAsync(Caller, id, Take(body, "definition"), Take(body, "expectedRevision"), ct)).ToJson());
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        await jobs.RemoveAsync(Caller, id, ct);
        return NoContent();
    }

    [HttpPost("{id}/test")]
    public async Task<IActionResult> Test(string id, CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        return Json((await jobs.TestAsync(Caller, id, Take(body, "params"), ct)).ToJson());
    }

    [HttpGet("{id}/versions")]
    public async Task<IActionResult> Versions(string id, CancellationToken ct) => Json(await jobs.VersionsAsync(Caller, id, Query(), ct));

    [HttpGet("{id}/versions/{n}")]
    public async Task<IActionResult> Version(string id, string n, CancellationToken ct)
    {
        var version = VersionOf(n);
        if (version < 0) throw JobDefinitionException.NotFound("version");
        return Json(await jobs.VersionAsync(Caller, id, version, ct));
    }

    [HttpPost("{id}/versions/{n}/restore")]
    public async Task<IActionResult> Restore(string id, string n, CancellationToken ct)
    {
        var version = VersionOf(n);
        if (version < 0) throw JobDefinitionException.NotFound("version");
        return Json((await jobs.RestoreAsync(Caller, id, version, ct)).ToJson());
    }
}
