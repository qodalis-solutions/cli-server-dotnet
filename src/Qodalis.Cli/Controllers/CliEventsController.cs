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
            // data is an object when it is given (an array or a string is not published as an empty event)
            if (body["data"] != null && body["data"] is not JsonObject) return BadRequest(new { error = "data is an object", code = "invalid_request" });
            // A delay (contract 28.1): notBefore or delaySeconds, not both; the event waits in the scheduled events store until it is due
            var (id, due) = await api.PublishAsync(type ?? "", body["data"] as JsonObject, body["notBefore"], body["delaySeconds"], Caller, ct);
            return StatusCode(201, due is { } at ? new { id, type, notBefore = CliScheduledEvents.Iso(at) } : (object)new { id, type });
        }
        catch (CliEventsApiException e)
        {
            // One shape on this route, as on the other servers: { error: <message>, code }; a bad type is invalid_request
            return StatusCode(e.Status, new { error = e.Message, code = e.Code == "invalid_type" ? "invalid_request" : e.Code, issues = e.Details });
        }
        catch (CliEventScheduleException e)
        {
            return StatusCode(e.Status, new { error = e.Message, code = e.Code });
        }
    }

    /// <summary>The delayed events waiting for their time (contract 28.1 and 32; <c>events:admin</c>, who sees every row).</summary>
    [HttpGet("scheduled")]
    public async Task<IActionResult> GetScheduled([FromQuery] string? type = null, CancellationToken ct = default)
    {
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        try
        {
            var (items, total) = await api.ScheduledAsync(string.IsNullOrEmpty(type) ? null : type, page, size, Caller, includeChain: true, ct);
            return Ok(new { total, items });
        }
        catch (CliEventsApiException e)
        {
            return Fail(e);
        }
    }

    /// <summary>Cancels a scheduled event (<c>events:operate</c>): 204, or 404 <c>unknown_scheduled</c> when it went out already or the caller could not see it.</summary>
    [HttpDelete("scheduled/{id}")]
    public async Task<IActionResult> CancelScheduled(string id, CancellationToken ct)
    {
        var (cancelled, forbidden) = await api.CancelScheduledAsync(id, Caller, ct);
        if (forbidden) return StatusCode(403, new { error = $"forbidden: missing permission {CliRoutePolicy.EventsOperate}" });
        return cancelled ? NoContent() : NotFound(new { error = $"no scheduled event {id} (it may have gone out already)", code = "unknown_scheduled" });
    }

    /// <summary>The groups, which are the queues (contract 28.3; <c>events:admin</c>).</summary>
    [HttpGet("groups")]
    public async Task<IActionResult> GetGroups([FromQuery] string? q = null, CancellationToken ct = default)
    {
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        return Ok(CliListPage.Of(await api.GroupsAsync(q, ct), page, size));
    }

    private (string? Confirm, string? Before) ConfirmAndBefore(JsonNode? body)
    {
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        var query = Request.Query;
        return (query.TryGetValue("confirm", out var c) ? c.ToString() : Text(body?["confirm"]), query.TryGetValue("before", out var b) ? b.ToString() : Text(body?["before"]));
    }

    private IActionResult Operated(CliEventsApi.OperateResult r) => StatusCode(r.Status, r.Body);

    /// <summary>Pauses a group (<c>events:operate</c>, audited; a system group needs <c>confirm=&lt;group&gt;</c>).</summary>
    [HttpPost("groups/{group}/pause")]
    public async Task<IActionResult> PauseGroup(string group, [FromBody] JsonNode? body = null, CancellationToken ct = default) =>
        Operated(await api.SetGroupStateAsync(group, true, ConfirmAndBefore(body).Confirm, Caller, ct));

    /// <summary>Resumes a paused group.</summary>
    [HttpPost("groups/{group}/resume")]
    public async Task<IActionResult> ResumeGroup(string group, [FromBody] JsonNode? body = null, CancellationToken ct = default) =>
        Operated(await api.SetGroupStateAsync(group, false, ConfirmAndBefore(body).Confirm, Caller, ct));

    /// <summary>Drops a group's pending deliveries, never the ones in flight, the dead letters or the events.</summary>
    [HttpPost("groups/{group}/purge")]
    public async Task<IActionResult> PurgeGroup(string group, [FromBody] JsonNode? body = null, CancellationToken ct = default) =>
        Operated(await api.PurgeGroupAsync(group, ConfirmAndBefore(body).Confirm, Caller, ct));

    /// <summary>Puts up to 500 dead letters of a group back; answers <c>{ group, count, more, before }</c>, and a repeated call sends <c>before</c> back.</summary>
    [HttpPost("groups/{group}/dead-letters/replay-all")]
    public async Task<IActionResult> ReplayAll(string group, [FromBody] JsonNode? body = null, CancellationToken ct = default)
    {
        var (confirm, before) = ConfirmAndBefore(body);
        return Operated(await api.ActOnAllDeadLettersAsync(group, true, confirm, before, Caller, ct));
    }

    /// <summary>Deletes up to 500 dead letters of a group.</summary>
    [HttpPost("groups/{group}/dead-letters/discard-all")]
    public async Task<IActionResult> DiscardAll(string group, [FromBody] JsonNode? body = null, CancellationToken ct = default)
    {
        var (confirm, before) = ConfirmAndBefore(body);
        return Operated(await api.ActOnAllDeadLettersAsync(group, false, confirm, before, Caller, ct));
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

    /// <summary>The last events this copy saw, newest first; <c>subscriber=&lt;key&gt;</c> asks what one subscriber received (<c>events:admin</c>; <c>recorded: false</c> unless the transport records deliveries).</summary>
    [HttpGet("history")]
    public async Task<IActionResult> GetHistory([FromQuery] string? type = null, [FromQuery] string? q = null, [FromQuery] string? correlationId = null, [FromQuery] string? subscriber = null, CancellationToken ct = default)
    {
        CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        if (!string.IsNullOrEmpty(subscriber))
        {
            if (!api.Can(Caller, CliRoutePolicy.EventsAdmin)) return StatusCode(403, new { error = $"forbidden: missing permission {CliRoutePolicy.EventsAdmin}" });
            return await Stats(async () =>
            {
                var (items, total, recorded) = await api.SubscriberHistoryAsync(subscriber, Caller, page, size, ct);
                return new { items = items.Select(e => api.View(e, true)), total, recorded };
            });
        }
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

    private async Task<IActionResult> Stats(Func<Task<object>> answer)
    {
        try
        {
            return Ok(await answer());
        }
        catch (CliStatsInputException e)
        {
            return BadRequest(new { error = e.Message, field = e.Field, code = "invalid_request" });
        }
        catch (CliStatsLookupException e)
        {
            return StatusCode(e.Status, e.Field != null ? new { error = e.Message, field = e.Field, code = e.Code } : new { error = e.Message, code = e.Code });
        }
    }

    /// <summary>The numbers of the events: totals, the busiest types, the subscribers that need attention first (<c>events:admin</c>; <c>?types=</c> and <c>?subscribers=</c> 1 to 100, default 10; <c>enabled: false</c> when switched off).</summary>
    [HttpGet("stats")]
    public Task<IActionResult> GetStats([FromQuery] string? types = null, [FromQuery] string? subscribers = null, CancellationToken ct = default) =>
        // `?copy=` with nothing after it is a refused value, not an absent one
        Stats(() => api.StatsAsync(types, subscribers, Caller, ct, Request.Query.TryGetValue("copy", out var copy) ? copy.ToString() : null,
            Request.Query.TryGetValue("internal", out var internalFlag) ? internalFlag.ToString() : null));

    /// <summary>The history of the totals, of one <c>type</c> or of one <c>subscriber</c> key: 10-second points within the last hour, else 5-minute buckets.</summary>
    [HttpGet("stats/history")]
    public Task<IActionResult> GetStatsHistory([FromQuery] string? from = null, [FromQuery] string? to = null, [FromQuery] string? step = null, [FromQuery] string? type = null, [FromQuery] string? subscriber = null, CancellationToken ct = default) =>
        Stats(() => api.StatsHistoryAsync(from, to, step, type, subscriber, Caller, ct));

    /// <summary>The numbers of one event type and its last hour.</summary>
    [HttpGet("types/{type}/stats")]
    public Task<IActionResult> GetTypeStats(string type, CancellationToken ct = default) => Stats(() => api.TypeStatsAsync(type, ct));

    /// <summary>The numbers of one subscriber and its last hour; the key as the list gives it (the raw path segment, or decoded once, or in its route form).</summary>
    [HttpGet("subscribers/{key}/stats")]
    public Task<IActionResult> GetSubscriberStats(string key, CancellationToken ct = default) => Stats(() => api.SubscriberStatsAsync(KeySpellings(key), Caller, ct));

    /// <summary>
    /// A key is already URL-safe (<c>shop~order%3A%2A</c>): the raw path segment is the key, a client that encoded it once more is understood too. The route value is the
    /// segment decoded once, so its parts are encoded again as a last resort.
    /// </summary>
    private List<string> KeySpellings(string routeValue)
    {
        var spellings = new List<string>();
        var raw = HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()?.RawTarget?.Split('?')[0];
        if (!string.IsNullOrEmpty(raw) && raw.Split('/') is { Length: >= 2 } parts && parts[^1] == "stats" && parts[^2].Length > 0)
        {
            var segment = parts[^2];
            spellings.Add(segment);
            try { spellings.Add(Uri.UnescapeDataString(segment)); } catch (UriFormatException) { }
        }
        spellings.Add(routeValue);
        spellings.Add(string.Join('~', routeValue.Split('~').Select(Uri.EscapeDataString)));
        return [.. spellings.Distinct(StringComparer.Ordinal)];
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
            if (BadIds(body)) return BadRequest(new { error = "ids is a non-empty list of ids", code = "invalid_request" });
            var done = await api.ReplayAsync(Str(body, "group"), Ids(body), Str(body, "confirm"), Str(body, "before"), Caller, ct);
            return Answered("replayed", done);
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
            if (BadIds(body)) return BadRequest(new { error = "ids is a non-empty list of ids", code = "invalid_request" });
            var done = await api.DiscardAsync(Str(body, "group"), Ids(body), Str(body, "confirm"), Str(body, "before"), Caller, ct);
            return Answered("discarded", done);
        }
        catch (CliEventsApiException e)
        {
            return Fail(e);
        }
    }

    private static string? Str(JsonObject body, string name) => body[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private IActionResult Answered(string key, CliEventsApi.CliDeadLetterAnswer done)
    {
        var answer = new JsonObject { [key] = done.Count };
        if (done.More != null)
        {
            answer["more"] = done.More;
            answer["before"] = done.Before;
        }
        return Ok(answer);
    }

    /// <summary><c>ids</c> is given but is not a non-empty list of text.</summary>
    private static bool BadIds(JsonObject body) => body["ids"] is { } ids && (ids is not JsonArray a || a.Count == 0 || a.Any(i => i is not JsonValue v || !v.TryGetValue<string>(out _)));

    private static IReadOnlyList<string>? Ids(JsonObject body) => body["ids"] is JsonArray a ? [.. a.Select(i => i!.GetValue<string>())] : null;

    private object Project(CliEventDeadLetter d) => new { id = d.Id, group = d.Group, attempts = d.Attempts, error = d.Error, failedAt = d.FailedAt, @event = api.View(d.Event, true) };
}

/// <summary>The answer of <c>GET /events/subscribers</c>; <c>incomplete</c> is left out unless a plugin's provider failed or was too slow.</summary>
public sealed record CliEventSubscribersAnswer(
    [property: System.Text.Json.Serialization.JsonPropertyName("items")] IReadOnlyList<CliEventSubscriber> Items,
    [property: System.Text.Json.Serialization.JsonPropertyName("total")] int Total,
    [property: System.Text.Json.Serialization.JsonPropertyName("incomplete"), System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Incomplete);
