using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Controllers;

/// <summary>
/// <c>/api/v1/qcli/connections</c> (the route policy requires <c>connections:read</c> for reads and <c>connections:write</c> for the rest, except <c>/choices</c>, which any of
/// <c>connections:read</c>, <c>config:read</c> and <c>data:admin</c> may read): types, connections, defaults, tests. A secret value is in no answer.
/// </summary>
[ApiController]
[CliNoStore]
[Route("api/v1/qcli/connections")]
public sealed class CliConnectionsController(CliConnectionsApi api) : ControllerBase
{
    private static ContentResult Json(JsonNode node, int status = 200) => new() { StatusCode = status, ContentType = "application/json", Content = node.ToJsonString() };

    private static ContentResult Bad(string message, string code = "invalid", int status = 400, JsonObject? extra = null)
    {
        var o = new JsonObject { ["error"] = message, ["code"] = code };
        if (extra != null) foreach (var (k, v) in extra) o[k] = v?.DeepClone();
        return Json(o, status);
    }

    /// <summary>The answer 400 that names the first key of the body the route does not take, or null.</summary>
    private static ContentResult? Unknown(JsonObject body, params string[] allowed) =>
        CliBodyKeys.Unknown(body, allowed) is { } u ? Bad(u.Message, "invalid", 400, Fields(u.Key, CliBodyKeys.FieldMessage)) : null;

    private static JsonObject Fields(string key, string message) => new() { ["fields"] = new JsonObject { [key] = message } };

    private IActionResult? Gate(string permission)
    {
        if (api.Connections == null) return Bad("the connections service is not started yet", "not_ready", 503);
        return api.Can(permission) ? null : Bad($"forbidden: missing permission {permission}", "forbidden", 403);
    }

    private IActionResult Fail(Exception err)
    {
        switch (err)
        {
            case CliConnectionException e:
                var extra = new JsonObject();
                if (e.Fields != null) extra["fields"] = new JsonObject(e.Fields.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)f.Value)));
                if (e.UsedBy != null) extra["usedBy"] = new JsonArray([.. e.UsedBy.Select(u => (JsonNode?)u.ToJson())]);
                return Bad(e.Message, e.Code, CliConnectionsApi.StatusOf(e.Code), extra);
            case CliSecretException s:
                return Bad(s.Message, s.Code, CliConnectionsApi.StatusOf(s), s.Code == "invalid" ? Fields("settings", s.Message) : null);
            default:
                throw err;
        }
    }

    private async Task<JsonObject?> BodyAsync()
    {
        try
        {
            using var reader = new StreamReader(Request.Body);
            var text = await reader.ReadToEndAsync();
            return string.IsNullOrWhiteSpace(text) ? [] : JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsText(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out _);

    private static bool IsInteger(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) && d == Math.Floor(d) && !double.IsInfinity(d);

    private IActionResult? NameProblem(string name) =>
        CliConnectionConstants.NamePattern.IsMatch(name) ? null : Bad("not a valid connection name", "invalid", 400, Fields("name", "not a valid connection name"));

    private static IReadOnlyList<CliConnectionUse> Counted(IReadOnlyList<CliConnectionUse> uses) => [.. uses.Where(u => !u.Implicit)];

    private JsonObject WithUsage(CliConnections connections, CliConnectionRecord record)
    {
        // The counts are the settings and sources that name the connection; an empty setting that falls back to the default is listed in `usedBy` of one connection but not counted
        var list = Counted(connections.UsedBy(record.Name));
        var o = record.ToJson();
        o["usedBy"] = new JsonObject { ["total"] = list.Count, ["settings"] = list.Count(u => u.Kind == "setting"), ["sources"] = list.Count(u => u.Kind == "source") };
        if (record.IsDefault && connections.DefaultInCode(record.Kind)) o["defaultInCode"] = true;
        return o;
    }

    [HttpGet("types")]
    public IActionResult Types()
    {
        if (Gate(CliRoutePolicy.ConnectionsRead) is { } refused) return refused;
        var connections = api.Connections!;
        return Json(new JsonArray([.. connections.Types().Select(d => (JsonNode?)CliConnectionsApi.TypeData(connections, d))]));
    }

    [HttpGet("choices")]
    public IActionResult Choices([FromQuery] string? kind, [FromQuery] string? types)
    {
        if (api.Connections == null) return Bad("the connections service is not started yet", "not_ready", 503);
        if (!CliConnectionsApi.ChoicePermissions.Any(api.Can))
            return Bad($"forbidden: missing permission {string.Join(" or ", CliConnectionsApi.ChoicePermissions)}", "forbidden", 403);
        var wanted = string.IsNullOrEmpty(types) ? null : types.Split(',').Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
        var items = api.Connections.List(kind: string.IsNullOrEmpty(kind) ? null : kind).Items.Where(c => wanted == null || wanted.Count == 0 || wanted.Contains(c.Type));
        var result = new JsonArray();
        foreach (var c in items)
        {
            var o = new JsonObject { ["name"] = c.Name, ["type"] = c.Type, ["kind"] = c.Kind };
            if (!string.IsNullOrEmpty(c.Description)) o["description"] = c.Description;
            o["isDefault"] = c.IsDefault;
            if (c.LastTest != null) o["lastTest"] = c.LastTest.ToJson();
            result.Add(o);
        }
        return Json(result);
    }

    [HttpGet("")]
    public IActionResult List([FromQuery] string? q, [FromQuery] string? kind, [FromQuery] string? type)
    {
        if (Gate(CliRoutePolicy.ConnectionsRead) is { } refused) return refused;
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        var connections = api.Connections!;
        var (items, total) = connections.List(page, size, string.IsNullOrEmpty(q) ? null : q, string.IsNullOrEmpty(kind) ? null : kind, string.IsNullOrEmpty(type) ? null : type);
        return Json(new JsonObject { ["items"] = new JsonArray([.. items.Select(r => (JsonNode?)WithUsage(connections, r))]), ["total"] = total });
    }

    [HttpPost("test")]
    public async Task<IActionResult> TestUnsaved()
    {
        if (Gate(CliRoutePolicy.ConnectionsWrite) is { } refused) return refused;
        var body = await BodyAsync() ?? [];
        if (Unknown(body, "type", "settings", "name") is { } unknownTest) return unknownTest;
        if (!IsText(body["type"])) return Bad("type is required", "invalid", 400, Fields("type", "is required"));
        if (body["settings"] != null && body["settings"] is not JsonObject) return Bad("settings is an object", "invalid", 400, Fields("settings", "must be an object"));
        if (body["name"] != null && !IsText(body["name"])) return Bad("name is text", "invalid", 400, Fields("name", "must be text"));
        var actor = api.Actor;
        if (api.Limit.Reserve(actor) is not { } slot) return Bad("too many tests: try again in a minute", "rate_limited", 429);
        var type = body["type"]!.GetValue<string>();
        var name = body["name"]?.GetValue<string>();
        try
        {
            var result = await api.Connections!.TestAsync(type, (JsonObject?)body["settings"]?.DeepClone() ?? [], name, api.Person());
            api.Audit("connections.test", name ?? $"(unsaved {type})");
            return Json(result.ToJson());
        }
        catch (Exception err) when (err is CliConnectionException or CliSecretException)
        {
            // Settings that fail validation ran nothing: the slot is given back
            if (err is CliConnectionException { Code: "invalid" }) api.Limit.Release(actor, slot);
            return Fail(err);
        }
    }

    [HttpGet("{name}")]
    public IActionResult Get(string name)
    {
        if (Gate(CliRoutePolicy.ConnectionsRead) is { } refused) return refused;
        if (NameProblem(name) is { } invalid) return invalid;
        var connections = api.Connections!;
        var record = connections.Get(name);
        if (record == null) return Bad($"no connection {name}", "not_found", 404);
        var o = record.ToJson();
        o["usedBy"] = new JsonArray([.. connections.UsedBy(name).Select(u => (JsonNode?)u.ToJson())]);
        if (record.IsDefault && connections.DefaultInCode(record.Kind)) o["defaultInCode"] = true;
        return Json(o);
    }

    [HttpPost("")]
    public async Task<IActionResult> Create()
    {
        if (Gate(CliRoutePolicy.ConnectionsWrite) is { } refused) return refused;
        var body = await BodyAsync() ?? [];
        if (Unknown(body, "name", "type", "description", "settings", "default") is { } unknownCreate) return unknownCreate;
        if (!IsText(body["name"])) return Bad("name is required", "invalid", 400, Fields("name", "is required"));
        if (!IsText(body["type"])) return Bad("type is required", "invalid", 400, Fields("type", "is required"));
        if (body["settings"] != null && body["settings"] is not JsonObject) return Bad("settings is an object", "invalid", 400, Fields("settings", "must be an object"));
        if (body["description"] != null && !IsText(body["description"])) return Bad("description is text", "invalid", 400, Fields("description", "must be text"));
        try
        {
            var record = await api.Connections!.CreateAsync(new CliConnectionInput
            {
                Name = body["name"]!.GetValue<string>(),
                Type = body["type"]!.GetValue<string>(),
                Description = body["description"]?.GetValue<string>(),
                Settings = (JsonObject?)body["settings"]?.DeepClone() ?? [],
                Default = body["default"] is JsonValue d && d.TryGetValue<bool>(out var flag) && flag ? true : null,
            }, caller: api.Person());
            api.Audit("connections.create", record.Name);
            return Json(record.ToJson(), 201);
        }
        catch (Exception err) when (err is CliConnectionException or CliSecretException)
        {
            return Fail(err);
        }
    }

    [HttpPut("{name}/default")]
    public async Task<IActionResult> SetDefault(string name)
    {
        if (Gate(CliRoutePolicy.ConnectionsWrite) is { } refused) return refused;
        if (NameProblem(name) is { } invalid) return invalid;
        try
        {
            await api.Connections!.SetDefaultAsync(name);
            api.Audit("connections.default", name);
            return Json(api.Connections.Get(name)!.ToJson());
        }
        catch (Exception err) when (err is CliConnectionException or CliSecretException)
        {
            return Fail(err);
        }
    }

    [HttpPut("{name}")]
    public async Task<IActionResult> Update(string name)
    {
        if (Gate(CliRoutePolicy.ConnectionsWrite) is { } refused) return refused;
        if (NameProblem(name) is { } invalid) return invalid;
        var body = await BodyAsync() ?? [];
        if (Unknown(body, "description", "settings", "expectedVersion") is { } unknownUpdate) return unknownUpdate;
        if (body["settings"] != null && body["settings"] is not JsonObject) return Bad("settings is an object", "invalid", 400, Fields("settings", "must be an object"));
        if (body["description"] != null && !IsText(body["description"])) return Bad("description is text", "invalid", 400, Fields("description", "must be text"));
        if (body.ContainsKey("expectedVersion") && !IsInteger(body["expectedVersion"])) return Bad("expectedVersion is a number", "invalid", 400, Fields("expectedVersion", "must be a number"));
        var current = api.Connections!.Get(name);
        if (current == null) return Bad($"no connection {name}", "not_found", 404);
        try
        {
            var (record, restartNeeded) = await api.Connections.UpdateAsync(
                name,
                body["description"]?.GetValue<string>(),
                (JsonObject?)body["settings"]?.DeepClone() ?? [],
                body["expectedVersion"] is { } v ? (long)v.GetValue<double>() : current.Version,
                api.Person());
            api.Audit("connections.update", name);
            var o = record.ToJson();
            o["restartNeeded"] = new JsonArray([.. restartNeeded.Select(u => (JsonNode?)u.ToJson())]);
            return Json(o);
        }
        catch (Exception err) when (err is CliConnectionException or CliSecretException)
        {
            return Fail(err);
        }
    }

    [HttpDelete("{name}")]
    public async Task<IActionResult> Delete(string name, [FromQuery] string? force)
    {
        if (Gate(CliRoutePolicy.ConnectionsWrite) is { } refused) return refused;
        if (NameProblem(name) is { } invalid) return invalid;
        try
        {
            var forced = force == "true";
            var uses = api.Connections!.UsedBy(name);
            if (!await api.Connections.DeleteAsync(name, forced)) return Bad($"no connection {name}", "not_found", 404);
            api.Audit("connections.delete", forced && uses.Count > 0 ? $"{name} (forced, used by {uses.Count})" : name);
            return Json(new JsonObject { ["deleted"] = true });
        }
        catch (Exception err) when (err is CliConnectionException or CliSecretException)
        {
            return Fail(err);
        }
    }

    [HttpPost("{name}/test")]
    public async Task<IActionResult> Test(string name)
    {
        if (Gate(CliRoutePolicy.ConnectionsWrite) is { } refused) return refused;
        if (NameProblem(name) is { } invalid) return invalid;
        if (api.Connections!.Get(name) == null) return Bad($"no connection {name}", "not_found", 404);
        if (api.Limit.Reserve(api.Actor) == null) return Bad("too many tests: try again in a minute", "rate_limited", 429);
        try
        {
            var result = await api.Connections.TestAsync(name);
            api.Audit("connections.test", name);
            return Json(result.ToJson());
        }
        catch (Exception err) when (err is CliConnectionException or CliSecretException)
        {
            return Fail(err);
        }
    }
}
