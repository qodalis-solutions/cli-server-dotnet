using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Controllers;

/// <summary>
/// <c>/api/v1/qcli/cache</c> (contract section 14; the route policy decides <c>cache:read</c> or <c>cache:manage</c>): <c>GET /stats</c>, <c>GET /keys</c>,
/// <c>GET /entry</c> and <c>POST /clear</c>.
/// </summary>
[ApiController]
[Route("api/v1/qcli/cache")]
public class CliCacheController(CliCacheApi api, Qodalis.Cli.Events.CliServerInstance? instance = null) : ControllerBase
{
    private IActionResult Fail(CliCacheApiException e) => StatusCode(e.Status, new { error = e.Code, message = e.Message });

    [HttpGet("stats")]
    public async Task<IActionResult> Stats([FromQuery] string? store)
    {
        try
        {
            return Ok(await api.StatsAsync(store));
        }
        catch (CliCacheApiException e)
        {
            return Fail(e);
        }
    }

    [HttpGet("keys")]
    public async Task<IActionResult> Keys([FromQuery] string? ns, [FromQuery(Name = "namespace")] string? @namespace, [FromQuery] string? q, [FromQuery] string? store)
    {
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        try
        {
            var (items, total) = await api.KeysAsync(store, @namespace ?? ns, q, page, size);
            return Ok(new { items, total });
        }
        catch (CliCacheApiException e)
        {
            return Fail(e);
        }
    }

    [HttpGet("entry")]
    public async Task<IActionResult> Entry([FromQuery] string? key, [FromQuery] string? store)
    {
        try
        {
            return Ok(await api.EntryAsync(store, key));
        }
        catch (CliCacheApiException e)
        {
            return Fail(e);
        }
    }

    [HttpPost("clear")]
    public async Task<IActionResult> Clear([FromBody] JsonObject? body)
    {
        string? Text(string name) => body?[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
        var all = body?["all"] is JsonValue a && a.TryGetValue<bool>(out var b) && b;
        try
        {
            var registered = Text("registered") ?? (body?["registered"] != null ? "" : null);
            var deleted = await api.ClearAsync(Text("store"), Text("key"), Text("tag"), Text("namespace"), all, HttpContext.GetCliPrincipal(), registered);
            // A registered cache is cleared on this copy only: the answer says it was and which copy (the name its heartbeats use), contract 36
            if (registered != null) return Ok(new { cleared = true, copy = instance?.InstanceId ?? "", deleted });
            return Ok(new { deleted });
        }
        catch (CliCacheApiException e)
        {
            return Fail(e);
        }
    }
}
