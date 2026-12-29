using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.EfCore;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Tests.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Qodalis.Server.Tests;

/// <summary>
/// Polls become events (contract 35.7): a custom action (flows) or a stored provider (messaging) changed on one copy is seen by the others at once, by
/// <c>flows:actions-changed</c> and <c>messaging:providers-changed</c>; the 30 and 60 second polls stay as the safety net (here switched off, or not reached,
/// so only the event can do it).
/// </summary>
public sealed class RegistryEventsCopiesTests : IAsyncLifetime
{
    private readonly List<IAsyncDisposable> _hosts = [];
    private readonly List<string> _files = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var h in _hosts) await h.DisposeAsync();
        SqliteConnection.ClearAllPools();
        foreach (var f in _files)
        {
            try { File.Delete(f); } catch (IOException) { }
        }
    }

    private string Db()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qd-registry-events-{Guid.NewGuid():N}.db");
        _files.Add(file);
        return file;
    }

    private async Task<ActionsRig> ActionsCopyAsync(CopiesHub hub, string db, string id)
    {
        // SetActionRefresh(0) (the rig's): no poll, so only the event can make the other copy read the actions
        var rig = await ActionsRig.StartAsync(qdConfigure: qd =>
        {
            qd.ServerOptions.InstanceId = id;
            qd.Services.AddQdEventTransport(new CopiesHubTransport(hub));
            qd.AddFlowsEfCore(o => o.UseSqlite($"Data Source={db};Pooling=False"));
        });
        _hosts.Add(rig);
        return rig;
    }

    [Fact]
    public async Task AnActionCreatedChangedAndDeletedOnA_ReachesB_AtOnce_WithTheRefreshTimerOff_TheSubscriptionIsASystemOneWithItsTitle()
    {
        var hub = new CopiesHub();
        var db = Db();
        var a = await ActionsCopyAsync(hub, db, "copy-a");
        var b = await ActionsCopyAsync(hub, db, "copy-b");
        Assert.False(b.Registry.Has("custom.greet"));
        await a.MakeAsync(ActionsRig.Greet());
        Assert.True(await CopyServer.UntilAsync(() => b.Registry.Has("custom.greet")));
        var updated = ActionsRig.Greet();
        updated["title"] = "Greeter";
        await a.Actions.UpdateAsync(FlowsService.SystemCaller, "greet", new FlowActionRequest { Definition = updated, ExpectedRevision = 1 });
        Assert.True(await CopyServer.UntilAsync(() => b.Registry.Get("custom.greet")?.Title == "Greeter"));
        await a.Actions.RemoveAsync(FlowsService.SystemCaller, "greet");
        Assert.True(await CopyServer.UntilAsync(() => !b.Registry.Has("custom.greet")));
        Assert.Equal(1, await SubscribersAsync(b.Host.Client, "flows:actions-changed", "Reloads the custom actions"));
    }

    /// <summary>How many system subscriptions of the pattern with this title <c>GET /events/subscribers</c> lists.</summary>
    private static async Task<int> SubscribersAsync(HttpClient client, string pattern, string title)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/qd/events/subscribers?size=500");
        request.Headers.Add("X-Test-User", "root;events:admin");
        var body = JsonDocument.Parse(await (await client.SendAsync(request)).Content.ReadAsStringAsync()).RootElement;
        var items = body.TryGetProperty("items", out var i) ? i : body;
        return items.EnumerateArray().Count(s => s.GetProperty("pattern").GetString() == pattern && s.TryGetProperty("title", out var t) && t.GetString() == title
            && s.TryGetProperty("system", out var system) && system.GetBoolean());
    }

    private async Task<MessagingTestHost> ProvidersCopyAsync(CopiesHub hub, string db, string id)
    {
        var h = await MessagingTestHost.StartAsync(sqlite: true, sharedDb: db, qd: qd =>
        {
            qd.ServerOptions.InstanceId = id;
            qd.Services.AddQdEventTransport(new CopiesHubTransport(hub));
        });
        _hosts.Add(h);
        return h;
    }

    [Fact]
    public async Task AProviderCreatedChangedAndDeletedOnA_ReachesB_AtOnce_WithoutTheOneMinuteReload()
    {
        var hub = new CopiesHub();
        var db = Db();
        var a = await ProvidersCopyAsync(hub, db, "copy-a");
        var b = await ProvidersCopyAsync(hub, db, "copy-b");
        var admin = $"adm;{MessagingTestHost.All}";
        var hook = new { id = "hook", type = "webhook", channels = new[] { "chat" }, priority = 1, enabled = true, settings = new { url = "https://hooks.example/in" } };
        Assert.Equal(System.Net.HttpStatusCode.Created, (await a.PostAsync($"{MessagingTestHost.Admin}/providers", hook, admin)).Status);
        // the clock of the host stands still (a ManualTimeProvider): the minute is never reached, so only the event can do it
        Assert.True(await CopyServer.UntilAsync(() => b.Messaging.ProviderIds.Contains("hook")));
        var changed = new { id = "hook", type = "webhook", channels = new[] { "chat" }, priority = 7, enabled = true, settings = new { url = "https://hooks.example/other" } };
        Assert.Equal(System.Net.HttpStatusCode.OK, (await a.PutAsync($"{MessagingTestHost.Admin}/providers/hook", changed, admin)).Status);
        Assert.True(await CopyServer.UntilAsync(async () =>
        {
            var list = (await b.GetAsync($"{MessagingTestHost.Admin}/providers?size=100", admin)).Body;
            var items = list.TryGetProperty("items", out var i) ? i : list;
            return items.EnumerateArray().Any(p => p.GetProperty("id").GetString() == "hook" && p.GetProperty("priority").GetInt32() == 7);
        }));
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await a.JsonAsync(HttpMethod.Delete, $"{MessagingTestHost.Admin}/providers/hook", null, admin)).Status);
        Assert.True(await CopyServer.UntilAsync(() => !b.Messaging.ProviderIds.Contains("hook")));
        Assert.Equal(1, await SubscribersAsync(b.Client, "messaging:providers-changed", "Reloads the stored providers"));
    }
}
