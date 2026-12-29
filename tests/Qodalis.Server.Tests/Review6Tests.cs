using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>A memory transport whose replay and discard fail while <see cref="Fail"/> is set.</summary>
public sealed class R6FailingTransport(IQdEventTransport inner) : IQdEventTransport
{
    public bool Fail { get; set; }
    public string Name => inner.Name;
    public bool Durable => inner.Durable;
    public Task StartAsync(IQdEventTransportHost host, CancellationToken ct = default) => inner.StartAsync(host, ct);
    public Task StopAsync(CancellationToken ct = default) => inner.StopAsync(ct);
    public Task PublishAsync(IReadOnlyList<QdEvent> events, CancellationToken ct = default) => inner.PublishAsync(events, ct);
    public Task AddGroupAsync(QdEventGroup group, CancellationToken ct = default) => inner.AddGroupAsync(group, ct);
    public Task RemoveGroupAsync(string name, CancellationToken ct = default) => inner.RemoveGroupAsync(name, ct);
    public Task<QdEventTransportStats> StatsAsync(CancellationToken ct = default) => inner.StatsAsync(ct);
    public Task<(IReadOnlyList<QdEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default) => inner.DeadLettersAsync(group, page, size, ct);
    public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => Fail ? throw new IOException("broker away") : inner.ReplayAsync(group, ids, ct);
    public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => Fail ? throw new IOException("broker away") : inner.DiscardAsync(group, ids, ct);
}

/// <summary>The fourth round of reviews (contract section 34).</summary>
public class Review6Tests
{
    private const string E = "/api/v1/qd/events";

    private static HttpRequestMessage As(HttpMethod method, string url, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body == null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static HttpRequestMessage AsJson(HttpMethod method, string url, string token, string json)
    {
        var request = new HttpRequestMessage(method, url) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static async Task<(HttpStatusCode Status, string? Code)> Send(UsersTestHost h, HttpRequestMessage request)
    {
        var response = await h.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        string? code = null;
        try { if (JsonDocument.Parse(text).RootElement.TryGetProperty("code", out var c)) code = c.GetString(); } catch (JsonException) { }
        return (response.StatusCode, code);
    }

    /// <summary>Section 34: the permission before the body, <c>ids</c> absent is the whole group, present a non-empty list of strings, <c>before</c> a readable time; a refused body is audited.</summary>
    [Theory]
    [InlineData("{}", 200, null)]
    [InlineData("{\"ids\":[\"a\"]}", 200, null)]
    [InlineData("{\"ids\":[]}", 400, "invalid_request")]
    [InlineData("{\"ids\":null}", 400, "invalid_request")]
    [InlineData("{\"ids\":\"a\"}", 400, "invalid_request")]
    [InlineData("{\"ids\":[1]}", 400, "invalid_request")]
    [InlineData("{\"before\":\"2026-12-26T10:00:00Z\"}", 200, null)]
    [InlineData("{\"before\":\"not a time\"}", 400, "invalid_request")]
    [InlineData("{\"before\":\"\"}", 400, "invalid_request")]
    [InlineData("{\"before\":5}", 400, "invalid_request")]
    public async Task R6_OldDeadLetterBodies_AreCheckedAfterThePermission_AndARefusedBodyIsAudited(string body, int status, string? code)
    {
        var audit = new R5Audit();
        await using var h = await UsersTestHost.StartAsync(configureServices: s => s.AddSingleton<Qodalis.Server.Abstractions.Audit.IAuditStore>(audit));
        var bus = h.Service<QdEventBus>();
        bus.Subscribe("t:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "test.queue" });
        var root = await h.RootTokenAsync();
        var operate = await h.UserWithPermissionsAsync(root, "evop", "events:read", "events:admin", "events:operate");
        string[] Entries() { lock (audit.Entries) return [.. audit.Entries.Select(e => $"{e.Event}|{e.Username}|{e.Target}")]; }
        var json = body.Insert(1, "\"group\":\"test.queue\"" + (body.Length > 2 ? "," : ""));
        foreach (var action in new[] { "replay", "discard" })
        {
            var got = await Send(h, AsJson(HttpMethod.Post, $"{E}/dead-letters/{action}", operate, json));
            Assert.Equal((status, code), ((int)got.Status, got.Code));
            if (status == 400) Assert.Contains($"events.{action}|evop|test.queue refused invalid_request", Entries());
            // the same `before` on the group actions
            if (!body.Contains("ids"))
            {
                var all = await Send(h, AsJson(HttpMethod.Post, $"{E}/groups/test.queue/dead-letters/{action}-all", operate, body));
                Assert.Equal((status, code), ((int)all.Status, all.Code));
            }
        }
    }

    [Fact]
    public async Task R6_ThePermissionIsCheckedBeforeTheBody()
    {
        var audit = new R5Audit();
        await using var h = await UsersTestHost.StartAsync(configureServices: s => s.AddSingleton<Qodalis.Server.Abstractions.Audit.IAuditStore>(audit));
        h.Service<QdEventBus>().Subscribe("t:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "test.queue" });
        var root = await h.RootTokenAsync();
        var reader = await h.UserWithPermissionsAsync(root, "evread", "events:read", "events:admin");
        var got = await Send(h, AsJson(HttpMethod.Post, $"{E}/dead-letters/discard", reader, "{\"group\":\"test.queue\",\"ids\":[]}"));
        Assert.Equal(HttpStatusCode.Forbidden, got.Status);
        lock (audit.Entries) Assert.Contains(audit.Entries, e => e.Event == "events.discard" && e.Target == "test.queue refused forbidden");
    }

    [Fact]
    public async Task R6_ATransportThatFails_IsAuditedAndAnsweredAs500ActionFailed_OnTheOldRoutes()
    {
        var audit = new R5Audit();
        await using var h = await UsersTestHost.StartAsync(configureServices: s => s.AddSingleton<Qodalis.Server.Abstractions.Audit.IAuditStore>(audit));
        var bus = h.Service<QdEventBus>();
        var transport = new R6FailingTransport(new MemoryEventTransport());
        bus.UseTransport(transport);
        bus.Subscribe("t:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "test.queue" });
        await bus.StartAsync();
        var root = await h.RootTokenAsync();
        var operate = await h.UserWithPermissionsAsync(root, "evop", "events:read", "events:admin", "events:operate");
        transport.Fail = true;
        foreach (var (action, body) in new[] { ("replay", "{\"group\":\"test.queue\"}"), ("discard", "{\"group\":\"test.queue\",\"ids\":[\"a\"]}") })
        {
            var got = await Send(h, AsJson(HttpMethod.Post, $"{E}/dead-letters/{action}", operate, body));
            Assert.Equal((HttpStatusCode.InternalServerError, "action_failed"), (got.Status, got.Code));
            lock (audit.Entries) Assert.Contains(audit.Entries, e => e.Event == $"events.{action}" && e.Target.StartsWith("test.queue failed broker away"));
        }
    }

    /// <summary>Section 34: the route policy lets <c>events:read</c> reach the actions, the handler asks <c>events:operate</c>; nothing else under /events gets wider.</summary>
    [Fact]
    public void R6_TheRoutePolicy_LetsEventsReadReachTheActions_AndNothingElse()
    {
        string? Need(string method, string path) => Qodalis.Server.Security.QdRoutePolicy.Resolve(method, path).Permission;
        foreach (var path in new[] { "groups/a.b/pause", "groups/a.b/resume", "groups/a.b/purge", "groups/a.b/dead-letters/replay-all", "groups/a.b/dead-letters/discard-all", "dead-letters/replay", "dead-letters/discard" })
            Assert.Equal("events:read", Need("POST", $"{E}/{path}"));
        // reading stays admin
        foreach (var path in new[] { "groups", "dead-letters", "connections", "subscribers", "stats", "scheduled" })
            Assert.Equal("events:admin", Need("GET", $"{E}/{path}"));
        Assert.Equal("events:admin", Need("POST", $"{E}/types"));
        Assert.Equal("events:admin", Need("DELETE", $"{E}/types/app:x"));
        Assert.Equal("events:publish", Need("POST", $"{E}/publish"));
        Assert.Equal("events:admin", Need("POST", $"{E}/dead-letters/other"));
        Assert.Equal("events:admin", Need("POST", $"{E}/groups"));
    }

    [Fact]
    public async Task R6_AHolderOfEventsOperateWithoutEventsAdmin_UsesTheActions_AndARefusalIsAudited()
    {
        var audit = new R5Audit();
        await using var h = await UsersTestHost.StartAsync(configureServices: s => s.AddSingleton<Qodalis.Server.Abstractions.Audit.IAuditStore>(audit));
        h.Service<QdEventBus>().Subscribe("t:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "test.queue" });
        var root = await h.RootTokenAsync();
        var operate = await h.UserWithPermissionsAsync(root, "evop", "events:read", "events:operate");
        var reader = await h.UserWithPermissionsAsync(root, "evread", "events:read");
        string[] Entries() { lock (audit.Entries) return [.. audit.Entries.Select(e => $"{e.Event}|{e.Username}|{e.Target}")]; }
        Assert.Equal(HttpStatusCode.OK, (await h.Client.SendAsync(As(HttpMethod.Post, $"{E}/groups/test.queue/pause", operate))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.Client.SendAsync(As(HttpMethod.Post, $"{E}/groups/test.queue/resume", operate))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.Client.SendAsync(As(HttpMethod.Post, $"{E}/dead-letters/replay", operate, new { group = "test.queue" }))).StatusCode);
        // the list is still admin
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.SendAsync(As(HttpMethod.Get, $"{E}/groups", operate))).StatusCode);
        // a reader reaches the handler, which refuses and audits
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.SendAsync(As(HttpMethod.Post, $"{E}/groups/test.queue/pause", reader))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.SendAsync(As(HttpMethod.Post, $"{E}/dead-letters/discard", reader, new { group = "test.queue" }))).StatusCode);
        Assert.Contains("events.group.pause|evread|test.queue refused forbidden", Entries());
        Assert.Contains("events.discard|evread|test.queue refused forbidden", Entries());
    }

    /// <summary>Section 34: on RabbitMQ a name starting with <c>paused</c> or <c>instance</c>, ending with <c>dead</c> or holding <c>retry</c> before another segment is a queue of another group or of a copy.</summary>
    [Theory]
    [InlineData("paused.flows", false)]
    [InlineData("instance.abc", false)]
    [InlineData("a.b.dead", false)]
    [InlineData("a.b.retry.x", false)]
    [InlineData("a.retry", true)]
    [InlineData("a.dead.b", true)]
    [InlineData("a.paused", true)]
    [InlineData("flows.triggers", true)]
    [InlineData("flows", false)]
    public void R6_ReservedGroupNames(string name, bool valid) => Assert.Equal(valid, QdEventGroups.IsValidName(name));

    /// <summary>Every group the server declares itself is still a valid name.</summary>
    [Theory]
    [InlineData("flows.triggers")]
    [InlineData("flows.waits")]
    [InlineData("jobs.events")]
    [InlineData("jobs.run-requests")]
    [InlineData("identity.links")]
    [InlineData("demo.always-fails")]
    public void R6_TheOfficialGroups_AreValidNames(string name) => Assert.True(QdEventGroups.IsValidName(name));

    /// <summary>The bodies of the older routes from the shared vectors (<c>oldDeadLetterBodies</c>), also sent to the group actions when they have no <c>ids</c>.</summary>
    [Fact]
    public async Task R6_OldDeadLetterBodies_SharedVectors()
    {
        using var stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-review5-vectors.json")!;
        var cases = System.Text.Json.Nodes.JsonNode.Parse(stream)!["oldDeadLetterBodies"]!["cases"]!.AsArray();
        Assert.NotEmpty(cases);
        await using var h = await UsersTestHost.StartAsync();
        h.Service<QdEventBus>().Subscribe("t:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "w.work" });
        var root = await h.RootTokenAsync();
        var operate = await h.UserWithPermissionsAsync(root, "evop", "events:read", "events:operate");
        foreach (var c in cases)
        {
            var body = (System.Text.Json.Nodes.JsonObject)c!["body"]!.DeepClone();
            var status = c["status"]!.GetValue<int>();
            var code = c["code"]?.GetValue<string>();
            var withGroup = (System.Text.Json.Nodes.JsonObject)body.DeepClone();
            withGroup["group"] = "w.work";
            foreach (var action in new[] { "replay", "discard" })
            {
                var got = await Send(h, AsJson(HttpMethod.Post, $"{E}/dead-letters/{action}", operate, withGroup.ToJsonString()));
                Assert.True((status, code) == ((int)got.Status, got.Code), $"{action} {body.ToJsonString()}: {got.Status} {got.Code}");
                if (!body.ContainsKey("ids"))
                {
                    var all = await Send(h, AsJson(HttpMethod.Post, $"{E}/groups/w.work/dead-letters/{action}-all", operate, body.ToJsonString()));
                    Assert.True((status, code) == ((int)all.Status, all.Code), $"{action}-all {body.ToJsonString()}: {all.Status} {all.Code}");
                }
            }
        }
    }
}
