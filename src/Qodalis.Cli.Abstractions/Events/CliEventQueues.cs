using System.Text.Json.Nodes;

namespace Qodalis.Cli.Abstractions.Events;

/// <summary>What a subscription says about its group: shown by <c>GET /events/groups</c> and stored by a transport that can (contract 28.2 and 30).</summary>
public sealed record CliEventGroupDeclaration(string? Title = null, bool System = false, bool Purge = true, string? PauseEffect = null);

/// <summary>
/// A token bucket for <c>RatePerSecond</c> (contract 28.2): it holds at most <c>max(1, rate)</c> tokens and starts full, so a rate under 1/s still lets one delivery
/// start. Time is passed in (milliseconds of a monotonic source), so it is testable and shared as vectors. A clock that steps back restarts the bucket with no tokens.
/// </summary>
public sealed class CliEventTokenBucket
{
    private double _tokens;
    private double _at;

    /// <summary>A bucket that starts full at <paramref name="nowMs"/>.</summary>
    public CliEventTokenBucket(double ratePerSecond, double nowMs)
    {
        RatePerSecond = ratePerSecond;
        Capacity = Math.Max(1, ratePerSecond);
        _tokens = Capacity;
        _at = nowMs;
    }

    /// <summary>The deliveries per second.</summary>
    public double RatePerSecond { get; }

    /// <summary>The most tokens it holds.</summary>
    public double Capacity { get; }

    private void Refill(double nowMs)
    {
        if (nowMs < _at) _tokens = 0;
        else if (nowMs > _at) _tokens = Math.Min(Capacity, _tokens + (nowMs - _at) / 1000 * RatePerSecond);
        _at = nowMs;
    }

    /// <summary>Whole tokens available now.</summary>
    public int Available(double nowMs)
    {
        Refill(nowMs);
        return (int)Math.Floor(_tokens + 1e-9);
    }

    /// <summary>Takes up to <paramref name="wanted"/> whole tokens; answers how many were taken.</summary>
    public int Take(int wanted, double nowMs)
    {
        var n = Math.Min(wanted, Available(nowMs));
        _tokens -= n;
        return n;
    }

    /// <summary>Milliseconds until one whole token is there (0 when there is one).</summary>
    public double MsUntilToken(double nowMs)
    {
        Refill(nowMs);
        if (_tokens >= 1 - 1e-9) return 0;
        return Math.Ceiling((1 - _tokens) / RatePerSecond * 1000);
    }
}

/// <summary>
/// The groups the server needs (contract 28.2). The three servers flag the same list: <c>System</c> groups need <c>confirm=&lt;group&gt;</c> for every action,
/// <c>Purge = false</c> refuses a purge, <c>PauseEffect</c> is the sentence the Console shows.
/// </summary>
public static class CliEventGroupDeclarations
{
    /// <summary>The lowest <c>RatePerSecond</c> of a group.</summary>
    public const double MinRate = 0.1;

    /// <summary>The highest <c>RatePerSecond</c> of a group.</summary>
    public const double MaxRate = 1000;

    /// <summary>The official groups and what they declare.</summary>
    public static readonly IReadOnlyDictionary<string, CliEventGroupDeclaration> Official = new Dictionary<string, CliEventGroupDeclaration>(StringComparer.Ordinal)
    {
        ["flows.triggers"] = new(Title: "Starts the flows an event triggers", System: true, Purge: true, PauseEffect: "No flow is started by an event while this is paused"),
        ["flows.waits"] = new(Title: "Resumes the flow runs that wait for an event", System: true, Purge: true, PauseEffect: "Waiting runs still reach their timeouts while this is paused, and the events they missed are not delivered again after the timeout"),
        ["jobs.events"] = new(Title: "Starts the jobs set to run on an event", System: true, Purge: true, PauseEffect: "No job set to start on an event is started while this is paused"),
        ["jobs.run-requests"] = new(Title: "Starts the jobs that were asked to run now", System: true, Purge: true, PauseEffect: "No job that was asked to run now is started while this is paused"),
        ["identity.links"] = new(Title: "Unlinks the sign-in accounts of a deleted user", System: true, Purge: false, PauseEffect: "The linked sign-in accounts of a deleted user are not removed while this is paused"),
    };

    /// <summary>The declaration of an official group; null for any other.</summary>
    public static CliEventGroupDeclaration? OfficialFor(string group) => Official.TryGetValue(group, out var d) ? d : null;

    /// <summary>The subscribe options an official group declares (<c>System</c>, <c>Purge</c>, <c>PauseEffect</c>); none for any other group.</summary>
    public static CliEventSubscribeOptions Apply(string group, CliEventSubscribeOptions options) =>
        OfficialFor(group) is { } d ? options with { Title = d.Title ?? options.Title, System = true, Purge = d.Purge, PauseEffect = d.PauseEffect } : options;
}

/// <summary>A delayed event waiting for its time (contract 28.1): not on the transport until it is due.</summary>
public sealed class CliScheduledEvent
{
    public required string Id { get; init; }
    public required string Type { get; init; }

    /// <summary>The event's fields as JSON.</summary>
    public JsonObject Data { get; init; } = [];

    /// <summary>The resolved audience as the wire writes it (<see cref="CliEventWire.AudienceToJson"/>).</summary>
    public JsonObject Audience { get; init; } = [];

    public string Source { get; init; } = CliEventPublishOptions.CoreSource;
    public string? CorrelationId { get; init; }
    public string? CausationId { get; init; }
    public int Hops { get; init; }

    /// <summary>ISO 8601 UTC: the event is released at or after this time.</summary>
    public required string NotBefore { get; init; }

    /// <summary>ISO 8601 UTC: when the publish was asked for.</summary>
    public required string RequestedAt { get; init; }

    /// <summary>Who asked: the signed-in person or token's user name; null for code that schedules, which only the store's caps limit.</summary>
    public string? RequestedBy { get; init; }
}

/// <summary>What <c>AddAsync</c> answers (contract 30): stored, stored already (the same id), or a cap stopped it.</summary>
public enum CliScheduledAddResult
{
    Added,
    Exists,
    Full,
    OwnerFull,
}

/// <summary>The caps <c>AddAsync</c> enforces in the insert itself, never by counting first (contract 30).</summary>
public sealed record CliScheduledLimits(int MaxRows, int MaxOwnerRows, long? MaxBytes = null);

/// <summary>A row claimed for release; <c>CompleteAsync</c> deletes it, <c>UnclaimAsync</c> puts it back (the publish failed).</summary>
public sealed record CliScheduledClaim(CliScheduledEvent Event, string Token);

/// <summary>Where delayed events wait (contract 28.1): memory, or a table of the database transport / of the databases plugin.</summary>
public interface ICliScheduledEventStore
{
    /// <summary>Rows survive a restart.</summary>
    bool Durable { get; }

    /// <summary>The most rows the store holds (10,000 in memory, 100,000 in a database).</summary>
    int Limit { get; }

    /// <summary>Stores the row if the caps allow it, in one step. The same id again answers <see cref="CliScheduledAddResult.Exists"/>.</summary>
    Task<CliScheduledAddResult> AddAsync(CliScheduledEvent e, CliScheduledLimits limits, CancellationToken ct = default);

    Task<int> CountAsync(CancellationToken ct = default);

    /// <summary>One waiting row (claimed or not), or null.</summary>
    Task<CliScheduledEvent?> GetAsync(string id, CancellationToken ct = default);

    /// <summary>Per exact type, for the numbers of contract 27.</summary>
    Task<IReadOnlyDictionary<string, int>> CountsByTypeAsync(CancellationToken ct = default);

    /// <summary>Oldest due first; <paramref name="pattern"/> is a bus pattern (<c>*</c>, <c>ns:*</c>, a type).</summary>
    Task<(IReadOnlyList<CliScheduledEvent> Items, int Total)> ListAsync(string? pattern, int skip, int take, CancellationToken ct = default);

    /// <summary>True when the row was waiting (not claimed, not gone).</summary>
    Task<bool> CancelAsync(string id, CancellationToken ct = default);

    /// <summary>Claims up to <paramref name="limit"/> rows due at <paramref name="now"/> (a conditional update); a claim lasts <paramref name="claim"/>, then another copy may take the row.</summary>
    Task<IReadOnlyList<CliScheduledClaim>> ClaimDueAsync(DateTimeOffset now, int limit, TimeSpan claim, CancellationToken ct = default);

    Task CompleteAsync(CliScheduledClaim claim, CancellationToken ct = default);

    Task UnclaimAsync(CliScheduledClaim claim, CancellationToken ct = default);
}

/// <summary>The result of <see cref="CliScheduledEvents.ResolveDelay"/>.</summary>
public sealed record CliEventDelayResult(bool Ok, DateTimeOffset? NotBefore = null, string? Message = null)
{
    /// <summary>The error code of a refusal (always <c>invalid_event</c>).</summary>
    public string? Code => Ok ? null : "invalid_event";
}

/// <summary>A delayed publish the server refuses (contract 28.1): the route and the command answer with <see cref="Status"/> and <see cref="Code"/>.</summary>
public sealed class CliEventScheduleException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;

    /// <summary>Retrying never helps (a bad time, the data is too large, the transport has no store for delayed events): the outbox relay removes such a row instead of keeping it for ever.</summary>
    public bool Refused => Status is 400 or 409;

    /// <summary>The store is full (429): the row stays and is tried again later, without holding up the rows behind it.</summary>
    public bool Busy => Status == 429;
}

/// <summary>Constants and pure helpers of delayed events (contract 28.1 and 30); shared as vectors.</summary>
public static partial class CliScheduledEvents
{
    public static readonly TimeSpan MaxDelay = TimeSpan.FromDays(7);
    public const int MaxMemory = 10_000;
    public const int MaxDatabase = 100_000;
    public const int MaxDataBytes = 16 * 1024;
    public const int MaxPerCaller = 500;
    public const long MaxMemoryBytes = 16L * 1024 * 1024;

    /// <summary>A sweep takes pages of this size until one comes back short, and one claim covers at most this many rows.</summary>
    public const int Page = 20;

    public static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ClaimDuration = TimeSpan.FromSeconds(60);

    /// <summary>A row is left to the next sweep when less than this is left of its claim.</summary>
    public static readonly TimeSpan ClaimMargin = TimeSpan.FromSeconds(10);

    [System.Text.RegularExpressions.GeneratedRegex(@"^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(\.\d{1,9})?(Z|[+-](\d{2}):(\d{2}))$")]
    private static partial System.Text.RegularExpressions.Regex IsoWithZone();

    /// <summary>The instant of an ISO 8601 time with a zone that is a real calendar time (month 1-12, a day that exists, hour 0-23, minute and second 0-59, an offset under 24 hours); null otherwise. A fraction is cut to milliseconds.</summary>
    public static DateTimeOffset? ParseRealIso(string text)
    {
        if (text.Length > 40) return null;
        var m = IsoWithZone().Match(text);
        if (!m.Success) return null;
        var year = int.Parse(m.Groups[1].Value);
        var month = int.Parse(m.Groups[2].Value);
        var day = int.Parse(m.Groups[3].Value);
        var hour = int.Parse(m.Groups[4].Value);
        var minute = int.Parse(m.Groups[5].Value);
        var second = int.Parse(m.Groups[6].Value);
        if (year < 1 || month is < 1 or > 12 || hour > 23 || minute > 59 || second > 59) return null;
        if (day < 1 || day > DateTime.DaysInMonth(year, month)) return null;
        var offset = TimeSpan.Zero;
        if (m.Groups[9].Success)
        {
            var oh = int.Parse(m.Groups[9].Value);
            var om = int.Parse(m.Groups[10].Value);
            if (oh > 23 || om > 59) return null;
            offset = new TimeSpan(oh, om, 0);
            if (m.Groups[8].Value[0] == '-') offset = -offset;
        }
        var ms = m.Groups[7].Success ? int.Parse((m.Groups[7].Value[1..] + "000")[..3]) : 0;
        try
        {
            return new DateTimeOffset(new DateTime(year, month, day, hour, minute, second, ms), offset).ToUniversalTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>
    /// The time a delayed publish is due, from <paramref name="notBefore"/> (an ISO 8601 time with a zone) or <paramref name="delaySeconds"/> (a number, fractions allowed), never both.
    /// At most 7 days ahead; a time that is not after <paramref name="now"/> (and a delay of 0) means "publish at once": the answer has no <c>NotBefore</c>.
    /// </summary>
    public static CliEventDelayResult ResolveDelay(JsonNode? notBefore, JsonNode? delaySeconds, DateTimeOffset now)
    {
        static CliEventDelayResult Bad(string message) => new(false, null, message);
        if (notBefore != null && delaySeconds != null) return Bad("give notBefore or delaySeconds, not both");
        DateTimeOffset due;
        if (delaySeconds != null)
        {
            if (delaySeconds is not JsonValue dv || !dv.TryGetValue<double>(out var seconds) || dv.GetValueKind() != System.Text.Json.JsonValueKind.Number || double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
                return Bad("delaySeconds is a number of seconds, 0 or more");
            if (seconds * 1000 > MaxDelay.TotalMilliseconds) return Bad("an event can be delayed by at most 7 days");
            due = now.AddMilliseconds(Math.Round(seconds * 1000, MidpointRounding.AwayFromZero));
        }
        else if (notBefore != null)
        {
            var parsed = notBefore is JsonValue nv && nv.TryGetValue<string>(out var text) ? ParseRealIso(text) : null;
            if (parsed == null) return Bad("notBefore is an ISO 8601 time with a time zone, such as 2026-12-26T18:00:00Z");
            due = parsed.Value;
            if (due - now > MaxDelay) return Bad("an event can be delayed by at most 7 days");
        }
        else return new(true);
        return due <= now ? new(true) : new(true, due);
    }

    /// <summary>The event a due row becomes (contract 28.1): the same id, <c>Timestamp</c> the release time, <c>RequestedAt</c> the time it was asked for.</summary>
    public static CliEvent Release(CliScheduledEvent row, DateTime releasedAt) => new()
    {
        Id = row.Id, Type = row.Type, Timestamp = releasedAt, RequestedAt = row.RequestedAt,
        Data = row.Data.ToDictionary(p => p.Key, p => (object?)p.Value?.DeepClone()),
        Audience = CliEventWire.AudienceFromJson(row.Audience), Source = row.Source, Hops = row.Hops,
        CorrelationId = row.CorrelationId, CausationId = row.CausationId,
    };

    /// <summary>The millisecond text of an instant (the form rows keep their times in).</summary>
    public static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
