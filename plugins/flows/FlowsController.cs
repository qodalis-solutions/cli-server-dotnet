using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Formatters;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>Answers a <see cref="FlowsException"/> with its status and <c>{ error, message, field?, ...details }</c>.</summary>
internal sealed class FlowsErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not FlowsException ex) return;
        context.Result = new ContentResult { Content = ex.ToBody().ToJsonString(), ContentType = "application/json", StatusCode = ex.Status };
        context.ExceptionHandled = true;
    }
}

/// <summary>
/// Writes the controller's objects with the plugin's own JSON options (camelCase, nulls kept unless a member says otherwise) whatever the host
/// configured (<c>AddJsonOptions</c> may drop nulls or rename properties): the API's shape is the same on every server.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class FlowsJsonAttribute : ResultFilterAttribute
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    private static readonly SystemTextJsonOutputFormatter Formatter = new(Options);

    public override void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is ObjectResult result)
        {
            result.Formatters.Clear();
            result.Formatters.Add(Formatter);
        }
    }
}

/// <summary>The step catalog of <c>GET /steps</c>: built (and its ETag) once per registry signature.</summary>
public sealed class FlowStepsCatalogCache(FlowStepRegistry registry)
{
    private readonly object _lock = new();
    private (string Signature, string Text, string ETag)? _cached;

    public (string Text, string ETag) Get(IReadOnlyList<FlowStepCatalogEntry> entries)
    {
        var signature = registry.Signature();
        lock (_lock)
        {
            if (_cached is not { } c || c.Signature != signature)
            {
                var text = JsonSerializer.Serialize(entries, FlowsJsonAttribute.Options);
                var etag = $"\"{Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..20]}\"";
                _cached = c = (signature, text, etag);
            }
            return (c.Text, c.ETag);
        }
    }
}

/// <summary>
/// The flows API (<c>/api/v1/qcli/flows</c>): thin over <see cref="FlowsService"/>, which makes every decision (permissions, limits, errors). The
/// gate is <c>flows:read</c>; the service checks <c>edit</c>, <c>publish</c> and <c>run</c> per action. A caller without a sign-in (a server
/// without authentication) is the system, who may do everything.
/// </summary>
[ApiController]
[Route(Prefix)]
[FlowsErrors]
[FlowsJson]
public sealed class FlowsController(FlowsService flows, FlowStepsCatalogCache catalog) : ControllerBase
{
    public const string Prefix = "/api/v1/qcli/flows";

    /// <summary>The most a body takes (2 MB, as Node's <c>json({ limit: '2mb' })</c>).</summary>
    public const int BodyLimit = 2 * 1024 * 1024;

    private CliPrincipal Caller => HttpContext.GetCliPrincipal() ?? FlowsService.SystemCaller;

    private FlowQuery Query() => new()
    {
        Page = Q("page"), Size = Q("size"), Q = Q("q"), Enabled = Q("enabled"), Origin = Q("origin"), Flow = Q("flow"), Status = Q("status"), From = Q("from"), To = Q("to"),
    };

    private string? Q(string name) => Request.Query.TryGetValue(name, out var v) ? v.FirstOrDefault() : null;

    /// <summary>The JSON object of the body: {} without one or for anything but an object (a body that is not JSON is 400, one over the limit 413).</summary>
    private async Task<JsonObject> BodyAsync(CancellationToken ct)
    {
        if (!Request.HasJsonContentType()) return [];
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await Request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > BodyLimit) throw new FlowsException(413, "too_large", "the body is too large");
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
            throw new FlowsException(400, "invalid_json", "the body is not valid JSON");
        }
        if (node is JsonValue) throw new FlowsException(400, "invalid_json", "the body is not valid JSON");
        return node as JsonObject ?? [];
    }

    /// <summary>A member of the body as a node of its own (a node that has a parent cannot be put in another object).</summary>
    private static JsonNode? Take(JsonObject body, string name) => body[name]?.DeepClone();

    /// <summary>A version number of a path: a whole number, else -1 (there is no such version).</summary>
    private static int VersionOf(string value) => value.Length > 0 && value.All(char.IsAsciiDigit) && int.TryParse(value, out var n) ? n : -1;

    private static bool Flag(string? value) => value is "true" or "1";

    // ---------------------------------------------------------------- the step catalog

    /// <summary>The step catalog, with an <c>ETag</c> the Console keeps it by for the session (304 to <c>If-None-Match</c>).</summary>
    [HttpGet("steps")]
    public IActionResult Steps()
    {
        var (text, etag) = catalog.Get(flows.StepCatalog(Caller));
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = "private, max-age=0, must-revalidate";
        var given = Request.Headers.IfNoneMatch.ToString();
        if (given.Length > 0 && given.Split(',').Select(t => t.Trim()).Any(t => t == etag || t == $"W/{etag}" || t == "*")) return StatusCode(StatusCodes.Status304NotModified);
        return Content(text, "application/json");
    }

    // ---------------------------------------------------------------- runs

    [HttpGet("runs")]
    public async Task<IActionResult> Runs(CancellationToken ct) => Ok(await flows.RunsAsync(Caller, Query(), ct));

    [HttpGet("runs/{id}")]
    public async Task<IActionResult> Run(string id, CancellationToken ct) => Ok(await flows.RunAsync(Caller, id, ct));

    [HttpGet("runs/{id}/steps")]
    public async Task<IActionResult> RunSteps(string id, CancellationToken ct) => Ok(await flows.StepsAsync(Caller, id, Query(), ct));

    [HttpPost("runs/{id}/cancel")]
    public async Task<IActionResult> Cancel(string id, CancellationToken ct)
    {
        await flows.CancelAsync(Caller, id, ct);
        return Ok(new { runId = id, cancelRequested = true });
    }

    [HttpPost("runs/{id}/retry")]
    public async Task<IActionResult> Retry(string id, CancellationToken ct)
    {
        await flows.RetryAsync(Caller, id, ct);
        return Ok(new { runId = id });
    }

    // ---------------------------------------------------------------- flows

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct) => Ok(await flows.ListAsync(Caller, Query(), ct));

    [HttpPost]
    public async Task<IActionResult> Create(CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        var created = await flows.CreateAsync(Caller, new FlowCreateRequest
        {
            Name = Take(body, "name"), Title = Take(body, "title"), Description = Take(body, "description"), Definition = Take(body, "definition"),
        }, ct: ct);
        return StatusCode(StatusCodes.Status201Created, created);
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken ct) => Ok(await flows.GetAsync(Caller, id, ct));

    [HttpPut("{id}")]
    public async Task<IActionResult> Save(string id, CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        return Ok(await flows.SaveDraftAsync(Caller, id, new FlowSaveRequest
        {
            Title = Take(body, "title"), Description = Take(body, "description"), Definition = Take(body, "definition"), ExpectedRevision = Take(body, "expectedRevision"),
        }, ct: ct));
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Remove(string id, CancellationToken ct)
    {
        await flows.RemoveAsync(Caller, id, Flag(Q("force")), ct);
        return NoContent();
    }

    [HttpPost("{id}/duplicate")]
    public async Task<IActionResult> Duplicate(string id, CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        return StatusCode(StatusCodes.Status201Created, await flows.DuplicateAsync(Caller, id, new FlowDuplicateRequest { Name = Take(body, "name"), Title = Take(body, "title") }, ct));
    }

    [HttpPost("{id}/validate")]
    public async Task<IActionResult> Validate(string id, CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        return Ok(await flows.ValidateAsync(Caller, id, Take(body, "definition"), ct));
    }

    [HttpPost("{id}/publish")]
    public async Task<IActionResult> Publish(string id, CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        return Ok(new { version = await flows.PublishAsync(Caller, id, Take(body, "note"), ct) });
    }

    [HttpPost("{id}/enable")]
    public async Task<IActionResult> Enable(string id, CancellationToken ct) => Ok(await flows.SetEnabledAsync(Caller, id, true, ct));

    [HttpPost("{id}/disable")]
    public async Task<IActionResult> Disable(string id, CancellationToken ct) => Ok(await flows.SetEnabledAsync(Caller, id, false, ct));

    [HttpGet("{id}/versions")]
    public async Task<IActionResult> Versions(string id, CancellationToken ct) => Ok(await flows.VersionsAsync(Caller, id, Query(), ct));

    [HttpGet("{id}/versions/{n}")]
    public async Task<IActionResult> Version(string id, string n, CancellationToken ct) => Ok(await flows.VersionAsync(Caller, id, VersionOf(n), ct));

    [HttpPost("{id}/versions/{n}/restore")]
    public async Task<IActionResult> Restore(string id, string n, CancellationToken ct) => Ok(await flows.RestoreAsync(Caller, id, VersionOf(n), ct));

    /// <summary>Starts a run: <c>{ input?, version?: number | "draft" }</c> (default the published version); 202 with <c>{ runId }</c>.</summary>
    [HttpPost("{id}/run")]
    public async Task<IActionResult> StartRun(string id, CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        int? version = null;
        var draft = false;
        var given = body["version"];
        if (given != null)
        {
            if (given is JsonValue value && value.TryGetValue<string>(out var text) && text == "draft") draft = true;
            else if (given is JsonValue number && number.TryGetValue<double>(out var d) && d == Math.Floor(d) && Math.Abs(d) <= int.MaxValue) version = (int)d;
            else throw FlowsException.InvalidField("version", "version must be a version number or 'draft'");
        }
        var runId = await flows.StartRunAsync(id, new FlowRunRequest { Input = Take(body, "input"), Version = version, Draft = draft }, Caller, ct: ct);
        return StatusCode(StatusCodes.Status202Accepted, new { runId });
    }
}
