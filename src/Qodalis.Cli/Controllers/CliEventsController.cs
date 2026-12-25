using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Controllers;

/// <summary>
/// <c>/api/v1/qcli/events</c> (contract section 9; the route policy decides <c>events:read</c>, <c>events:publish</c> or <c>events:admin</c>):
/// <c>GET /catalog</c>, <c>POST /publish</c>, <c>GET/POST/PUT/DELETE /types</c>, <c>GET /transport</c>, <c>GET /history</c>, <c>GET /connections</c>,
/// <c>GET /subscribers</c>, <c>GET /dead-letters</c>, <c>POST /dead-letters/replay</c> and <c>/discard</c>. A bad <c>page</c> or <c>size</c> is a 400 <c>{ error, field }</c>.
/// </summary>
[ApiController]
[Route("api/v1/qcli/events")]
public class CliEventsController(CliEventsApi api) : ControllerBase
{
    private CliPrincipal? Caller => HttpContext.GetCliPrincipal();

    private IActionResult Fail(CliEventsApiException e) => StatusCode(e.Status, new { error = e.Code, message = e.Message, issues = e.Details });

    private IActionResult Fail(CliCustomTypeException e) => StatusCode(e.Status, new { error = e.Code, message = e.Message, issues = e.Issues });

    /// <summary>The declared event types; one a caller is not in the audience of comes without schema and sample.</summary>
    [HttpGet("catalog")]
    public IActionResult GetCatalog([FromQuery] string? q = null, [FromQuery] string? source = null)
    {
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        return Ok(CliListPage.Of(api.Catalog(q, source, Caller), page, size));
    }

    /// <summary>Publishes an event by hand (source <c>manual</c>).</summary>
    [HttpPost("publish")]
    public async Task<IActionResult> Publish([FromBody] JsonObject body, CancellationToken ct)
    {
        try
        {
            var type = body["type"] is JsonValue t && t.TryGetValue<string>(out var s) ? s : null;
            var id = await api.PublishAsync(type ?? "", body["data"] as JsonObject, Caller, ct);
            return Ok(new { id });
        }
        catch (CliEventsApiException e)
        {
            return Fail(e);
        }
    }

    /// <summary>The custom types.</summary>
    [HttpGet("types")]
    public IActionResult GetTypes()
    {
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        return Ok(CliListPage.Of(api.CustomTypes(Caller), page, size));
    }

    /// <summary>Declares a custom type.</summary>
    [HttpPost("types")]
    public async Task<IActionResult> CreateType([FromBody] JsonNode? body, CancellationToken ct)
    {
        try
        {
            var entry = await api.Custom.CreateAsync(body, Caller?.UserName ?? "anonymous", ct);
            await api.AuditAsync("events.type.created", Caller, entry.Type);
            return Created($"api/v1/qcli/events/types/{entry.Type}", entry);
        }
        catch (CliCustomTypeException e)
        {
            return Fail(e);
        }
    }

    /// <summary>Changes a custom type.</summary>
    [HttpPut("types/{type}")]
    public async Task<IActionResult> UpdateType(string type, [FromBody] JsonNode? body, CancellationToken ct)
    {
        try
        {
            var entry = await api.Custom.UpdateAsync(type, body, Caller?.UserName ?? "anonymous", ct);
            await api.AuditAsync("events.type.updated", Caller, type);
            return Ok(entry);
        }
        catch (CliCustomTypeException e)
        {
            return Fail(e);
        }
    }

    /// <summary>Deletes a custom type.</summary>
    [HttpDelete("types/{type}")]
    public async Task<IActionResult> DeleteType(string type, CancellationToken ct)
    {
        try
        {
            await api.Custom.RemoveAsync(type, Caller?.UserName ?? "anonymous", ct);
            await api.AuditAsync("events.type.deleted", Caller, type);
            return NoContent();
        }
        catch (CliCustomTypeException e)
        {
            return Fail(e);
        }
    }

    /// <summary>The transport, this copy's id and the groups with their counters.</summary>
    [HttpGet("transport")]
    public async Task<IActionResult> GetTransport(CancellationToken ct) => Ok(await api.TransportAsync(ct));

    /// <summary>The last events this copy saw, newest first.</summary>
    [HttpGet("history")]
    public IActionResult GetHistory([FromQuery] string? type = null, [FromQuery] string? q = null, [FromQuery] string? correlationId = null)
    {
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        var (items, total) = api.History(type, q, correlationId, Caller, page, size);
        return Ok(new { items, total });
    }

    /// <summary>The connected events sockets.</summary>
    [HttpGet("connections")]
    public IActionResult GetConnections()
    {
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        return Ok(CliListPage.Of(api.Connections(), page, size));
    }

    /// <summary>Who reacts to events: flows, runs waiting for an event, jobs, handlers of the server and its plugins, and sockets by pattern (<c>events:admin</c>; <c>size</c> up to 500).</summary>
    [HttpGet("subscribers")]
    public async Task<IActionResult> GetSubscribers([FromQuery] string? type = null, [FromQuery] string? kind = null, [FromQuery] string? q = null, CancellationToken ct = default)
    {
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad, 500);
        if (bad != null) return bad;
        var (items, total, incomplete) = await api.SubscribersAsync(new CliEventSubscribersQuery(page, size, type, kind, q), Caller, ct);
        return Ok(new CliEventSubscribersAnswer(items, total, incomplete ? true : null));
    }

    /// <summary>The dead letters of a group.</summary>
    [HttpGet("dead-letters")]
    public async Task<IActionResult> GetDeadLetters([FromQuery] string? group, CancellationToken ct)
    {
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        try
        {
            var (items, total) = await api.DeadLettersAsync(group, page, size, ct);
            return Ok(new { items = items.Select(Project), total });
        }
        catch (CliEventsApiException e)
        {
            return Fail(e);
        }
    }

    /// <summary>Puts dead letters back (<c>{ group, ids? }</c>).</summary>
    [HttpPost("dead-letters/replay")]
    public async Task<IActionResult> Replay([FromBody] JsonObject body, CancellationToken ct)
    {
        try
        {
            return Ok(new { replayed = await api.ReplayAsync(Str(body, "group"), Ids(body), Caller, ct) });
        }
        catch (CliEventsApiException e)
        {
            return Fail(e);
        }
    }

    /// <summary>Discards dead letters (<c>{ group, ids? }</c>).</summary>
    [HttpPost("dead-letters/discard")]
    public async Task<IActionResult> Discard([FromBody] JsonObject body, CancellationToken ct)
    {
        try
        {
            return Ok(new { discarded = await api.DiscardAsync(Str(body, "group"), Ids(body), Caller, ct) });
        }
        catch (CliEventsApiException e)
        {
            return Fail(e);
        }
    }

    private static string? Str(JsonObject body, string name) => body[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static IReadOnlyList<string>? Ids(JsonObject body) => body["ids"] is JsonArray a ? [.. a.Select(i => i?.GetValue<string>() ?? "")] : null;

    private object Project(CliEventDeadLetter d) => new { id = d.Id, group = d.Group, attempts = d.Attempts, error = d.Error, failedAt = d.FailedAt, @event = api.View(d.Event, true) };
}

/// <summary>The answer of <c>GET /events/subscribers</c>; <c>incomplete</c> is left out unless a plugin's provider failed or was too slow.</summary>
public sealed record CliEventSubscribersAnswer(
    [property: System.Text.Json.Serialization.JsonPropertyName("items")] IReadOnlyList<CliEventSubscriber> Items,
    [property: System.Text.Json.Serialization.JsonPropertyName("total")] int Total,
    [property: System.Text.Json.Serialization.JsonPropertyName("incomplete"), System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Incomplete);
