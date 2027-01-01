using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Services;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

using Host = Qodalis.Server.Tests.MarketplaceTestHost;

namespace Qodalis.Server.Tests;

/// <summary>
/// The Qodalis Console's routes, permission, event, config provider, data folder and package names (the "dashboard"
/// aliases of 2026-12-02 were removed in 3.1.0, with the rest of the old names). The cases mirror server-node's
/// <c>console-rename-compat.test.ts</c>.
/// </summary>
public sealed class ConsoleRenameCompatTests : IAsyncLifetime
{
    private const string Market = FakeMarketplaceNet.Market;
    private const string V1 = "/api/v1/qd";
    private const string Base = V1 + "/console/marketplace";
    private const string ConfigApi = V1 + "/config";
    private const string Tickets = "@acme/console-plugin-tickets";
    private const string Jobs = "@qodalis/console-module-jobs";

    private static JsonNode Settings => JsonNode.Parse("""
        {"entries":[{"key":"refreshSeconds","type":"number","default":30,"validation":{"min":5,"max":3600}}]}
        """)!;

    private readonly MarketplaceTestServers _servers = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _servers.DisposeAsync();

    private string TempDir() => _servers.TempDir();

    private static FakeVersion[] V(params string[] versions) => versions.Select(v => new FakeVersion(v)).ToArray();

    private static async Task<JsonNode> Json(HttpResponseMessage res) => JsonNode.Parse(await res.Content.ReadAsStringAsync())!;

    private static string J(string json) => JsonNode.Parse(json)!.ToJsonString();

    private Task<Host> StartAsync(FakeMarketplaceNet? net = null, string? dir = null, Action<QdBuilder>? configure = null, bool setDir = true) =>
        _servers.StartAsync(net, dir, configure: configure, setDir: setDir);

    /// <summary>Log lines of a server, as "Level: message".</summary>
    private sealed class LogList : ILoggerProvider, ILogger
    {
        public List<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add($"{logLevel}: {formatter(state, exception)}");
        }

        public bool Has(string line)
        {
            lock (Lines) return Lines.Contains(line);
        }
    }

    // ---------------------------------------------------------------------------------------------------- routes

    [Fact]
    public async Task ExtensionsAndTheMarketplace_401WithoutSignIn_403WithoutThePermission()
    {
        var (h, net, _, tokens) = await _servers.StartProtectedAsync(new()
        {
            ["viewer"] = ["admin:access"],
            ["installer"] = ["admin:access", "console:install"],
        });
        net.Publish(Tickets, V("1.0.0", "1.1.0"));

        foreach (var path in new[] { $"{V1}/console/extensions", Base, $"{Base}/plugins", $"{Base}/installed" })
        {
            Assert.Equal(401, (int)(await h.GetAsync(path)).StatusCode);
            Assert.Equal(200, (int)(await h.GetAsync(path, tokens["viewer"])).StatusCode);
        }
        Assert.Equal(J($$"""{"marketplaceUrl":"{{Market}}","install":"verified","consoleApi":2}"""),
            (await Json(await h.GetAsync(Base, tokens["viewer"]))).ToJsonString());

        // Changes: 401 without sign-in, 403 naming console:install without the permission
        Assert.Equal(401, (int)(await h.PostAsync($"{Base}/installed", null, new { name = Tickets })).StatusCode);
        var refused = await h.PostAsync($"{Base}/installed", tokens["viewer"], new { name = Tickets });
        Assert.Equal(403, (int)refused.StatusCode);
        Assert.Contains("console:install", (await Json(refused))["error"]!.GetValue<string>());
        Assert.Equal(403, (int)(await h.DeleteAsync($"{Base}/installed/{Tickets}", tokens["viewer"])).StatusCode);

        // The permission passes
        Assert.Equal(201, (int)(await h.PostAsync($"{Base}/installed", tokens["installer"], new { name = Tickets, version = "1.0.0" })).StatusCode);
        Assert.Equal(200, (int)(await h.PutAsync($"{Base}/installed/{Tickets}", tokens["installer"], new { })).StatusCode);
        Assert.Equal(200, (int)(await h.DeleteAsync($"{Base}/installed/{Tickets}", tokens["installer"])).StatusCode);
    }

    [Fact]
    public void TheRoutePermissions_ListTheMarketplacePath_AndTheCoreTreatsTheConsoleRoutesAsAdminRoutes()
    {
        var services = new ServiceCollection();
        var qd = new QdBuilder(services);
        qd.AddAdmin();
        var byPath = qd.ServerOptions.RoutePermissions.ToDictionary(p => p.Path, p => (p.Read, p.Write));
        Assert.Equal(("admin:access", "console:install"), byPath[$"{V1}/console/marketplace"]);
        // Without the admin plugin's table, the core's: the extensions route is an admin route
        Assert.Equal(QdRoutePolicy.AdminAccess, QdRoutePolicy.Resolve("GET", $"{V1}/console/extensions").Permission);
    }

    // ---------------------------------------------------------------------------------------------------- permissions

    [Fact]
    public void Matching_AnyCase_AndTheWildcardForms()
    {
        foreach (var granted in new[] { "console:install", "Console:Install", "console:*", "*:install", "*" })
        {
            Assert.True(QdPermissionMatcher.Matches(granted, "console:install"), granted);
            Assert.True(QdConfigContext.PermissionMatches(granted, "console:install"), $"config: {granted}");
            Assert.True(PermissionMatcher.Matches(granted, "console:install"), $"users: {granted}");
        }
        Assert.False(QdPermissionMatcher.Matches("console:install", "console:read"));
        Assert.False(QdPermissionMatcher.Matches("console:*", "config:write"));
        Assert.True(QdPermissionMatcher.HasPermission(["jobs:read", "console:install"], "console:install"));
        Assert.True(QdConfigContext.HasQdPermission(["console:*"], "console:install"));
    }

    [Fact]
    public async Task TheCatalog_ListsConsoleInstallOnly()
    {
        var (h, _, _, tokens) = await _servers.StartProtectedAsync([]);
        var names = (await Json(await h.GetAsync($"{V1}/permissions", tokens["root"]))).AsArray().Select(p => p!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("console:install", names);
        Assert.DoesNotContain("dashboard:install", names);
        Assert.Equal("console:install", QdRoutePolicy.ConsoleInstall);
    }

    [Fact]
    public async Task UsersGroups_AGroupHoldingConsoleInstall_OrConsoleStar_Installs_TheSessionListsIt()
    {
        var (h, net, _, tokens) = await _servers.StartProtectedAsync(new()
        {
            ["exact"] = ["admin:access", "commands:execute", "console:install"],
            ["wild"] = ["admin:access", "console:*"],
        });
        net.Publish(Tickets, V("1.0.0"));
        Assert.Equal(201, (int)(await h.PostAsync($"{Base}/installed", tokens["wild"], new { name = Tickets })).StatusCode);
        Assert.Equal(200, (int)(await h.DeleteAsync($"{Base}/installed/{Tickets}", tokens["exact"])).StatusCode);
        // The terminal command checks console:install too
        var run = await ConfigCommands.RunAsync(h.Client, h.Service<ICliCommandRegistry>(), $"admin console install {Tickets}", tokens["exact"]);
        Assert.StartsWith($"Installed {Tickets}@1.0.0", run.Text);

        var session = await Json(await h.GetAsync($"{V1}/sessions/current", tokens["exact"]));
        Assert.Equal(J("""["admin:access","commands:execute","console:install"]"""), session["permissions"]!.ToJsonString());
        var wild = await Json(await h.GetAsync($"{V1}/sessions/current", tokens["wild"]));
        Assert.Equal(J("""["admin:access","console:*"]"""), wild["permissions"]!.ToJsonString());
    }

    [Fact]
    public async Task ApiTokens_AScopedToken_WorksForAUserGrantedThePermission()
    {
        var (h, net, _, tokens) = await _servers.StartProtectedAsync(new() { ["owner"] = ["admin:access", "console:install", "tokens:read"] });
        net.Publish(Tickets, V("1.0.0"));
        async Task<string> Create(string name, params string[] permissions)
        {
            var res = await h.PostAsync("tokens", tokens["owner"], new { name, permissions });
            Assert.Equal(201, (int)res.StatusCode);
            return (await Json(res))["token"]!.GetValue<string>();
        }
        var scoped = await Create("scoped", "admin:access", "console:install");
        var readOnly = await Create("read-only", "admin:access");
        Assert.Equal(201, (int)(await h.PostAsync($"{Base}/installed", scoped, new { name = Tickets })).StatusCode);
        Assert.Equal(403, (int)(await h.PostAsync($"{Base}/installed", readOnly, new { name = Tickets })).StatusCode);
    }

    [Fact]
    public async Task TheAnonymousAdminSet_ConsoleInstallRefusedWithoutSignIn()
    {
        Assert.Contains("console:install", CliCommandPermissions.SignInRequired);
        Assert.DoesNotContain("dashboard:install", CliCommandPermissions.SignInRequired);
        var options = new QdServerOptions();
        Assert.Equal(["console:install"], CliCommandPermissions.RefusedAnonymously(options, ["console:install"]));
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"));
        var h = await StartAsync(net);
        var (status, _, body) = await h.RunAnonymous($"admin console install {Tickets}");
        Assert.Equal(403, status);
        Assert.StartsWith("sign-in required: console:install", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task AHostsAuthAdapter_GrantingConsoleInstall_PassesACheckForIt()
    {
        await using var h = await UsersTestHost.StartAsync(o => o.UseExternalAuth(_ => new ExternalAuthResult
        {
            User = new User { Id = "ext-host-user", Name = "host-user", Email = "host-user@external.com" },
            // What a host grants (RateBell grants QdRoutePolicy.ConsoleInstall)
            Permissions = ["commands:execute", "console:install"],
        }), configureQd: qd => qd
            .SetAllowedOrigins("http://app.test")
            .AddProcessor(new TestProcessor("needs", "needs a permission") { RequiredPermissions = ["console:install"] })
            .AddProcessor(new TestProcessor("other", "needs another permission") { RequiredPermissions = ["jobs:manage"] }));
        // The host's sign-in is a cookie: a change comes from the app's origin
        Task<HttpResponseMessage> Execute(string command) => h.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"{V1}/execute")
        {
            Headers = { { "Origin", "http://app.test" } },
            Content = System.Net.Http.Json.JsonContent.Create(new { command, value = "", args = new { }, chainCommands = Array.Empty<string>() }),
        });
        var needs = await Execute("needs");
        Assert.True(200 == (int)needs.StatusCode, await needs.Content.ReadAsStringAsync());
        Assert.Contains("Executed needs", await needs.Content.ReadAsStringAsync());
        Assert.Equal(403, (int)(await Execute("other")).StatusCode);
        // A principal a host builds itself
        var principal = new QdPrincipal("u", "u", ["console:install"]);
        Assert.True(principal.Can("console:install"));
        Assert.False(principal.Can("jobs:read"));
        Assert.Empty(CliCommandPermissions.Missing(principal, ["console:install"]));
    }

    // ---------------------------------------------------------------------------------------------------- events

    [Fact]
    public async Task InstallUpdateAndRemove_PublishTheEvent_WithItsPayload()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0", "1.1.0"));
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets, version = "1.0.0" })).StatusCode);
        Assert.Equal(200, (int)(await h.Put(Tickets)).StatusCode);
        Assert.Equal(200, (int)(await h.Delete(Tickets)).StatusCode);
        List<QdEvent> current;
        lock (h.Events) current = [.. h.Events];
        Assert.Equal(["install", "update", "remove"], current.Select(e => e.Data!["action"]!.ToString()));
        Assert.All(current, e => Assert.Equal("console:extensions-changed", e.Type));
        Assert.Equal(J($$"""{"action":"update","name":"{{Tickets}}","version":"1.1.0","id":"tickets","previousVersion":"1.0.0"}"""),
            JsonSerializer.Serialize(current[1].Data));
        Assert.Equal("admin:access", current[0].Audience?.Permission);
        // The audit log uses the event names
        Assert.Equal(["console.plugin.install", "console.plugin.update", "console.plugin.remove"],
            h.Audit.Entries.Where(a => a.Event.EndsWith(".plugin.install") || a.Event.EndsWith(".plugin.update") || a.Event.EndsWith(".plugin.remove"))
                .Select(a => a.Event));
    }

    // ---------------------------------------------------------------------------------------------------- config provider

    [Fact]
    public async Task TheProvider_IsFoundUnderItsId_OverRest_TheConfigCommand_AndConfigChanged()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0", Config: Settings)], title: "Tickets");
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);

        var view = await Json(await h.Get($"{ConfigApi}/console-plugins"));
        Assert.Equal("console-plugins", view["id"]!.GetValue<string>());
        Assert.Equal("Console plugins", view["title"]!.GetValue<string>());
        var list = (await Json(await h.Get(ConfigApi)))["providers"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToList();
        Assert.Contains("console-plugins", list);
        Assert.DoesNotContain("dashboard-plugins", list);
        Assert.Equal(404, (int)(await h.Get($"{ConfigApi}/dashboard-plugins")).StatusCode);

        var patched = await h.Send(HttpMethod.Patch, $"{ConfigApi}/console-plugins/tickets", new { changes = new { refreshSeconds = 45 } });
        Assert.Equal(200, (int)patched.StatusCode);
        Assert.Contains("refreshSeconds = 90", await h.Run("config set console-plugins.tickets.refreshSeconds 90"));
        Assert.StartsWith("console-plugins.tickets  Tickets", await h.Run("config get console-plugins.tickets"));
        Assert.Equal(J("""{"refreshSeconds":90}"""), (await Json(await h.Get($"{Base}/installed/{Tickets}/config")))["values"]!.ToJsonString());
        Assert.Contains("refreshSeconds", await h.Run("config reset console-plugins.tickets.refreshSeconds"));
        List<QdEvent> changed;
        lock (h.ConfigEvents) changed = h.ConfigEvents.Where(e => e.Type == QdConfigConstants.ChangedEvent).ToList();
        Assert.Equal(3, changed.Count);
        Assert.All(changed, e => Assert.Equal("console-plugins", e.Data!["provider"]!.ToString()));
    }

    [Fact]
    public async Task TheHostsStoreSetForTheId_IsTheProvidersStore()
    {
        var store = new InMemoryConfigStore();
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0", Config: Settings)], title: "Tickets");
        var h = await StartAsync(net, configure: qd => qd.SetConfigStore(store, "console-plugins"));
        Assert.Same(store, h.Service<QdConfigRegistry>().StoreOf("console-plugins"));
        Assert.Equal(201, (int)(await h.Post(JsonNode.Parse($$$"""{"name":"{{{Tickets}}}","config":{"refreshSeconds":60}}""")!)).StatusCode);
        Assert.Equal(J("""{"refreshSeconds":60}"""), (await store.ReadAsync("console-plugins", "tickets")).ValuesToJson().ToJsonString());
    }

    [Fact]
    public void TheRegistry_FindsAProviderByAnAlias_AndRefusesAnIdOrAliasAlreadyTaken()
    {
        var registry = new QdConfigRegistry();
        var provider = new NamedProvider("old-id");
        registry.Add(new AliasedProvider("console-plugins", ["old-id"]));
        Assert.True(registry.Has("old-id"));
        Assert.Same(registry.Find("console-plugins"), registry.Find("old-id"));
        Assert.Throws<InvalidOperationException>(() => registry.Add(new ConsolePluginsConfigProvider()));
        Assert.Throws<InvalidOperationException>(() => registry.Add(provider));
        Assert.Equal(["console-plugins"], registry.Providers.Select(p => p.Id));
    }

    private sealed class NamedProvider(string id) : IQdConfigProvider
    {
        public string Id => id;
        public string Title => id;

        public Task<IReadOnlyList<QdConfigSection>> GetSectionsAsync(QdConfigContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<QdConfigSection>>([]);
    }

    private sealed class AliasedProvider(string id, IReadOnlyList<string> aliases) : IQdConfigProvider
    {
        public string Id => id;
        public string Title => id;
        public IReadOnlyList<string> Aliases => aliases;

        public Task<IReadOnlyList<QdConfigSection>> GetSectionsAsync(QdConfigContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<QdConfigSection>>([]);
    }

    // ---------------------------------------------------------------------------------------------------- data folder

    [Fact]
    public void Fresh_TheFolder_NothingCreated()
    {
        var dataDir = TempDir();
        Assert.Equal(Path.Combine(dataDir, "console-plugins"), ConsoleMarketplace.ResolvePluginsDir(dataDir));
        Assert.False(Directory.Exists(Path.Combine(dataDir, "console-plugins")));
    }

    [Fact]
    public void AFolderNamedDashboardPlugins_IsNotMoved()
    {
        var dataDir = TempDir();
        Directory.CreateDirectory(Path.Combine(dataDir, "dashboard-plugins"));
        Assert.Equal(Path.Combine(dataDir, "console-plugins"), ConsoleMarketplace.ResolvePluginsDir(dataDir));
        Assert.True(Directory.Exists(Path.Combine(dataDir, "dashboard-plugins")));
        Assert.False(Directory.Exists(Path.Combine(dataDir, "console-plugins")));
    }

    [Fact]
    public async Task AnExplicitDir_IsUsedAsGiven()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"));
        var explicitDir = Path.Combine(TempDir(), "my-plugins");
        var h = await StartAsync(net, explicitDir);
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);
        Assert.True(File.Exists(Path.Combine(explicitDir, "installed.json")));
        Assert.Equal(Path.GetFullPath(explicitDir), h.Service<ConsoleMarketplace>().Dir);
    }

    // ---------------------------------------------------------------------------------------------------- package names

    [Fact]
    public void IdDerivation_AndOfficialDetection()
    {
        Assert.Equal("jobs", ConsoleMarketplace.OfficialModuleId(Jobs));
        Assert.Equal("jobs", ConsoleMarketplace.PluginId(Jobs, "other-id"));
        Assert.Null(ConsoleMarketplace.OfficialModuleId("@qodalis/cli-dashboard-module-jobs"));
        Assert.Null(ConsoleMarketplace.OfficialModuleId("@acme/console-module-jobs"));
        Assert.Equal("tickets", ConsoleMarketplace.PluginId("@acme/console-module-tickets"));
        Assert.Equal("tickets", ConsoleMarketplace.PluginId("@acme/console-plugin-tickets"));
        Assert.True(ConsoleMarketplace.SamePlugin(Jobs, Jobs));
        Assert.False(ConsoleMarketplace.SamePlugin(Jobs, "@qodalis/console-module-audit"));
        Assert.False(ConsoleMarketplace.SamePlugin("@acme/a", "@acme/b"));
        Assert.True(ConsoleMarketplace.IsConsoleKind("dashboard"));
        Assert.True(ConsoleMarketplace.IsConsoleKind("console"));
        Assert.False(ConsoleMarketplace.IsConsoleKind("server"));
    }

    [Fact]
    public void ModuleIdentity_FromABuildOfAConsoleModule()
    {
        IFileProvider Build(string? banner, string? packageJson)
        {
            var dir = TempDir();
            File.WriteAllText(Path.Combine(dir, "extension.js"), $"{banner}\nexport default {{}};");
            if (packageJson != null) File.WriteAllText(Path.Combine(dir, "package.json"), packageJson);
            return new PhysicalFileProvider(dir);
        }
        // The banner names the package whatever npm package carries the build
        Assert.Equal((Jobs, "2.0.0"), QdBuilder.ConsoleModuleIdentity(Build($"/*! {Jobs} 2.0.0 */", null)));
        // Without a banner: the package.json of a Console module, nothing else
        Assert.Equal((Jobs, "2.0.0"), QdBuilder.ConsoleModuleIdentity(Build(null, $$"""{"name":"{{Jobs}}","version":"2.0.0"}""")));
        Assert.Null(QdBuilder.ConsoleModuleIdentity(Build(null, """{"name":"@acme/other","version":"1.0.0"}""")));
    }

    [Fact]
    public async Task APageAddedInCodeFromTheOfficialPackage_IsAddedInCode()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Jobs, V("1.0.0"), title: "Jobs");
        var h = await StartAsync(net, configure: qd => qd.AddConsoleExtension(new QdConsoleExtension
        {
            Id = "jobs", Title = "Jobs", Entry = "/qd/modules/jobs/extension.js", Package = Jobs, Version = "1.0.0",
        }));
        var item = (await Json(await h.Get($"{Base}/plugins")))["items"]!.AsArray().Single(i => i!["name"]!.GetValue<string>() == Jobs)!;
        Assert.Equal(J("""{"version":"1.0.0","source":"code"}"""), item["installed"]!.ToJsonString());
        var refused = await h.Post(new { name = Jobs });
        Assert.Equal(409, (int)refused.StatusCode);
        Assert.StartsWith("already added in code", (await Json(refused))["error"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------------------------------------------- updates, API, kind

    [Fact]
    public async Task Updates_TheConsolePluginsList_AndNotItsOldName()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"));
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);
        net.Publish(Tickets, V("1.0.0", "1.1.0"));
        var checkedResult = await Json(await h.Send(HttpMethod.Post, $"{V1}/updates/check"));
        Assert.Single(checkedResult["consolePlugins"]!.AsArray());
        Assert.Null(checkedResult["dashboardPlugins"]);
    }

    [Fact]
    public async Task TheConsoleApi_ConsoleApiWinsOverDashboardApi_DashboardApiAloneStillCounts()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0", ConsoleApi: 3, DashboardApi: 1)]);
        net.Publish("@acme/console-plugin-reports", [new FakeVersion("1.0.0", ConsoleApi: 1, DashboardApi: 3)]);
        net.Publish("@acme/console-plugin-legacy", [new FakeVersion("1.0.0", DashboardApi: 3)]);
        var h = await StartAsync(net);
        Assert.Equal(J("""{"error":"needs Console API 3"}"""), (await Json(await h.Post(new { name = Tickets }))).ToJsonString());
        Assert.Equal(201, (int)(await h.Post(new { name = "@acme/console-plugin-reports" })).StatusCode);
        Assert.Equal(J("""{"error":"needs Console API 3"}"""), (await Json(await h.Post(new { name = "@acme/console-plugin-legacy" }))).ToJsonString());
        // The server asks the plugin store with the wire query it understands
        Assert.Equal(200, (int)(await h.Get($"{Base}/plugins")).StatusCode);
        Assert.Contains(net.Calls, c => c.Contains("/plugins?") && c.Contains("kind=dashboard") && c.Contains("dashboardApi=2"));
    }

    [Fact]
    public async Task ARecordOfKindConsole_IsAConsolePlugin()
    {
        var net = new FakeMarketplaceNet { IgnoresKind = true };
        net.Publish("@acme/console-plugin-notes", V("1.0.0"), kind: "console");
        net.Publish("weather", V("1.0.0"), kind: "server");
        var h = await StartAsync(net);
        var items = (await Json(await h.Get($"{Base}/plugins")))["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>());
        Assert.Equal(["@acme/console-plugin-notes"], items);
        var installed = await h.Post(new { name = "@acme/console-plugin-notes" });
        Assert.Equal(201, (int)installed.StatusCode);
        Assert.Equal("notes", (await Json(installed))["id"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------------------------------------------- terminal

    [Fact]
    public async Task TheTerminal_EverySubCommand_AndNoDashboardAlias()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0", "1.1.0"), title: "Tickets");
        var h = await StartAsync(net);
        var command = h.Service<ICliCommandRegistry>().FindProcessor("admin")!.Processors!.Single(p => p.Command == "console");
        Assert.True(command.Aliases == null || !command.Aliases.Any());
        Assert.StartsWith($"Installed {Tickets}@1.0.0: the Console page \"Tickets\" (/x/tickets).", await h.Run($"admin console install {Tickets}@1.0.0"));
        Assert.Contains($"1 Console plugin(s) from {Market}", await h.Run("admin console"));
        Assert.Contains("1.1.0", await h.Run($"admin console update {Tickets}"));
        Assert.Contains(Tickets, await h.Run($"admin console remove {Tickets} --yes"));
        Assert.StartsWith("No Console plugins installed", await h.Run("admin console"));
    }

    [Fact]
    public async Task AProtectedServer_ChecksConsoleInstall_ForAdminConsoleInstall()
    {
        var (h, net, _, tokens) = await _servers.StartProtectedAsync(new()
        {
            ["viewer"] = ["admin:access", "commands:execute"],
            ["installer"] = ["admin:access", "commands:execute", "console:install"],
        });
        net.Publish(Tickets, V("1.0.0"));
        var registry = h.Service<ICliCommandRegistry>();
        var refused = await ConfigCommands.RunAsync(h.Client, registry, $"admin console install {Tickets}", tokens["viewer"]);
        Assert.Equal(403, refused.Status);
        Assert.Contains("console:install", refused.Body.GetProperty("error").GetString());
        Assert.StartsWith($"Installed {Tickets}@1.0.0", (await ConfigCommands.RunAsync(h.Client, registry, $"admin console install {Tickets}", tokens["installer"])).Text);
    }
}
