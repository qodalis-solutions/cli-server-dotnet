using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Plugin.Users.Stores;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Docker;
using Qodalis.Server.Tests.Helpers;
using Xunit;

namespace Qodalis.Server.Tests.Settings;

/// <summary>The choice providers of the settings forms (spec 3b.1): what each lists, who may see it and the settings that use them
/// (the counterparts of server-node <c>settings-providers.test.ts</c> and <c>docker-choices.test.ts</c>).</summary>
public sealed class SettingsProvidersTests
{
    private static QdConfigChoiceRequest As(string? q, Dictionary<string, string>? parameters, params string[] permissions) =>
        new() { Q = q, Params = parameters ?? [], Caller = QdConfigContext.For(new QdConfigCaller(null, "u", permissions), "api") };

    private static Task<QdConfigChoicePage> List(IServiceProvider services, string id, string[] permissions, string? q = null, Dictionary<string, string>? p = null) =>
        services.GetRequiredService<QdConfigChoices>().ListAsync(id, As(q, p, permissions));

    // ── groups and users ──────────────────────────────────────────────────

    [Fact]
    public async Task Groups_ListsTheGroupsBuiltInOnesMarked_ForUsersReadOrConfigRead_AnEmptyListWithout_QFilters()
    {
        await using var host = await UsersTestHost.StartAsync();
        await host.Service<IGroupStore>().CreateGroupAsync(new() { Name = "editors", Description = "Writes the articles", Permissions = [] });
        var all = await List(host.Host.Services, "groups", ["users:read"]);
        Assert.Contains("admin", all.Items.Select(i => i.Value));
        Assert.Contains("editors", all.Items.Select(i => i.Value));
        Assert.Equal("Writes the articles", all.Items.Single(i => i.Value == "editors").Description);
        Assert.Equal("built-in", all.Items.Single(i => i.Value == "admin").Badge);
        Assert.Equal(all.Total, (await List(host.Host.Services, "groups", ["config:read"])).Total);
        var none = await List(host.Host.Services, "groups", ["commands:execute"]);
        Assert.Empty(none.Items);
        Assert.Equal(0, none.Total);
        Assert.Equal(["editors"], (await List(host.Host.Services, "groups", ["users:read"], "edit")).Items.Select(i => i.Value));
    }

    [Fact]
    public async Task Users_ListsTheAccountsById_WithTheNameAsLabel_UsersReadOnly_DisabledOnesLeftOut()
    {
        await using var host = await UsersTestHost.StartAsync();
        var users = host.Service<IUserStore>();
        var root = (await users.GetUserAsync("root"))!;
        var res = await List(host.Host.Services, "users", ["users:read"]);
        var item = res.Items.Single(i => i.Value == root.Id);
        Assert.Equal("root", item.Label);
        Assert.Equal(0, (await List(host.Host.Services, "users", ["commands:execute"])).Total);
        Assert.Contains(root.Id, (await List(host.Host.Services, "users", ["users:read"], "RO")).Items.Select(i => i.Value));
        await users.UpdateUserAsync(root.Id, new Qodalis.Server.Plugin.Users.Models.UpdateUserDto { Disabled = true });
        Assert.DoesNotContain(root.Id, (await List(host.Host.Services, "users", ["users:read"])).Items.Select(i => i.Value));
    }

    [Fact]
    public async Task ServerAccessPermission_PicksFromPermissions_AndAcceptsAPermissionOfItsOwn()
    {
        await using var host = await UsersTestHost.StartAsync();
        var config = host.Service<QdConfigService>();
        var users = (await config.GetAsync("users", QdConfigContext.For(null, "api"))).Sections.Single(s => s.Id == "serverAccess");
        var choices = users.Entries.Single(e => e.Key == "serverAccessPermission").Choices!;
        Assert.Equal(("permissions", true), (choices.Provider, choices.AllowCustom == true));
    }

    // ── mcp and the Console ───────────────────────────────────────────────

    [Fact]
    public async Task McpToolsAndExclude_SuggestTheTools_PatternsStayPossible()
    {
        await using var host = await ConfigTestHost.StartAsync(qd => qd.AddMcp());
        var mcp = (await host.Host.Services.GetRequiredService<QdConfigService>().GetAsync("mcp", QdConfigContext.For(null, "api"))).Sections.Single(s => s.Id == "mcp");
        foreach (var key in new[] { "tools", "exclude" })
        {
            var choices = mcp.Entries.Single(e => e.Key == key).Choices!;
            Assert.Equal(("mcp-tools", true), (choices.Provider, choices.AllowCustom == true));
        }
        Assert.True((await List(host.Host.Services, "mcp-tools", [])).Total > 0);
    }

    [Fact]
    public async Task ConsolePages_ListsThePagesOfTheMenuById_HiddenPagesUsesItAndAcceptsIdsNotThereYet()
    {
        await using var host = await ConfigTestHost.StartAsync(qd =>
        {
            qd.AddConsoleExtension(new QdConsoleExtension { Id = "billing", Title = "Billing", Entry = "/billing/admin.js" });
            qd.AddConsoleExtension(new QdConsoleExtension { Id = "weather", Title = "Weather", Entry = "/weather/admin.js" });
        }, admin: true);
        var pages = await List(host.Host.Services, "console-pages", []);
        Assert.Equal("Billing", pages.Items.Single(i => i.Value == "billing").Label);
        Assert.Contains("weather", pages.Items.Select(i => i.Value));
        var config = host.Host.Services.GetRequiredService<QdConfigService>();
        var nav = (await config.GetAsync("console", QdConfigContext.For(null, "api"))).Sections.Single(s => s.Id == "navigation");
        var choices = nav.Entries.Single(e => e.Key == "hiddenPages").Choices!;
        Assert.Equal(("console-pages", true), (choices.Provider, choices.AllowCustom == true));
        await config.UpdateAsync("console", "navigation", new QdConfigUpdateRequest { Changes = ConfigStoreContractTests.C("""{"hiddenPages":["billing","not-installed-yet"]}""") }, QdConfigContext.For(null, "api"));
    }

    // ── docker ────────────────────────────────────────────────────────────

    [Fact]
    public async Task DockerHosts_ListsLocalFirstAsTheDefault_AndTheValidHosts_NeverACertificate_AnEmptyListWithoutDockerRead()
    {
        await using var h = await DockerHarness.StartAsync();
        h.Settings = h.Settings with
        {
            Hosts = new Dictionary<string, DockerHostConfig?>
            {
                ["west"] = new() { Endpoint = "tcp://10.0.0.5:2376", TlsKey = "/secret/key.pem" },
                ["Bad Name"] = new() { Endpoint = "tcp://x:1" },
                ["noend"] = null,
            },
        };
        var res = await List(h.Services, "docker.hosts", ["docker:read"]);
        Assert.Equal(["local", "west"], res.Items.Select(i => i.Value));
        Assert.Equal("default", res.Items[0].Badge);
        Assert.Equal("tcp://10.0.0.5:2376", res.Items[1].Description);
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(res));
        Assert.Equal(0, (await List(h.Services, "docker.hosts", ["commands:execute"])).Total);
        Assert.Equal(2, (await List(h.Services, "docker.hosts", ["config:read"])).Total);
    }

    [Fact]
    public async Task DockerContainers_ListsByNameWithoutASlash_WithImageAndState_AHiddenOneIsLeftOut_AnUnknownOrDeadHostIsEmpty()
    {
        await using var h = await DockerHarness.StartAsync();
        var res = await List(h.Services, "docker.containers", ["docker:read"]);
        Assert.True(res.Total >= 8);
        var web = res.Items.Single(i => i.Value == "web");
        Assert.False(web.Value.StartsWith('/'));
        Assert.False(string.IsNullOrEmpty(web.Description));
        Assert.All((await List(h.Services, "docker.containers", ["docker:read"], "we")).Items, i => Assert.Contains("we", i.Value));

        h.Settings = h.Settings with { Hide = ["web"] };
        Assert.DoesNotContain("web", (await List(h.Services, "docker.containers", ["docker:read"], null, new() { ["host"] = "local" })).Items.Select(i => i.Value));
        Assert.Equal(0, (await List(h.Services, "docker.containers", ["docker:read"], null, new() { ["host"] = "nowhere" })).Total);
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["dead"] = new() { Endpoint = "tcp://127.0.0.1:1" } } };
        Assert.Equal(0, (await List(h.Services, "docker.containers", ["docker:read"], null, new() { ["host"] = "dead" })).Total);
        Assert.Equal(0, (await List(h.Services, "docker.containers", [])).Total);
    }
}
