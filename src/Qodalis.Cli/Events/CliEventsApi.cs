using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Events;

/// <summary>A refused call of the events API: the HTTP status, the error code and its details.</summary>
public sealed class CliEventsApiException(int status, string code, string message, object? details = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public object? Details { get; } = details;
}

/// <summary>One event as the history and <c>events list</c> show it.</summary>
public sealed record CliEventView(string Id, string Type, string Timestamp, string Source, string? CorrelationId, string? CausationId, int Hops, IReadOnlyDictionary<string, object?> Data);

/// <summary>
/// What the events routes and the <c>events</c> command share (contract section 9): the catalog as a caller may see it, publishing by hand,
/// the history shown by audience, the transport, the connected sockets and the dead letters. Permission checks are the routes'.
/// </summary>
public sealed partial class CliEventsApi(CliEventBus bus, CliEventCatalog catalog, CliEventCustomTypes custom, ICliEventSocketManager sockets, CliServerOptions options, IServiceProvider services, CliEventSubscribersRegistry? subscribers = null)
{
    /// <summary>The principal as the server knows it now (a long listener asks every few seconds); null when its session ended. A server without an auth bridge keeps it as it is.</summary>
    public async Task<CliPrincipal?> RevalidateAsync(CliPrincipal? principal)
    {
        if (principal == null) return null;
        return services.GetService(typeof(ICliAuthBridge)) is ICliAuthBridge bridge ? await bridge.RevalidateAsync(principal, false) : principal;
    }

    /// <summary>Whether the caller holds <paramref name="permission"/> (a server without sign-in: every one but those that need it).</summary>
    public bool Can(CliPrincipal? principal, string permission) =>
        principal != null ? principal.Can(permission) : !options.RequireAuthentication && CliCommandPermissions.AnonymousCan(options, permission);

    /// <summary>Whether the caller is in the audience of a declared type.</summary>
    public bool InAudience(CliEventCatalogEntry entry, CliPrincipal? principal) =>
        Can(principal, CliRoutePolicy.EventsAdmin)
        || (entry.Audience.Kind != CliEventAudienceKind.Internal
            && CliEventPolicy.Allows(CliEventPolicy.Resolve(entry.Audience, null), principal, options.RequireAuthentication));

    /// <summary>The catalog, sorted by type; a type the caller is not in the audience of is listed without its schema and sample.</summary>
    public IReadOnlyList<CliEventCatalogEntry> Catalog(string? q, string? source, CliPrincipal? principal)
    {
        var entries = catalog.Search(q).Where(e => string.IsNullOrEmpty(source) || e.Source == source);
        return [.. entries.Select(e => InAudience(e, principal) ? e : e with { Schema = null, Sample = null })];
    }

    /// <summary>The custom types; one the caller is not in the audience of comes without schema and sample, as in the catalog.</summary>
    public IReadOnlyList<CliEventCatalogEntry> CustomTypes(CliPrincipal? principal) =>
        [.. custom.List().Select(e => InAudience(e, principal) ? e : e with { Schema = null, Sample = null })];

    /// <summary>Publishes by hand (source <c>manual</c>): a publishable or undeclared type, its data checked against a declared schema.</summary>
    public async Task<string> PublishAsync(string type, JsonObject? data, CliPrincipal? principal, CancellationToken ct = default) =>
        (await PublishAsync(type, data, null, null, principal, ct)).Id;

    /// <summary>
    /// Publishes by hand, at once or later (contract 28.1): <paramref name="notBefore"/> (an ISO 8601 time with a zone) or <paramref name="delaySeconds"/>, never both. A delayed event waits in the scheduled
    /// events store. A refused delay throws <see cref="CliEventScheduleException"/> (400 <c>invalid_event</c>, 409 <c>delay_needs_database</c>, 429 <c>too_many_scheduled</c>).
    /// </summary>
    public async Task<(string Id, DateTimeOffset? NotBefore)> PublishAsync(string type, JsonObject? data, JsonNode? notBefore, JsonNode? delaySeconds, CliPrincipal? principal, CancellationToken ct = default)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(type ?? "", @"^[^\s:*]+:[^\s*]+$")) throw new CliEventsApiException(400, "invalid_type", $"invalid event type: {type} (namespace:name)");
        var declared = catalog.Find(type!);
        if (declared is { Publishable: false })
            throw new CliEventsApiException(403, "reserved_event_type", $"the event type {type} is reserved: only the {declared.Source} plugin publishes it");
        if (declared?.Schema != null)
        {
            var issues = CliEventPolicy.ValidateData(declared.Schema, data ?? []);
            if (issues.Count > 0) throw new CliEventsApiException(400, "invalid_data", "the data does not match the schema of the type", issues);
        }
        if (CliEventPolicy.LimitProblem(type!, data, null, CliEventPublishOptions.ManualSource) is { } problem) throw new CliEventsApiException(400, "invalid_event", problem);
        var delay = CliScheduledEvents.ResolveDelay(notBefore, delaySeconds, bus.Time.GetUtcNow());
        if (!delay.Ok) throw new CliEventScheduleException(400, "invalid_event", delay.Message!);
        var id = Guid.NewGuid().ToString();
        // No audience: the declaration decides who receives it; what a person hands over carries the server's time
        if (delay.NotBefore is { } due)
        {
            var requestedBy = string.IsNullOrEmpty(principal?.UserName) ? null : principal.UserName;
            await bus.PublishCheckedAsync(type!, data, null, new CliEventPublishOptions(Id: id, Source: CliEventPublishOptions.ManualSource, ServerTime: true, NotBefore: due, RequestedBy: requestedBy), ct);
            await AuditAsync("events.publish", principal, $"{type} {id} notBefore={CliScheduledEvents.Iso(due)}");
            return (id, due);
        }
        await bus.PublishAsync(type!, data, null, new CliEventPublishOptions(Id: id, Source: CliEventPublishOptions.ManualSource, ServerTime: true), ct);
        await AuditAsync("events.publish", principal, $"{type} {id}");
        return (id, null);
    }

    /// <summary>The history, newest first, each event shown by its audience and with its schema's fields only (<c>events:admin</c> sees everything).</summary>
    public (IReadOnlyList<CliEventView> Items, int Total) History(string? type, string? q, string? correlationId, CliPrincipal? principal, int page, int size)
    {
        var admin = Can(principal, CliRoutePolicy.EventsAdmin);
        var signIn = options.RequireAuthentication;
        var events = bus.History().AsEnumerable().Reverse()
            .Where(e => string.IsNullOrEmpty(type) || CliEventPattern.Matches(e.Type, type))
            .Where(e => string.IsNullOrEmpty(q) || e.Type.Contains(q, StringComparison.OrdinalIgnoreCase) || e.Source.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Where(e => string.IsNullOrEmpty(correlationId) || e.CorrelationId == correlationId)
            .Where(e => admin || CliEventPolicy.Allows(e.Audience, principal, signIn))
            .ToList();
        var items = events.Skip((page - 1) * size).Take(size).Select(e => View(e, admin)).ToList();
        return (items, events.Count);
    }

    /// <summary>One event as shown to a caller (all of its data for <c>events:admin</c>, else the fields of its schema).</summary>
    public CliEventView View(CliEvent e, bool admin)
    {
        IReadOnlyDictionary<string, object?> data = e.Data;
        if (!admin)
        {
            var wire = new JsonObject();
            foreach (var (key, value) in e.Data) wire[key] = value == null ? null : System.Text.Json.JsonSerializer.SerializeToNode(value, value.GetType(), CliEventBus.JsonOptions);
            var limited = CliEventPolicy.LimitWireData(catalog.Find(e.Type)?.Schema, wire);
            data = limited.ToDictionary(p => p.Key, p => (object?)p.Value?.DeepClone());
        }
        return new(e.Id, e.Type, CliEventWire.FormatTime(e.Timestamp), e.Source, e.CorrelationId, e.CausationId, e.Hops, data);
    }

    /// <summary>The transport, this copy's id and the groups with their counters.</summary>
    public async Task<object> TransportAsync(CancellationToken ct = default)
    {
        var stats = await bus.TransportStatsAsync(ct);
        return new { name = stats.Name, durable = stats.Durable, instanceId = bus.InstanceId, instances = stats.Instances, groups = stats.Groups.OrderBy(g => g.Group, StringComparer.Ordinal) };
    }

    /// <summary>The connected events sockets, newest first.</summary>
    public IReadOnlyList<object> Connections() => [.. sockets.GetClients().OrderByDescending(c => c.ConnectedAt, StringComparer.Ordinal).Select(c => (object)new
    {
        id = c.Id, connectedAt = c.ConnectedAt, protocol = c.Protocol, userId = c.UserId, userName = c.UserName, address = c.RemoteAddress,
        // How many subscriptions: a version-1 socket has the one it opened with
        subscriptions = c.Protocol == 2 ? c.Subscriptions.Count : 1, sent = c.Sent, dropped = c.Dropped,
    })];

    /// <summary>Who reacts to events (contract 26.2): the list the caller may see; <c>Incomplete</c> when a plugin did not answer in time or failed.</summary>
    public async Task<(IReadOnlyList<CliEventSubscriber> Items, int Total, bool Incomplete)> SubscribersAsync(CliEventSubscribersQuery query, CliPrincipal? principal, CancellationToken ct = default)
    {
        var (entries, incomplete) = subscribers == null ? ([], false) : await subscribers.CollectAsync(ct);
        var (items, total) = CliEventSubscribers.Query(entries, query, permission => Can(principal, permission));
        return (items, total, incomplete);
    }

    /// <summary>Dead letters of a group (<c>group</c> is required, an unknown group is a 404).</summary>
    public async Task<(IReadOnlyList<CliEventDeadLetter> Items, int Total)> DeadLettersAsync(string? group, int page, int size, CancellationToken ct = default)
    {
        await KnownGroupAsync(group, ct);
        return await bus.DeadLettersAsync(group!, page, size, ct);
    }

    /// <summary>What <c>before</c> is set to when the body gave one that is not text: the bus refuses it as a time that cannot be read.</summary>
    public const string UnreadableBefore = "\u0000";

    /// <summary>Puts dead letters of a group back (section 32 and 34: the rules of the group actions).</summary>
    public Task<CliDeadLetterAnswer> ReplayAsync(string? group, IReadOnlyList<string>? ids, string? confirm, string? before, CliPrincipal? principal, CancellationToken ct = default) => ActOnDeadLettersAsync(true, group, () => (ids, before), confirm, principal, ct);

    /// <summary>Discards dead letters of a group (section 32 and 34: the rules of the group actions).</summary>
    public Task<CliDeadLetterAnswer> DiscardAsync(string? group, IReadOnlyList<string>? ids, string? confirm, string? before, CliPrincipal? principal, CancellationToken ct = default) => ActOnDeadLettersAsync(false, group, () => (ids, before), confirm, principal, ct);

    /// <summary>The body of the older route (<c>{ group, ids?, confirm?, before? }</c>), read after the permission is checked (section 34).</summary>
    public Task<CliDeadLetterAnswer> ReplayAsync(JsonObject body, CliPrincipal? principal, CancellationToken ct = default) => ActOnDeadLettersAsync(true, Text(body, "group"), () => ReadBody(body), Text(body, "confirm"), principal, ct);

    /// <summary>The body of the older route (<c>{ group, ids?, confirm?, before? }</c>), read after the permission is checked (section 34).</summary>
    public Task<CliDeadLetterAnswer> DiscardAsync(JsonObject body, CliPrincipal? principal, CancellationToken ct = default) => ActOnDeadLettersAsync(false, Text(body, "group"), () => ReadBody(body), Text(body, "confirm"), principal, ct);

    private static string? Text(JsonObject body, string name) => body[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary><c>ids</c> absent is the whole group; present it is a non-empty list of text (<c>[]</c> and <c>null</c> are refused); <c>before</c> present is passed on to be read as a time.</summary>
    private static (IReadOnlyList<string>? Ids, string? Before) ReadBody(JsonObject body)
    {
        IReadOnlyList<string>? ids = null;
        if (body.ContainsKey("ids"))
        {
            if (body["ids"] is not JsonArray a || a.Count == 0 || a.Any(i => i is not JsonValue v || !v.TryGetValue<string>(out _)))
                throw new CliEventGroupException(400, "invalid_request", "ids is a non-empty list of ids; leave it out for the whole group");
            ids = [.. a.Select(i => i!.GetValue<string>())];
        }
        string? before = null;
        if (body.ContainsKey("before")) before = body["before"] is JsonValue b && b.TryGetValue<string>(out var text) ? text : UnreadableBefore;
        return (ids, before);
    }

    /// <summary>What a replay or discard did: <see cref="Count"/>, and for the form without ids whether more are left (<see cref="More"/>) and the time the run began (<see cref="Before"/>).</summary>
    public sealed record CliDeadLetterAnswer(int Count, bool? More = null, string? Before = null);

    /// <summary>
    /// The older replay and discard by ids: they need <c>events:operate</c> (checked before the body; a caller of a server without sign-in is refused where that permission needs one), <c>confirm</c> for a system group,
    /// at most <see cref="CliEventBus.DeadLetterBatch"/> ids a call, and every attempt is audited: what was done, the refusals (a body that cannot be read too) and a failure of the transport, which is answered 500 <c>action_failed</c>.
    /// Without ids it is the group's replay-all or discard-all.
    /// </summary>
    private async Task<CliDeadLetterAnswer> ActOnDeadLettersAsync(bool replay, string? group, Func<(IReadOnlyList<string>? Ids, string? Before)> readBody, string? confirm, CliPrincipal? principal, CancellationToken ct)
    {
        var eventName = replay ? "events.replay" : "events.discard";
        var shown = Printable(group is { Length: > 200 } ? group[..200] : group ?? "");
        async Task<CliEventsApiException> Refuse(int status, string code, string message)
        {
            await AuditAsync(eventName, principal, $"{shown} refused {code}");
            return new CliEventsApiException(status, code, message);
        }
        if (!Can(principal, OperatePermission)) throw await Refuse(403, "forbidden", $"forbidden: missing permission {OperatePermission}");
        if (string.IsNullOrEmpty(group)) throw await Refuse(400, "group_required", "group is required");
        IReadOnlyList<string>? ids;
        string? before;
        try
        {
            (ids, before) = readBody();
        }
        catch (CliEventGroupException e)
        {
            throw await Refuse(e.Status, e.Code, e.Message);
        }
        if (ids is { Count: > CliEventBus.DeadLetterBatch }) throw await Refuse(400, "too_many_ids", $"at most {CliEventBus.DeadLetterBatch} ids a call");
        try
        {
            var info = await bus.RequireGroupAsync(group, ct);
            CliEventBus.Confirmed(info, confirm);
            CliDeadLetterAnswer answer;
            if (ids == null)
            {
                var run = await bus.ActOnAllDeadLettersAsync(group, replay, confirm, before, ct);
                answer = new CliDeadLetterAnswer(run.Count, run.More, run.Before);
            }
            else answer = new CliDeadLetterAnswer(replay ? await bus.ReplayAsync(group, ids, ct) : await bus.DiscardAsync(group, ids, ct));
            await AuditAsync(eventName, principal, $"{shown}: {answer.Count}{(answer.More == true ? "+" : "")}");
            return answer;
        }
        catch (CliEventGroupException e)
        {
            throw await Refuse(e.Status, e.Code, e.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException and not CliEventsApiException)
        {
            // The detail of a failure goes to the audit entry, never to the caller
            var detail = Printable(e.Message);
            await AuditAsync(eventName, principal, $"{shown} failed {(detail.Length > 200 ? detail[..200] : detail)}");
            throw new CliEventsApiException(500, "action_failed", $"{shown}: the action failed");
        }
    }

    private async Task KnownGroupAsync(string? group, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(group)) throw new CliEventsApiException(400, "group_required", "group is required");
        var stats = await bus.TransportStatsAsync(ct);
        if (!stats.Groups.Any(g => g.Group == group)) throw new CliEventsApiException(404, "unknown_group", $"unknown event group {group}");
    }

    /// <summary>The custom types.</summary>
    public CliEventCustomTypes Custom => custom;

    /// <summary>Audits a change made by a person.</summary>
    public async Task AuditAsync(string eventName, CliPrincipal? principal, string target)
    {
        try
        {
            var store = services.GetService(typeof(IAuditStore)) as IAuditStore;
            if (store == null) return;
            await store.LogAsync(new AuditEntry
            {
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Event = eventName, Username = principal?.UserName ?? "anonymous", UserId = principal?.UserId,
                Actor = principal?.UserName, ActorId = principal?.UserId, Target = target,
            });
        }
        catch
        {
            // an audit that fails never fails the call
        }
    }
}
