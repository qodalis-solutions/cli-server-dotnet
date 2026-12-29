using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Controllers;

/// <summary>Every answer of the vault's API is <c>Cache-Control: no-store</c> (a revealed value must not be kept by a cache).</summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class CliNoStoreAttribute : ActionFilterAttribute
{
    public override void OnResultExecuting(ResultExecutingContext context) => context.HttpContext.Response.Headers.CacheControl = "no-store";
}

/// <summary>
/// <c>/api/v1/qcli/secrets</c> (the route policy requires <c>secrets:read</c>; each route checks its own permission): the vault's secrets, its status, writing,
/// deleting, revealing one value (with a reason, audited), moving plain-text settings in and re-wrapping the keys. A value is in no answer except
/// <c>POST /{name}/reveal</c>.
/// </summary>
[ApiController]
[CliNoStore]
[Route("api/v1/qcli/secrets")]
public sealed class CliSecretsController(CliSecretsApi api) : ControllerBase
{
    private static ObjectResult Error(int status, string message, string code = "invalid_request") => new(new { error = message, code }) { StatusCode = status };

    private IActionResult? Gate(string permission)
    {
        if (api.Vault == null) return Error(503, "the secrets vault is not started yet", "not_ready");
        return api.Can(permission) ? null : Error(403, $"forbidden: missing permission {permission}", "forbidden");
    }

    private static ObjectResult Bad(string message, string code = "invalid_request", int status = 400, JsonObject? extra = null)
    {
        var body = new JsonObject { ["error"] = message, ["code"] = code };
        if (extra != null) foreach (var (k, v) in extra) body[k] = v?.DeepClone();
        return new ObjectResult(body) { StatusCode = status };
    }

    private static JsonObject FieldsOf(string field, string message) => new() { ["fields"] = new JsonObject { [field] = message } };

    /// <summary>The error of the vault as the API answers it.</summary>
    private static IActionResult Fail(CliSecretException e) => e switch
    {
        CliSecretUnreadableException => Bad(e.Message, "unreadable", 409),
        CliSecretFieldsException f => Bad(e.Message, "invalid", 400, new JsonObject { ["fields"] = new JsonObject(f.Fields.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value)))) }),
        _ => Bad(e.Message, e.Code, e.Code switch { "invalid" => 400, "scope" => 403, "too_large" => 413, "not_found" => 404, _ => 409 }),
    };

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

    private static IActionResult Json(JsonNode node, int status = 200) => new ContentResult { StatusCode = status, ContentType = "application/json", Content = node.ToJsonString() };

    private static bool IsString(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String;

    [HttpGet("")]
    public async Task<IActionResult> List()
    {
        if (Gate(CliRoutePolicy.SecretsRead) is { } refused) return refused;
        // the list always pages: page 1 of 20 unless asked otherwise
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        var q = Request.Query;
        string? Q(string key) => q.TryGetValue(key, out var v) ? v.ToString() : null;
        var owner = Q("owner");
        string? type = null;
        if (q.ContainsKey("type"))
        {
            type = Q("type");
            if (type == null || !CliSecretTypes.All.Contains(type)) return Bad($"type is one of {string.Join(", ", CliSecretTypes.All)}");
        }
        string? status = null;
        if (q.ContainsKey("status"))
        {
            status = Q("status");
            if (status == null || !CliSecretStatuses.All.Contains(status)) return Bad($"status is one of {string.Join(", ", CliSecretStatuses.All)}");
        }
        string? sort = null;
        if (q.ContainsKey("sort"))
        {
            sort = Q("sort");
            if (sort == null || !Sorts.Contains(sort)) return Bad($"sort is one of {string.Join(", ", Sorts)}");
        }
        string? dir = null;
        if (q.ContainsKey("dir"))
        {
            dir = Q("dir");
            if (dir is not ("asc" or "desc")) return Bad("dir is asc or desc");
        }
        var filter = new CliSecretFilter
        {
            Page = page,
            Size = size,
            Q = string.IsNullOrEmpty(Q("q")) ? null : Q("q"),
            // `owner=` (empty) or `owner=none`: the shared secrets
            SharedOnly = owner is "" or "none",
            Owner = owner is null or "" or "none" ? null : owner,
            Managed = Q("managed") is "true" or "false" ? Q("managed") == "true" : null,
            Folder = Q("folder")?.Trim('/'),
            Direct = Q("direct") == "true",
            Type = type,
            Status = status,
            Readable = Q("readable") is "true" or "false" ? Q("readable") == "true" : null,
            NeverUsed = Q("neverUsed") == "true",
            Sort = sort,
            Dir = dir,
        };
        var result = await api.Vault!.ListAsync(filter);
        var items = new JsonArray();
        foreach (var info in result.Items) items.Add(api.ListItem(info));
        return Json(new JsonObject { ["items"] = items, ["total"] = result.Total });
    }

    private static readonly string[] Sorts = ["name", "updatedAt", "lastUsedAt", "expiresAt"];

    [HttpGet("folders")]
    public IActionResult Folders()
    {
        if (Gate(CliRoutePolicy.SecretsRead) is { } refused) return refused;
        var managed = api.Vault!.ManagedCounts();
        var all = new JsonArray();
        foreach (var (path, count) in api.Vault.Folders()) all.Add(new JsonObject { ["path"] = path, ["count"] = count });
        all.Add(new JsonObject { ["path"] = "$settings", ["count"] = managed.Settings, ["builtin"] = "settings" });
        all.Add(new JsonObject { ["path"] = "$connections", ["count"] = managed.Connections, ["builtin"] = "connections" });
        return Json(all);
    }

    [HttpGet("status")]
    public async Task<IActionResult> Status()
    {
        if (Gate(CliRoutePolicy.SecretsRead) is { } refused) return refused;
        var status = api.Vault!.Status();
        var plain = await api.PlainTextSettings();
        var o = new JsonObject { ["backend"] = api.Backend, ["keySource"] = status.KeySource };
        if (status.Kid != null) o["kid"] = status.Kid;
        o["previousKids"] = new JsonArray([.. status.PreviousKids.Select(k => (JsonNode?)JsonValue.Create(k))]);
        o["unreadable"] = status.Unreadable;
        o["needsRekey"] = status.NeedsRekey;
        o["writable"] = status.Writable;
        o["plainTextSettings"] = new JsonArray([.. plain.Select(p => (JsonNode?)new JsonObject { ["provider"] = p.Provider, ["section"] = p.Section, ["key"] = p.Key })]);
        return Json(o);
    }

    [HttpGet("overview")]
    public async Task<IActionResult> Overview()
    {
        if (Gate(CliRoutePolicy.SecretsRead) is { } refused) return refused;
        var o = api.Vault!.Overview();
        var plain = await api.PlainTextSettings();
        var key = new JsonObject { ["keySource"] = o.KeySource };
        if (o.Kid != null) key["kid"] = o.Kid;
        key["needsRekey"] = o.NeedsRekey;
        return Json(new JsonObject
        {
            ["total"] = o.Total,
            ["byType"] = new JsonObject(o.ByType.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value)))),
            ["byStatus"] = new JsonObject(o.ByStatus.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value)))),
            ["unreadable"] = o.Unreadable,
            ["neverUsed"] = o.NeverUsed,
            ["key"] = key,
            ["plainTextSettings"] = plain.Count,
            ["mounts"] = new JsonArray(),
        });
    }

    [HttpPost("generate")]
    public async Task<IActionResult> Generate()
    {
        if (Gate(CliRoutePolicy.SecretsWrite) is { } refused) return refused;
        var body = await BodyAsync();
        if (body == null) return Bad($"kind is one of {string.Join(", ", CliSecretGenerator.Kinds)}", "invalid", 400, FieldsOf("kind", $"must be one of {string.Join(", ", CliSecretGenerator.Kinds)}"));
        try
        {
            // Nothing is stored or logged: the value goes to the caller only
            var (value, bits) = CliSecretGenerator.Generate(body);
            return Json(new JsonObject { ["value"] = value, ["entropyBits"] = bits });
        }
        catch (CliSecretException e)
        {
            return Fail(e);
        }
    }

    [HttpPost("migrate")]
    public async Task<IActionResult> Migrate()
    {
        if (Gate(CliRoutePolicy.SecretsAdmin) is { } refused) return refused;
        try
        {
            var (moved, failed) = await api.Migrate();
            api.AuditQuietly("secrets.migrate", $"{moved} moved, {failed} failed");
            return Json(new JsonObject { ["moved"] = moved, ["failed"] = failed });
        }
        catch (CliSecretException e)
        {
            return Fail(e);
        }
    }

    [HttpPost("rekey")]
    public async Task<IActionResult> Rekey()
    {
        if (Gate(CliRoutePolicy.SecretsAdmin) is { } refused) return refused;
        try
        {
            var result = await api.Vault!.RekeyAsync();
            api.AuditQuietly("secrets.rekey", $"{result.Rewrapped} re-wrapped, {result.Unreadable} unreadable");
            return Json(new JsonObject { ["rewrapped"] = result.Rewrapped, ["unreadable"] = result.Unreadable });
        }
        catch (CliSecretException e)
        {
            return Fail(e);
        }
    }

    // ---- one secret: the catch-all (a name is a path; its own actions sit behind `/-/`)

    /// <summary>The write body, checked: <c>value</c> or <c>fields</c> for the content, the metadata, <c>expectedVersion</c> and <c>comment</c>.</summary>
    private static CliSecretPut? PutOf(JsonObject body, string by, out IActionResult? error)
    {
        error = null;
        string? value = null, type = null, description = null, owner = null, comment = null;
        JsonObject? fields = null;
        long? expected = null;
        var ownerSet = false;
        if (body["value"] is { } v)
        {
            if (!IsString(v)) { error = Bad("value is text", "invalid", 400, FieldsOf("value", "must be text")); return null; }
            value = v.GetValue<string>();
        }
        if (body["fields"] is { } f)
        {
            if (f is not JsonObject fo) { error = Bad("fields is an object", "invalid", 400, FieldsOf("fields", "must be an object")); return null; }
            fields = fo;
        }
        if (body["type"] is { } t)
        {
            if (!IsString(t)) { error = Bad("type is text"); return null; }
            type = t.GetValue<string>();
        }
        if (body["description"] is { } d)
        {
            if (!IsString(d)) { error = Bad("description is text"); return null; }
            description = d.GetValue<string>();
        }
        if (body.ContainsKey("owner"))
        {
            var o = body["owner"];
            if (o != null && (!IsString(o) || o.GetValue<string>().Length == 0)) { error = Bad("owner is a plugin id or null"); return null; }
            ownerSet = true;
            owner = o?.GetValue<string>();
        }
        if (body["comment"] is { } c)
        {
            if (!IsString(c) || c.GetValue<string>().Length > 200) { error = Bad("comment is text of at most 200 characters"); return null; }
            comment = c.GetValue<string>();
        }
        if (body["expectedVersion"] is { } ev)
        {
            if (ev is not JsonValue ejv || ejv.GetValueKind() != JsonValueKind.Number || !ejv.TryGetValue<double>(out var ed) || ed != Math.Floor(ed) || ed < 0)
            {
                error = Bad("expectedVersion is a whole number");
                return null;
            }
            expected = (long)ed;
        }
        string? expiresAt = null;
        double? every = null;
        string? onExpiry = null;
        var expiresSet = false;
        var everySet = false;
        if (body.ContainsKey("expiresAt"))
        {
            var e = body["expiresAt"];
            if (e != null && !IsString(e)) { error = Bad("expiresAt is a date or null", "invalid", 400, FieldsOf("expiresAt", "must be a date or null")); return null; }
            expiresSet = true;
            expiresAt = e?.GetValue<string>();
        }
        if (body.ContainsKey("rotateEveryDays"))
        {
            var r = body["rotateEveryDays"];
            if (r != null && (r is not JsonValue rv || rv.GetValueKind() != JsonValueKind.Number)) { error = Bad("rotateEveryDays is a number or null", "invalid", 400, FieldsOf("rotateEveryDays", "must be a number or null")); return null; }
            everySet = true;
            every = r == null ? null : r.GetValue<double>();
        }
        if (body.ContainsKey("onExpiry"))
        {
            if (!IsString(body["onExpiry"]) || !CliSecretOnExpiry.All.Contains(body["onExpiry"]!.GetValue<string>()))
            {
                error = Bad("onExpiry is warn or block", "invalid", 400, FieldsOf("onExpiry", $"must be one of {string.Join(", ", CliSecretOnExpiry.All)}"));
                return null;
            }
            onExpiry = body["onExpiry"]!.GetValue<string>();
        }
        var dates = expiresSet || everySet || onExpiry != null
            ? new CliSecretDates { ExpiresAt = expiresAt, ExpiresAtSet = expiresSet, RotateEveryDays = every, RotateEveryDaysSet = everySet, OnExpiry = onExpiry }
            : null;
        return new CliSecretPut
        {
            Value = value, Fields = fields, Type = type, Description = description, OwnerSet = ownerSet, Owner = owner, Comment = comment, ExpectedVersion = expected, By = by, Dates = dates,
        };
    }

    private static string RevealDetails(string name, string? field, long? version, string? reason) =>
        $"{name}{(version != null ? $" v{version}" : "")}{(!string.IsNullOrEmpty(field) ? $"#{field}" : "")}{(!string.IsNullOrEmpty(reason) ? $": {reason}" : "")}";

    /// <summary>Reveals a value (the current one, or a version) when the reveal is on record; the value is withheld if it cannot be audited.</summary>
    private async Task<IActionResult> Reveal(string name, long? version, bool legacy)
    {
        if (Gate(CliRoutePolicy.SecretsReveal) is { } refused) return refused;
        var body = await BodyAsync() ?? [];
        var reasonGiven = body["reason"] != null;
        var reason = body["reason"] is JsonValue r && r.GetValueKind() == JsonValueKind.String ? r.GetValue<string>().Trim() : "";
        if ((legacy || reasonGiven) && (reason.Length < 3 || reason.Length > 200)) return Bad("reason is required: 3 to 200 characters");
        string? field = null;
        if (body["field"] is { } fn)
        {
            if (!IsString(fn) || fn.GetValue<string>() == "") return Bad("field is the name of a field");
            field = fn.GetValue<string>();
        }
        var vault = api.Vault!;
        var info = await vault.DescribeAsync(name);
        if (info == null) return Bad($"no secret {name}", "not_found", 404);
        // A slot of the limit is taken once the request is valid; the caller with none left waits
        if (api.Reveals.Reserve(api.Actor) == null)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(api.Reveals.RetryAfterMs(api.Actor) / 1000.0));
            Response.Headers["Retry-After"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Bad("too many reveals: wait a moment", "rate_limited", 429, new JsonObject { ["retryAfterSeconds"] = seconds });
        }
        string value;
        try
        {
            if (version != null) value = await vault.RevealVersionAsync(name, version.Value, field);
            else
            {
                value = await vault.GetAsync(name, field)
                    ?? (!info.Readable ? throw new CliSecretUnreadableException("unknown_key", info.Kid) : throw new CliSecretNotFoundException($"{name} has no field {field}"));
            }
        }
        catch (CliSecretException e)
        {
            return Fail(e);
        }
        // The value leaves only when the reveal is on record
        try
        {
            await api.AuditAsync("secrets.reveal", RevealDetails(name, field, version, string.IsNullOrEmpty(reason) ? null : reason));
        }
        catch (Exception)
        {
            return Bad("the reveal could not be audited, so the value is not returned", "audit_failed", 500);
        }
        return Json(new JsonObject { ["value"] = value });
    }

    private JsonObject ZeroUsage(CliSecretInfo info)
    {
        var o = CliSecretsApi.InfoJson(info);
        o["usedBy"] = new JsonObject { ["settings"] = 0, ["connections"] = 0 };
        return o;
    }

    [AcceptVerbs("GET", "PUT", "POST", "DELETE", Route = "{**path}")]
    public async Task<IActionResult> One(string path)
    {
        var segments = (path ?? "").Split('/');
        var dash = Array.IndexOf(segments, "-");
        var nameParts = dash < 0 ? segments : segments[..dash];
        var action = dash < 0 ? [] : segments[(dash + 1)..];
        var legacyReveal = false;
        var method = Request.Method;
        // The first-round form: POST /secrets/<name>/reveal with a reason
        if (dash < 0 && method == "POST" && segments.Length >= 2 && segments[^1] == "reveal")
        {
            nameParts = segments[..^1];
            action = ["reveal"];
            legacyReveal = true;
        }
        var name = string.Join('/', nameParts);
        var known = action.Length != 0 || method is "GET" or "PUT" or "DELETE";
        if (!known) return Bad("no such route", "not_found", 404);
        if (!CliSecretConstants.IsValidName(name)) return Bad("not a valid secret name", "invalid_name");
        long? version = null;
        if (action.Length >= 2 && action[0] == "versions")
        {
            if (!double.TryParse(action[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var vd) || vd != Math.Floor(vd) || vd < 1 || vd > int.MaxValue)
                return Bad("a version is a whole number from 1", "invalid_request");
            version = (long)vd;
        }
        try
        {
            // The secret itself
            if (action.Length == 0)
            {
                if (method == "GET")
                {
                    if (Gate(CliRoutePolicy.SecretsRead) is { } r1) return r1;
                    var info = await api.Vault!.DescribeAsync(name);
                    if (info == null) return Bad($"no secret {name}", "not_found", 404);
                    var o = CliSecretsApi.InfoJson(info);
                    o["usedBy"] = new JsonArray([.. api.UsedBy(name).Select(u => (JsonNode?)u.ToJson())]);
                    return Json(o);
                }
                if (method == "PUT")
                {
                    if (Gate(CliRoutePolicy.SecretsWrite) is { } r2) return r2;
                    var input = PutOf(await BodyAsync() ?? [], api.Actor, out var invalid);
                    if (input == null) return invalid!;
                    var existing = await api.Vault!.DescribeAsync(name);
                    if (existing?.Managed == true) return Bad($"{name} is managed by the server: change the setting or connection it belongs to", "managed", 409);
                    // What the service did decides the audit entry, never a comparison of timestamps
                    var (info, change) = await api.Vault.PutWithChangeAsync(name, input);
                    switch (change)
                    {
                        case CliSecretPutChange.Created: api.AuditQuietly("secrets.create", name); break;
                        case CliSecretPutChange.Value or CliSecretPutChange.Both: api.AuditQuietly("secrets.set", name); break;
                        case CliSecretPutChange.Metadata: api.AuditQuietly("secrets.update", name); break;
                    }
                    return Json(ZeroUsage(info), existing != null ? 200 : 201);
                }
                // DELETE
                if (Gate(CliRoutePolicy.SecretsWrite) is { } r3) return r3;
                var current = await api.Vault!.DescribeAsync(name);
                if (current == null) return Bad($"no secret {name}", "not_found", 404);
                if (current.Managed) return Bad($"{name} is managed by the server: it is removed with the setting or connection it belongs to", "managed", 409);
                var uses = api.UsedBy(name);
                if (uses.Count > 0 && Request.Query["force"] != "true")
                    return Bad($"{name} is used by {uses.Count} setting(s) or connection(s)", "in_use", 409,
                        new JsonObject { ["usedBy"] = new JsonArray([.. uses.Select(u => (JsonNode?)u.ToJson())]) });
                await api.Vault.DeleteAsync(name);
                api.AuditQuietly("secrets.delete", uses.Count > 0 ? $"{name} (forced, used by {uses.Count})" : name);
                return Json(new JsonObject { ["deleted"] = true });
            }

            // The actions behind /-/
            var verb = action[0];
            if (verb == "reveal" && action.Length == 1 && method == "POST") return await Reveal(name, null, legacyReveal);
            if (verb == "rotate" && action.Length == 1 && method == "POST")
            {
                if (Gate(CliRoutePolicy.SecretsWrite) is { } r7) return r7;
                var body = await BodyAsync() ?? [];
                var existing = await api.Vault!.DescribeAsync(name);
                if (existing == null) return Bad($"no secret {name}", "not_found", 404);
                if (existing.Managed) return Bad($"{name} is managed by the server", "managed", 409);
                if (body["comment"] is { } cm && (!IsString(cm) || cm.GetValue<string>().Length > 200)) return Bad("comment is text of at most 200 characters", "invalid", 400, FieldsOf("comment", "at most 200 characters"));
                if (body["field"] is { } fl && !IsString(fl)) return Bad("field is the name of a field", "invalid", 400, FieldsOf("field", "must be text"));
                if (body.ContainsKey("generate") && body["generate"] is not JsonObject) return Bad("generate is an object", "invalid", 400, FieldsOf("generate", "must be an object"));
                if (body["value"] is { } vl && !IsString(vl)) return Bad("value is text", "invalid", 400, FieldsOf("value", "must be text"));
                var info = await api.Vault.RotateAsync(name, new CliSecretRotate
                {
                    Generate = body["generate"] as JsonObject, Value = body["value"]?.GetValue<string>(), Field = body["field"]?.GetValue<string>(), Comment = body["comment"]?.GetValue<string>(), By = api.Actor,
                });
                api.AuditQuietly("secrets.rotate", name);
                // Never a value: a generated one is in the vault only
                return Json(ZeroUsage(info));
            }
            if (verb == "activity" && action.Length == 1 && method == "GET")
            {
                if (Gate(CliRoutePolicy.SecretsRead) is { } r8) return r8;
                var kind = Request.Query.TryGetValue("kind", out var kv) ? kv.ToString() : null;
                if (kind != null && kind is not ("audit" or "usage")) return Bad("kind is audit or usage");
                CliListPage.TryRead(CliListPage.QueryOf(this), out var apage, out var asize, out var abad);
                if (abad != null) return abad;
                if (await api.Vault!.DescribeAsync(name) == null) return Bad($"no secret {name}", "not_found", 404);
                var items = new List<(string At, JsonObject Item)>();
                if (kind != "audit")
                {
                    foreach (var u in api.Vault.UsageOf(name))
                        items.Add((u.LastUsedAt, new JsonObject { ["kind"] = "usage", ["at"] = u.LastUsedAt, ["consumer"] = u.Consumer, ["firstUsedAt"] = u.FirstUsedAt, ["lastUsedAt"] = u.LastUsedAt, ["count"] = u.Count }));
                }
                if (kind != "usage")
                {
                    foreach (var e in await api.AuditEntriesAsync(name))
                    {
                        var details = e.Details ?? "";
                        if (details != name && !details.StartsWith(name + " ", StringComparison.Ordinal) && !details.StartsWith(name + "#", StringComparison.Ordinal) && !details.StartsWith(name + ":", StringComparison.Ordinal)) continue;
                        var at = CliSecretExpiry.Iso(e.Timestamp);
                        items.Add((at, new JsonObject { ["kind"] = "audit", ["at"] = at, ["event"] = e.Event, ["actor"] = e.Actor ?? e.Username, ["details"] = details }));
                    }
                }
                var ordered = items.OrderByDescending(i => i.At, StringComparer.Ordinal).ToList();
                var from = (apage - 1) * asize;
                return Json(new JsonObject { ["items"] = new JsonArray([.. ordered.Skip(from).Take(asize).Select(i => (JsonNode?)i.Item)]), ["total"] = ordered.Count });
            }
            if (verb == "versions")
            {
                if (action.Length == 1 && method == "GET")
                {
                    if (Gate(CliRoutePolicy.SecretsRead) is { } r4) return r4;
                    CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
                    if (bad != null) return bad;
                    var result = await api.Vault!.VersionsAsync(name, page, size);
                    return Json(new JsonObject { ["items"] = new JsonArray([.. result.Items.Select(VersionJson)]), ["total"] = result.Total });
                }
                if (action.Length == 3 && action[2] == "reveal" && method == "POST") return await Reveal(name, version, false);
                if (action.Length == 3 && action[2] == "restore" && method == "POST")
                {
                    if (Gate(CliRoutePolicy.SecretsWrite) is { } r5) return r5;
                    var existing = await api.Vault!.DescribeAsync(name);
                    if (existing == null) return Bad($"no secret {name}", "not_found", 404);
                    if (existing.Managed) return Bad($"{name} is managed by the server", "managed", 409);
                    var info = await api.Vault.RestoreAsync(name, version!.Value, new CliSecretSetOptions { By = api.Actor });
                    api.AuditQuietly("secrets.restore", $"{name} v{version}");
                    return Json(ZeroUsage(info));
                }
                if (action.Length == 2 && method == "DELETE")
                {
                    if (Gate(CliRoutePolicy.SecretsAdmin) is { } r6) return r6;
                    await api.Vault!.DeleteVersionAsync(name, version!.Value);
                    api.AuditQuietly("secrets.version.delete", $"{name} v{version}");
                    return Json(new JsonObject { ["deleted"] = true });
                }
            }
            return Bad("no such route", "not_found", 404);
        }
        catch (CliSecretException e)
        {
            return Fail(e);
        }
    }

    private static JsonNode VersionJson(CliSecretVersionInfo v)
    {
        var o = new JsonObject { ["version"] = v.Version, ["createdAt"] = v.CreatedAt };
        if (!string.IsNullOrEmpty(v.CreatedBy)) o["createdBy"] = v.CreatedBy;
        if (!string.IsNullOrEmpty(v.Comment)) o["comment"] = v.Comment;
        o["current"] = v.Current;
        o["fields"] = new JsonArray([.. v.Fields.Select(f => (JsonNode?)JsonValue.Create(f))]);
        o["changedFields"] = new JsonArray([.. v.ChangedFields.Select(f => (JsonNode?)JsonValue.Create(f))]);
        o["readable"] = v.Readable;
        return o;
    }
}
