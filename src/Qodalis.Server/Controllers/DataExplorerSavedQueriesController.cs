using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Services;
using static Qodalis.Server.Controllers.DataExplorerRequestReader;

namespace Qodalis.Server.Controllers;

/// <summary>
/// The saved queries of the data explorer: the caller's own queries and the shared ones they may see. Without a store
/// (the data explorer plugin's entry is not added, or <c>savedQueries</c> is <c>off</c>) every route answers 404.
/// </summary>
[ApiController]
[Route("api/qd/data-explorer/saved-queries")]
public class DataExplorerSavedQueriesController : ControllerBase
{
    private const int MaxFilterLength = 200;

    private readonly DataExplorerSavedQueryHost _host;

    /// <summary>Initializes a new instance of <see cref="DataExplorerSavedQueriesController"/>.</summary>
    /// <param name="host">The saved query store and its service.</param>
    public DataExplorerSavedQueriesController(DataExplorerSavedQueryHost host)
    {
        _host = host;
    }

    private async Task<IActionResult> RouteAsync(Func<DataExplorerSavedQueryService, DataExplorerCaller?, Task<IActionResult>> handler)
    {
        try
        {
            var service = _host.Service;
            if (service == null) return NotFound(new { error = "Saved queries are not available on this server.", errorCode = DataExplorerErrorCodes.NotSupported });
            return await handler(service, DataExplorerCallers.From(HttpContext));
        }
        catch (DataExplorerSavedQueryException refusal)
        {
            var body = new Dictionary<string, object?> { ["error"] = refusal.Message };
            if (refusal.ErrorCode != null) body["errorCode"] = refusal.ErrorCode;
            if (refusal.Current != null) body["current"] = refusal.Current;
            return StatusCode(refusal.Status, body);
        }
        catch (DataExplorerBadRequest bad)
        {
            return BadRequest(new { error = bad.Message, errorCode = "invalid_argument" });
        }
        catch (DataExplorerBodyTooLarge)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { error = "request body too large", errorCode = DataExplorerErrorCodes.QueryTooLong });
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception ex) when (ex is not DataExplorerSavedQueryException)
        {
            // Unexpected (a store that failed): { error } with the message, never the framework's error page or a stack trace
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = DataExplorerSecrets.Scrub(string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message), errorCode = "internal_error" });
        }
    }

    private static string? Text(string? value, string name)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length > MaxFilterLength) throw new DataExplorerSavedQueryException(400, $"\"{name}\" must be a string of at most {MaxFilterLength} characters.");
        return value;
    }

    /// <summary>The queries the caller may see (<c>source</c>, <c>q</c>, <c>scope</c>, <c>page</c>, <c>size</c>) as <c>{ items, total }</c>.</summary>
    [HttpGet]
    public Task<IActionResult> List(CancellationToken ct) => RouteAsync(async (service, caller) =>
    {
        // `page` defaults to 1 here, `size` to 20
        if (!QdListPage.TryRead(Request.Query, out var page, out var size, out var bad) && bad != null) return bad;
        var scopeText = Text(Request.Query["scope"], "scope") ?? "all";
        var scope = scopeText switch
        {
            "mine" => DataExplorerSavedQueryScope.Mine,
            "shared" => DataExplorerSavedQueryScope.Shared,
            "all" => DataExplorerSavedQueryScope.All,
            _ => throw new DataExplorerSavedQueryException(400, "\"scope\" must be mine, shared or all."),
        };
        var source = Text(Request.Query["source"], "source");
        var q = Text(Request.Query["q"], "q");
        var result = await service.ListAsync(caller, new DataExplorerSavedQueryListRequest(source, q, scope, page, size), ct);
        return Ok(new { items = result.Items, total = result.Total });
    });

    /// <summary>Saves a query (201).</summary>
    [HttpPost]
    public Task<IActionResult> Create(CancellationToken ct) => RouteAsync(async (service, caller) =>
    {
        var created = await service.CreateAsync(caller, await BodyOrNullAsync(ct), ct);
        return StatusCode(StatusCodes.Status201Created, created);
    });

    /// <summary>One query (404 when it is not the caller's to see).</summary>
    [HttpGet("{id}")]
    public Task<IActionResult> Get(string id, CancellationToken ct) => RouteAsync(async (service, caller) =>
        Ok(await service.GetAsync(caller, id, ct)));

    /// <summary>Changes a query (<c>version</c> is required; 409 <c>{ error, errorCode, current }</c> when it changed).</summary>
    [HttpPut("{id}")]
    public Task<IActionResult> Update(string id, CancellationToken ct) => RouteAsync(async (service, caller) =>
        Ok(await service.UpdateAsync(caller, id, await BodyOrNullAsync(ct), ct)));

    /// <summary>Deletes a query (204).</summary>
    [HttpDelete("{id}")]
    public Task<IActionResult> Delete(string id, CancellationToken ct) => RouteAsync(async (service, caller) =>
    {
        await service.RemoveAsync(caller, id, ct);
        return NoContent();
    });

    /// <summary>The JSON body, or <c>null</c> when it is empty or not JSON (the service refuses it).</summary>
    private async Task<JsonNode?> BodyOrNullAsync(CancellationToken ct)
    {
        try
        {
            return await ParseBodyAsync(Request, ct);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
