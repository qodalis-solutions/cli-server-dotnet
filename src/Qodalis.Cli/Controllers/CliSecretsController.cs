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
        CliSecretMountException m => Bad(e.Message, e.Code, e.Code switch { "invalid" => 400, "not_found" => 404, "unavailable" => 503, _ => 409 },
            m.Fields != null ? new JsonObject { ["fields"] = new JsonObject(m.Fields.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value)))) } : null),
        CliSecretFieldsException f => Bad(e.Message, "invalid", 400, new JsonObject { ["fields"] = new JsonObject(f.Fields.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value)))) }),
        _ => Bad(e.Message, e.Code, e.Code switch { "invalid" => 400, "scope" or "forbidden" => 403, "too_large" => 413, "not_found" => 404, "backend" => 502, _ => 409 }),
    };

    /// <summary>The vault as the caller of this request sees it (the rules of the vault, spec 1b.4).</summary>
    private CliSecretsView View => api.View();

    /// <summary><c>?env=</c>: the environment named, none, or an answer of 400.</summary>
    private (string? Env, IActionResult? Error) EnvOf()
    {
        if (!Request.Query.TryGetValue("env", out var raw) || raw.ToString() == "") return (null, null);
        var value = raw.ToString();
        if (!CliSecretRuleKinds.IsValidEnvironment(value))
            return (null, Bad("env is an environment name: lower case letters, digits and - (1 to 32 characters)", "invalid", 400, FieldsOf("env", "must be an environment name")));
        return (value, null);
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
        var (env, envError) = EnvOf();
        if (envError != null) return envError;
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
            Environment = env,
            Resolved = env != null && Q("resolved") == "true",
        };
        var result = await View.ListAsync(filter);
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
        foreach (var f in View.Folders())
        {
            var item = new JsonObject { ["path"] = f.Path, ["count"] = f.Count };
            if (f.Description != null) item["description"] = f.Description;
            if (f.Explicit) item["explicit"] = true;
            if (f.Mount != null) item["mount"] = f.Mount;
            all.Add(item);
        }
        all.Add(new JsonObject { ["path"] = "$settings", ["count"] = managed.Settings, ["builtin"] = "settings" });
        all.Add(new JsonObject { ["path"] = "$connections", ["count"] = managed.Connections, ["builtin"] = "connections" });
        return Json(all);
    }

    [HttpGet("status")]
    public async Task<IActionResult> Status()
    {
        if (Gate(CliRoutePolicy.SecretsRead) is { } refused) return refused;
        var status = View.Status();
        var plain = await api.PlainTextSettings();
        var o = new JsonObject { ["backend"] = api.Backend, ["environment"] = api.Vault!.Environment, ["keySource"] = status.KeySource };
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
        var o = View.Overview();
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
            ["environment"] = api.Vault!.Environment,
            ["environments"] = new JsonArray([.. api.Vault.KnownEnvironments().Select(e => (JsonNode?)JsonValue.Create(e))]),
            ["plainTextSettings"] = plain.Count,
            ["mounts"] = ShownSummaries(),
        });
    }

    /// <summary>The page header's mounts: only the ones under folders the caller may read, counted from their view.</summary>
    private JsonArray ShownSummaries()
    {
        var shown = new JsonArray();
        foreach (var summary in api.Mounts?.Summaries() ?? [])
        {
            if (summary is not JsonObject o) continue;
            var info = api.Mounts!.Get(o["id"]!.GetValue<string>());
            if (info == null || MountAs(info) is not { } mine) continue;
            var copy = (JsonObject)o.DeepClone();
            copy["count"] = mine.Count;
            shown.Add(copy);
        }
        return shown;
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

    // ---- import, export as an encrypted file and restore (spec 1b.7): the passphrase is in no log, audit entry or answer

    private static IActionResult FailTransfer(CliSecretException e) => e is CliSecretTransferRequestException t
        ? Bad(e.Message, "invalid", 400, new JsonObject { ["fields"] = new JsonObject(t.Fields.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)JsonValue.Create(f.Value)))) })
        : Fail(e);

    private static bool IsNames(JsonNode? n) => n is JsonArray a && a.All(IsString);

    private IActionResult? Take(Qodalis.Cli.Connections.CliActorRateLimit limit, string what)
    {
        if (limit.Reserve(api.Actor) != null) return null;
        var seconds = Math.Max(1, (int)Math.Ceiling(limit.RetryAfterMs(api.Actor) / 1000.0));
        Response.Headers["Retry-After"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Bad($"too many {what}: wait a while", "rate_limited", 429, new JsonObject { ["retryAfterSeconds"] = seconds });
    }

    private async Task<(CliSecretTransferPlan? Plan, JsonObject? Body, IActionResult? Error)> ImportPlanAsync()
    {
        var body = await BodyAsync() ?? [];
        if (body["comment"] != null && (!IsString(body["comment"]) || body["comment"]!.GetValue<string>().Length > 200))
            return (null, null, Bad("comment is text of at most 200 characters", "invalid", 400, FieldsOf("comment", "at most 200 characters")));
        if (body["names"] != null && !IsNames(body["names"]))
            return (null, null, Bad("names is a list of names", "invalid", 400, FieldsOf("names", "must be a list of names")));
        var comment = IsString(body["comment"]) ? body["comment"]!.GetValue<string>() : null;
        var plan = await CliSecretsTransferPlans.BuildImportAsync(View, CliSecretImportRequest.Of(body), api.Actor, comment);
        return (plan, body, null);
    }

    [HttpPost("import/preview")]
    public async Task<IActionResult> ImportPreview()
    {
        if (Gate(CliRoutePolicy.SecretsWrite) is { } refused) return refused;
        try
        {
            var (plan, _, error) = await ImportPlanAsync();
            if (error != null) return error;
            return Json(new JsonObject { ["items"] = new JsonArray([.. plan!.Rows.Select(r => (JsonNode?)r.ToJson())]), ["counts"] = plan.Counts().ToJson() });
        }
        catch (CliSecretException e)
        {
            return FailTransfer(e);
        }
    }

    [HttpPost("import")]
    public async Task<IActionResult> Import()
    {
        if (Gate(CliRoutePolicy.SecretsWrite) is { } refused) return refused;
        try
        {
            var (plan, body, error) = await ImportPlanAsync();
            if (error != null) return error;
            var folder = IsString(body!["folder"]) && body["folder"]!.GetValue<string>() != "" ? $", folder {body["folder"]!.GetValue<string>()}" : "";
            var env = IsString(body["env"]) && body["env"]!.GetValue<string>() != "" ? $", environment {body["env"]!.GetValue<string>()}" : "";
            var names = body["names"] is JsonArray n ? n.Select(x => x!.GetValue<string>()).ToList() : null;
            var result = await CliSecretsTransferPlans.ApplyAsync(View, plan!, names);
            api.AuditQuietly("secrets.import", $"{result.Created} created, {result.Updated} updated, {result.Same} unchanged{folder}{env}");
            return Json(result.ToJson());
        }
        catch (CliSecretException e)
        {
            return FailTransfer(e);
        }
    }

    [HttpPost("export")]
    public async Task<IActionResult> Export()
    {
        if (Gate(CliRoutePolicy.SecretsAdmin) is { } refused) return refused;
        var body = await BodyAsync() ?? [];
        var fields = new JsonObject();
        if (!IsString(body["passphrase"]) || body["passphrase"]!.GetValue<string>().Length < CliSecretTransfer.ExportMinPassphrase) fields["passphrase"] = $"needs at least {CliSecretTransfer.ExportMinPassphrase} characters";
        else if (body["passphrase"]!.GetValue<string>().Length > 1024) fields["passphrase"] = "is too long";
        if (body["paths"] != null && (body["paths"] is not JsonArray pa || pa.Any(p => !IsString(p) || !CliSecretConstants.IsValidName(p!.GetValue<string>().Trim('/'))))) fields["paths"] = "must be a list of secret names or folders";
        if (body["history"] != null && !(body["history"] is JsonValue h && h.GetValueKind() is JsonValueKind.True or JsonValueKind.False)) fields["history"] = "must be true or false";
        if (fields.Count > 0) return Bad("the export needs a passphrase of at least 12 characters", "invalid", 400, new JsonObject { ["fields"] = fields });
        if (Take(api.Exports, "exports") is { } limited) return limited;
        try
        {
            var paths = body["paths"] is JsonArray list ? list.Select(x => x!.GetValue<string>()).ToList() : null;
            var withHistory = body["history"] is JsonValue hv && hv.GetValueKind() == JsonValueKind.True;
            var (items, skipped) = View.ExportItems(paths is { Count: > 0 } ? paths : null, withHistory);
            if (items.Count == 0) return Bad("there is nothing to export", "invalid", 400, FieldsOf("paths", "no secret matches"));
            var plain = new JsonObject { ["format"] = 1, ["exportedAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture), ["items"] = new JsonArray([.. items.Select(i => (JsonNode?)i.ToJson())]) };
            var file = await CliSecretTransfer.SealExportFileAsync(plain.ToJsonString(), body["passphrase"]!.GetValue<string>());
            try
            {
                await api.AuditAsync("secrets.export", $"{items.Count} secret(s){(skipped > 0 ? $", {skipped} unreadable left out" : "")}{(paths is { Count: > 0 } ? $", paths {string.Join(' ', paths)}" : "")}{(withHistory ? ", with history" : "")}");
            }
            catch (Exception)
            {
                return Bad("the export could not be audited, so the file is not returned", "audit_failed", 500);
            }
            Response.Headers["Content-Disposition"] = $"attachment; filename=\"secrets-{DateTime.UtcNow:yyyy-MM-dd}.qcli\"";
            Response.Headers["X-Qcli-Secrets-Count"] = items.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new ContentResult { StatusCode = 200, ContentType = $"{CliSecretTransfer.ExportContentType}; charset=utf-8", Content = file };
        }
        catch (CliSecretException e)
        {
            return Fail(e);
        }
    }

    /// <summary>Opens the file of a restore request; the same answer for a wrong passphrase and for a file that is not one.</summary>
    private async Task<(CliSecretTransferPlan? Plan, string? ExportedAt, List<string>? Names, IActionResult? Error)> OpenRestoreAsync()
    {
        var body = await BodyAsync() ?? [];
        // The Console sends the text of the file as `content`
        var file = body["file"] ?? body["content"];
        var fields = new JsonObject();
        string? fileText = null;
        if (file is JsonValue fv && fv.GetValueKind() == JsonValueKind.String) fileText = fv.GetValue<string>();
        else if (file is JsonObject fo) fileText = fo.ToJsonString();
        if (fileText == null) fields["file"] = "must be the file";
        else if (fileText.Length > 2_000_000) fields["file"] = "is too large";
        if (!IsString(body["passphrase"]) || body["passphrase"]!.GetValue<string>() == "") fields["passphrase"] = "is required";
        if (body["names"] != null && !IsNames(body["names"])) fields["names"] = "must be a list of names";
        if (body["comment"] != null && (!IsString(body["comment"]) || body["comment"]!.GetValue<string>().Length > 200)) fields["comment"] = "at most 200 characters";
        if (fields.Count > 0) return (null, null, null, Bad("the file and the passphrase are required", "invalid", 400, new JsonObject { ["fields"] = fields }));
        if (Take(api.Openings, "tries at opening a file") is { } limited) return (null, null, null, limited);
        string plain;
        try
        {
            plain = await CliSecretTransfer.OpenExportFileAsync(fileText!, body["passphrase"]!.GetValue<string>());
        }
        catch (CliSecretExportFileException e)
        {
            return (null, null, null, Bad(e.Message, e.Code, 400));
        }
        var (items, exportedAt) = CliSecretsTransferPlans.ItemsOfExport(plain);
        var plan = await CliSecretsTransferPlans.BuildRestoreAsync(View, items, api.Actor, IsString(body["comment"]) ? body["comment"]!.GetValue<string>() : null);
        return (plan, exportedAt, body["names"] is JsonArray n ? n.Select(x => x!.GetValue<string>()).ToList() : null, null);
    }

    [HttpPost("restore/preview")]
    public async Task<IActionResult> RestorePreview()
    {
        if (Gate(CliRoutePolicy.SecretsAdmin) is { } refused) return refused;
        try
        {
            var (plan, exportedAt, _, error) = await OpenRestoreAsync();
            if (error != null) return error;
            var counts = plan!.Counts();
            var o = new JsonObject
            {
                ["items"] = new JsonArray([.. plan.Rows.Select(r => (JsonNode?)r.ToJson())]), ["counts"] = counts.ToJson(), ["overwrites"] = counts.Update,
                ["total"] = plan.Rows.Count, ["historyRestored"] = false,
            };
            if (exportedAt != null) o["exportedAt"] = exportedAt;
            return Json(o);
        }
        catch (CliSecretException e)
        {
            return FailTransfer(e);
        }
    }

    [HttpPost("restore")]
    public async Task<IActionResult> Restore()
    {
        if (Gate(CliRoutePolicy.SecretsAdmin) is { } refused) return refused;
        try
        {
            var (plan, _, names, error) = await OpenRestoreAsync();
            if (error != null) return error;
            var result = await CliSecretsTransferPlans.ApplyAsync(View, plan!, names);
            api.AuditQuietly("secrets.restore.file", $"{result.Created} created, {result.Updated} overwritten, {result.Same} unchanged");
            var o = result.ToJson();
            o["historyRestored"] = false;
            return Json(o);
        }
        catch (CliSecretException e)
        {
            return FailTransfer(e);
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
        var view = View;
        var info = await view.DescribeAsync(name);
        if (info == null) return Bad($"no secret {name}", "not_found", 404);
        if (!view.Can(name, CliSecretRuleKinds.Reveal)) return Bad($"you may not reveal {CliSecretRuleKinds.SplitKey(name).Name}", "forbidden", 403);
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
            if (version != null) value = await view.RevealVersionAsync(name, version.Value, field);
            else
            {
                value = await view.GetAsync(name, field, exact: true)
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

    // ---- labels, rules and folders (spec 1b.4)

    private sealed record RuleShown(string Kind, string Id, IReadOnlyList<string> Actions, CliSecretRuleOrigin? Origin);

    private static RuleShown Shown(CliSecretRule r) => new(r.Subject.Kind, r.Subject.Id, r.Actions, null);

    private static RuleShown Shown(CliSecretOriginRule r) => new(r.Subject.Kind, r.Subject.Id, r.Actions, r.Origin);

    /// <summary>The read-only <c>label</c> of each subject the server can name (never stored).</summary>
    private async Task<Dictionary<(string Kind, string Id), string>> LabelsAsync(IEnumerable<(string Kind, string Id)> subjects)
    {
        var labels = new Dictionary<(string, string), string>();
        if (api.SubjectLabels == null) return labels;
        foreach (var group in subjects.Distinct().GroupBy(s => s.Kind))
        {
            IReadOnlyDictionary<string, string> names;
            try { names = await api.SubjectLabels(group.Key, [.. group.Select(g => g.Id)]); }
            catch { continue; }
            foreach (var (id, label) in names) labels[(group.Key, id)] = label;
        }
        return labels;
    }

    private static JsonObject SubjectJson(string kind, string id, IReadOnlyDictionary<(string Kind, string Id), string> labels)
    {
        var o = new JsonObject { ["kind"] = kind, ["id"] = id };
        if (labels.TryGetValue((kind, id), out var label)) o["label"] = label;
        return o;
    }

    private static JsonArray RulesJson(IEnumerable<RuleShown> rules, IReadOnlyDictionary<(string Kind, string Id), string> labels) =>
        new([.. rules.Select(r =>
        {
            var o = new JsonObject { ["subject"] = SubjectJson(r.Kind, r.Id, labels), ["actions"] = new JsonArray([.. r.Actions.Select(a => (JsonNode?)JsonValue.Create(a))]) };
            if (r.Origin != null) o["origin"] = new JsonObject { ["kind"] = r.Origin.Kind, ["path"] = r.Origin.Path };
            return (JsonNode?)o;
        })]);

    private async Task<JsonArray> RulesJsonAsync(IReadOnlyList<RuleShown> rules) => RulesJson(rules, await LabelsAsync(rules.Select(r => (r.Kind, r.Id))));

    /// <summary>An explanation of access without the folders the person may not read: their names are not theirs to learn (an administrator sees all).</summary>
    private CliSecretAccessExplanation ReadableAccess(string name, CliSecretAccessExplanation access)
    {
        var person = api.Person();
        if (person.Admin) return access;
        var baseName = CliSecretRuleKinds.SplitKey(name).Name;
        bool Ok(string path) => path == "" || path == baseName || path == CliSecretRuleKinds.RootFolder || api.Vault!.PermitFolder(path, person, CliSecretRuleKinds.Read).Allowed;
        return new CliSecretAccessExplanation(access.Inherit, [.. access.Rules.Where(r => Ok(r.Origin.Path))], [.. access.Effective.Where(Ok)], access.CutAt != null && Ok(access.CutAt) ? access.CutAt : null);
    }

    /// <summary>A mount as the caller may see it: none under a folder they may not read; what they may read is counted from their own view, and the address and credential names and the last error stay with <c>secrets:admin</c>.</summary>
    private CliSecretMountInfo? MountAs(CliSecretMountInfo info)
    {
        var person = api.Person();
        if (person.Admin) return info;
        if (!api.Vault!.PermitFolder(info.Path, person, CliSecretRuleKinds.Read).Allowed) return null;
        var o = new JsonObject();
        foreach (var (k, v) in info.Json)
        {
            switch (k)
            {
                case "lastError" or "settings": break;
                case "secrets" when v is JsonObject credentials:
                    o[k] = new JsonObject(credentials.Select(c => KeyValuePair.Create<string, JsonNode?>(c.Key, new JsonObject { ["isSet"] = (c.Value as JsonObject)?["isSet"]?.DeepClone() ?? false })));
                    break;
                case "lastTest" when v is JsonObject test:
                    o[k] = new JsonObject { ["ok"] = test["ok"]?.DeepClone(), ["at"] = test["at"]?.DeepClone() };
                    break;
                default: o[k] = v?.DeepClone(); break;
            }
        }
        o["settings"] = new JsonObject();
        o["count"] = View.ListAsync(new CliSecretFilter { Folder = info.Path, Size = 1 }).GetAwaiter().GetResult().Total;
        return new CliSecretMountInfo(o);
    }

    private async Task<JsonObject> AccessJsonAsync(CliSecretAccessExplanation access)
    {
        var shown = access.Rules.Select(Shown).ToList();
        var o = new JsonObject { ["inherit"] = access.Inherit, ["rules"] = await RulesJsonAsync(shown), ["effective"] = new JsonArray([.. access.Effective.Select(e => (JsonNode?)JsonValue.Create(e))]) };
        if (access.CutAt != null) o["cutAt"] = access.CutAt;
        return o;
    }

    /// <summary>What a folder is as the API shows it; null when the caller cannot see one.</summary>
    private async Task<JsonObject?> FolderDetailAsync(string given)
    {
        var vault = api.Vault!;
        var view = View;
        var path = given == "" ? CliSecretRuleKinds.RootFolder : given;
        var shown = path == CliSecretRuleKinds.RootFolder ? "" : path;
        var record = vault.FolderRecords().FirstOrDefault(f => f.Path == path);
        var listed = view.Folders().FirstOrDefault(f => f.Path == path);
        if (record == null && listed == null && path != CliSecretRuleKinds.RootFolder) return null;
        if (record != null && listed == null && !vault.PermitFolder(path, api.Person(), CliSecretRuleKinds.Read).Allowed) return null;
        var rules = (record?.Rules ?? []).Select(Shown).ToList();
        var inherited = vault.InheritedRules(path).Select(Shown).ToList();
        var labels = await LabelsAsync(rules.Concat(inherited).Select(r => (r.Kind, r.Id)));
        var o = new JsonObject { ["path"] = shown };
        if (!string.IsNullOrEmpty(record?.Description)) o["description"] = record!.Description;
        o["rules"] = RulesJson(rules, labels);
        o["inherit"] = record?.Inherit != false;
        o["count"] = path == CliSecretRuleKinds.RootFolder ? view.Overview().Total : listed?.Count ?? 0;
        o["inherited"] = RulesJson(inherited, labels);
        if (record != null)
        {
            o["explicit"] = true;
            if (record.CreatedAt != null) o["createdAt"] = record.CreatedAt;
            if (record.UpdatedAt != null) o["updatedAt"] = record.UpdatedAt;
        }
        return o;
    }

    [HttpGet("environments")]
    public IActionResult Environments()
    {
        if (Gate(CliRoutePolicy.SecretsRead) is { } refused) return refused;
        return Json(new JsonObject { ["current"] = api.Vault!.Environment, ["known"] = new JsonArray([.. api.Vault.KnownEnvironments().Select(e => (JsonNode?)JsonValue.Create(e))]) });
    }

    // Create a folder: the body names the path (the same as PUT on the folder)
    [HttpPost("folders")]
    public async Task<IActionResult> CreateFolder()
    {
        var body = await BodyAsync() ?? [];
        if (!IsString(body["path"]) || body["path"]!.GetValue<string>() == "") return Bad("path is the path of the folder", "invalid", 400, FieldsOf("path", "is required"));
        var path = body["path"]!.GetValue<string>();
        body.Remove("path");
        return await Collection(["folders", .. path.Split('/')], "PUT", body);
    }

    /// <summary>The routes of the vault as a whole that sit behind <c>/-/</c>: folders and the access check.</summary>
    private async Task<IActionResult> Collection(string[] rest, string method, JsonObject? bodyGiven = null)
    {
        var verb = rest.Length > 0 ? rest[0] : "";
        var tail = rest.Length > 1 ? rest[1..] : [];
        var vault = api.Vault!;
        if (verb == "access" && tail.Length == 1 && tail[0] == "check" && method == "GET")
        {
            if (Gate(CliRoutePolicy.SecretsRead) is { } r1) return r1;
            var name = Request.Query.TryGetValue("name", out var nv) ? nv.ToString() : "";
            if (!CliSecretConstants.IsValidName(name)) return Bad("name is the name of a secret", "invalid", 400, FieldsOf("name", "must be a secret name"));
            var action = Request.Query.TryGetValue("action", out var av) ? av.ToString() : "read";
            if (!CliSecretRuleKinds.Actions.Contains(action)) return Bad($"action is one of {string.Join(", ", CliSecretRuleKinds.Actions)}", "invalid", 400, FieldsOf("action", $"must be one of {string.Join(", ", CliSecretRuleKinds.Actions)}"));
            // A secret that is hidden and one that is not there answer alike (an administrator may check a name that is not there yet)
            if (!api.Person().Admin && (vault.DescribeSync(name) == null || !View.Sees(name))) return Bad($"no secret {name}", "not_found", 404);
            var subject = Request.Query.TryGetValue("subject", out var sv) ? sv.ToString() : "";
            try
            {
                var (decision, kind, id) = vault.CheckSubject(name, subject, action);
                var labels = await LabelsAsync([(kind, id)]);
                var effective = ReadableAccess(name, new CliSecretAccessExplanation(true, [], decision.Effective, null)).Effective;
                return Json(new JsonObject
                {
                    ["name"] = name, ["action"] = action, ["allowed"] = decision.Allowed, ["reason"] = decision.Reason,
                    ["effective"] = new JsonArray([.. effective.Select(e => (JsonNode?)JsonValue.Create(e))]),
                    ["subject"] = SubjectJson(kind, id, labels),
                });
            }
            catch (CliSecretException e)
            {
                return Fail(e);
            }
        }
        if (verb == "backends" && tail.Length == 0 && method == "GET")
        {
            if (Gate(CliRoutePolicy.SecretsRead) is { } rb) return rb;
            if (api.Mounts == null) return Json(new JsonArray());
            return Json(new JsonArray([.. api.Mounts.Backends().Select(b =>
            {
                var o = new JsonObject { ["id"] = b.Id, ["title"] = b.Title };
                if (!string.IsNullOrEmpty(b.Description)) o["description"] = b.Description;
                o["capabilities"] = b.Capabilities.ToJson();
                o["fields"] = new JsonArray([.. b.Settings.Select(f => (JsonNode?)Qodalis.Cli.Connections.CliConnectionsApi.FieldData(f))]);
                return (JsonNode?)o;
            })]));
        }
        if (verb == "mounts") return await MountRoutes(tail, method);
        if (verb == "folders" && tail.Length >= 1)
        {
            var renaming = method == "POST" && tail.Length >= 2 && tail[^1] == "rename";
            var path = string.Join('/', renaming ? tail[..^1] : tail);
            try
            {
                if (renaming)
                {
                    if (Gate(CliRoutePolicy.SecretsAdmin) is { } r2) return r2;
                    var body = await BodyAsync() ?? [];
                    if (!IsString(body["to"]) || body["to"]!.GetValue<string>() == "") return Bad("to is the new path of the folder", "invalid", 400, FieldsOf("to", "is required"));
                    var to = body["to"]!.GetValue<string>();
                    var result = await vault.RenameFolderAsync(path, to);
                    api.AuditQuietly("secrets.folder.rename", $"{path} -> {to} ({result.Renamed} renamed)");
                    return Json(RenameJson(result));
                }
                if (method == "GET")
                {
                    if (Gate(CliRoutePolicy.SecretsRead) is { } r3) return r3;
                    var detail = await FolderDetailAsync(path);
                    return detail != null ? Json(detail) : Bad($"no folder {path}", "not_found", 404);
                }
                if (method == "PUT")
                {
                    if (Gate(CliRoutePolicy.SecretsWrite) is { } r4) return r4;
                    var person = api.Person();
                    var body = bodyGiven ?? await BodyAsync() ?? [];
                    if (vault.FolderRecords().Any(f => f.Path == path) && !vault.PermitFolder(path, person, CliSecretRuleKinds.Read).Allowed) return Bad($"no folder {path}", "not_found", 404);
                    // `rules: null` is no change, here and in what is written below
                    var rulesChange = body["rules"] != null || body.ContainsKey("inherit");
                    var allowed = rulesChange ? vault.ExplicitlyGranted(path, person, CliSecretRuleKinds.Admin, true) : vault.PermitFolder(path, person, CliSecretRuleKinds.Write).Allowed;
                    if (!allowed) return Bad(rulesChange ? "changing the rules of a folder needs secrets:admin or the admin right on it" : $"you may not change the folder {path}", "forbidden", 403);
                    var known = View.Folders().Any(f => f.Path == path);
                    var put = FolderPutOf(path, body);
                    await vault.PutFolderAsync(path, put);
                    api.AuditQuietly("secrets.folder.put", rulesChange ? $"{path} (rules)" : path);
                    return Json((await FolderDetailAsync(path))!, known ? 200 : 201);
                }
                if (method == "DELETE")
                {
                    if (Gate(CliRoutePolicy.SecretsWrite) is { } r5) return r5;
                    var person = api.Person();
                    if (!vault.FolderRecords().Any(f => f.Path == path) || !vault.PermitFolder(path, person, CliSecretRuleKinds.Read).Allowed) return Bad($"no folder {path}", "not_found", 404);
                    if (!vault.PermitFolder(path, person, CliSecretRuleKinds.Admin).Allowed) return Bad($"you may not delete the folder {path}", "forbidden", 403);
                    await vault.DeleteFolderAsync(path);
                    api.AuditQuietly("secrets.folder.delete", path);
                    return Json(new JsonObject { ["deleted"] = true });
                }
            }
            catch (CliSecretException e)
            {
                return Fail(e);
            }
        }
        return Bad("no such route", "not_found", 404);
    }

    private static readonly System.Text.RegularExpressions.Regex MountId = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The routes of the mounts behind <c>/-/mounts</c>: reads need secrets:read, everything else secrets:admin. No answer holds a value.</summary>
    private async Task<IActionResult> MountRoutes(string[] tail, string method)
    {
        var mounts = api.Mounts;
        if (mounts == null) return Bad("no such route", "not_found", 404);
        string Label(string id) => $"{id} ({mounts.Get(id)?.Path ?? "?"})";
        var body = method is "POST" or "PUT" ? await BodyAsync() ?? [] : [];
        static bool NotObject(JsonNode? n) => n != null && n is not JsonObject;
        try
        {
            if (tail.Length == 0 && method == "GET")
            {
                if (Gate(CliRoutePolicy.SecretsRead) is { } r1) return r1;
                CliListPage.TryRead(Request.Query, out var page, out var size, out var bad);
                if (bad != null) return bad;
                var q = Request.Query.TryGetValue("q", out var qv) && qv.ToString() is { Length: > 0 } qs ? qs : null;
                var mine = mounts.List(null, null, q).Items.Select(MountAs).OfType<CliSecretMountInfo>().ToList();
                var from = (page - 1) * size;
                return Json(new JsonObject { ["items"] = new JsonArray([.. mine.Skip(from).Take(size).Select(i => (JsonNode?)i.Json.DeepClone())]), ["total"] = mine.Count });
            }
            if (tail.Length == 0 && method == "POST")
            {
                if (Gate(CliRoutePolicy.SecretsAdmin) is { } r2) return r2;
                if (NotObject(body["settings"])) return Bad("settings is an object", "invalid", 400, FieldsOf("settings", "must be an object"));
                var input = new JsonObject();
                if (IsString(body["id"])) input["id"] = body["id"]!.DeepClone();
                input["path"] = body["path"]?.DeepClone();
                input["backend"] = body["backend"]?.DeepClone();
                if (IsString(body["description"])) input["description"] = body["description"]!.DeepClone();
                input["settings"] = body["settings"]?.DeepClone() ?? new JsonObject();
                foreach (var key in new[] { "refreshSeconds", "maxStaleSeconds", "readOnly" })
                    if (body.ContainsKey(key)) input[key] = body[key]?.DeepClone();
                var info = await mounts.CreateAsync(input);
                api.AuditQuietly("secrets.mount.create", $"{info.Id} ({info.Path})");
                return Json(info.Json, 201);
            }
            if (tail.Length == 1 && tail[0] == "test" && method == "POST")
            {
                if (Gate(CliRoutePolicy.SecretsAdmin) is { } r3) return r3;
                if (!IsString(body["backend"])) return Bad("backend is required", "invalid", 400, FieldsOf("backend", "is required"));
                if (NotObject(body["settings"])) return Bad("settings is an object", "invalid", 400, FieldsOf("settings", "must be an object"));
                if (body["id"] != null && !IsString(body["id"])) return Bad("id is text", "invalid", 400, FieldsOf("id", "must be text"));
                var actor = api.Actor;
                if (api.MountTests.Reserve(actor) is not { } slot)
                    return Bad("too many tests: try again in a minute", "rate_limited", 429, new JsonObject { ["retryAfterSeconds"] = Math.Max(1, (int)Math.Ceiling(api.MountTests.RetryAfterMs(actor) / 1000.0)) });
                try
                {
                    var target = new JsonObject { ["backend"] = body["backend"]!.DeepClone(), ["settings"] = body["settings"]?.DeepClone() ?? new JsonObject() };
                    if (IsString(body["id"])) target["id"] = body["id"]!.DeepClone();
                    var result = await mounts.TestAsync(target);
                    api.AuditQuietly("secrets.mount.test", IsString(body["id"]) ? body["id"]!.GetValue<string>() : $"(unsaved {body["backend"]!.GetValue<string>()})");
                    return Json(result.ToJson());
                }
                catch (CliSecretMountException e) when (e.Code == "invalid")
                {
                    // Settings that fail validation ran nothing: the slot is given back
                    api.MountTests.Release(actor, slot);
                    throw;
                }
            }
            var id = tail.Length > 0 ? tail[0] : "";
            if (!MountId.IsMatch(id)) return Bad("not a valid mount id", "invalid", 400, FieldsOf("id", "not a valid mount id"));
            if (tail.Length == 1 && method == "GET")
            {
                if (Gate(CliRoutePolicy.SecretsRead) is { } r4) return r4;
                return mounts.Get(id) is { } found && MountAs(found) is { } visible ? Json(visible.Json) : Bad($"there is no mount {id}", "not_found", 404);
            }
            if (tail.Length == 1 && method == "PUT")
            {
                if (Gate(CliRoutePolicy.SecretsAdmin) is { } r5) return r5;
                if (mounts.Get(id) is not { } current) return Bad($"there is no mount {id}", "not_found", 404);
                if (NotObject(body["settings"])) return Bad("settings is an object", "invalid", 400, FieldsOf("settings", "must be an object"));
                if (body["expectedVersion"] != null && !(body["expectedVersion"] is JsonValue ev && ev.TryGetValue<double>(out var evd) && evd == Math.Floor(evd))) return Bad("expectedVersion is a number", "invalid", 400, FieldsOf("expectedVersion", "must be a number"));
                var patch = new JsonObject();
                if (IsString(body["description"])) patch["description"] = body["description"]!.DeepClone();
                if (body.ContainsKey("settings")) patch["settings"] = body["settings"]?.DeepClone();
                foreach (var key in new[] { "refreshSeconds", "maxStaleSeconds", "readOnly" })
                    if (body.ContainsKey(key)) patch[key] = body[key]?.DeepClone();
                var expected = body["expectedVersion"] is JsonValue v && v.TryGetValue<double>(out var d) ? (long)d : current.Version;
                var info = await mounts.UpdateAsync(id, patch, expected);
                api.AuditQuietly("secrets.mount.update", Label(id));
                return Json(info.Json);
            }
            if (tail.Length == 1 && method == "DELETE")
            {
                if (Gate(CliRoutePolicy.SecretsAdmin) is { } r6) return r6;
                var was = Label(id);
                if (!await mounts.DeleteAsync(id)) return Bad($"there is no mount {id}", "not_found", 404);
                api.AuditQuietly("secrets.mount.delete", was);
                return Json(new JsonObject { ["deleted"] = true });
            }
            if (tail.Length == 2 && tail[1] == "test" && method == "POST")
            {
                if (Gate(CliRoutePolicy.SecretsAdmin) is { } r7) return r7;
                if (mounts.Get(id) == null) return Bad($"there is no mount {id}", "not_found", 404);
                if (Take(api.MountTests, "tests") is { } limited) return limited;
                var result = await mounts.TestAsync(id);
                api.AuditQuietly("secrets.mount.test", id);
                return Json(result.ToJson());
            }
            if (tail.Length == 2 && tail[1] == "refresh" && method == "POST")
            {
                if (Gate(CliRoutePolicy.SecretsAdmin) is { } r8) return r8;
                if (mounts.Get(id) == null) return Bad($"there is no mount {id}", "not_found", 404);
                var info = await mounts.RefreshAsync(id);
                api.AuditQuietly("secrets.mount.refresh", id);
                return Json(info.Json);
            }
        }
        catch (CliSecretException e)
        {
            return Fail(e);
        }
        return Bad("no such route", "not_found", 404);
    }

    private static JsonObject RenameJson(CliSecretFolderRename result)
    {
        var references = new JsonObject { ["updated"] = result.References.Updated };
        if (result.References.Settings != null) references["settings"] = result.References.Settings;
        if (result.References.Connections != null) references["connections"] = result.References.Connections;
        if (result.References.Mounts != null) references["mounts"] = result.References.Mounts;
        return new JsonObject
        {
            ["renamed"] = result.Renamed, ["from"] = result.From, ["to"] = result.To, ["references"] = references,
            ["unrewritten"] = new JsonArray([.. result.Unrewritten.Select(u =>
            {
                var o = new JsonObject { ["kind"] = u.Kind, ["name"] = u.Name };
                if (u.Id != null) o["id"] = u.Id;
                return (JsonNode?)o;
            })]),
        };
    }

    /// <summary>The body of a folder write, checked as the vault checks it (path first, then the fields together).</summary>
    private static CliSecretFolderPut FolderPutOf(string path, JsonObject body)
    {
        if ((path == CliSecretRuleKinds.RootFolder ? null : CliSecretConstants.FolderPathProblem(path)) is { } problem) throw new CliSecretValueException(problem);
        var problems = new Dictionary<string, string>();
        List<CliSecretRule>? rules = null;
        if (body["rules"] != null)
        {
            var (ruleProblem, checkedRules) = CliSecretAccess.CheckRules(body["rules"]);
            if (ruleProblem != null) problems["rules"] = ruleProblem;
            else rules = checkedRules;
        }
        string? description = null;
        if (body.ContainsKey("description") && body["description"] != null)
        {
            if (!IsString(body["description"]) || body["description"]!.GetValue<string>().Length > 500) problems["description"] = "must be text of at most 500 characters";
            else description = body["description"]!.GetValue<string>();
        }
        else if (body.ContainsKey("description")) description = "";
        bool? inherit = null;
        if (body.ContainsKey("inherit"))
        {
            if (body["inherit"] is JsonValue iv && iv.GetValueKind() is JsonValueKind.True or JsonValueKind.False) inherit = iv.GetValue<bool>();
            else problems["inherit"] = "must be true or false";
        }
        if (problems.Count > 0) throw new CliSecretFieldsException(problems);
        return new CliSecretFolderPut { Description = description, Rules = rules, Inherit = inherit };
    }

    [AcceptVerbs("GET", "PUT", "POST", "DELETE", Route = "{**path}")]
    public async Task<IActionResult> One(string path)
    {
        var segments = (path ?? "").Split('/');
        if (segments[0] == "-") return await Collection(segments[1..], Request.Method);
        // The folder routes as the Console writes them: /folders/<path>, the root at /folders/-/root, an action after /-/ (rename)
        if (segments[0] == "folders" && segments.Length >= 2)
        {
            var folderTail = segments[1..];
            if (folderTail.Length == 2 && folderTail[0] == "-" && folderTail[1] == "root") return await Collection(["folders", CliSecretRuleKinds.RootFolder], Request.Method);
            var d = Array.IndexOf(folderTail, "-");
            if (d >= 0)
            {
                if (string.Join('/', folderTail[(d + 1)..]) == "rename") return await Collection(["folders", .. folderTail[..d], "rename"], Request.Method);
                return Bad("no such route", "not_found", 404);
            }
            return await Collection(["folders", .. folderTail], Request.Method);
        }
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
        var baseName = string.Join('/', nameParts);
        var known = action.Length != 0 || method is "GET" or "PUT" or "DELETE";
        if (!known) return Bad("no such route", "not_found", 404);
        if (!CliSecretConstants.IsValidName(baseName)) return Bad("not a valid secret name", "invalid_name");
        var (env, envError) = EnvOf();
        if (envError != null) return envError;
        // The key of the record the route is about: the secret, or its value in an environment
        var name = CliSecretRuleKinds.KeyOf(baseName, env);
        var view = View;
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
                    var info = await view.DescribeAsync(name);
                    JsonObject o;
                    // `resolved`: an environment without a value of its own answers the base value, marked
                    if (info == null && env != null && Request.Query["resolved"] == "true" && await view.DescribeAsync(baseName) is { } fallback)
                    {
                        o = CliSecretsApi.InfoJson(fallback);
                        o["fallback"] = true;
                    }
                    else if (info == null) return Bad($"no secret {name}", "not_found", 404);
                    else o = CliSecretsApi.InfoJson(info);
                    o["usedBy"] = new JsonArray([.. (env != null ? [] : api.UsedBy(name)).Select(u => (JsonNode?)u.ToJson())]);
                    return Json(o);
                }
                if (method == "PUT")
                {
                    if (Gate(CliRoutePolicy.SecretsWrite) is { } r2) return r2;
                    var input = PutOf(await BodyAsync() ?? [], api.Actor, out var invalid);
                    if (input == null) return invalid!;
                    var existing = await view.DescribeAsync(name);
                    if (existing?.Managed == true) return Bad($"{name} is managed by the server: change the setting or connection it belongs to", "managed", 409);
                    // What the service did decides the audit entry, never a comparison of timestamps
                    var (info, change) = await view.PutWithChangeAsync(name, input);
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
                var current = await view.DescribeAsync(name);
                if (current == null) return Bad($"no secret {name}", "not_found", 404);
                if (current.Managed) return Bad($"{name} is managed by the server: it is removed with the setting or connection it belongs to", "managed", 409);
                var uses = env != null ? [] : api.UsedBy(name);
                if (uses.Count > 0 && Request.Query["force"] != "true")
                    return Bad($"{name} is used by {uses.Count} setting(s) or connection(s)", "in_use", 409,
                        new JsonObject { ["usedBy"] = new JsonArray([.. uses.Select(u => (JsonNode?)u.ToJson())]) });
                await view.DeleteAsync(name);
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
                var existing = await view.DescribeAsync(name);
                if (existing == null) return Bad($"no secret {name}", "not_found", 404);
                if (existing.Managed) return Bad($"{name} is managed by the server", "managed", 409);
                if (body["comment"] is { } cm && (!IsString(cm) || cm.GetValue<string>().Length > 200)) return Bad("comment is text of at most 200 characters", "invalid", 400, FieldsOf("comment", "at most 200 characters"));
                if (body["field"] is { } fl && !IsString(fl)) return Bad("field is the name of a field", "invalid", 400, FieldsOf("field", "must be text"));
                if (body.ContainsKey("generate") && body["generate"] is not JsonObject) return Bad("generate is an object", "invalid", 400, FieldsOf("generate", "must be an object"));
                if (body["value"] is { } vl && !IsString(vl)) return Bad("value is text", "invalid", 400, FieldsOf("value", "must be text"));
                var info = await view.RotateAsync(name, new CliSecretRotate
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
                if (await view.DescribeAsync(name) == null) return Bad($"no secret {name}", "not_found", 404);
                var items = new List<(string At, JsonObject Item)>();
                if (kind != "audit")
                {
                    foreach (var u in api.Vault!.UsageOf(baseName))
                        items.Add((u.LastUsedAt, new JsonObject { ["kind"] = "usage", ["at"] = u.LastUsedAt, ["consumer"] = u.Consumer, ["firstUsedAt"] = u.FirstUsedAt, ["lastUsedAt"] = u.LastUsedAt, ["count"] = u.Count }));
                }
                if (kind != "usage")
                {
                    foreach (var e in await api.AuditEntriesAsync(name))
                    {
                        var details = e.Details ?? "";
                        if (CliSecretsApi.SecretOfAudit(e) != name) continue;
                        var at = CliSecretExpiry.Iso(e.Timestamp);
                        items.Add((at, new JsonObject { ["kind"] = "audit", ["at"] = at, ["event"] = e.Event, ["actor"] = e.Actor ?? e.Username, ["details"] = details }));
                    }
                }
                var ordered = items.OrderByDescending(i => i.At, StringComparer.Ordinal).ToList();
                var from = (apage - 1) * asize;
                return Json(new JsonObject { ["items"] = new JsonArray([.. ordered.Skip(from).Take(asize).Select(i => (JsonNode?)i.Item)]), ["total"] = ordered.Count });
            }
            if (verb == "rules" && action.Length == 1 && method == "PUT")
            {
                if (Gate(CliRoutePolicy.SecretsWrite) is { } r9) return r9;
                if (env != null) return Bad("rules belong to the secret, not to one of its environments", "invalid", 400, FieldsOf("env", "rules take no environment"));
                var existing = await view.DescribeAsync(name);
                if (existing == null) return Bad($"no secret {name}", "not_found", 404);
                if (existing.Managed) return Bad($"{name} is managed by the server and takes no rules", "managed", 409);
                if (!api.Vault!.ExplicitlyGranted(name, api.Person(), CliSecretRuleKinds.Admin, false)) return Bad("changing the rules of a secret needs secrets:admin or the admin right on it", "forbidden", 403);
                var body = await BodyAsync() ?? [];
                if (body["rules"] is not JsonArray list) return Bad("rules is a list", "invalid", 400, FieldsOf("rules", "must be a list"));
                var (problem, rules) = CliSecretAccess.CheckRules(list);
                if (problem != null) return Fail(new CliSecretFieldsException("rules", problem));
                bool? inherit = null;
                if (body.ContainsKey("inherit"))
                {
                    if (body["inherit"] is JsonValue iv && iv.GetValueKind() is JsonValueKind.True or JsonValueKind.False) inherit = iv.GetValue<bool>();
                    else return Fail(new CliSecretFieldsException("inherit", "must be true or false"));
                }
                var info = await api.Vault.SetRulesAsync(name, rules!, inherit);
                api.AuditQuietly("secrets.rules", $"{name}: {list.Count} rule(s){(inherit == false ? ", not inherited" : "")}");
                var o = ZeroUsage(info);
                o["access"] = await AccessJsonAsync(ReadableAccess(name, api.Vault.ExplainAccess(name)));
                return Json(o);
            }
            if (verb == "access" && action.Length == 1 && method == "GET")
            {
                if (Gate(CliRoutePolicy.SecretsRead) is { } r10) return r10;
                if (await view.DescribeAsync(name) == null) return Bad($"no secret {name}", "not_found", 404);
                return Json(await AccessJsonAsync(ReadableAccess(name, api.Vault!.ExplainAccess(name))));
            }
            if (verb == "versions")
            {
                if (action.Length == 1 && method == "GET")
                {
                    if (Gate(CliRoutePolicy.SecretsRead) is { } r4) return r4;
                    CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
                    if (bad != null) return bad;
                    var result = await view.VersionsAsync(name, page, size);
                    return Json(new JsonObject { ["items"] = new JsonArray([.. result.Items.Select(VersionJson)]), ["total"] = result.Total });
                }
                if (action.Length == 3 && action[2] == "reveal" && method == "POST") return await Reveal(name, version, false);
                if (action.Length == 3 && action[2] == "restore" && method == "POST")
                {
                    if (Gate(CliRoutePolicy.SecretsWrite) is { } r5) return r5;
                    var existing = await view.DescribeAsync(name);
                    if (existing == null) return Bad($"no secret {name}", "not_found", 404);
                    if (existing.Managed) return Bad($"{name} is managed by the server", "managed", 409);
                    var info = await view.RestoreAsync(name, version!.Value, new CliSecretSetOptions { By = api.Actor });
                    api.AuditQuietly("secrets.restore", $"{name} v{version}");
                    return Json(ZeroUsage(info));
                }
                if (action.Length == 2 && method == "DELETE")
                {
                    if (Gate(CliRoutePolicy.SecretsAdmin) is { } r6) return r6;
                    await view.DeleteVersionAsync(name, version!.Value);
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
