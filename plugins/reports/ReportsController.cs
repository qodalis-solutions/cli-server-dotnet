using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Formatters;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Plugin.Reports;

/// <summary>Answers a <see cref="ReportException"/> as <c>{ error, code, ...extra }</c> with its status.</summary>
internal sealed class ReportsErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not ReportException ex) return;
        context.Result = new JsonResult(ex.ToBody(), ReportsJson.Options) { StatusCode = ex.Status };
        context.ExceptionHandled = true;
    }
}

/// <summary>Writes the controller's objects with the plugin's own JSON options whatever the host configured.</summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class ReportsJsonAttribute : ResultFilterAttribute
{
    private static readonly SystemTextJsonOutputFormatter Formatter = new(ReportsJson.Options);

    public override void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is ObjectResult result)
        {
            result.Formatters.Clear();
            result.Formatters.Add(Formatter);
        }
    }
}

internal static class ReportsHttp
{
    public static ReportsCaller CallerOf(HttpContext http) => ReportsCaller.Of(http.GetCliPrincipal(), http.Connection.RemoteIpAddress?.ToString());

    public static FileContentResult Send(ExportedFile file, HttpResponse response)
    {
        var ascii = new string(file.Name.Select(c => c is < ' ' or > '~' or '"' or '\\' ? '_' : c).ToArray());
        response.Headers.ContentDisposition = $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(file.Name)}";
        response.Headers.CacheControl = "private, no-store";
        return new FileContentResult(file.Bytes, file.ContentType);
    }

    /// <summary>The file, or 202 with the handed-off run's <c>{ runId, reportId, status, format }</c>.</summary>
    public static IActionResult SendOrQueue(ExportOutcome outcome, HttpResponse response) =>
        outcome.Queued is { } q ? new JsonResult(new { q.RunId, q.ReportId, q.Status, q.Format }, ReportsJson.Options) { StatusCode = 202 } : Send(outcome.File!, response);

    public static ReportExportOptions Options(string? dataset, string? block, string? separator)
    {
        var o = new ReportExportOptions();
        if (!string.IsNullOrEmpty(dataset)) o["dataset"] = dataset;
        if (!string.IsNullOrEmpty(block)) o["block"] = block;
        if (!string.IsNullOrEmpty(separator)) o["separator"] = separator;
        return o;
    }

    public static Dictionary<string, object?> ParamsOf(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try
        {
            if (JsonNode.Parse(json) is JsonObject o) return ReportsService.ParamsOf(o);
        }
        catch (JsonException)
        {
        }
        throw ReportException.Of("invalid_parameter", "params must be a JSON object", ("parameter", "params"));
    }
}

/// <summary>The reports admin API (<c>/api/v1/qcli/reports</c>): reports, runs, exports, links, schedules and favorites (contract section 11).</summary>
[ApiController]
[Route(Prefix)]
[ReportsErrors]
[ReportsJson]
public sealed class ReportsController(ReportsService service) : ControllerBase
{
    public const string Prefix = "/api/v1/qcli/reports";

    private ReportsCaller Caller => ReportsHttp.CallerOf(HttpContext);

    [HttpGet("")]
    public async Task<IActionResult> List([FromQuery] string? q, [FromQuery] string? category, [FromQuery] string? origin, [FromQuery] bool favorite, [FromQuery] int? page, [FromQuery] int? size, CancellationToken ct)
    {
        var (items, total) = await service.ListReportsAsync(q, category, origin, favorite, page, size, Caller, ct);
        return Ok(new { items, total });
    }

    [HttpGet("categories")]
    public async Task<IActionResult> Categories(CancellationToken ct) => Ok(await service.CategoriesAsync(Caller, ct));

    [HttpPost("")]
    public async Task<IActionResult> Create([FromBody] JsonNode? body, CancellationToken ct) => StatusCode(201, await service.CreateReportAsync(body, Caller, ct));

    [HttpPost("preview")]
    public async Task<IActionResult> Preview([FromBody] JsonNode? body, CancellationToken ct) => Ok(await service.PreviewAsync(body, Caller, ct));

    [HttpPost("compile")]
    public async Task<IActionResult> Compile([FromBody] JsonNode? body, CancellationToken ct) => Ok(await service.CompileAsync(body, Caller, ct));

    [HttpPost("import")]
    public async Task<IActionResult> Import([FromBody] JsonNode? body, CancellationToken ct) => StatusCode(201, await service.ImportReportAsync(body, Caller, ct));

    [HttpGet("definition-sources")]
    public async Task<IActionResult> DefinitionSources(CancellationToken ct) => Ok(await service.DefinitionSourcesAsync(Caller, ct));

    [HttpPost("definition-sources/{id}/reload")]
    public async Task<IActionResult> ReloadDefinitionSource(string id, CancellationToken ct) => Ok(await service.ReloadDefinitionSourceAsync(id, Caller, ct));

    [HttpGet("providers")]
    public async Task<IActionResult> Providers() => Ok(await service.ProvidersAsync(Caller));

    [HttpGet("sources")]
    public async Task<IActionResult> Sources([FromQuery] string? provider, CancellationToken ct) => Ok(await service.SourcesAsync(provider, Caller, ct));

    [HttpGet("sources/{provider}/{source}/schema")]
    public async Task<IActionResult> Schema(string provider, string source, CancellationToken ct) => Ok(await service.SourceSchemaAsync(provider, source, Caller, ct));

    /// <summary><c>GET /reports/runs/{runId}</c>: a run handed to a worker. A report whose id is <c>runs</c> falls through to its own routes.</summary>
    [HttpGet("runs/{runId}")]
    public async Task<IActionResult> RunStatus(string runId, CancellationToken ct) => Ok(await service.RunStatusAsync(runId, Caller, ct));

    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken ct) => Ok(await service.GetReportAsync(id, Caller, ct));

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] JsonNode? body, CancellationToken ct) => Ok(await service.UpdateReportAsync(id, body, Caller, ct));

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        await service.DeleteReportAsync(id, Caller, ct);
        return NoContent();
    }

    [HttpPost("{id}/duplicate")]
    public async Task<IActionResult> Duplicate(string id, [FromBody] JsonNode? body, CancellationToken ct) => StatusCode(201, await service.DuplicateReportAsync(id, body, Caller, ct));

    [HttpGet("{id}/definition")]
    public async Task<IActionResult> Definition(string id, CancellationToken ct)
    {
        var def = await service.DefinitionJsonAsync(id, Caller, ct);
        Response.Headers.ContentDisposition = $"attachment; filename=\"{def.Id}.json\"; filename*=UTF-8''{Uri.EscapeDataString(def.Id + ".json")}";
        return Ok(def);
    }

    [HttpPost("{id}/run")]
    public async Task<IActionResult> Run(string id, [FromBody] JsonNode? body, CancellationToken ct) => Ok(await service.RunReportByIdAsync(id, body, Caller, ct));

    [HttpGet("{id}/export")]
    public async Task<IActionResult> Export(string id, [FromQuery] string? format, [FromQuery(Name = "params")] string? parameters, [FromQuery] string? timeZone,
        [FromQuery] string? dataset, [FromQuery] string? block, [FromQuery] string? separator, CancellationToken ct) =>
        ReportsHttp.SendOrQueue(await service.ExportReportOrQueueAsync(id, format, ReportsHttp.ParamsOf(parameters), timeZone, ReportsHttp.Options(dataset, block, separator), Caller, ct), Response);

    [HttpPost("{id}/export")]
    public async Task<IActionResult> ExportPost(string id, [FromBody] JsonNode? body, CancellationToken ct)
    {
        var node = body as JsonObject ?? [];
        if (node.ContainsKey("params") && node["params"] is not JsonObject) throw ReportException.Of("invalid_parameter", "params must be a JSON object", ("parameter", "params"));
        string? Text(string key) => node[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return ReportsHttp.SendOrQueue(await service.ExportReportOrQueueAsync(id, Text("format"), ReportsService.ParamsOf(node["params"]), Text("timeZone"), ReportsHttp.Options(Text("dataset"), Text("block"), Text("separator")), Caller, ct), Response);
    }

    [HttpGet("{id}/runs")]
    public async Task<IActionResult> Runs(string id, [FromQuery] int? page, [FromQuery] int? size, CancellationToken ct)
    {
        var (items, total) = await service.ListRunsAsync(id, page, size, Caller, ct);
        return Ok(new { items, total });
    }

    [HttpGet("{id}/runs/{runId}")]
    public async Task<IActionResult> GetRun(string id, string runId, CancellationToken ct) => Ok(await service.GetRunAsync(id, runId, Caller, ct));

    [HttpGet("{id}/runs/{runId}/export")]
    public async Task<IActionResult> ExportRun(string id, string runId, [FromQuery] string? format, [FromQuery] string? dataset, [FromQuery] string? block, [FromQuery] string? separator, CancellationToken ct) =>
        ReportsHttp.SendOrQueue(await service.ExportStoredRunOrQueueAsync(id, runId, format, ReportsHttp.Options(dataset, block, separator), Caller, ct), Response);

    [HttpPost("{id}/runs/{runId}/link")]
    public async Task<IActionResult> Link(string id, string runId, [FromBody] JsonNode? body, CancellationToken ct)
    {
        double? hours = body?["expiresInHours"] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
        return StatusCode(201, await service.CreateLinkAsync(id, runId, (string?)body?["format"], hours, Caller, ct));
    }

    [HttpGet("{id}/schedules")]
    public async Task<IActionResult> Schedules(string id, CancellationToken ct) => Ok(await service.ListSchedulesAsync(id, Caller, ct));

    [HttpPost("{id}/schedules")]
    public async Task<IActionResult> CreateSchedule(string id, [FromBody] JsonNode? body, CancellationToken ct) => StatusCode(201, await service.CreateScheduleAsync(id, body, Caller, ct));

    [HttpPut("{id}/schedules/{sid}")]
    public async Task<IActionResult> UpdateSchedule(string id, string sid, [FromBody] JsonNode? body, CancellationToken ct) => Ok(await service.UpdateScheduleAsync(id, sid, body, Caller, ct));

    [HttpDelete("{id}/schedules/{sid}")]
    public async Task<IActionResult> DeleteSchedule(string id, string sid, CancellationToken ct)
    {
        await service.DeleteScheduleAsync(id, sid, Caller, ct);
        return NoContent();
    }

    [HttpPost("{id}/schedules/{sid}/run-now")]
    public async Task<IActionResult> RunNow(string id, string sid, CancellationToken ct)
    {
        var outcome = await service.RunScheduleNowAsync(id, sid, Caller, ct);
        return outcome.Queued is { } q ? StatusCode(202, new { queued = true, job = q.Job, runId = q.RunId }) : Ok(outcome.Run);
    }

    [HttpPut("{id}/favorite")]
    public async Task<IActionResult> Favorite(string id, CancellationToken ct)
    {
        await service.SetFavoriteAsync(id, true, Caller, ct);
        return NoContent();
    }

    [HttpDelete("{id}/favorite")]
    public async Task<IActionResult> Unfavorite(string id, CancellationToken ct)
    {
        await service.SetFavoriteAsync(id, false, Caller, ct);
        return NoContent();
    }

    /// <summary>Anything else under the prefix.</summary>
    [Route("{**rest}")]
    [AcceptVerbs("GET", "POST", "PUT", "DELETE", "PATCH")]
    public IActionResult NotFoundFallback() => StatusCode(404, new { error = "not found", code = "not_found" });
}

/// <summary><c>GET /api/qcli/reports/files/{token}</c>: a stored file by its signed link, without sign-in.</summary>
[ApiController]
[Route(ReportsService.FilesPrefix)]
[ReportsErrors]
[ReportsJson]
public sealed class ReportsFilesController(ReportsService service) : ControllerBase
{
    [HttpGet("{token}")]
    public async Task<IActionResult> Get(string token, CancellationToken ct) => ReportsHttp.Send(await service.FileByTokenAsync(token, ct), Response);
}
