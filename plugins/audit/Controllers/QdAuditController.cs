using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Insights;
using Qodalis.Server.Controllers;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Audit.Controllers;

/// <summary>
/// The audit log API: <c>GET</c> lists entries (<c>audit:read</c> on a protected server), <c>DELETE</c> clears the
/// log (<c>audit:clear</c>). The Qodalis Console's Audit page and the CLI's <c>audit</c> command read it.
/// </summary>
// No [ApiController]: refusals answer { error } like the rest of the users and audit APIs, not ProblemDetails
[Route("api/v1/qd/audit")]
public class QdAuditController : ControllerBase
{
    /// <summary>Entries returned when the request names no limit.</summary>
    public const int DefaultLimit = 100;

    /// <summary>The most entries one request returns, so a database store never loads the whole log.</summary>
    public const int MaxLimit = 1000;

    /// <summary>The event recorded after the log was cleared.</summary>
    public const string ClearedEvent = "audit_cleared";

    private readonly IAuditStore _store;

    /// <summary>Initializes a new instance of the <see cref="QdAuditController"/> class.</summary>
    public QdAuditController(IAuditStore store)
    {
        _store = store;
    }

    /// <summary>
    /// Entries newest first, filtered by <paramref name="event"/>, <paramref name="username"/> (the user an entry is
    /// about) and <paramref name="actor"/> (who did it), all exact and case-insensitive, and by time
    /// (<paramref name="from"/> &lt;= timestamp &lt; <paramref name="to"/>, each ISO 8601 or epoch milliseconds); paged
    /// with <paramref name="limit"/> (default 100, at most 1000) and <paramref name="offset"/>.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> GetEntries(
        [FromQuery(Name = "event")] string? @event,
        [FromQuery] string? username,
        [FromQuery] string? actor,
        [FromQuery] int? limit,
        [FromQuery] int? offset,
        [FromQuery] string? from = null,
        [FromQuery] string? to = null,
        [FromQuery] string? q = null)
    {
        var paged = QdListPage.TryRead(ControllerContext?.HttpContext?.Request.Query ?? QueryCollection.Empty, out var page, out var size, out var bad);
        if (bad != null) return bad;
        if (paged)
        {
            // paged: the same filters plus `q`, newest first, { items, total }; limit and offset do not apply
            if (!TryParseTime(from, out var pf)) return BadRequest(new { error = "from must be an ISO 8601 time or epoch milliseconds" });
            if (!TryParseTime(to, out var pt)) return BadRequest(new { error = "to must be an ISO 8601 time or epoch milliseconds" });
            var filters = new AuditQueryOptions { Event = NullIfEmpty(@event), Username = NullIfEmpty(username), Actor = NullIfEmpty(actor), From = pf, To = pt, Q = NullIfEmpty(q) };
            var rows = await _store.GetEntriesAsync(new AuditQueryOptions
            {
                Event = filters.Event, Username = filters.Username, Actor = filters.Actor, From = filters.From, To = filters.To, Q = filters.Q,
                Limit = size, Offset = (page - 1) * size,
            });
            return Ok(new { items = rows, total = await _store.CountAsync(filters) });
        }
        if (!ModelState.IsValid || limit < 0 || offset < 0)
            return BadRequest(new { error = "limit and offset must be integers >= 0" });
        if (!TryParseTime(from, out var fromTime))
            return BadRequest(new { error = "from must be an ISO 8601 time or epoch milliseconds" });
        if (!TryParseTime(to, out var toTime))
            return BadRequest(new { error = "to must be an ISO 8601 time or epoch milliseconds" });

        return Ok(await _store.GetEntriesAsync(new AuditQueryOptions
        {
            Event = NullIfEmpty(@event),
            Username = NullIfEmpty(username),
            Actor = NullIfEmpty(actor),
            From = fromTime,
            To = toTime,
            Limit = Math.Min(limit ?? DefaultLimit, MaxLimit),
            Offset = offset,
            Q = NullIfEmpty(q),
        }));
    }

    /// <summary>
    /// Counts over the whole range, not a page: <c>{ total, buckets: [{ start, end, count }], byEvent: [{ event, count }] }</c> for the same
    /// filters as the list (<c>event</c>, <c>username</c>, <c>q</c>) and a time range (<c>from</c>, <c>to</c>, <c>buckets</c>; the last 24 hours in 24 buckets by default).
    /// </summary>
    [HttpGet("stats")]
    public async Task<IActionResult> GetStats([FromQuery(Name = "event")] string? @event, [FromQuery] string? username, [FromQuery] string? actor, [FromQuery] string? q,
        [FromQuery] string? from = null, [FromQuery] string? to = null, [FromQuery] string? buckets = null)
    {
        if (!TryParseTime(from, out var f)) return BadRequest(new { error = "from must be an ISO 8601 time or epoch milliseconds" });
        if (!TryParseTime(to, out var t)) return BadRequest(new { error = "to must be an ISO 8601 time or epoch milliseconds" });
        if (!string.IsNullOrWhiteSpace(buckets) && !(int.TryParse(buckets, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count is >= 1 and <= TimeBuckets.MaxCount))
            return BadRequest(new { error = $"buckets must be a whole number from 1 to {TimeBuckets.MaxCount}", field = "buckets" });
        var end = t ?? DateTimeOffset.UtcNow;
        var start = f ?? end - TimeBuckets.DefaultSpan;
        if (end <= start) return BadRequest(new { error = "to must be after from" });
        var spanMs = (long)(end - start).TotalMilliseconds;
        var wanted = string.IsNullOrWhiteSpace(buckets) ? TimeBuckets.DefaultCount : int.Parse(buckets, CultureInfo.InvariantCulture);
        // whole-millisecond buckets (so the database can count them with an integer division); never more buckets than milliseconds
        var bucketCount = (int)Math.Max(1, Math.Min(wanted, spanMs));
        var width = Math.Max(1, spanMs / bucketCount);
        var fromMs = start.ToUnixTimeMilliseconds();
        var stats = await _store.GetStatisticsAsync(new AuditQueryOptions { Event = NullIfEmpty(@event), Username = NullIfEmpty(username), Actor = NullIfEmpty(actor), Q = NullIfEmpty(q), From = start, To = end }, width, bucketCount);
        return Ok(new
        {
            total = stats.Total,
            buckets = Enumerable.Range(0, bucketCount).Select(i => new { start = TimeBuckets.Format(DateTimeOffset.FromUnixTimeMilliseconds(fromMs + i * width)), end = TimeBuckets.Format(i + 1 == bucketCount ? end : DateTimeOffset.FromUnixTimeMilliseconds(fromMs + (i + 1) * width)), count = stats.Counts[i], byEvent = stats.BucketEvents[i].Select(e => new { @event = e.Event, count = e.Count }) }),
            byEvent = stats.ByEvent.Select(e => new { @event = e.Event, count = e.Count }),
            byActor = stats.ByActor.Select(a => new { actor = a.Actor, count = a.Count }),
            actors = stats.Actors,
            oldest = stats.Oldest,
            newest = stats.Newest,
        });
    }

    /// <summary>Clears the log, then records who cleared it (<c>audit_cleared</c>).</summary>
    [HttpDelete]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Clear()
    {
        await _store.ClearAsync();

        var caller = HttpContext.GetQdPrincipal();
        await _store.LogAsync(new AuditEntry
        {
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Event = ClearedEvent,
            Username = caller?.UserName ?? string.Empty,
            UserId = caller?.UserId,
            Details = "audit log cleared",
            Actor = caller?.UserName,
            ActorId = caller?.UserId,
            Metadata = new AuditMetadata { RemoteAddress = HttpContext.Connection.RemoteIpAddress?.ToString() },
        });
        return NoContent();
    }

    /// <summary>Parses epoch milliseconds or an ISO 8601 time (without an offset it is UTC); empty is null.</summary>
    internal static bool TryParseTime(string? value, out DateTimeOffset? time)
    {
        time = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        var text = value.Trim();
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
        {
            try
            {
                time = DateTimeOffset.FromUnixTimeMilliseconds(ms);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return false;
        time = parsed;
        return true;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
