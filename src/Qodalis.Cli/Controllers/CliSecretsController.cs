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

    private static IActionResult Fail(CliSecretException e) => Error(e.Code == "invalid" ? 400 : e.Code == "scope" ? 403 : 409, e.Message, e.Code);

    private static bool ValidName(string name) => CliSecretConstants.IsValidName(name);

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

    [HttpGet("")]
    public async Task<IActionResult> List([FromQuery] string? q, [FromQuery] string? owner, [FromQuery] string? managed)
    {
        if (Gate(CliRoutePolicy.SecretsRead) is { } refused) return refused;
        // the list always pages: page 1 of 20 unless asked otherwise
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        var filter = new CliSecretFilter
        {
            Page = page,
            Size = size,
            Q = string.IsNullOrEmpty(q) ? null : q,
            SharedOnly = Request.Query.ContainsKey("owner") && owner is null or "" or "none",
            Owner = owner is null or "" or "none" ? null : owner,
            Managed = managed is "true" or "false" ? managed == "true" : null,
        };
        var result = await api.Vault!.ListAsync(filter);
        var items = new JsonArray();
        foreach (var info in result.Items) items.Add(api.ListItem(info));
        return Content(new JsonObject { ["items"] = items, ["total"] = result.Total }.ToJsonString(), "application/json");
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
        return Content(o.ToJsonString(), "application/json");
    }

    [HttpPost("migrate")]
    public async Task<IActionResult> Migrate()
    {
        if (Gate(CliRoutePolicy.SecretsAdmin) is { } refused) return refused;
        try
        {
            var (moved, failed) = await api.Migrate();
            api.AuditQuietly("secrets.migrate", $"{moved} moved, {failed} failed");
            return Content(new JsonObject { ["moved"] = moved, ["failed"] = failed }.ToJsonString(), "application/json");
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
            return Content(new JsonObject { ["rewrapped"] = result.Rewrapped, ["unreadable"] = result.Unreadable }.ToJsonString(), "application/json");
        }
        catch (CliSecretException e)
        {
            return Fail(e);
        }
    }

    [HttpGet("{name}")]
    public async Task<IActionResult> One(string name)
    {
        if (Gate(CliRoutePolicy.SecretsRead) is { } refused) return refused;
        if (!ValidName(name)) return Error(400, "not a valid secret name", "invalid_name");
        var info = await api.Vault!.DescribeAsync(name);
        if (info == null) return Error(404, $"no secret {name}", "not_found");
        var o = CliSecretsApi.InfoJson(info);
        o["usedBy"] = new JsonArray([.. api.UsedBy(name).Select(u => (JsonNode?)u.ToJson())]);
        return Content(o.ToJsonString(), "application/json");
    }

    [HttpPut("{name}")]
    public async Task<IActionResult> Put(string name)
    {
        if (Gate(CliRoutePolicy.SecretsWrite) is { } refused) return refused;
        if (!ValidName(name)) return Error(400, "not a valid secret name", "invalid_name");
        var body = await BodyAsync() ?? [];
        var value = body["value"];
        var description = body["description"];
        var owner = body["owner"];
        if (value != null && !IsString(value)) return Error(400, "value is text");
        if (description != null && !IsString(description)) return Error(400, "description is text");
        if (owner != null && (!IsString(owner) || owner.GetValue<string>().Length == 0)) return Error(400, "owner is a plugin id or null");
        var vault = api.Vault!;
        var existing = await vault.DescribeAsync(name);
        if (existing?.Managed == true) return Error(409, $"{name} is managed by the server: change the setting or connection it belongs to", "managed");
        var options = new CliSecretSetOptions
        {
            Description = description?.GetValue<string>(),
            OwnerSet = body.ContainsKey("owner"),
            Owner = owner?.GetValue<string>(),
        };
        try
        {
            if (value == null)
            {
                // Metadata only: the same value, sealed again at the next version
                if (existing == null) return Error(400, "value is required to create a secret");
                var current = vault.Get(name);
                if (current == null) return Error(409, $"{name} cannot be read with this server's keys (it needs {existing.Kid})", "unreadable");
                var updated = await vault.SetAsync(name, current, options);
                api.AuditQuietly("secrets.update", name);
                return Content(CliSecretsApi.InfoJson(updated).ToJsonString(), "application/json");
            }
            var info = await vault.SetAsync(name, value.GetValue<string>(), options);
            api.AuditQuietly(existing != null ? "secrets.set" : "secrets.create", name);
            return new ContentResult { StatusCode = existing != null ? 200 : 201, ContentType = "application/json", Content = CliSecretsApi.InfoJson(info).ToJsonString() };
        }
        catch (CliSecretException e)
        {
            return Fail(e);
        }
    }

    private static bool IsString(JsonNode node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String;

    [HttpDelete("{name}")]
    public async Task<IActionResult> Delete(string name, [FromQuery] string? force)
    {
        if (Gate(CliRoutePolicy.SecretsWrite) is { } refused) return refused;
        if (!ValidName(name)) return Error(400, "not a valid secret name", "invalid_name");
        var vault = api.Vault!;
        var existing = await vault.DescribeAsync(name);
        if (existing == null) return Error(404, $"no secret {name}", "not_found");
        if (existing.Managed) return Error(409, $"{name} is managed by the server: it is removed with the setting or connection it belongs to", "managed");
        var uses = api.UsedBy(name);
        if (uses.Count > 0 && force != "true")
            return new ContentResult
            {
                StatusCode = 409, ContentType = "application/json",
                Content = new JsonObject
                {
                    ["error"] = $"{name} is used by {uses.Count} setting(s) or connection(s)", ["code"] = "in_use",
                    ["usedBy"] = new JsonArray([.. uses.Select(u => (JsonNode?)u.ToJson())]),
                }.ToJsonString(),
            };
        try
        {
            await vault.DeleteAsync(name);
        }
        catch (CliSecretException e)
        {
            return Fail(e);
        }
        api.AuditQuietly("secrets.delete", uses.Count > 0 ? $"{name} (forced, used by {uses.Count})" : name);
        return Content(new JsonObject { ["deleted"] = true }.ToJsonString(), "application/json");
    }

    [HttpPost("{name}/reveal")]
    public async Task<IActionResult> Reveal(string name)
    {
        if (Gate(CliRoutePolicy.SecretsReveal) is { } refused) return refused;
        if (!ValidName(name)) return Error(400, "not a valid secret name", "invalid_name");
        var body = await BodyAsync() ?? [];
        var reason = body["reason"] is JsonValue r && r.GetValueKind() == JsonValueKind.String ? r.GetValue<string>().Trim() : "";
        if (reason.Length < 3 || reason.Length > 200) return Error(400, "reason is required: 3 to 200 characters");
        var vault = api.Vault!;
        var info = await vault.DescribeAsync(name);
        if (info == null) return Error(404, $"no secret {name}", "not_found");
        var value = vault.Get(name);
        if (value == null) return Error(409, $"{name} cannot be read with this server's keys (it needs {info.Kid})", "unreadable");
        // The value leaves only when the reveal is on record
        try
        {
            await api.AuditAsync("secrets.reveal", $"{name}: {reason}");
        }
        catch (Exception)
        {
            return Error(500, "the reveal could not be audited, so the value is not returned", "audit_failed");
        }
        return Content(new JsonObject { ["value"] = value }.ToJsonString(), "application/json");
    }
}
