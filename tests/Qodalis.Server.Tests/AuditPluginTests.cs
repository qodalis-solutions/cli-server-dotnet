using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Audit;
using Qodalis.Server.Plugin.Audit.Controllers;
using Qodalis.Server.Plugin.Audit.Extensions;
using Qodalis.Server.Plugin.Users.Extensions;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

public class AuditPluginTests
{
    private sealed class CustomAuditStore : InMemoryAuditStore;

    private static ServiceProvider Build(Action<QdBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(configure);
        return services.BuildServiceProvider();
    }

    private static IReadOnlyList<string> InstalledIds(IServiceProvider sp) =>
        [.. sp.GetRequiredService<QdInstalledPlugins>().All.Select(p => p.Id)];

    [Fact]
    public void AddAudit_KeepsTheLogInMemory_AndIsListedOnce()
    {
        using var sp = Build(qd => qd.AddAudit().AddAudit());

        Assert.IsType<InMemoryAuditStore>(QdEventAuditStore.Unwrap(sp.GetRequiredService<IAuditStore>()));
        Assert.Single(InstalledIds(sp), id => id == "Qodalis.Server.Plugin.Audit");
    }

    [Fact]
    public void TheUsersPlugin_AddsTheAuditPlugin_AndKeepsAStoreSetBeforeOrAfter()
    {
        using var users = Build(qd => qd.AddUsers());
        using var before = Build(qd => qd.SetAuditStore<CustomAuditStore>().AddUsers());
        using var after = Build(qd => qd.AddUsers().SetAuditStore<CustomAuditStore>());
        using var option = Build(qd => qd.AddUsers(o => o.SetAuditStore<CustomAuditStore>()));

        Assert.Contains("Qodalis.Server.Plugin.Audit", InstalledIds(users));
        Assert.IsType<InMemoryAuditStore>(QdEventAuditStore.Unwrap(users.GetRequiredService<IAuditStore>()));
        Assert.IsType<CustomAuditStore>(QdEventAuditStore.Unwrap(before.GetRequiredService<IAuditStore>()));
        Assert.IsType<CustomAuditStore>(QdEventAuditStore.Unwrap(after.GetRequiredService<IAuditStore>()));
        Assert.IsType<CustomAuditStore>(QdEventAuditStore.Unwrap(option.GetRequiredService<IAuditStore>()));
    }

    [Fact]
    public async Task GetEntries_ReturnsTheDefaultPage_NeverMoreThanTheMaximum_AndRefusesNegativePaging()
    {
        var store = new InMemoryAuditStore(5000);
        for (var i = 0; i < QdAuditController.MaxLimit + 5; i++)
            await store.LogAsync(new AuditEntry { Event = "note", Username = $"u{i}", Timestamp = i });
        var controller = new QdAuditController(store);

        var page = Assert.IsType<OkObjectResult>(await controller.GetEntries(null, null, null, null, null));
        var most = Assert.IsType<OkObjectResult>(await controller.GetEntries(null, null, null, 5000, null));
        var filtered = Assert.IsType<OkObjectResult>(await controller.GetEntries("NOTE", "U3", null, null, null));

        Assert.Equal(QdAuditController.DefaultLimit, Assert.IsType<List<AuditEntry>>(page.Value).Count);
        Assert.Equal(QdAuditController.MaxLimit, Assert.IsType<List<AuditEntry>>(most.Value).Count);
        Assert.Equal("u3", Assert.Single(Assert.IsType<List<AuditEntry>>(filtered.Value)).Username);
        Assert.IsType<BadRequestObjectResult>(await controller.GetEntries(null, null, null, -1, null));
        Assert.IsType<BadRequestObjectResult>(await controller.GetEntries(null, null, null, null, -1));
    }

    [Fact]
    public async Task Clear_EmptiesTheLog_AndRecordsWhoClearedIt()
    {
        var store = new InMemoryAuditStore();
        await store.LogAsync(new AuditEntry { Event = "login", Username = "bob", Timestamp = 1 });
        var http = new DefaultHttpContext();
        http.SetQdPrincipal(new QdPrincipal("u1", "alice", ["audit:clear"]));
        var controller = new QdAuditController(store) { ControllerContext = new ControllerContext { HttpContext = http } };

        Assert.IsType<NoContentResult>(await controller.Clear());

        var entry = Assert.Single(await store.GetEntriesAsync());
        Assert.Equal(QdAuditController.ClearedEvent, entry.Event);
        Assert.Equal("alice", entry.Actor);
        Assert.Equal("u1", entry.ActorId);
    }
}
