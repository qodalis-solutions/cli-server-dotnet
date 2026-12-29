using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Formatters;
using Qodalis.Server.Expressions;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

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

/// <summary>The JSON Schema of <c>GET /schema</c>: serialized (and its ETag made) once per registry signature.</summary>
public sealed class FlowYamlSchemaCache
{
    private readonly object _lock = new();
    private (string Signature, string Text, string ETag)? _cached;

    public (string Text, string ETag) Get((JsonObject Schema, string Signature) built)
    {
        lock (_lock)
        {
            if (_cached is not { } c || c.Signature != built.Signature)
            {
                var text = built.Schema.ToJsonString();
                var etag = $"\"{Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..20]}\"";
                _cached = c = (built.Signature, text, etag);
            }
            return (c.Text, c.ETag);
        }
    }
}

/// <summary>
/// The flows API (<c>/api/v1/qd/flows</c>): thin over <see cref="FlowsService"/>, which makes every decision (permissions, limits, errors). The
/// gate is <c>flows:read</c>; the service checks <c>edit</c>, <c>publish</c> and <c>run</c> per action. A caller without a sign-in (a server
/// without authentication) is the system, who may do everything.
/// </summary>
[ApiController]
[Route(Prefix)]
[FlowsErrors]
[FlowsJson]
public sealed class FlowsController(FlowsService flows, FlowActionsService actions, FlowTasksService tasks, FlowStepsCatalogCache catalog, FlowYamlSchemaCache schema, FlowWebhooks hooks) : ControllerBase
{
    public const string Prefix = "/api/v1/qd/flows";

    /// <summary>The most a body takes (2 MB, as Node's <c>json({ limit: '2mb' })</c>).</summary>
    public const int BodyLimit = 2 * 1024 * 1024;

    /// <summary>The most the YAML routes take (256 KB).</summary>
    public const int YamlBodyLimit = 256 * 1024;

    private QdPrincipal Caller => HttpContext.GetQdPrincipal() ?? FlowsService.SystemCaller;

    private FlowQuery Query() => new()
    {
        Page = Q("page"), Size = Q("size"), Q = Q("q"), Enabled = Q("enabled"), Origin = Q("origin"), Flow = Q("flow"), Status = Q("status"), From = Q("from"), To = Q("to"), Run = Q("run"), Scope = Q("scope"), WaitingFor = Q("waitingFor"), WaitingOver = Q("waitingOver"), Debug = Q("debug"), Sort = Q("sort"),
    };

    private string? Q(string name) => Request.Query.TryGetValue(name, out var v) ? v.FirstOrDefault() : null;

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
                throw new FlowsException(413, "too_large", limit == BodyLimit ? "the body is too large" : $"the body is at most {limit / 1024} KB");
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length == 0) return [];
        JsonNode? node;
        try
        {
            node = FlowExpression.WholeNumbers(JsonNode.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length).Span));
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

    private bool NotModified(string etag) => Qodalis.Server.Http.QdHttpCacheExtensions.IsNotModified(Request, new Qodalis.Server.Abstractions.Http.QdValidators(etag));

    // ---------------------------------------------------------------- the step catalog

    /// <summary>The step catalog, with an <c>ETag</c> the Console keeps it by for the session (304 to <c>If-None-Match</c>).</summary>
    [HttpGet("steps")]
    public IActionResult Steps()
    {
        var (text, etag) = catalog.Get(flows.StepCatalog(Caller));
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = Qodalis.Server.Abstractions.Http.QdCacheControl.Revalidate;
        if (NotModified(etag)) return StatusCode(StatusCodes.Status304NotModified);
        return Content(text, "application/json");
    }

    // ---------------------------------------------------------------- YAML (literal segments: they win over {id})

    /// <summary>The JSON Schema of a flow written as YAML, built from the step types available now (<c>ETag</c> like the step catalog).</summary>
    [HttpGet("schema")]
    public IActionResult Schema()
    {
        var (text, etag) = schema.Get(flows.YamlSchema(Caller));
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = Qodalis.Server.Abstractions.Http.QdCacheControl.Revalidate;
        if (NotModified(etag)) return StatusCode(StatusCodes.Status304NotModified);
        return Content(text, "application/json");
    }

    /// <summary>Reads a text and answers <c>{ flows, errors }</c>; nothing is written.</summary>
    [HttpPost("yaml/check")]
    public async Task<IActionResult> YamlCheck(CancellationToken ct)
    {
        var body = await BodyAsync(ct, YamlBodyLimit);
        return Ok(await flows.YamlCheckAsync(Caller, Take(body, "yaml"), Take(body, "defaults"), ct));
    }

    /// <summary>YAML text of stored flows (<c>ids</c>) or of the definition in the body.</summary>
    [HttpPost("yaml")]
    public async Task<IActionResult> Yaml(CancellationToken ct)
    {
        var body = await BodyAsync(ct, YamlBodyLimit);
        return Ok(await flows.ToYamlAsync(Caller, new FlowYamlExportRequest
        {
            Ids = Take(body, "ids"), Name = Take(body, "name"), Title = Take(body, "title"), Description = Take(body, "description"), Enabled = Take(body, "enabled"), Definition = Take(body, "definition"),
        }, ct));
    }

    /// <summary>Imports the flows of a text as drafts, all or none.</summary>
    [HttpPost("import")]
    public async Task<IActionResult> Import(CancellationToken ct)
    {
        var body = await BodyAsync(ct, YamlBodyLimit);
        return Ok(await flows.ImportYamlAsync(Caller, Take(body, "yaml"), Take(body, "overwrite"), ct));
    }

    // ---------------------------------------------------------------- definition sources (flows:admin, checked by the service)

    /// <summary>The definition sources with their state: <c>[{ id, title, kind, mode, flows, lastLoadedAt?, error?, reloadable }]</c>.</summary>
    [HttpGet("sources")]
    public IActionResult Sources() => Ok(flows.ListSources(Caller));

    /// <summary>Reloads one source now: 404 for an unknown one, 409 <c>not_reloadable</c> for code, 422 <c>source_error</c> when the load fails (the previous flows stay).</summary>
    [HttpPost("sources/{id}/reload")]
    public async Task<IActionResult> ReloadSource(string id, CancellationToken ct) => Ok(await flows.ReloadSourceAsync(Caller, id, ct));

    // ---------------------------------------------------------------- custom actions (section 7a; `actions` is a reserved flow name)

    [HttpGet("actions")]
    public async Task<IActionResult> Actions(CancellationToken ct) => Ok(await actions.ListAsync(Caller, Query(), ct));

    [HttpPost("actions/validate")]
    public async Task<IActionResult> ValidateAction(CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        return Ok(new { issues = await actions.ValidateAsync(Caller, new FlowActionRequest { Definition = Take(body, "definition") }) });
    }

    [HttpPost("actions")]
    public async Task<IActionResult> CreateAction(CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        return StatusCode(StatusCodes.Status201Created, await actions.CreateAsync(Caller, new FlowActionRequest { Definition = Take(body, "definition") }, ct));
    }

    [HttpGet("actions/{id}")]
    public async Task<IActionResult> GetAction(string id, CancellationToken ct) => Ok(await actions.GetAsync(Caller, id, ct));

    [HttpPut("actions/{id}")]
    public async Task<IActionResult> UpdateAction(string id, CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        return Ok(await actions.UpdateAsync(Caller, id, new FlowActionRequest { Definition = Take(body, "definition"), ExpectedRevision = Take(body, "expectedRevision") }, ct));
    }

    [HttpDelete("actions/{id}")]
    public async Task<IActionResult> DeleteAction(string id, CancellationToken ct)
    {
        await actions.RemoveAsync(Caller, id, Flag(Q("force")), ct);
        return NoContent();
    }

    [HttpPost("actions/{id}/test")]
    public async Task<IActionResult> TestAction(string id, CancellationToken ct)
    {
        var body = await BodyAsync(ct);
        return Ok((await actions.TestAsync(Caller, id, Take(body, "input"), ct)).ToJson());
    }

    // ---------------------------------------------------------------- tasks for people (section 7c; `tasks` is a reserved flow name; permission flows:tasks)

    [HttpGet("tasks")]
    public async Task<IActionResult> Tasks(CancellationToken ct) => Ok(await tasks.ListAsync(Caller, Query(), ct));

    [HttpGet("tasks/count")]
    public async Task<IActionResult> TaskCount(CancellationToken ct) => Ok(await tasks.CountAsync(Caller, ct));

    [HttpGet("tasks/{id}")]
    public async Task<IActionResult> GetTask(string id, CancellationToken ct) => Ok(await tasks.GetAsync(Caller, id, ct));

    [HttpPost("tasks/{id}/claim")]
    public async Task<IActionResult> ClaimTask(string id, CancellationToken ct) => Ok(await tasks.ClaimAsync(Caller, id, ct));

    [HttpPost("tasks/{id}/release")]
    public async Task<IActionResult> ReleaseTask(string id, CancellationToken ct) => Ok(await tasks.ReleaseAsync(Caller, id, ct));

    [HttpPost("tasks/{id}/complete")]
    public async Task<IActionResult> CompleteTask(string id, CancellationToken ct) => Ok(await tasks.CompleteAsync(Caller, id, await BodyAsync(ct), ct));

    [HttpPost("tasks/{id}/reassign")]
    public async Task<IActionResult> ReassignTask(string id, CancellationToken ct) => Ok(await tasks.ReassignAsync(Caller, id, await BodyAsync(ct), ct));

    [HttpPost("tasks/{id}/cancel")]
    public async Task<IActionResult> CancelTask(string id, CancellationToken ct) => Ok(await tasks.CancelAsync(Caller, id, ct));

    // ---------------------------------------------------------------- runs

    [HttpGet("stats")]
    public async Task<IActionResult> Stats(CancellationToken ct) => Ok(await flows.StatsAsync(Caller, Request.Query.TryGetValue("range", out var range) ? range.ToArray()! : null, ct));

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

    /// <summary>The debugger's answer to a paused run: <c>{ action: step | continue | stop, breakpoints?, mocks? }</c> (23.3).</summary>
    [HttpPost("runs/{id}/debug")]
    public async Task<IActionResult> Debug(string id, CancellationToken ct) => Ok(await flows.DebugActionAsync(Caller, id, await BodyAsync(ct), ct));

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

    /// <summary>The token of the flow's webhook trigger: only for who may edit the flow (it is the credential).</summary>
    private async Task<object> HookAsync(string id, bool rotate, CancellationToken ct)
    {
        var caller = Caller;
        if (!caller.Can(FlowsPermissions.Edit)) throw FlowsException.Forbidden(FlowsPermissions.Edit);
        var flow = await flows.GetAsync(caller, id, ct);
        var trigger = (flow.Definition?["nodes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(n => FlowModel.Text(n, "id") == FlowModel.TriggerNodeId);
        if (FlowModel.Text(trigger, "type") != "trigger.webhook") throw FlowsException.InvalidField("trigger", "the flow has no webhook trigger");
        var token = rotate ? await hooks.RotateAsync(flow.Id, ct) : await hooks.TokenOfAsync(flow.Id, ct);
        var path = $"{FlowWebhooks.Prefix}/{token}";
        // `url` is what a caller posts to: the address this request came in on (behind a proxy, the forwarded headers middleware sets the scheme and host)
        var secret = (trigger?["config"] as JsonObject)?["secret"];
        return new { token, path, url = $"{Request.Scheme}://{Request.Host}{path}", signed = FlowExpression.IsTruthy(secret) };
    }

    [HttpGet("{id}/webhook")]
    public async Task<IActionResult> Webhook(string id, CancellationToken ct) => Ok(await HookAsync(id, false, ct));

    [HttpPost("{id}/webhook/rotate")]
    public async Task<IActionResult> RotateWebhook(string id, CancellationToken ct) => Ok(await HookAsync(id, true, ct));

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
        return Ok(await flows.PublishWithIssuesAsync(Caller, id, Take(body, "note"), ct));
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
        string? Text(string field)
        {
            var v = body[field];
            if (v == null) return null;
            return FlowExpression.IsString(v, out var s) ? s : throw FlowsException.InvalidField(field, $"{field} must be text");
        }
        var runId = await flows.StartRunAsync(id, new FlowRunRequest
        {
            Input = Take(body, "input"), Version = version, Draft = draft, FromRun = Text("fromRun"), Debug = body["debug"] is JsonValue dbg && dbg.TryGetValue<bool>(out var on) && on,
            Pause = Take(body, "pause"), Breakpoints = Take(body, "breakpoints"), Mocks = Take(body, "mocks"),
        }, Caller, ct: ct);
        return StatusCode(StatusCodes.Status202Accepted, new { runId });
    }
}
