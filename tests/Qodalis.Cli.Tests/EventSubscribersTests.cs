using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>Who reacts to events (contract 26.1 and 26.2): the shared vectors, the registry, the route, the command and the plugins' providers.</summary>
public sealed class EventSubscribersTests
{
    private const string Route = "/api/v1/qcli/events/subscribers";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    // ------------------------------------------------------------------ the shared vectors

    private static JsonObject Vectors()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-event-subscribers-vectors.json")!;
        return JsonNode.Parse(stream)!.AsObject();
    }

    public static IEnumerable<object[]> VectorCases() => ((JsonArray)Vectors()["cases"]!).Select((c, i) => new object[] { i, (string)c!["name"]! });

    private static CliEventSubscriber Entry(JsonNode node)
    {
        string? S(string name) => (string?)node[name];
        return new CliEventSubscriber
        {
            Kind = S("kind")!, Pattern = S("pattern")!, Source = S("source")!, Id = S("id"), Title = S("title"), Link = S("link"), Group = S("group"),
            Count = (int?)node["count"], System = (bool?)node["system"] is true ? true : null, ReadPermission = S("readPermission"),
        };
    }

    [Theory]
    [MemberData(nameof(VectorCases))]
    public void TheVectorsSharedWithTheOtherServers(int index, string name)
    {
        var vectors = Vectors();
        var entries = ((JsonArray)vectors["entries"]!).Select(e => Entry(e!)).ToList();
        var c = (JsonObject)((JsonArray)vectors["cases"]!)[index]!;
        var can = ((JsonArray)c["can"]!).Select(p => (string)p!).ToHashSet();
        var q = (JsonObject)c["query"]!;
        var (items, total) = CliEventSubscribers.Query(entries, new CliEventSubscribersQuery((int)q["page"]!, (int)q["size"]!, (string?)q["type"], (string?)q["kind"], (string?)q["q"]), can.Contains);
        var expected = (JsonObject)c["expected"]!;
        var actual = new JsonObject { ["items"] = JsonSerializer.SerializeToNode(items, Web), ["total"] = total };
        Assert.True(JsonNode.DeepEquals(expected, actual), $"{name}\nexpected {expected.ToJsonString()}\nactual   {actual.ToJsonString()}");
    }

    public static IEnumerable<object[]> DedupeCases() => ((JsonArray)((JsonObject)Vectors()["dedupe"]!)["cases"]!).Select((c, i) => new object[] { i, (string)c!["name"]! });

    [Theory]
    [MemberData(nameof(DedupeCases))]
    public void TheDedupeVectorsSharedWithTheOtherServers(int index, string name)
    {
        var section = (JsonObject)Vectors()["dedupe"]!;
        var entries = ((JsonArray)section["entries"]!).Select(e => Entry(e!)).ToList();
        var c = (JsonObject)((JsonArray)section["cases"]!)[index]!;
        var can = ((JsonArray)c["can"]!).Select(p => (string)p!).ToHashSet();
        var q = (JsonObject)c["query"]!;
        var (items, total) = CliEventSubscribers.Query(entries, new CliEventSubscribersQuery((int)q["page"]!, (int)q["size"]!, (string?)q["type"], (string?)q["kind"], (string?)q["q"]), can.Contains);
        var expected = (JsonObject)c["expected"]!;
        var actual = new JsonObject { ["items"] = JsonSerializer.SerializeToNode(items, Web), ["total"] = total };
        Assert.True(JsonNode.DeepEquals(expected, actual), $"{name}\nexpected {expected.ToJsonString()}\nactual   {actual.ToJsonString()}");
    }

    // ------------------------------------------------------------------ the rules

    [Fact]
    public void TheKey_IsPercentEncodedPartsJoinedByTilde_AndAFlowOrJobWithoutReadRightHasNone()
    {
        Assert.Equal("cache~user%3A%2A", CliEventSubscribers.KeyOf(new CliEventSubscriber { Kind = "handler", Pattern = "user:*", Source = "cache" }));
        Assert.Equal("identity.links", CliEventSubscribers.KeyOf(new CliEventSubscriber { Kind = "handler", Pattern = "user:deleted", Source = "identity", Group = "identity.links" }));
        Assert.Equal("job~def%3Anightly", CliEventSubscribers.KeyOf(new CliEventSubscriber { Kind = "job", Pattern = "x:y", Source = "jobs", Id = "def:nightly" }));
        Assert.Equal("flow-wait~f1~order%3Apaid", CliEventSubscribers.KeyOf(new CliEventSubscriber { Kind = "flow-wait", Pattern = "order:paid", Source = "flows", Id = "f1" }));
        Assert.Equal("socket~%2A", CliEventSubscribers.KeyOf(new CliEventSubscriber { Kind = "socket", Pattern = "*", Source = "core" }));
        Assert.Equal("core~a%7E%21%27%28%29%C3%A9", CliEventSubscribers.KeyOf(new CliEventSubscriber { Kind = "handler", Pattern = "a~!'()é", Source = "core" }));
        var hidden = new CliEventSubscriber { Kind = "flow", Pattern = "a:b", Source = "flows", Id = "f1", Title = "t", Link = "/flows/f1", ReadPermission = "flows:read" };
        var (items, _) = CliEventSubscribers.Query([hidden], new(1, 20), _ => false);
        Assert.Equal("""{"kind":"flow","pattern":"a:b","source":"flows"}""", JsonSerializer.Serialize(items[0], Web));
    }

    [Fact]
    public void TwoSubscriptionsWithTheSameKey_AreListedOnce_WithTheCountAndTheFirstTitle()
    {
        CliEventSubscriber H(string? title, int? count = null) => new() { Kind = "handler", Pattern = "server:plugins-changed", Source = "flows", Title = title, Count = count };
        var (items, total) = CliEventSubscribers.Query([H("First"), H("Second"), H(null)], new(1, 20), _ => true);
        Assert.Equal(1, total);
        Assert.Equal(("First", 3, "flows~server%3Aplugins-changed"), (items[0].Title, items[0].Count, items[0].Key));
        // only handlers are merged (a flow-wait or socket keeps its own count); entries without a key (hidden flows) are never merged
        var (waits, _) = CliEventSubscribers.Query([new() { Kind = "flow-wait", Pattern = "a:b", Source = "flows", Id = "f", Count = 2 }, new() { Kind = "flow-wait", Pattern = "a:b", Source = "flows", Id = "f", Count = 3 }], new(1, 20), _ => true);
        Assert.Equal([2, 3], waits.Select(w => w.Count!.Value));
        var hidden = new CliEventSubscriber { Kind = "flow", Pattern = "a:b", Source = "flows", Id = "f", ReadPermission = "flows:read" };
        Assert.Equal(2, CliEventSubscribers.Query([hidden, hidden with { Id = "g" }], new(1, 20), _ => false).Total);
        // a single subscription has no count
        Assert.Null(CliEventSubscribers.Query([H("One")], new(1, 20), _ => true).Items[0].Count);
    }

    [Theory]
    [InlineData("core", true)]
    [InlineData("cache", true)]
    [InlineData("flows", true)]
    [InlineData("Qodalis.Cli.Plugin.Reports", true)]
    [InlineData("Qodalis.Cli", true)]
    [InlineData("weather", true)]
    [InlineData("Qodalis.Cli.Plugin.Evil", false)]
    [InlineData("Qodalis.Cli.Plugin.Flows.Extra", false)]
    [InlineData("flows-extra", false)]
    [InlineData("Qodalis.Clip.Evil", false)]
    [InlineData("acme-plugin", false)]
    public void TheSystemFlagIsHonouredOnlyForTheCoreAndTheOfficialPlugins(string source, bool honoured)
    {
        var bus = new CliEventBus();
        bus.ForSource(source)!.Subscribe("a:b", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Title = "Does a thing", System = true });
        var sub = Assert.Single(bus.Subscriptions());
        Assert.Equal((source, "Does a thing", honoured), (sub.Source, sub.Title, sub.System));
    }

    // ------------------------------------------------------------------ the bus

    [Fact]
    public void TheBusListsEveryPlainSubscriptionAndGroup_WithSourceAndTitle_ButNotTheFanOutOrTheTails()
    {
        var bus = new CliEventBus();
        bus.Subscribe("order:*", (_, _) => Task.CompletedTask);
        bus.ForSource("acme")!.Subscribe("user:created", (_, _) => Task.CompletedTask);
        bus.ForSource("acme")!.Subscribe("user:deleted", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "acme.cleanup", Title = "Cleans up" });
        bus.SubscribeUnlisted("*", (_, _) => Task.CompletedTask);
        bus.SystemView("cache").Subscribe("user:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Title = "Forgets" });
        var list = bus.Subscriptions().OrderBy(s => s.Pattern, StringComparer.Ordinal).ToList();
        Assert.Equal(
            [("order:*", "core", (string?)null, (string?)null, false), ("user:*", "cache", null, "Forgets", true), ("user:created", "acme", null, null, false), ("user:deleted", "acme", "acme.cleanup", "Cleans up", false)],
            list.Select(s => (s.Pattern, s.Source, s.Group, s.Title, s.System)));
        // unlisted does not mean unused: it still receives events
    }

    [Fact]
    public async Task AnUnlistedSubscription_StillReceivesEvents_AndADisposedOneLeavesTheList()
    {
        await using var bus = new CliEventBus();
        var seen = 0;
        using var fanOut = bus.SubscribeUnlisted("*", (_, _) => { seen++; return Task.CompletedTask; });
        var handler = bus.Subscribe("a:b", (_, _) => Task.CompletedTask);
        await bus.PublishAsync("a:b", new { });
        Assert.Equal(1, seen);
        Assert.Single(bus.Subscriptions());
        handler.Dispose();
        Assert.Empty(bus.Subscriptions());
    }

    // ------------------------------------------------------------------ the registry

    private static CliEventSubscribersRegistry Registry(CliEventBus? bus = null, IReadOnlyList<CliSocketPatterns>? sockets = null, TimeProvider? time = null) =>
        new(() => bus, () => sockets ?? [], null, time);

    private static Func<CancellationToken, Task<IReadOnlyList<CliEventSubscriberDraft>>> Drafts(params CliEventSubscriberDraft[] drafts) => _ => Task.FromResult<IReadOnlyList<CliEventSubscriberDraft>>(drafts);

    [Fact]
    public async Task AProvider_IsStampedWithThePluginsSource_ItsGroupReplacesTheHandlerEntry_AndSystemFollowsTheRule()
    {
        await using var bus = new CliEventBus();
        bus.ForSource("jobs")!.Subscribe("*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "jobs.events" });
        bus.ForSource("jobs")!.Subscribe("job:failed", (_, _) => Task.CompletedTask);
        var registry = Registry(bus);
        using var jobs = registry.ForSource("jobs").Register("jobs.events", Drafts(new CliEventSubscriberDraft("job", "job:failed", "def:a", "A", "/jobs/def%3Aa", System: true, ReadPermission: "jobs:read")));
        using var third = registry.ForSource("acme").Register(null, Drafts(new CliEventSubscriberDraft("handler", "x:y", Title: "Mine", System: true)));
        var (entries, incomplete) = await registry.CollectAsync();
        Assert.False(incomplete);
        Assert.DoesNotContain(entries, e => e.Group == "jobs.events");
        var job = Assert.Single(entries, e => e.Kind == "job");
        Assert.Equal(("jobs", "jobs:read", true), (job.Source, job.ReadPermission, job.System));
        var mine = Assert.Single(entries, e => e.Source == "acme");
        Assert.Equal(("Mine", (bool?)null), (mine.Title, mine.System));
        Assert.Contains(entries, e => e is { Kind: "handler", Pattern: "job:failed", Source: "jobs" });
        // removed: gone, and the group's handler entry is back
        jobs.Dispose();
        Assert.Contains((await registry.CollectAsync()).Entries, e => e.Group == "jobs.events");
    }

    [Fact]
    public async Task AProviderThatThrows_IsLeftOut_TheAnswerIsIncomplete_AndItsGroupIsStillReplaced()
    {
        await using var bus = new CliEventBus();
        bus.ForSource("flows")!.Subscribe("*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "flows.triggers" });
        var registry = Registry(bus);
        using var bad = registry.ForSource("flows").Register("flows.triggers", _ => throw new InvalidOperationException("the store is down"));
        using var good = registry.ForSource("jobs").Register(null, Drafts(new CliEventSubscriberDraft("job", "a:b", "def:a")));
        var (entries, incomplete) = await registry.CollectAsync();
        Assert.True(incomplete);
        Assert.DoesNotContain(entries, e => e.Group == "flows.triggers");
        Assert.Contains(entries, e => e.Kind == "job");
    }

    [Fact]
    public async Task ASlowProvider_AfterTwoSeconds_IsLeftOut_AndTheAnswerIsIncomplete()
    {
        var time = new FakeTimeProvider();
        var registry = Registry(time: time);
        var never = new TaskCompletionSource<IReadOnlyList<CliEventSubscriberDraft>>();
        using var slow = registry.ForSource("flows").Register(null, _ => never.Task);
        using var fast = registry.ForSource("jobs").Register(null, Drafts(new CliEventSubscriberDraft("job", "a:b", "def:a")));
        var pending = registry.CollectAsync();
        // Both providers are asked at once, each with a 2 s timer. The fast one's timer is gone when its answer was taken: only then is the clock free to move,
        // or a busy process that had not yet run the fast provider would see its timer fire together with the slow one's
        var end = DateTime.UtcNow.AddSeconds(60);
        while (time.ActiveTimers != 1 && DateTime.UtcNow < end) await Task.Delay(5);
        Assert.Equal(1, time.ActiveTimers);
        Assert.False(pending.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1999));
        await Task.Delay(50);
        Assert.False(pending.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));
        var (entries, incomplete) = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(incomplete);
        Assert.Equal(["job"], entries.Select(e => e.Kind));
    }

    [Fact]
    public async Task Sockets_AreCountedByPattern_AConnectionCountsOncePerPattern_AV1SocketIsTheCatchAll_AndNothingNamesAUser()
    {
        var registry = Registry(sockets:
        [
            new(2, ["job:*", "user:*"]), new(2, ["job:*", "job:*"]), new(1, []), new(2, []),
        ]);
        var (entries, _) = await registry.CollectAsync();
        var sockets = entries.Where(e => e.Kind == "socket").OrderBy(e => e.Pattern, StringComparer.Ordinal).ToList();
        Assert.Equal([("*", 1), ("job:*", 2), ("user:*", 1)], sockets.Select(s => (s.Pattern, s.Count!.Value)));
        Assert.All(sockets, s => Assert.Equal("core", s.Source));
        var json = CliEventSubscribers.Query(entries, new(1, 20, Kind: "socket"), _ => true).Items.Select(i => JsonSerializer.Serialize(i, Web));
        Assert.All(json, j => Assert.DoesNotContain("user", JsonNode.Parse(j)!.AsObject().Where(p => p.Key != "pattern").Select(p => p.Key).Aggregate("", (a, b) => a + b)));
    }

    // ------------------------------------------------------------------ the route and the command, through the real server

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Get(HttpClient client, string path, string? token = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task TheRouteIsKnownToThePolicy_AndGoesThroughTheUsersMiddleware_401WithoutSignIn_403WithoutEventsAdmin_200WithIt()
    {
        var decision = CliRoutePolicy.Resolve("GET", Route);
        Assert.Equal(CliRoutePolicy.EventsAdmin, decision.Permission);
        Assert.True(CliRoutePolicy.IsCliPath(Route));
        await using var h = await UsersTestHost.StartAsync();
        var root = await h.RootTokenAsync();
        var reader = await h.UserWithPermissionsAsync(root, "reader", "events:read");
        var admin = await h.UserWithPermissionsAsync(root, "evadmin", "events:admin");
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(h.Client, Route)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(h.Client, Route, reader)).Status);
        var (status, body) = await Get(h.Client, Route, admin);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("total").GetInt32() >= 1);
        Assert.False(body.TryGetProperty("incomplete", out _));
        // the server's own subscriptions are listed, titled and marked system, each with a key
        var items = body.GetProperty("items").EnumerateArray().ToList();
        var types = items.Single(i => i.GetProperty("pattern").GetString() == "events:types-changed");
        Assert.Equal(("handler", "core", "Reloads the custom event types", true, "core~events%3Atypes-changed"),
            (types.GetProperty("kind").GetString(), types.GetProperty("source").GetString(), types.GetProperty("title").GetString(), types.GetProperty("system").GetBoolean(), types.GetProperty("key").GetString()));
        Assert.All(items, i => Assert.True(i.TryGetProperty("key", out _)));
        Assert.Contains(items, i => i.GetProperty("source").GetString() == "cache" && i.GetProperty("title").GetString() == "Forgets cached sign-ins");
        Assert.Equal(HttpStatusCode.OK, (await Get(h.Client, Route, root)).Status);
    }

    [Theory]
    [InlineData("?size=501", "size")]
    [InlineData("?size=0", "size")]
    [InlineData("?size=abc", "size")]
    [InlineData("?page=0", "page")]
    [InlineData("?page=x", "page")]
    public async Task BadPaging_IsA400WithTheField(string query, string field)
    {
        await using var h = await ConfigTestHost.StartAsync();
        var (status, body) = await Get(h.Client, Route + query);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(field, body.GetProperty("field").GetString());
        Assert.Contains(field == "size" ? "1 to 500" : "1 to 1000000", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task TheSize_UpTo500_IsAccepted_AndTheListFiltersByTypeKindAndQ()
    {
        await using var h = await ConfigTestHost.StartAsync();
        h.Service<ICliEventBus>().ForSource("acme")!.Subscribe("order:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Title = "Tracks orders" });
        Assert.Equal(HttpStatusCode.OK, (await Get(h.Client, Route + "?size=500")).Status);
        var (_, body) = await Get(h.Client, Route + "?type=order:paid&kind=handler&q=tracks");
        var item = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal(("order:*", "acme", "Tracks orders"), (item.GetProperty("pattern").GetString(), item.GetProperty("source").GetString(), item.GetProperty("title").GetString()));
        Assert.False(item.TryGetProperty("system", out _));
        Assert.Equal(1, body.GetProperty("total").GetInt32());
        Assert.Equal(0, (await Get(h.Client, Route + "?kind=job")).Body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task ARealEventsSocket_IsCountedByItsPatterns_WithoutWhoOpenedIt()
    {
        await using var h = await ConfigTestHost.StartAsync();
        await using var v2 = await WsSession.OpenAsync(h.Host, "/ws/v2/qcli/events", "http://localhost");
        await v2.UntilAsync(m => m.TryGetProperty("op", out var op) && op.GetString() == "hello");
        await v2.SendAsync(new { op = "subscribe", id = "a", patterns = new[] { "job:*", "flow:*" } });
        await v2.SendAsync(new { op = "subscribe", id = "b", patterns = new[] { "job:*" } });
        await v2.UntilAsync(m => m.TryGetProperty("op", out var op) && op.GetString() == "subscribed" && m.GetProperty("id").GetString() == "b");
        await using var v1 = await WsSession.OpenAsync(h.Host, "/ws/v1/qcli/events", "http://localhost");
        var (_, body) = await Get(h.Client, Route + "?kind=socket");
        var sockets = body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([("*", 1), ("flow:*", 1), ("job:*", 1)], sockets.OrderBy(s => s.GetProperty("pattern").GetString(), StringComparer.Ordinal).Select(s => (s.GetProperty("pattern").GetString()!, s.GetProperty("count").GetInt32())));
        Assert.All(sockets, s => Assert.Equal(["count", "key", "kind", "pattern", "source"], s.EnumerateObject().Select(p => p.Name).Order()));
    }

    private static async Task<JsonElement> Command(HttpClient client, string? token, string[] chain, Dictionary<string, object>? args = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qcli/execute")
        {
            Content = JsonContent.Create(new { command = "events", chainCommands = chain, rawCommand = "events " + string.Join(' ', chain), value = "", positionals = Array.Empty<string>(), args = args ?? [] }),
        };
        if (token != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    [Fact]
    public async Task TheCommand_PrintsTheTable_Json_AndNeedsEventsAdmin()
    {
        await using var h = await UsersTestHost.StartAsync();
        var root = await h.RootTokenAsync();
        var reader = await h.UserWithPermissionsAsync(root, "reader", "events:read", "commands:execute");
        h.Service<ICliEventBus>().ForSource("acme")!.Subscribe("order:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Title = "Tracks orders" });
        var table = await Command(h.Client, root, ["subscribers"], new() { ["q"] = "tracks" });
        Assert.Equal(0, table.GetProperty("exitCode").GetInt32());
        var text = table.GetRawText();
        Assert.Contains("Kind", text);
        Assert.Contains("Pattern", text);
        Assert.Contains("Title", text);
        Assert.Contains("Source", text);
        Assert.Contains("Count", text);
        Assert.Contains("Tracks orders", text);
        Assert.Contains("order:*", text);
        var json = await Command(h.Client, root, ["subscribers"], new() { ["q"] = "tracks", ["json"] = true });
        var parsed = json.GetProperty("outputs")[0].GetProperty("value");
        Assert.Equal(1, parsed.GetProperty("total").GetInt32());
        Assert.Equal("Tracks orders", parsed.GetProperty("items")[0].GetProperty("title").GetString());
        var forbidden = await Command(h.Client, reader, ["subscribers"]);
        Assert.False(forbidden.TryGetProperty("exitCode", out var code) && code.GetInt32() == 0, forbidden.GetRawText());
        Assert.Contains("events:admin", forbidden.GetRawText());
    }

    // ------------------------------------------------------------------ the plugins

    [Fact]
    public async Task Flows_AFlowWithAnEventTriggerAndRunsWaitingForAnEvent_AreListedForWhoMayReadFlows()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        var flows = h.Service<FlowsService>();
        var flow = await flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "welcome-new-user", Definition = TriggersEnv.EventDefinition("user:created") });
        await flows.PublishAsync(FlowsService.SystemCaller, flow.Id);
        await flows.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
        var store = h.Service<IFlowsStore>();
        var run = FlowsStoreContract.Run(flow.Id, r => r with { Status = "waiting", WakeAt = FlowsStoreContract.At(9_000_000) });
        await store.InsertRunAsync(run);
        foreach (var n in new[] { "w1", "w2" })
            await store.AddEventWaitAsync(new FlowEventWaitRow(n, run.Id, "s" + n, "t" + n, "order:paid", null, FlowsStoreContract.At(1)));

        var reader = JobsHost.User("reader", "events:admin", "flows:read");
        var (_, withRead) = await GetJobs(h, "?kind=flow", reader);
        var item = Assert.Single(withRead.GetProperty("items").EnumerateArray());
        Assert.Equal(("user:created", flow.Id, "welcome-new-user", $"/flows/{flow.Id}", "flows", $"flow~{flow.Id}"),
            (item.GetProperty("pattern").GetString(), item.GetProperty("id").GetString(), item.GetProperty("title").GetString(), item.GetProperty("link").GetString(), item.GetProperty("source").GetString(), item.GetProperty("key").GetString()));
        var (_, waits) = await GetJobs(h, "?kind=flow-wait", reader);
        var wait = Assert.Single(waits.GetProperty("items").EnumerateArray());
        Assert.Equal(("order:paid", 2, $"flow-wait~{flow.Id}~order%3Apaid"), (wait.GetProperty("pattern").GetString(), wait.GetProperty("count").GetInt32(), wait.GetProperty("key").GetString()));
        // the group's own catch-all handler entries are replaced by the provider
        var (_, all) = await GetJobs(h, "?kind=handler", reader);
        Assert.DoesNotContain(all.GetProperty("items").EnumerateArray(), i => i.TryGetProperty("group", out var g) && g.GetString() is "flows.triggers" or "flows.waits");

        // without flows:read the entries stay, without id, title, link and key, and cannot be found by what is hidden
        var blind = JobsHost.User("blind", "events:admin");
        var (_, hiddenFlows) = await GetJobs(h, "?kind=flow", blind);
        var hidden = Assert.Single(hiddenFlows.GetProperty("items").EnumerateArray());
        Assert.Equal(["kind", "pattern", "source"], hidden.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(0, (await GetJobs(h, "?q=welcome", blind)).Body.GetProperty("total").GetInt32());
        Assert.Equal(0, (await GetJobs(h, "?q=welcome", blind)).Body.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Jobs_AnEnabledJobWithAnEventTrigger_IsListedWithItsTitleAndAnEncodedLink()
    {
        await using var h = await JobsHost.StartAsync();
        var editor = JobsHost.User("editor", JobsHost.Editor);
        var def = JsonNode.Parse("""{"name":"on-fail","title":"Tell on failure","onEvent":"job:failed","permissions":["commands:execute"],"run":{"type":"command","commands":["echo hi"]}}""")!;
        Assert.Equal(201, (await h.Post("", new JsonObject { ["definition"] = def }, editor)).Code);
        var untitled = JsonNode.Parse("""{"name":"plain","onEvent":"order:*","permissions":["commands:execute"],"run":{"type":"command","commands":["echo hi"]}}""")!;
        Assert.Equal(201, (await h.Post("", new JsonObject { ["definition"] = untitled }, editor)).Code);
        var off = JsonNode.Parse("""{"name":"off","enabled":false,"onEvent":"x:y","permissions":["commands:execute"],"run":{"type":"command","commands":["echo hi"]}}""")!;
        Assert.Equal(201, (await h.Post("", new JsonObject { ["definition"] = off }, editor)).Code);

        var admin = JobsHost.User("admin", "events:admin", "jobs:read");
        var (_, body) = await GetJobs(h, "?kind=job", admin);
        var items = body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([("job:failed", "def:on-fail", "Tell on failure", "/jobs/def%3Aon-fail", "jobs", "job~def%3Aon-fail"), ("order:*", "def:plain", "plain", "/jobs/def%3Aplain", "jobs", "job~def%3Aplain")],
            items.Select(i => (i.GetProperty("pattern").GetString()!, i.GetProperty("id").GetString()!, i.GetProperty("title").GetString()!, i.GetProperty("link").GetString()!, i.GetProperty("source").GetString()!, i.GetProperty("key").GetString()!)));
        var (_, blind) = await GetJobs(h, "?kind=job", JobsHost.User("blind", "events:admin"));
        Assert.All(blind.GetProperty("items").EnumerateArray(), i => Assert.Equal(["kind", "pattern", "source"], i.EnumerateObject().Select(p => p.Name).Order()));
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> GetJobs(JobsHost h, string query, string who)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, Route + query);
        request.Headers.Add("X-Test-User", who);
        var response = await h.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }
}
