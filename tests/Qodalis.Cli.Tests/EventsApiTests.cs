using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The events API of contract section 9: publish, custom types, transport, history, connections and dead letters.</summary>
public sealed class EventsApiTests
{
    private const string Events = "/api/v1/qcli/events";

    private static Task<ConfigTestHost> Host() => ConfigTestHost.StartAsync(cli => cli.AddEventsOnce("shop", e => e
        .Add("shop:order", "An order", "Shop", audience: CliEventAudienceSpec.WithPermission("orders:read"), schema: new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "string" } }, ["required"] = new JsonArray("id") }, publishable: true)
        .Add("shop:internal", "Reserved", "Shop", audience: CliEventAudienceSpec.Authenticated)));

    private static async Task<(int Status, JsonElement Body)> Call(ConfigTestHost h, HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, Events + path) { Content = body == null ? null : JsonContent.Create(body) };
        var response = await h.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task Publish_ARealTypeIsCheckedAgainstItsSchema_AReservedOneIsRefused_AnUndeclaredOneIsInternal()
    {
        await using var h = await Host();
        var (ok, body) = await Call(h, HttpMethod.Post, "/publish", new { type = "shop:order", data = new { id = "o1" } });
        Assert.Equal(201, ok);
        Assert.False(string.IsNullOrEmpty(body.GetProperty("id").GetString()));
        Assert.Equal("invalid_data", (await Call(h, HttpMethod.Post, "/publish", new { type = "shop:order", data = new { } })).Body.GetProperty("code").GetString());
        var (reserved, reservedBody) = await Call(h, HttpMethod.Post, "/publish", new { type = "shop:internal" });
        Assert.Equal((403, "reserved_event_type"), (reserved, reservedBody.GetProperty("code").GetString()));
        Assert.Equal(201, (await Call(h, HttpMethod.Post, "/publish", new { type = "free:thing" })).Status);
        var (nonsense, nonsenseBody) = await Call(h, HttpMethod.Post, "/publish", new { type = "nonsense" });
        Assert.Equal((400, "invalid_request"), (nonsense, nonsenseBody.GetProperty("code").GetString()));
        // data is an object when it is given
        foreach (var data in new object[] { new[] { 1 }, "text", 5 })
        {
            var (status, wrong) = await Call(h, HttpMethod.Post, "/publish", new { type = "free:thing", data });
            Assert.Equal((400, "invalid_request"), (status, wrong.GetProperty("code").GetString()));
        }
        var history = h.Service<CliEventBus>().History();
        Assert.Equal("manual", history.First(e => e.Type == "shop:order").Source);
    }

    [Fact]
    public async Task CustomTypes_AreCreatedChangedAndDeleted_AreInTheCatalogAsCustom_AndPublishable()
    {
        await using var h = await Host();
        var (created, entry) = await Call(h, HttpMethod.Post, "/types", new { type = "app:order.paid", description = "Paid", audience = "authenticated" });
        Assert.Equal(201, created);
        Assert.Equal(("custom", "Custom", true), (entry.GetProperty("source").GetString(), entry.GetProperty("group").GetString(), entry.GetProperty("custom").GetBoolean()));
        Assert.Equal(409, (await Call(h, HttpMethod.Post, "/types", new { type = "app:order.paid", description = "x", audience = "internal" })).Status);
        var (bad, badBody) = await Call(h, HttpMethod.Post, "/types", new { type = "wrong", description = "", audience = 3 });
        Assert.Equal((400, "invalid_type"), (bad, badBody.GetProperty("error").GetString()));
        Assert.Equal(1, (await Call(h, HttpMethod.Get, "/types")).Body.GetProperty("total").GetInt32());
        Assert.Equal(201, (await Call(h, HttpMethod.Post, "/publish", new { type = "app:order.paid" })).Status);

        Assert.Equal(200, (await Call(h, HttpMethod.Put, "/types/app:order.paid", new { description = "Paid now", audience = "orders:read" })).Status);
        Assert.Equal("Paid now", h.Service<CliEventCatalog>().Find("app:order.paid")!.Description);
        Assert.Equal(404, (await Call(h, HttpMethod.Put, "/types/shop:order", new { description = "x", audience = "internal" })).Status);
        Assert.Equal(204, (await Call(h, HttpMethod.Delete, "/types/app:order.paid")).Status);
        Assert.Null(h.Service<CliEventCatalog>().Find("app:order.paid"));
    }

    [Fact]
    public async Task TheHistory_ShowsTheEventsNewestFirst_FilteredByTypeAndQ()
    {
        await using var h = await Host();
        await Call(h, HttpMethod.Post, "/publish", new { type = "shop:order", data = new { id = "a" } });
        await Call(h, HttpMethod.Post, "/publish", new { type = "free:thing" });
        var all = (await Call(h, HttpMethod.Get, "/history?type=shop:*")).Body;
        Assert.Equal(1, all.GetProperty("total").GetInt32());
        Assert.Equal("shop:order", all.GetProperty("items")[0].GetProperty("type").GetString());
        Assert.Equal("manual", all.GetProperty("items")[0].GetProperty("source").GetString());
        Assert.Equal(1, (await Call(h, HttpMethod.Get, "/history?q=FREE")).Body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Transport_TellsItsNameTheInstanceAndTheGroups()
    {
        await using var h = await Host();
        h.Service<ICliEventBus>().Subscribe("*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "test.group" });
        await Task.Delay(30);
        var body = (await Call(h, HttpMethod.Get, "/transport")).Body;
        Assert.Equal(("memory", false), (body.GetProperty("name").GetString(), body.GetProperty("durable").GetBoolean()));
        Assert.Equal(h.Service<CliEventBus>().InstanceId, body.GetProperty("instanceId").GetString());
        Assert.Contains(body.GetProperty("groups").EnumerateArray(), g => g.GetProperty("group").GetString() == "test.group");
    }

    [Fact]
    public async Task DeadLetters_NeedAKnownGroup_CanBeListedReplayedAndDiscarded()
    {
        await using var h = await Host();
        Assert.Equal("group_required", (await Call(h, HttpMethod.Get, "/dead-letters")).Body.GetProperty("error").GetString());
        Assert.Equal((404, "unknown_group"), ((await Call(h, HttpMethod.Get, "/dead-letters?group=no.such")).Status, (await Call(h, HttpMethod.Get, "/dead-letters?group=no.such")).Body.GetProperty("error").GetString()));
        var bus = h.Service<CliEventBus>();
        var fail = true;
        bus.Subscribe("fail:*", (_, _) => fail ? throw new InvalidOperationException("nope") : Task.CompletedTask, new CliEventSubscribeOptions { Group = "test.failing", MaxAttempts = 1 });
        await Call(h, HttpMethod.Post, "/publish", new { type = "fail:once" });
        var list = (await Call(h, HttpMethod.Get, "/dead-letters?group=test.failing")).Body;
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.Equal("nope", list.GetProperty("items")[0].GetProperty("error").GetString());
        fail = false;
        Assert.Equal(1, (await Call(h, HttpMethod.Post, "/dead-letters/replay", new { group = "test.failing" })).Body.GetProperty("replayed").GetInt32());
        await bus.IdleAsync();
        Assert.Equal(0, (await Call(h, HttpMethod.Get, "/dead-letters?group=test.failing")).Body.GetProperty("total").GetInt32());
        Assert.Equal(0, (await Call(h, HttpMethod.Post, "/dead-letters/discard", new { group = "test.failing" })).Body.GetProperty("discarded").GetInt32());
    }

    [Fact]
    public void TheRoutesNeedTheirPermissions()
    {
        string? Need(string method, string path) => CliRoutePolicy.Resolve(method, path).Permission;
        Assert.Equal("events:read", Need("GET", $"{Events}/catalog"));
        Assert.Equal("events:read", Need("GET", $"{Events}/history"));
        Assert.Equal("events:read", Need("GET", $"{Events}/transport"));
        Assert.Equal("events:read", Need("GET", $"{Events}/types"));
        Assert.Equal("events:publish", Need("POST", $"{Events}/publish"));
        Assert.Equal("events:admin", Need("POST", $"{Events}/types"));
        Assert.Equal("events:admin", Need("DELETE", $"{Events}/types/app:x"));
        Assert.Equal("events:admin", Need("GET", $"{Events}/connections"));
        Assert.Equal("events:admin", Need("GET", $"{Events}/dead-letters"));
        // the action is checked by the handler (events:operate), the gate asks what a reader has
        Assert.Equal("events:read", Need("POST", $"{Events}/dead-letters/replay"));
        Assert.Equal("events:admin", Need("GET", "/api/v1/qcli/ws/clients"));
    }

    [Fact]
    public async Task TheCapabilities_ListTheEventSocketVersions_AndTheStatusTheInstanceId()
    {
        await using var h = await ConfigTestHost.StartAsync(admin: true);
        await h.SignInAdminAsync();
        var capabilities = JsonDocument.Parse(await h.Client.GetStringAsync("/api/v1/qcli/capabilities")).RootElement;
        Assert.Equal([1, 2], capabilities.GetProperty("sockets").GetProperty("events").EnumerateArray().Select(v => v.GetInt32()));
        var status = JsonDocument.Parse(await h.Client.GetStringAsync("/api/v1/qcli/status")).RootElement;
        Assert.Equal(h.Service<CliEventBus>().InstanceId, status.GetProperty("instanceId").GetString());
    }

    [Fact]
    public async Task AnUnknownPathUnderTheSocketPrefixes_Is404AtOnce()
    {
        await using var h = await Host();
        foreach (var path in new[] { "/ws/v9/qcli/events", "/ws/v1/qcli/nope", "/ws/qcli/whatever", "/ws/v2/qcli/logs" })
            Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task AnEventsUpgradeFromAnotherSite_IsRefusedWith403_EvenWithoutSignIn()
    {
        await using var h = await Host();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => WsSession.OpenAsync(h.Host, "/ws/v1/qcli/events", "https://evil.example"));
        Assert.Contains("403", refused.Message);
        await using var ok = await WsSession.OpenAsync(h.Host, "/ws/v2/qcli/events", "http://localhost");
        var hello = await ok.UntilAsync(m => m.TryGetProperty("op", out var op) && op.GetString() == "hello");
        Assert.Equal(2, hello.GetProperty("v").GetInt32());
    }

    [Fact]
    public async Task Connections_SubscriptionsIsACount_OfTheV2SubscriptionsAndOneForV1()
    {
        await using var h = await Host();
        await using var v2 = await WsSession.OpenAsync(h.Host, "/ws/v2/qcli/events", "http://localhost");
        await v2.UntilAsync(m => m.TryGetProperty("op", out var op) && op.GetString() == "hello");
        await v2.SendAsync(new { op = "subscribe", id = "a", patterns = new[] { "job:*" } });
        await v2.SendAsync(new { op = "subscribe", id = "b", patterns = new[] { "flow:*" } });
        await v2.UntilAsync(m => m.TryGetProperty("op", out var op) && op.GetString() == "subscribed" && m.GetProperty("id").GetString() == "b");
        await using var v1 = await WsSession.OpenAsync(h.Host, "/ws/v1/qcli/events", "http://localhost");
        await v1.UntilAsync(m => m.TryGetProperty("type", out var t) && t.GetString() == "connected");

        var (status, body) = await Call(h, HttpMethod.Get, "/connections");
        Assert.Equal(200, status);
        var byProtocol = body.GetProperty("items").EnumerateArray().ToDictionary(c => c.GetProperty("protocol").GetInt32(), c => c.GetProperty("subscriptions"));
        // The Console shows the number: a list of ids would read as NaN there
        Assert.Equal(JsonValueKind.Number, byProtocol[2].ValueKind);
        Assert.Equal(2, byProtocol[2].GetInt32());
        Assert.Equal(1, byProtocol[1].GetInt32());
    }

    [Fact]
    public async Task Publish_AnEventOverTheLimitsIs400InvalidEvent_AndItTakesTheServersTime()
    {
        await using var h = await Host();
        var (status, body) = await Call(h, HttpMethod.Post, "/publish", new { type = "free:" + new string('x', 300) });
        Assert.Equal((400, "invalid_event"), (status, body.GetProperty("code").GetString()));
        Assert.Equal(400, (await Call(h, HttpMethod.Post, "/publish", new { type = "free:big", data = new { blob = new string('y', 300_000) } })).Status);
        Assert.Equal(201, (await Call(h, HttpMethod.Post, "/publish", new { type = "free:timed", data = new { timestamp = "2001-02-03T04:05:06Z" } })).Status);
        var timed = h.Service<CliEventBus>().History().Single(e => e.Type == "free:timed");
        Assert.True(timed.Timestamp > DateTime.UtcNow.AddMinutes(-1));
        Assert.DoesNotContain("timestamp", timed.Data.Keys);
    }

    [Fact]
    public async Task CustomTypes_AChangeMadeThroughAnotherCopyOnTheSameStore_TakesEffectHereOnReload_AndAnnouncesItself()
    {
        await using var h = await Host();
        var types = h.Service<CliEventCustomTypes>();
        var catalog = h.Service<CliEventCatalog>();
        var bus = h.Service<CliEventBus>();
        var announced = 0;
        bus.Subscribe(CliEventCustomTypes.TypesChangedEvent, (_, _) => { announced++; return Task.CompletedTask; });
        await types.CreateAsync(JsonNode.Parse("""{"type":"app:one","description":"One","audience":"authenticated"}"""), "t");
        Assert.Equal(1, announced);
        // another copy shares the store: here a second catalog over the same config store
        var other = new CliEventCatalog();
        var otherTypes = new CliEventCustomTypes(other, () => h.Service<Qodalis.Cli.Abstractions.Config.ICliConfigStore>());
        await otherTypes.LoadAsync();
        Assert.Equal(CliEventAudienceKind.Authenticated, other.Find("app:one")!.Audience.Kind);
        await types.UpdateAsync("app:one", JsonNode.Parse("""{"description":"One","audience":"orders:read"}"""), "t");
        await otherTypes.LoadAsync();
        Assert.Equal("orders:read", other.Find("app:one")!.Audience.Permission);
        await types.RemoveAsync("app:one", "t");
        await otherTypes.LoadAsync();
        Assert.Null(other.Find("app:one"));
        Assert.Equal(3, announced);
        Assert.Null(catalog.Find("app:one"));
        Assert.True(catalog.Find(CliEventCustomTypes.TypesChangedEvent)!.Audience.Kind == CliEventAudienceKind.Internal);
        Assert.False(catalog.Find(CliEventCustomTypes.TypesChangedEvent)!.History);
    }

    [Fact]
    public async Task TheTypesRoute_HidesSchemaAndSampleOfATypeTheCallerIsNotIn_AsTheCatalogDoes()
    {
        await using var h = await Host();
        await h.Service<CliEventCustomTypes>().CreateAsync(JsonNode.Parse("""{"type":"app:secret","description":"S","audience":"orders:read","schema":{"type":"object","properties":{"id":{"type":"string"}}}}"""), "t");
        var api = h.Service<CliEventsApi>();
        var reader = new CliPrincipal("u1", "reader", ["events:read"]);
        var seen = api.CustomTypes(reader).Single();
        Assert.Null(seen.Schema);
        Assert.Null(seen.Sample);
        Assert.NotNull(api.CustomTypes(new CliPrincipal("u2", "orders", ["events:read", "orders:read"])).Single().Schema);
        Assert.NotNull(api.CustomTypes(new CliPrincipal("u3", "admin", ["events:admin"])).Single().Schema);
    }
}
