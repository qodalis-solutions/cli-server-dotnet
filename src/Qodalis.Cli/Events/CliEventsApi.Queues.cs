using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Events;

public sealed partial class CliEventsApi
{
    /// <summary>Acting on groups and cancelling scheduled events (contract 28.2): above <c>events:admin</c>, because it can stop every flow and job.</summary>
    public const string OperatePermission = CliRoutePolicy.EventsOperate;

    /// <summary>Control characters out of text printed to a terminal or an audit entry (an event type is data someone published).</summary>
    public static string Printable(string? value) =>
        string.Concat((value ?? "").Select(c => c <= '\u001f' || (c >= '\u007f' && c <= '\u009f') || c is '\u2028' or '\u2029' || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? ' ' : c));

    /// <summary>The groups (<c>GET /events/groups</c>) that match <paramref name="q"/> in the group, pattern, title or source, sorted by name.</summary>
    public async Task<IReadOnlyList<CliEventGroupInfo>> GroupsAsync(string? q, CancellationToken ct = default)
    {
        var all = await bus.ListGroupsAsync(ct);
        return [.. all.Where(g => string.IsNullOrEmpty(q) || $"{g.Group} {g.Pattern} {g.Title} {g.Source}".Contains(q, StringComparison.OrdinalIgnoreCase)).OrderBy(g => g.Group, StringComparer.Ordinal)];
    }

    /// <summary>The answer of an action on a group: the HTTP status and the body.</summary>
    public sealed record OperateResult(int Status, object Body);

    /// <summary>
    /// Runs one action on a group (pause, resume, purge, replay-all, discard-all) for a caller: <c>events:operate</c> is checked here and every attempt leaves an audit entry (contract 30):
    /// what was done, a refusal with its code, or a failure with its message. A failure answers 500 <c>action_failed</c> without its detail.
    /// </summary>
    public async Task<OperateResult> OperateGroupAsync(string eventName, string group, CliPrincipal? principal, Func<Task<(object Body, string Audit)>> action)
    {
        var shown = Printable(group.Length > 200 ? group[..200] : group);
        if (!Can(principal, OperatePermission))
        {
            await AuditAsync(eventName, principal, $"{shown} refused forbidden");
            return new OperateResult(403, new { error = $"forbidden: missing permission {OperatePermission}" });
        }
        try
        {
            var (body, audit) = await action();
            await AuditAsync(eventName, principal, $"{shown} {audit}");
            return new OperateResult(200, body);
        }
        catch (CliEventGroupException e)
        {
            await AuditAsync(eventName, principal, $"{shown} refused {e.Code}");
            return new OperateResult(e.Status, new { error = e.Message, code = e.Code });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var detail = Printable(e.Message);
            await AuditAsync(eventName, principal, $"{shown} failed {(detail.Length > 200 ? detail[..200] : detail)}");
            return new OperateResult(500, new { error = $"{shown}: the action failed", code = "action_failed" });
        }
    }

    /// <summary>Pauses or resumes a group (<c>events.group.pause</c> / <c>resume</c>).</summary>
    public Task<OperateResult> SetGroupStateAsync(string group, bool paused, string? confirm, CliPrincipal? principal, CancellationToken ct = default) =>
        OperateGroupAsync(paused ? "events.group.pause" : "events.group.resume", group, principal, async () =>
        {
            var info = await bus.RequireGroupAsync(group, ct);
            var done = await bus.SetGroupStateAsync(group, paused, confirm, ct);
            return (new JsonObject { ["group"] = group, ["state"] = done.State, ["previous"] = done.Previous, ["durable"] = done.Durable, ["pauseEffect"] = info.PauseEffect }.NoNulls(), $"{done.Previous} -> {done.State}");
        });

    /// <summary>Drops a group's pending deliveries (<c>events.group.purge</c>).</summary>
    public Task<OperateResult> PurgeGroupAsync(string group, string? confirm, CliPrincipal? principal, CancellationToken ct = default) =>
        OperateGroupAsync("events.group.purge", group, principal, async () =>
        {
            var purged = await bus.PurgeGroupAsync(group, confirm, ct);
            return (new { group, purged }, purged.ToString());
        });

    /// <summary>Replays or discards up to 500 dead letters of a group (<c>events.group.replay-all</c> / <c>discard-all</c>); <paramref name="before"/> is the time a repeated run began.</summary>
    public Task<OperateResult> ActOnAllDeadLettersAsync(string group, bool replay, string? confirm, string? before, CliPrincipal? principal, CancellationToken ct = default) =>
        OperateGroupAsync(replay ? "events.group.replay-all" : "events.group.discard-all", group, principal, async () =>
        {
            var done = await bus.ActOnAllDeadLettersAsync(group, replay, confirm, before is { Length: <= 40 } ? before : null, ct);
            return (new { group, count = done.Count, more = done.More, before = done.Before }, $"{done.Count}{(done.More ? "+" : "")}");
        });

    /// <summary>Whether the caller is in the audience of a scheduled row (a row is seen like a stored event, contract 30).</summary>
    public bool CanSee(CliScheduledEvent row, CliPrincipal? principal) =>
        Can(principal, CliRoutePolicy.EventsAdmin) || CliEventPolicy.Allows(CliEventWire.AudienceFromJson(row.Audience), principal, options.RequireAuthentication);

    /// <summary>One scheduled row as shown to a caller: the data only to a caller inside the audience (all of it for <c>events:admin</c>, else the schema's fields), the owner only to <c>events:admin</c>.</summary>
    public JsonObject ScheduledView(CliScheduledEvent e, CliPrincipal? principal, bool includeChain = true)
    {
        var admin = Can(principal, CliRoutePolicy.EventsAdmin);
        var json = new JsonObject
        {
            ["id"] = e.Id, ["type"] = e.Type, ["source"] = e.Source, ["notBefore"] = e.NotBefore, ["requestedAt"] = e.RequestedAt,
        };
        if (admin && !string.IsNullOrEmpty(e.RequestedBy)) json["requestedBy"] = e.RequestedBy;
        if (includeChain)
        {
            if (!string.IsNullOrEmpty(e.CorrelationId)) json["correlationId"] = e.CorrelationId;
            if (!string.IsNullOrEmpty(e.CausationId)) json["causationId"] = e.CausationId;
        }
        json["hops"] = e.Hops;
        if (admin) json["data"] = e.Data.DeepClone();
        else if (CanSee(e, principal)) json["data"] = CliEventPolicy.LimitWireData(catalog.Find(e.Type)?.Schema, e.Data);
        return json;
    }

    /// <summary>The scheduled events (<c>GET /events/scheduled</c>, section 32): needs <c>events:admin</c>, who sees every row, so the list is one paged query.</summary>
    public async Task<(IReadOnlyList<JsonObject> Items, int Total)> ScheduledAsync(string? pattern, int page, int size, CliPrincipal? principal, bool includeChain, CancellationToken ct = default)
    {
        if (!Can(principal, CliRoutePolicy.EventsAdmin)) throw new CliEventsApiException(403, "forbidden", $"forbidden: missing permission {CliRoutePolicy.EventsAdmin}");
        var (items, total) = await bus.ListScheduledAsync(pattern, page, size, ct);
        return ([.. items.Select(e => ScheduledView(e, principal, includeChain))], total);
    }

    /// <summary>
    /// Cancels a scheduled event (<c>events.scheduled.cancel</c>): needs <c>events:operate</c> and that the caller could see the row; false when it already went out or was never visible. Audited,
    /// the refusal too.
    /// </summary>
    public async Task<(bool Cancelled, bool Forbidden)> CancelScheduledAsync(string id, CliPrincipal? principal, CancellationToken ct = default)
    {
        var shown = Printable(id.Length > 64 ? id[..64] : id);
        if (!Can(principal, OperatePermission))
        {
            await AuditAsync("events.scheduled.cancel", principal, $"{shown} refused forbidden");
            return (false, true);
        }
        // Cancelling needs that the caller could see the row (contract 30)
        var row = await bus.FindScheduledAsync(id, ct);
        if (row == null || !CanSee(row, principal) || !await bus.CancelScheduledAsync(id, ct))
        {
            await AuditAsync("events.scheduled.cancel", principal, $"{shown} refused unknown_scheduled");
            return (false, false);
        }
        await AuditAsync("events.scheduled.cancel", principal, shown);
        return (true, false);
    }
}

internal static class JsonObjectNulls
{
    /// <summary>The object without its null members.</summary>
    public static JsonObject NoNulls(this JsonObject o)
    {
        foreach (var key in o.Where(p => p.Value == null).Select(p => p.Key).ToList()) o.Remove(key);
        return o;
    }
}
