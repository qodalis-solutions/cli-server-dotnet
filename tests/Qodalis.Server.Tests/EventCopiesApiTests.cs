using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The routes of "every copy is visible" (contract 29.1): <c>/status/live</c>, <c>/ready</c>, <c>/copies</c>, the numbers summed over copies and the problems as health entries.</summary>
public sealed class EventCopiesApiTests
{
    private const string V1 = "/api/v1/qd";

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Get(HttpClient client, string path, string? token = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, V1 + path);
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task Live_AnswersAtOnce_Ready_WhenTheEventsServiceAndEveryPluginStarted_BothWithoutSignInAndWithNothingRevealed()
    {
        var probe = new TaskCompletionSource();
        await using var h = await ConfigTestHost.StartAsync(qd => qd.Services.AddSingleton<IQdReadyProbe>(new Probe(probe.Task)));
        var live = await Get(h.Client, "/status/live");
        Assert.Equal(HttpStatusCode.OK, live.Status);
        Assert.Equal("""{"status":"ok"}""", live.Body.GetRawText());
        var notYet = await Get(h.Client, "/status/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, notYet.Status);
        Assert.Equal(JsonValueKind.Undefined, notYet.Body.ValueKind);
        probe.SetResult();
        var ready = await Get(h.Client, "/status/ready");
        Assert.Equal((HttpStatusCode.OK, """{"status":"ok"}"""), (ready.Status, ready.Body.GetRawText()));
        Assert.DoesNotContain(h.Service<QdServerInstance>().InstanceId, live.Body.GetRawText());
    }

    [Fact]
    public async Task Ready_StaysUnavailable_WhenAPluginFailedToStart()
    {
        await using var h = await ConfigTestHost.StartAsync(qd => qd.Services.AddSingleton<IQdReadyProbe>(new Probe(Task.FromException(new InvalidOperationException("no database")))));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Get(h.Client, "/status/ready")).Status);
    }

    private sealed class Probe(Task ready) : IQdReadyProbe
    {
        public Task Ready { get; } = ready;
    }

    private static async Task<(QdEventBus Bus, QdCopiesService Service)> Peer(CopiesHub hub, string id)
    {
        var catalog = new QdEventCatalog();
        var declarations = new QdEventCatalogBuilder();
        QdCoreEvents.Declare(declarations);
        catalog.Add(QdCoreEvents.Source, declarations.Entries);
        var bus = new QdEventBus(null, null, new QdEventBusOptions { InstanceId = id, Catalog = () => catalog, Transport = new CopiesHubTransport(hub) });
        await bus.StartAsync();
        return (bus, new QdCopiesService(bus, new QdCopiesSource
        {
            Version = "1.0.0", Host = id, Plugins = () => [], Runs = () => (null, null, null), Failing = () => [], Status = () => (null, null), EventsFailing = () => false,
        }));
    }

    [Fact]
    public async Task TheCopiesAreListed_TheNumbersAreSummedOverThem_AndCopyAsksForOne()
    {
        var hub = new CopiesHub { Groups = [new QdEventGroupStats { Group = "b.work", Pattern = "w:*", Source = "test" }] };
        await using var h = await ConfigTestHost.StartAsync(qd => qd.Services.AddSingleton<IQdEventTransport>(new CopiesHubTransport(hub)));
        var (busB, b) = await Peer(hub, "copy-b");
        try
        {
            busB.Subscribe("w:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "b.work", Title = "Does work" });
            for (var i = 0; i < 3; i++) await busB.PublishAsync("w:job");
            await busB.IdleAsync();
            await b.TickAsync();
            var self = h.Service<QdEventBus>();
            await self.PublishAsync("w:local");
            await h.Service<QdCopiesService>().TickAsync();

            var copies = await Get(h.Client, "/status/copies");
            Assert.Equal(HttpStatusCode.OK, copies.Status);
            Assert.Equal(self.InstanceId, copies.Body.GetProperty("instanceId").GetString());
            Assert.Equal("shared", copies.Body.GetProperty("transport").GetString());
            Assert.Equal((15, 120), (copies.Body.GetProperty("heartbeatSeconds").GetInt32(), copies.Body.GetProperty("keptSeconds").GetInt32()));
            Assert.Equal(new[] { self.InstanceId, "copy-b" }.Order(), copies.Body.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("instanceId").GetString()!).Order());
            Assert.Empty(copies.Body.GetProperty("problems").EnumerateArray());

            var sum = (await Get(h.Client, "/events/stats?types=100&subscribers=100")).Body;
            Assert.Equal(2, sum.GetProperty("copies").GetInt32());
            Assert.True(sum.GetProperty("totals").GetProperty("published").GetInt64() >= 4);
            Assert.Equal(3, sum.GetProperty("subscribers").EnumerateArray().Single(s => s.TryGetProperty("group", out var g) && g.GetString() == "b.work").GetProperty("delivered").GetInt64());
            Assert.Equal(3, sum.GetProperty("types").EnumerateArray().Single(t => t.GetProperty("type").GetString() == "w:job").GetProperty("published").GetInt64());

            var one = (await Get(h.Client, "/events/stats?copy=copy-b&types=100&subscribers=100")).Body;
            Assert.Equal(("copy-b", 1, 3), (one.GetProperty("instanceId").GetString(), one.GetProperty("copies").GetInt32(), (int)one.GetProperty("totals").GetProperty("published").GetInt64()));
            var types = one.GetProperty("types").EnumerateArray().Select(t => t.GetProperty("type").GetString()).ToList();
            Assert.Contains("w:job", types);
            Assert.DoesNotContain("w:local", types);

            var own = (await Get(h.Client, $"/events/stats?copy={self.InstanceId}&types=100")).Body;
            Assert.Equal(self.InstanceId, own.GetProperty("instanceId").GetString());
            Assert.DoesNotContain(own.GetProperty("types").EnumerateArray(), t => t.GetProperty("type").GetString() == "w:job");
            var unknown = await Get(h.Client, "/events/stats?copy=nobody");
            Assert.Equal((HttpStatusCode.NotFound, "unknown_copy"), (unknown.Status, unknown.Body.GetProperty("code").GetString()));
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), ((await Get(h.Client, "/events/stats?copy=")).Status, (await Get(h.Client, "/events/stats?copy=")).Body.GetProperty("code").GetString()));

            var groups = (await Get(h.Client, "/events/groups?size=100")).Body.GetProperty("items").EnumerateArray();
            Assert.Equal(1, groups.Single(g => g.GetProperty("group").GetString() == "b.work").GetProperty("consumers").GetInt32());
        }
        finally
        {
            await busB.StopAsync();
        }
    }

    [Fact]
    public async Task TheCopiesList_NeedsAdminAccess_LiveAndReady_NeedNothing()
    {
        await using var h = await UsersTestHost.StartAsync();
        var root = await h.RootTokenAsync();
        var viewer = await h.UserWithPermissionsAsync(root, "viewer", "events:read");
        var ops = await h.UserWithPermissionsAsync(root, "ops", "admin:access");
        Assert.Equal(HttpStatusCode.OK, (await Get(h.Client, "/status/live")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Get(h.Client, "/status/ready")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(h.Client, "/status/copies")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(h.Client, "/status/copies", viewer)).Status);
        var ok = await Get(h.Client, "/status/copies", ops);
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        Assert.Equal(1, ok.Body.GetProperty("items").GetArrayLength());
        // A caller that is signed in sees the same probes
        Assert.Equal(HttpStatusCode.OK, (await Get(h.Client, "/status/live", viewer)).Status);
    }

    [Fact]
    public async Task TheCpuUnit_IsPercentOfOneCore_AndTheCoresAreShown_InTheCopiesListAndTheStatus()
    {
        await using var h = await ConfigTestHost.StartAsync(admin: true);
        await h.SignInAdminAsync();
        var copies = await Get(h.Client, "/status/copies");
        Assert.Equal(HttpStatusCode.OK, copies.Status);
        var self = copies.Body.GetProperty("items")[0].GetProperty("status");
        Assert.Equal(Environment.ProcessorCount, self.GetProperty("cores").GetInt32());
        Assert.True(self.TryGetProperty("cpu", out _) && self.TryGetProperty("memory", out _));
        var status = await Get(h.Client, "/status");
        Assert.Equal(Environment.ProcessorCount, status.Body.GetProperty("cpuCores").GetInt32());
        Assert.True(status.Body.TryGetProperty("cpuUsagePercent", out _));
    }

    [Fact]
    public void TheRoutePolicy_KnowsTheNewRoutes()
    {
        Assert.True(QdRoutePolicy.Resolve("GET", "/api/v1/qd/status/live").IsPublic);
        Assert.True(QdRoutePolicy.Resolve("GET", "/api/v1/qd/status/ready").IsPublic);
        var copies = QdRoutePolicy.Resolve("GET", "/api/v1/qd/status/copies");
        Assert.False(copies.IsPublic);
        Assert.Equal(QdRoutePolicy.AdminAccess, copies.Permission);
    }

    [Fact]
    public async Task TheProblems_AreHealthEntriesAndItemsThatNeedAttention_WithTheir60Seconds()
    {
        var hub = new CopiesHub { Groups = [new QdEventGroupStats { Group = "mail.send", Pattern = "m:*", Source = "test", Pending = 2 }] };
        var time = new FakeTimeProvider();
        await using var h = await ConfigTestHost.StartAsync(qd =>
        {
            qd.Services.AddSingleton<TimeProvider>(time);
            qd.Services.AddSingleton<IQdEventTransport>(new CopiesHubTransport(hub, time));
        });
        var copies = h.Service<QdCopiesService>();
        var health = h.Service<IQdServiceHealth>();
        time.Advance(TimeSpan.FromSeconds(30));
        await copies.TickAsync();
        Assert.DoesNotContain(health.GetAll(), s => s.Id.StartsWith("copies:", StringComparison.Ordinal));
        time.Advance(TimeSpan.FromSeconds(40));
        await copies.TickAsync();
        time.Advance(TimeSpan.FromSeconds(70));
        await copies.TickAsync();
        Assert.Equal(QdServiceStates.Failing, health.GetAll().Single(s => s.Id == "copies:no_consumer:mail.send").State);
        var attention = await h.Service<Qodalis.Server.Health.QdAttentionService>().GetAsync();
        var item = attention.Items.Single(i => i.Id == "copies:no_consumer:mail.send");
        Assert.Equal((QdAttentionLevels.Error, "/events"), (item.Level, item.Path));
        var problem = (await Get(h.Client, "/status/copies")).Body.GetProperty("problems")[0];
        Assert.Equal(("no_consumer", "no_consumer:mail.send"), (problem.GetProperty("kind").GetString(), problem.GetProperty("key").GetString()));
    }
}
