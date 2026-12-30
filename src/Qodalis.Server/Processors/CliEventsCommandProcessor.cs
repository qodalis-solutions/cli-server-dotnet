using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Security;
using Qodalis.Server.Services;

namespace Qodalis.Server.Processors;

/// <summary>
/// <c>events</c>: the event catalog and publishing from the terminal. <c>events catalog [--q] [--page] [--size] [--json]</c>
/// needs <c>events:read</c>, <c>events publish &lt;type&gt; [--data &lt;json&gt;]</c> needs <c>events:publish</c>; the published
/// event's source is <c>manual</c> and its audience the catalog entry's permission, else everyone. Registered by the server
/// (unless the host registered its own <c>events</c>).
/// </summary>
public sealed class CliEventsCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <summary>See the catalog: <c>events:read</c>.</summary>
    public const string ReadPermission = "events:read";

    /// <summary>Publish an event by hand: <c>events:publish</c>.</summary>
    public const string PublishPermission = "events:publish";

    private readonly CatalogProcessor _catalog;
    private readonly Func<QdPrincipal?> _caller;

    /// <param name="catalog">The event catalog.</param>
    /// <param name="bus">The server's bus (null: <c>publish</c> fails).</param>
    /// <param name="caller">The command's caller (the signed-in user of the request or the ambient caller); null: not signed in.</param>
    public CliEventsCommandProcessor(IQdEventCatalog catalog, Func<IQdEventBus?> bus, Func<QdPrincipal?>? caller = null, Func<Events.QdEventsApi?>? api = null)
    {
        _caller = caller ?? (() => null);
        _catalog = new CatalogProcessor(catalog, api, _caller);
        var who = _caller;
        var list = new List<ICliCommandProcessor> { _catalog, new PublishProcessor(catalog, bus, api, _caller) };
        if (api != null)
        {
            Events.QdEventsApi Api() => api() ?? throw new InvalidOperationException("the events service is not available");
            Task<int> Done(ICliOutput o, string text) { o.Success(text); return Task.FromResult(0); }
            string? Group(CliProcessCommand c) => Arg(c, "group");
            string? Confirm(CliProcessCommand c) => Arg(c, "confirm") is { Length: > 0 } cf && cf != "true" ? cf : null;
            IReadOnlyList<string>? Ids(CliProcessCommand c) => Arg(c, "id") is { Length: > 0 } id && id != "true" ? id.Split(',', StringSplitOptions.RemoveEmptyEntries) : null;
            CliCommandParameterDescriptor P(string name, string description, CommandParameterType type = CommandParameterType.String) => new() { Name = name, Description = description, Type = type };
            var paging = new ICliCommandParameterDescriptor[] { P("page", "Page, from 1", CommandParameterType.Number), P("size", "Rows per page (1 to 100)", CommandParameterType.Number), P("json", "Print the result as JSON", CommandParameterType.Boolean) };

            list.Add(new Sub("list", "The last events this copy saw, newest first (events list [--type <pattern>] [--q <text>])", [ReadPermission], [P("type", "A type or pattern such as shop:*"), P("q", "Text in the type or source"), P("correlation", "A correlation id"), .. paging], (c, o, ct) =>
            {
                var (page, size) = (Int(c, "page", 1, 1, 1_000_000), Int(c, "size", 20, 1, 100));
                var (items, total) = Api().History(Arg(c, "type"), Arg(c, "q"), Arg(c, "correlation"), who(), page, size);
                if (Flag(c, "json")) { o.Json(new { items, total }); return Task.FromResult(0); }
                if (items.Count == 0) { o.Info("No events."); return Task.FromResult(0); }
                Tbl(o, items.Select(e => new object?[] { e.Timestamp, e.Type, e.Source, e.Hops, e.CorrelationId ?? "" }), [Col.Text("Time"), Col.Code("Type"), Col.Text("Source"), Col.Text("Hops"), Col.Code("Correlation")],
                    new CliTableOptions { Page = new QdPageRequest((page - 1) * size, size), Total = total });
                return Task.FromResult(0);
            }));
            list.Add(new Sub("tail", "Prints the events as they happen until the time is up (events tail [--seconds <n>] [--type <pattern>])", [ReadPermission], [P("seconds", "How long to listen (1 to 300, default 30)", CommandParameterType.Number), P("type", "A type or pattern such as shop:*")], async (c, o, ct) =>
            {
                var seconds = Int(c, "seconds", 30, 1, 300);
                var pattern = Arg(c, "type") is { Length: > 0 } t && t != "true" ? t : "*";
                var events = bus() ?? throw new InvalidOperationException("the event bus is not available");
                // Bounded: a burst the terminal cannot print is dropped (and counted), never kept without limit
                var channel = System.Threading.Channels.Channel.CreateBounded<Qodalis.Server.Abstractions.Events.QdEvent>(new System.Threading.Channels.BoundedChannelOptions(1000) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite });
                var skipped = 0;
                Func<Qodalis.Server.Abstractions.Events.QdEvent, CancellationToken, Task> push = (e, _) => { if (!channel.Writer.TryWrite(e)) Interlocked.Increment(ref skipped); return Task.CompletedTask; };
                // A tail is a client like a socket: the subscribers list does not show each one (it would flicker)
                using var subscription = events is QdEventBus host ? host.SubscribeUnlisted(pattern, push) : events.Subscribe(pattern, push);
                var apiNow = Api();
                var principal = who();
                var admin = apiNow.Can(principal, QdRoutePolicy.EventsAdmin);
                var checkedAt = Environment.TickCount64;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(seconds));
                o.Info($"Listening for {seconds} s ({pattern}) ...");
                try
                {
                    await foreach (var e in channel.Reader.ReadAllAsync(limit.Token))
                    {
                        // The listener's rights are read again every 5 seconds: a session that ended, or a permission taken away, stops what it sees
                        if (principal != null && Environment.TickCount64 - checkedAt >= 5000)
                        {
                            checkedAt = Environment.TickCount64;
                            principal = await apiNow.RevalidateAsync(principal);
                            if (principal == null) { o.Error("Your session ended."); return 1; }
                            admin = apiNow.Can(principal, QdRoutePolicy.EventsAdmin);
                            if (!apiNow.Can(principal, ReadPermission)) { o.Error("You can no longer read events."); return 1; }
                        }
                        if (Interlocked.Exchange(ref skipped, 0) is > 0 and var lost) o.Info($"{lost} events were skipped: too many at once.");
                        if (!admin && !Qodalis.Server.Abstractions.Events.QdEventPolicy.Allows(e.Audience, principal, false)) continue;
                        var view = apiNow.View(e, admin);
                        o.Text($"{view.Timestamp} {view.Type} ({view.Source}) {System.Text.Json.JsonSerializer.Serialize(view.Data)}");
                    }
                }
                catch (OperationCanceledException)
                {
                    // the time is up (or the caller left)
                }
                return 0;
            }));
            list.Add(new Sub("transport", "The events transport, this copy's id and the delivery groups", [ReadPermission], [P("json", "Print the result as JSON", CommandParameterType.Boolean)], async (c, o, ct) =>
            {
                var transport = await Api().TransportAsync(ct);
                if (Flag(c, "json")) { o.Json(transport); return 0; }
                o.Text(System.Text.Json.JsonSerializer.Serialize(transport, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }));
                return 0;
            }));
            list.Add(new Sub("connections", "The connected events sockets", [Qodalis.Server.Security.QdRoutePolicy.EventsAdmin], paging, (c, o, ct) =>
            {
                var items = Api().Connections();
                if (Flag(c, "json")) { o.Json(new { items, total = items.Count }); return Task.FromResult(0); }
                Tbl(o, items.Select(i => { var j = System.Text.Json.JsonSerializer.SerializeToElement(i); return new object?[] { j.GetProperty("id").GetString(), j.GetProperty("protocol").GetInt32(), j.TryGetProperty("userName", out var u) ? u.ToString() : "", j.GetProperty("address").GetString(), j.GetProperty("sent").GetInt64(), j.GetProperty("dropped").GetInt64() }; }),
                    [Col.Code("Id"), Col.Text("Protocol"), Col.Text("User"), Col.Text("Address"), Col.Text("Sent"), Col.Text("Dropped")]);
                return Task.FromResult(0);
            }));
            list.Add(new Sub("subscribers", "Who reacts to events: flows, jobs, handlers and sockets (events subscribers [--type <type>] [--kind <kind>])", [Qodalis.Server.Security.QdRoutePolicy.EventsAdmin],
                [P("type", "Only what reacts to this event type"), P("kind", "flow, flow-wait, job, handler or socket"), P("q", "Text in the pattern, title, id, source or group"), P("page", "Page, from 1", CommandParameterType.Number), P("size", "Rows per page (1 to 500)", CommandParameterType.Number), P("json", "Print the result as JSON", CommandParameterType.Boolean)], async (c, o, ct) =>
            {
                var (page, size) = (Int(c, "page", 1, 1, 1_000_000), Int(c, "size", 20, 1, 500));
                var (items, total, incomplete) = await Api().SubscribersAsync(new QdEventSubscribersQuery(page, size, Arg(c, "type"), Arg(c, "kind"), Arg(c, "q")), who(), ct);
                if (Flag(c, "json")) { o.Json(new Controllers.QdEventSubscribersAnswer(items, total, incomplete ? true : null)); return 0; }
                if (items.Count == 0) o.Info("No subscribers.");
                else
                    Tbl(o, items.Select(s => new object?[] { s.Kind, s.Pattern, s.Title ?? s.Id ?? s.Group ?? "", s.Source, s.Count?.ToString() ?? "" }), [Col.Text("Kind"), Col.Code("Pattern"), Col.Text("Title"), Col.Text("Source"), Col.Text("Count")],
                        new CliTableOptions { Page = new QdPageRequest((page - 1) * size, size), Total = total });
                if (incomplete) o.Warning("Incomplete: a plugin did not answer in time or failed.");
                return 0;
            }));
            list.Add(new Sub("stats", "Numbers of the events: totals, the busiest types and subscribers (events stats [--type <type>] [--subscriber <key>] [--top <n>])", [Qodalis.Server.Security.QdRoutePolicy.EventsAdmin],
                [P("type", "The numbers of one event type"), P("subscriber", "The numbers of one subscriber (its key, from `events subscribers --json`)"), P("top", "Rows of each table (1 to 100)", CommandParameterType.Number), P("json", "Print the result as JSON", CommandParameterType.Boolean)], async (c, o, ct) =>
            {
                var top = Int(c, "top", 10, 1, 100).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var type = Arg(c, "type") is { Length: > 0 } t && t != "true" ? t : null;
                var subscriber = Arg(c, "subscriber") is { Length: > 0 } sub && sub != "true" ? sub : null;
                try
                {
                    var answer = type != null ? await Api().TypeStatsAsync(type, ct) : subscriber != null ? await Api().SubscriberStatsAsync([subscriber], who(), ct) : await Api().StatsAsync(top, top, who(), ct);
                    if (Flag(c, "json")) { o.Json(answer); return 0; }
                    switch (answer)
                    {
                        case Events.QdEventStatsDisabled:
                            o.Info("The event numbers are off (QD_EVENT_STATS=0).");
                            break;
                        case Events.QdEventTypeStatsAnswer a:
                            Tbl(o, new[] { new object?[] { a.Type, a.Published, a.Delivered, a.Rate, a.LastPublishedAt ?? "" } }, [Col.Code("Type"), Col.Number("Published"), Col.Number("Delivered"), Col.Number("Per second"), Col.Text("Last published")]);
                            break;
                        case Events.QdEventSubscriberStatsAnswer a:
                            Tbl(o, new[] { new object?[] { a.Key, a.Kind, a.Delivered, a.Failed, a.Retried, a.DeadLettered, a.Pending, a.InFlight, a.Dead, a.Rate } },
                                [Col.Code("Key"), Col.Text("Kind"), Col.Number("Delivered"), Col.Number("Failed"), Col.Number("Retried"), Col.Number("Dead lettered"), Col.Number("Pending"), Col.Number("In flight"), Col.Number("Dead"), Col.Number("Per second")]);
                            if (a.LastError != null) o.Warning($"Last error{(a.LastFailedAt != null ? $" ({a.LastFailedAt})" : "")}: {a.LastError}");
                            break;
                        case Events.QdEventStatsAnswer a:
                            var totals = a.Totals;
                            Tbl(o, new[] { new object?[] { totals.Published, totals.Delivered, totals.Failed, totals.Pending, totals.InFlight, totals.Dead, totals.SocketsSent, totals.SocketsDropped, totals.Connections, totals.Rates.Published, totals.Rates.Delivered, totals.Rates.Failed } },
                                [Col.Number("Published"), Col.Number("Delivered"), Col.Number("Failed"), Col.Number("Pending"), Col.Number("In flight"), Col.Number("Dead"), Col.Number("Sockets sent"), Col.Number("Sockets dropped"), Col.Number("Connections"), Col.Number("Pub/s"), Col.Number("Del/s"), Col.Number("Fail/s")]);
                            if (a.Types.Count > 0) Tbl(o, a.Types.Select(r => new object?[] { r.Type, r.Published, r.Delivered, r.Rate }), [Col.Code("Type"), Col.Number("Published"), Col.Number("Delivered"), Col.Number("Per second")]);
                            if (a.Subscribers.Count > 0)
                                Tbl(o, a.Subscribers.Select(r => new object?[] { r.Key, r.Title ?? "", r.Delivered, r.Failed, r.Pending, r.Dead, r.Rate }),
                                    [Col.Code("Subscriber"), Col.Text("Title"), Col.Number("Delivered"), Col.Number("Failed"), Col.Number("Pending"), Col.Number("Dead"), Col.Number("Per second")]);
                            o.Info($"Counting since {a.Since} on this copy ({a.Instances} cop{(a.Instances == 1 ? "y" : "ies")} in all).");
                            break;
                    }
                    return 0;
                }
                catch (Events.QdStatsLookupException e) { o.Error($"Error: {e.Message}"); return 1; }
            }));
            list.Add(new Sub("types", "The custom event types (events types [--json])", [ReadPermission], [P("json", "Print the result as JSON", CommandParameterType.Boolean)], (c, o, ct) =>
            {
                var items = Api().CustomTypes(who());
                if (Flag(c, "json")) { o.Json(new { items, total = items.Count }); return Task.FromResult(0); }
                if (items.Count == 0) { o.Info("No custom types."); return Task.FromResult(0); }
                Tbl(o, items.Select(e => new object?[] { e.Type, e.Audience.ToJson().ToJsonString(), e.Description }), [Col.Code("Type"), Col.Code("Audience"), Col.Text("Description")]);
                return Task.FromResult(0);
            }));
            list.Add(new Sub("dead-letters", "The events a group gave up on (events dead-letters --group <name>)", [Qodalis.Server.Security.QdRoutePolicy.EventsAdmin], [P("group", "The group, such as flows.triggers"), .. paging], async (c, o, ct) =>
            {
                var (page, size) = (Int(c, "page", 1, 1, 1_000_000), Int(c, "size", 20, 1, 100));
                try
                {
                    var (items, total) = await Api().DeadLettersAsync(Group(c), page, size, ct);
                    if (Flag(c, "json")) { o.Json(new { items, total }); return 0; }
                    if (items.Count == 0) { o.Info("No dead letters."); return 0; }
                    Tbl(o, items.Select(d => new object?[] { d.Id, d.Event.Type, d.Attempts, d.FailedAt, d.Error }), [Col.Code("Id"), Col.Code("Type"), Col.Text("Attempts"), Col.Text("Failed"), Col.Text("Error")],
                        new CliTableOptions { Page = new QdPageRequest((page - 1) * size, size), Total = total });
                    return 0;
                }
                catch (Events.QdEventsApiException e) { o.Error($"Error: {e.Message}"); return 1; }
            }));
            list.Add(new Sub("replay", "Puts dead letters of a group back (events replay --group <name> --id <a,b> | --all)", [Qodalis.Server.Security.QdRoutePolicy.EventsOperate], [P("group", "The group"), P("id", "Dead letter ids, comma separated, at most 500"), P("all", "Every dead letter of the group, up to 500 a call", CommandParameterType.Boolean), P("confirm", "The group name again: a system group needs it")], async (c, o, ct) =>
            {
                if (Ids(c) == null && !Flag(c, "all")) { o.Error("Error: give --id <a,b> or --all"); return 1; }
                try { return await Done(o, $"Replayed {(await Api().ReplayAsync(Group(c), Ids(c), Confirm(c), null, who(), ct)).Count}."); }
                catch (Events.QdEventsApiException e) { o.Error($"Error: {e.Message}"); return 1; }
            }));
            list.Add(new Sub("discard", "Discards dead letters of a group (events discard --group <name> --id <a,b> | --all, with --yes)", [Qodalis.Server.Security.QdRoutePolicy.EventsOperate], [P("group", "The group"), P("id", "Dead letter ids, comma separated, at most 500"), P("all", "Every dead letter of the group, up to 500 a call", CommandParameterType.Boolean), P("yes", "Confirms the discard", CommandParameterType.Boolean), P("confirm", "The group name again: a system group needs it")], async (c, o, ct) =>
            {
                if (Ids(c) == null && !Flag(c, "all")) { o.Error("Error: give --id <a,b> or --all"); return 1; }
                if (!Flag(c, "yes")) { o.Error("Error: discarding cannot be undone: add --yes"); return 1; }
                try { return await Done(o, $"Discarded {(await Api().DiscardAsync(Group(c), Ids(c), Confirm(c), null, who(), ct)).Count}."); }
                catch (Events.QdEventsApiException e) { o.Error($"Error: {e.Message}"); return 1; }
            }));
            list.Add(new Sub("groups", "The event groups, which are the queues: state, depth and limits (events groups [--q <text>])", [Qodalis.Server.Security.QdRoutePolicy.EventsAdmin], [P("q", "Text in the group, pattern or title"), .. paging], async (c, o, ct) =>
            {
                var (page, size) = (Int(c, "page", 1, 1, 1_000_000), Int(c, "size", 20, 1, 100));
                var all = await Api().GroupsAsync(Arg(c, "q") is { Length: > 0 } q && q != "true" ? q : null, ct);
                var items = all.Skip((page - 1) * size).Take(size).ToList();
                if (Flag(c, "json")) { o.Json(new { items, total = all.Count }); return 0; }
                if (items.Count == 0) { o.Info("No groups."); return 0; }
                Tbl(o, items.Select(g => new object?[] { g.Group, g.Pattern, g.State + (g.State == "paused" && !g.Durable ? " (this copy only)" : ""), g.Pending, g.InFlight, g.Dead, g.RatePerSecond?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", g.Parallel, g.System == true ? "system" : "" }),
                    [Col.Code("Group"), Col.Code("Pattern"), Col.Text("State"), Col.Number("Pending"), Col.Number("In flight"), Col.Number("Dead"), Col.Number("Rate /s"), Col.Number("Parallel"), Col.Text("")],
                    new CliTableOptions { Page = new QdPageRequest((page - 1) * size, size), Total = all.Count });
                return 0;
            }));
            list.Add(new GroupProcessor(Api, who));
            list.Add(new Sub("scheduled", "The delayed events waiting for their time (events scheduled [--type <pattern>])", [Qodalis.Server.Security.QdRoutePolicy.EventsAdmin], [P("type", "An event type, `ns:*` or `*`"), .. paging], async (c, o, ct) =>
            {
                var (page, size) = (Int(c, "page", 1, 1, 1_000_000), Int(c, "size", 20, 1, 100));
                (IReadOnlyList<System.Text.Json.Nodes.JsonObject> Items, int Total) listed;
                try { listed = await Api().ScheduledAsync(Arg(c, "type") is { Length: > 0 } t && t != "true" ? t : null, page, size, who(), includeChain: false, ct); }
                catch (Events.QdEventsApiException e) { o.Error($"Error: {e.Message}"); return 1; }
                var (items, total) = listed;
                if (Flag(c, "json")) { o.Json(new { items, total }); return 0; }
                if (items.Count == 0) { o.Info("Nothing is scheduled."); return 0; }
                Tbl(o, items.Select(e => new object?[] { (string?)e["id"], (string?)e["type"], (string?)e["notBefore"], (string?)e["requestedAt"], (string?)e["source"] }),
                    [Col.Code("Id"), Col.Code("Type"), Col.Text("Due"), Col.Text("Asked"), Col.Text("Source")], new CliTableOptions { Page = new QdPageRequest((page - 1) * size, size), Total = total });
                return 0;
            }));
            list.Add(new CancelProcessor(Api, who));
        }
        Processors = list;
    }

    private sealed class Sub(string name, string description, string[] permissions, IEnumerable<ICliCommandParameterDescriptor> parameters, Func<CliProcessCommand, ICliOutput, CancellationToken, Task<int>> run)
        : CliCommandProcessor, ICliOutputCommandProcessor
    {
        // What a sub-command does to the server, by name: the rest changes something
        private static readonly HashSet<string> ReadSubs = ["list", "tail", "transport", "connections", "subscribers", "stats", "dead-letters", "groups", "scheduled"];
        private static readonly HashSet<string> DestructiveSubs = ["types", "discard"];

        public override string Command { get; set; } = name;
        public override string Description { get; set; } = description;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = permissions;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = parameters;
        public override bool? ReadOnly { get; set; } = ReadSubs.Contains(name) ? true : null;
        public override bool? Destructive { get; set; } = DestructiveSubs.Contains(name) ? true : null;
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => run(command, output, cancellationToken);
    }

    /// <inheritdoc />
    public override string Command { get; set; } = "events";
    /// <inheritdoc />
    public override string Description { get; set; } = "Server events: the catalog of event types, and publishing one";
    /// <inheritdoc />
    public override string? Module { get; set; } = "events";
    /// <inheritdoc />
    public override string? Icon { get; set; } = "📣";

    /// <summary>Without a sub-command: the catalog (the root has no permission of its own, so it is checked here).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        if (_caller() is { } principal && !principal.Can(ReadPermission))
        {
            output.Error($"Error: forbidden: missing permission {ReadPermission}");
            return Task.FromResult(1);
        }
        return _catalog.HandleOutputAsync(command, output, cancellationToken);
    }

    /// <summary>The text of an argument whatever its source (the web CLI sends JSON values, the plugin executor strings).</summary>
    internal static string? Arg(CliProcessCommand command, string name)
    {
        if (!command.Args.TryGetValue(name, out var value)) return null;
        return value switch
        {
            null => null,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            JsonElement e => e.GetRawText(),
            bool b => b ? "true" : "false",
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    /// <summary>A table whose text cells are cleaned like titles are (contract 30): an event type, a source, a pattern or a key can carry what a person's terminal would act on.</summary>
    private static void Tbl(ICliOutput o, System.Collections.IEnumerable rows, IReadOnlyList<Qodalis.Server.Models.CliColumn> columns, CliTableOptions? options = null) =>
        o.Table(rows.Cast<object?>().Select(r => r is object?[] cells ? (object)cells.Select(c => c is string text ? Events.QdEventsApi.Printable(text) : c).ToArray() : r), columns, options);

    internal static bool Flag(CliProcessCommand command, string name) => Arg(command, name) is "true" or "True" or "";

    private static int Int(CliProcessCommand command, string name, int fallback, int min, int max) =>
        int.TryParse(Arg(command, name), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
            ? n : fallback;

    /// <summary><c>events group pause|resume|purge|replay-all|discard-all &lt;group&gt; [--confirm &lt;group&gt;]</c>: <c>events:operate</c>; a system group needs its name in <c>--confirm</c>.</summary>
    private sealed class GroupProcessor : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public GroupProcessor(Func<Events.QdEventsApi> api, Func<QdPrincipal?> who)
        {
            Processors =
            [
                new ActionProcessor("pause", "Stops a group from starting new deliveries; what runs finishes", api, who),
                new ActionProcessor("resume", "Lets a paused group start deliveries again", api, who),
                new ActionProcessor("purge", "Drops a group's pending deliveries (not the ones in flight, the dead letters or the events)", api, who),
                new ActionProcessor("replay-all", "Puts up to 500 dead letters of a group back for delivery", api, who),
                new ActionProcessor("discard-all", "Deletes up to 500 dead letters of a group", api, who),
            ];
        }

        public override string Command { get; set; } = "group";
        public override string Description { get; set; } = "Operate an event group: pause, resume, purge, replay-all, discard-all (events group <action> <group>)";

        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            output.Info("events group pause|resume|purge|replay-all|discard-all <group> [--confirm <group>]");
            return Task.FromResult(0);
        }

        private sealed class ActionProcessor(string name, string description, Func<Events.QdEventsApi> api, Func<QdPrincipal?> who) : CliCommandProcessor, ICliOutputCommandProcessor
        {
            public override string Command { get; set; } = name;
            public override string Description { get; set; } = description;
            public override bool? ValueRequired { get; set; } = true;
            public override IEnumerable<string>? RequiredPermissions { get; set; } = [Qodalis.Server.Security.QdRoutePolicy.EventsOperate];
            // Dropping the pending deliveries and deleting dead letters cannot be undone
            public override bool? Destructive { get; set; } = name is "purge" or "discard-all" ? true : null;

            public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
            [
                new CliCommandParameterDescriptor { Name = "confirm", Description = "The group name again: a system group (flows, jobs, identity) needs it", Type = CommandParameterType.String },
                new CliCommandParameterDescriptor { Name = "before", Description = "replay-all and discard-all: the time a repeated run began (printed when more are left)", Type = CommandParameterType.String },
            ];

            public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
            {
                var group = QdValueHelpers.GetPositionals(command).FirstOrDefault();
                if (string.IsNullOrEmpty(group))
                {
                    output.Error($"Error: usage: events group {name} <group> [--confirm <group>]");
                    return 1;
                }
                var confirm = Arg(command, "confirm") is { Length: > 0 } c && c != "true" ? c : null;
                var before = Arg(command, "before") is { Length: > 0 } b && b != "true" ? b : null;
                var service = api();
                var principal = who();
                var result = name switch
                {
                    "pause" => await service.SetGroupStateAsync(group, true, confirm, principal, cancellationToken),
                    "resume" => await service.SetGroupStateAsync(group, false, confirm, principal, cancellationToken),
                    "purge" => await service.PurgeGroupAsync(group, confirm, principal, cancellationToken),
                    "replay-all" => await service.ActOnAllDeadLettersAsync(group, true, confirm, before, principal, cancellationToken),
                    _ => await service.ActOnAllDeadLettersAsync(group, false, confirm, before, principal, cancellationToken),
                };
                if (result.Status != 200)
                {
                    var body = JsonSerializer.SerializeToNode(result.Body) as JsonObject;
                    output.Error($"Error: {(string?)body?["code"] ?? "forbidden"}: {(string?)body?["error"]}");
                    return 1;
                }
                var json = JsonSerializer.SerializeToNode(result.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
                switch (name)
                {
                    case "pause" or "resume":
                        var state = (string?)json["state"];
                        output.Success($"{group} is {state}{(state == "paused" && json["durable"]?.GetValue<bool>() != true ? " (on this copy only, until it restarts)" : "")}.");
                        if (state == "paused" && (string?)json["pauseEffect"] is { Length: > 0 } effect) output.Warning(effect);
                        break;
                    case "purge":
                        output.Success($"Purged {(int)json["purged"]!} pending event(s) of {group}.");
                        break;
                    default:
                        var more = json["more"]?.GetValue<bool>() == true;
                        output.Success($"{(name == "replay-all" ? "Replayed" : "Discarded")} {(int)json["count"]!} dead letter(s) of {group}{(more ? $"; more are left: run it again with --before {(string?)json["before"]}" : "")}.");
                        break;
                }
                return 0;
            }
        }
    }

    /// <summary><c>events cancel &lt;id&gt;</c>: cancels a scheduled event (<c>events:operate</c>).</summary>
    private sealed class CancelProcessor(Func<Events.QdEventsApi> api, Func<QdPrincipal?> who) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        public override string Command { get; set; } = "cancel";
        public override string Description { get; set; } = "Cancels a scheduled event (events cancel <id>)";
        public override bool? ValueRequired { get; set; } = true;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [Qodalis.Server.Security.QdRoutePolicy.EventsOperate];

        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var id = QdValueHelpers.GetPositionals(command).FirstOrDefault();
            if (string.IsNullOrEmpty(id))
            {
                output.Error("Error: usage: events cancel <id>");
                return 1;
            }
            var (cancelled, forbidden) = await api().CancelScheduledAsync(id, who(), cancellationToken);
            if (forbidden) output.Error($"Error: forbidden: missing permission {Qodalis.Server.Security.QdRoutePolicy.EventsOperate}");
            else if (!cancelled) output.Error($"Error: no scheduled event {Events.QdEventsApi.Printable(id)} (it may have gone out already)");
            else
            {
                output.Success($"Cancelled {Events.QdEventsApi.Printable(id)}.");
                return 0;
            }
            return 1;
        }
    }

    private sealed class CatalogProcessor(IQdEventCatalog catalog, Func<Events.QdEventsApi?>? api, Func<QdPrincipal?> caller) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "catalog";
        public override string Description { get; set; } = "Lists the event types the server and its plugins publish, sorted by type";
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [ReadPermission];

        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor { Name = "q", Description = "Text in the type or the description", Type = CommandParameterType.String },
            new CliCommandParameterDescriptor { Name = "page", Description = "Page, from 1", Type = CommandParameterType.Number, DefaultValue = 1 },
            new CliCommandParameterDescriptor { Name = "size", Description = "Rows per page (1 to 100)", Type = CommandParameterType.Number, DefaultValue = 20 },
            new CliCommandParameterDescriptor { Name = "json", Description = "Print the result as JSON", Type = CommandParameterType.Boolean },
        ];

        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var q = Arg(command, "q");
            var page = Int(command, "page", 1, 1, 1_000_000);
            var size = Int(command, "size", 20, 1, 100);
            // An event type the caller is not in the audience of is listed without its schema and sample
            var all = api?.Invoke() is { } service ? service.Catalog(q is "true" ? null : q, null, caller()) : catalog.Search(q is "true" ? null : q);
            var items = all.Skip((page - 1) * size).Take(size).ToList();
            if (Flag(command, "json"))
            {
                output.Text(JsonSerializer.Serialize(new { items, total = all.Count }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
                return Task.FromResult(0);
            }
            if (items.Count == 0)
            {
                output.Info("No events.");
                return Task.FromResult(0);
            }
            Tbl(output, items.Select(e => new object?[] { e.Type, e.Group, e.Source, e.Audience.ToJson().ToJsonString(), e.Description }),
                [Col.Code("Type"), Col.Text("Group"), Col.Text("Source"), Col.Code("Permission"), Col.Text("Description")],
                new CliTableOptions { Page = new QdPageRequest((page - 1) * size, size), Total = all.Count });
            return Task.FromResult(0);
        }
    }

    private sealed class PublishProcessor(IQdEventCatalog catalog, Func<IQdEventBus?> bus, Func<Events.QdEventsApi?>? api, Func<QdPrincipal?> caller) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        private static readonly Regex TypePattern = new(@"^[^\s:*]+:[^\s*]+$", RegexOptions.CultureInvariant);

        public override string Command { get; set; } = "publish";
        public override string Description { get; set; } =
            "Publishes an event (events publish <type> [--data <json>]); the audience is the catalog entry's permission, else everyone";
        public override bool? ValueRequired { get; set; } = true;
        public override bool? AcceptsRawInput { get; set; } = true;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [PublishPermission];

        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor { Name = "data", Description = "The event data, a JSON object", Type = CommandParameterType.String },
            new CliCommandParameterDescriptor { Name = "delay", Description = "Deliver after this many seconds (at most 7 days); the event waits in the scheduled events store", Type = CommandParameterType.Number },
        ];

        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            static int Fail(ICliOutput o, string text)
            {
                o.Error($"Error: {text}");
                return 1;
            }
            var type = QdValueHelpers.GetPositionals(command).FirstOrDefault();
            if (string.IsNullOrEmpty(type)) return Fail(output, "usage: events publish <type> [--data <json>]");
            if (!TypePattern.IsMatch(type)) return Fail(output, $"invalid event type: {type} (namespace:name)");
            JsonElement data = default;
            var hasData = false;
            if (command.Args.TryGetValue("data", out var rawValue) && rawValue is not null)
            {
                var raw = rawValue is JsonElement { ValueKind: JsonValueKind.Object } obj ? obj.GetRawText() : Arg(command, "data");
                if (!string.IsNullOrEmpty(raw) && raw != "true")
                {
                    try
                    {
                        data = JsonDocument.Parse(raw).RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        return Fail(output, "--data is not valid JSON");
                    }
                    if (data.ValueKind != JsonValueKind.Object) return Fail(output, "--data must be a JSON object");
                    hasData = true;
                }
            }
            if (api?.Invoke() is { } service)
            {
                // The same checks as the HTTP route: ownership, the schema, the limits; no audience, the declaration decides
                try
                {
                    JsonNode? delay = null;
                    if (Arg(command, "delay") is { Length: > 0 } rawDelay && rawDelay != "true")
                        delay = double.TryParse(rawDelay, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) ? JsonValue.Create(seconds) : JsonValue.Create(rawDelay);
                    var (_, due) = await service.PublishAsync(type, hasData ? JsonNode.Parse(data.GetRawText()) as JsonObject : null, null, delay, caller(), cancellationToken);
                    output.Success(due is { } at ? $"Scheduled {type} for {QdScheduledEvents.Iso(at)}." : $"Published {type}.");
                    return 0;
                }
                catch (QdEventScheduleException e)
                {
                    return Fail(output, $"{e.Code}: {e.Message}");
                }
                catch (Events.QdEventsApiException e)
                {
                    return Fail(output, e.Code == "invalid_data" ? $"{e.Message}: {string.Join("; ", (e.Details as IEnumerable<QdEventDataIssue> ?? []).Select(i => i.Message))}" : e.Message);
                }
            }
            var events = bus();
            if (events == null) return Fail(output, "the event bus is not available");
            var declared = catalog.Find(type);
            // A type another plugin declares is its own unless it says publishable: nobody forges it by hand
            if (declared is { Publishable: false }) return Fail(output, $"the event type {type} is reserved: only the {declared.Source} plugin publishes it");
            await events.PublishAsync(type, hasData ? data : null, null,
                new QdEventPublishOptions(Source: QdEventPublishOptions.ManualSource, ServerTime: true), cancellationToken);
            output.Success($"Published {type}.");
            return 0;
        }
    }
}
