using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.DataSources;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Controllers;

/// <summary>
/// <c>/api/qcli/data-explorer/admin/sources</c> (every route needs <c>data:admin</c>; the prefix keeps needing <c>data:query</c>): <c>GET /</c> paged <c>{ items, total }</c>
/// (<c>page</c>, <c>size</c>, <c>q</c>), <c>POST /</c> (201), <c>POST /test</c>, <c>GET|PUT|DELETE /{name}</c> (<c>PUT</c> takes <c>expectedVersion</c>). Errors are <c>{ error, code }</c>
/// (and <c>fields</c> for <c>invalid</c>): 400 invalid, 404 not_found, 409 exists, read_only_origin and version_conflict. A source holds no credential, so none is in any answer.
/// </summary>
[ApiController]
[CliNoStore]
[CliDuplicateKeyFilter]
[Route("api/qcli/data-explorer/admin/sources")]
public sealed class DataExplorerSourcesController(DataExplorerSourcesApi api) : ControllerBase
{
    private static ContentResult Json(JsonNode node, int status = 200) => new() { StatusCode = status, ContentType = "application/json", Content = node.ToJsonString() };

    private static ContentResult Bad(string message, string code, int status, IReadOnlyDictionary<string, string>? fields = null)
    {
        var o = new JsonObject { ["error"] = message, ["code"] = code };
        if (fields != null) o["fields"] = new JsonObject(fields.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)f.Value)));
        return Json(o, status);
    }

    private static int StatusOf(string code) => code switch { "invalid" => 400, "not_found" => 404, _ => 409 };

    private IActionResult? Gate(out DataExplorerSourceManager? manager)
    {
        manager = null;
        if (!api.Can(CliRoutePolicy.DataAdmin)) return Bad($"forbidden: missing permission {CliRoutePolicy.DataAdmin}", "forbidden", 403);
        manager = api.Manager;
        return manager == null ? Bad("the data sources are not started yet", "not_ready", 503) : null;
    }

    /// <summary>What a source takes (<c>DataExplorerSourceInput</c>).</summary>
    private static readonly string[] SourceKeys = ["name", "description", "type", "connection", "readOnly", "timeoutMs", "maxRows", "masking", "maskColumns", "dropColumns", "allowedObjects", "requiredPermissions", "exportPermissions", "audit"];

    /// <summary>The body, a JSON object that holds no key the request does not take (an ignored key would let it look like it worked).</summary>
    private async Task<JsonObject> KnownBodyAsync(params string[] allowed)
    {
        var body = await BodyAsync();
        if (CliBodyKeys.Unknown(body, allowed) is { } u) throw new DataExplorerSourceException("invalid", u.Message, new Dictionary<string, string> { [u.Key] = CliBodyKeys.FieldMessage });
        return body;
    }

    private async Task<JsonObject> BodyAsync()
    {
        try
        {
            // Only a JSON content type is read, and only up to 1 MB (413 beyond it); an empty body is not an object
            var bytes = CliBodyKeys.IsJson(Request) ? await DataExplorerRequestReader.ReadBoundedAsync(Request, HttpContext.RequestAborted) : [];
            if (bytes.Any(b => b > (byte)' ') && CliBodyKeys.ParseObject(bytes) is { } body) return body;
        }
        catch (CliDuplicateKeyException e) { throw new DataExplorerSourceException("invalid", e.Message, new Dictionary<string, string> { [e.Key] = "given twice" }); }
        catch (JsonException) { /* answered below */ }
        throw new DataExplorerSourceException("invalid", "the request body must be a JSON object");
    }

    private async Task<IActionResult> Run(Func<DataExplorerSourceManager, Task<IActionResult>> handler)
    {
        if (Gate(out var manager) is { } refused) return refused;
        try { return await handler(manager!); }
        catch (DataExplorerSourceException e) { return Bad(e.Message, e.Code, StatusOf(e.Code), e.Fields); }
    }

    [HttpGet("")]
    public Task<IActionResult> List([FromQuery] string? q) => Run(manager =>
    {
        if (!CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad) && bad != null) return Task.FromResult(bad);
        var (items, total) = manager.List(page, size, q);
        return Task.FromResult<IActionResult>(Json(new JsonObject { ["items"] = new JsonArray([.. items.Select(i => (JsonNode?)i.ToJson())]), ["total"] = total }));
    });

    [HttpPost("test")]
    public Task<IActionResult> Test() => Run(async manager =>
    {
        var body = await KnownBodyAsync("connection", "type");
        if (body["connection"] is not JsonValue c || !c.TryGetValue<string>(out var connection) || connection.Trim().Length == 0)
            throw new DataExplorerSourceException("invalid", "connection is required", new Dictionary<string, string> { ["connection"] = "name the connection to test" });
        var type = body["type"] is JsonValue t && t.TryGetValue<string>(out var typeName) && typeName.Length > 0 ? typeName : null;
        return Json((await manager.TestAsync(connection, type)).ToJson());
    });

    [HttpPost("")]
    public Task<IActionResult> Create() => Run(async manager =>
    {
        var created = await manager.CreateAsync(await KnownBodyAsync(SourceKeys));
        api.Audit("data_source_created", created.Name);
        return Json(created.ToJson(), 201);
    });

    [HttpGet("{name}")]
    public Task<IActionResult> Get(string name) => Run(manager =>
    {
        var found = manager.Get(name) ?? throw new DataExplorerSourceException("not_found", $"no data source named {name}");
        return Task.FromResult<IActionResult>(Json(found.ToJson()));
    });

    [HttpPut("{name}")]
    public Task<IActionResult> Update(string name) => Run(async manager =>
    {
        var input = await KnownBodyAsync([.. SourceKeys, "expectedVersion"]);
        var expected = input["expectedVersion"];
        input.Remove("expectedVersion");
        if (expected is not JsonValue v || !v.TryGetValue<double>(out var number) || number != Math.Floor(number))
            throw new DataExplorerSourceException("invalid", "expectedVersion is required", new Dictionary<string, string> { ["expectedVersion"] = "send the version the edit is based on" });
        if (input["name"] is JsonValue n && n.TryGetValue<string>(out var bodyName) && bodyName != name)
            throw new DataExplorerSourceException("invalid", "the name of a source cannot change", new Dictionary<string, string> { ["name"] = "a source keeps its name" });
        var updated = await manager.UpdateAsync(name, input, (long)number);
        api.Audit("data_source_updated", updated.Name);
        return Json(updated.ToJson());
    });

    [HttpDelete("{name}")]
    public Task<IActionResult> Delete(string name) => Run(async manager =>
    {
        if (!await manager.DeleteAsync(name)) throw new DataExplorerSourceException("not_found", $"no data source named {name}");
        api.Audit("data_source_deleted", name);
        return Json(new JsonObject { ["deleted"] = true });
    });
}
