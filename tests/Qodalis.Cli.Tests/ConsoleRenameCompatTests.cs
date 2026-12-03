using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Notifications;
using Qodalis.Cli.Config;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Models;
using Qodalis.Cli.Plugin.Admin.Extensions;
using Qodalis.Cli.Plugin.Admin.Services;
using Qodalis.Cli.Plugin.Users.Models;
using Qodalis.Cli.Plugin.Users.Services;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;

using Host = Qodalis.Cli.Tests.MarketplaceTestHost;

namespace Qodalis.Cli.Tests;

/// <summary>
/// The Qodalis Console rename (spec 2026-12-02-qodalis-console-rename-design, section 3): everything that worked under
/// the old "dashboard" names keeps working next to the new ones. Old and new routes with the same protection, the
/// permission <c>dashboard:install</c> equivalent to <c>console:install</c> in every grant source, both events, the config
/// provider alias and the copy of values saved under the old id, the data folder move, both official package name
/// families, <c>consolePlugins</c> / <c>dashboardPlugins</c>, <c>consoleApi ?? dashboardApi</c>, <c>admin console</c> and
/// its alias <c>admin dashboard</c>. The obsolete .NET members are in <see cref="ConsoleRenameObsoleteApiTests"/>.
/// The cases mirror cli-server-node's <c>console-rename-compat.test.ts</c>.
/// </summary>
public sealed class ConsoleRenameCompatTests : IAsyncLifetime
{
    private const string Market = FakeMarketplaceNet.Market;
    private const string V1 = "/api/v1/qcli";
    private const string Base = V1 + "/console/marketplace";
    private const string LegacyBase = V1 + "/dashboard/marketplace";
    private const string ConfigApi = V1 + "/config";
    private const string Tickets = "@acme/console-plugin-tickets";
    private const string Jobs = "@qodalis/console-module-jobs";
    private const string LegacyJobs = "@qodalis/cli-dashboard-module-jobs";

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

    private Task<Host> StartAsync(FakeMarketplaceNet? net = null, string? dir = null, Action<CliBuilder>? configure = null, bool setDir = true) =>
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
    public async Task ExtensionsAndTheMarketplace_AnswerOnBothPaths_401WithoutSignIn_403WithoutThePermission()
    {
        var (h, net, _, tokens) = await _servers.StartProtectedAsync(new()
        {
            ["viewer"] = ["admin:access"],
            ["oldInstaller"] = ["admin:access", "dashboard:install"],
            ["newInstaller"] = ["admin:access", "console:install"],
        });
        net.Publish(Tickets, V("1.0.0", "1.1.0"));

        foreach (var path in new[]
                 {
                     $"{V1}/console/extensions", $"{V1}/dashboard/extensions", Base, LegacyBase, $"{Base}/plugins", $"{LegacyBase}/plugins",
                     $"{Base}/installed", $"{LegacyBase}/installed",
                 })
        {
            Assert.Equal(401, (int)(await h.GetAsync(path)).StatusCode);
            Assert.Equal(200, (int)(await h.GetAsync(path, tokens["viewer"])).StatusCode);
        }
        var newList = (await Json(await h.GetAsync($"{V1}/console/extensions", tokens["viewer"]))).ToJsonString();
        Assert.Equal(newList, (await Json(await h.GetAsync($"{V1}/dashboard/extensions", tokens["viewer"]))).ToJsonString());
        Assert.Equal(J($$"""{"marketplaceUrl":"{{Market}}","install":"verified","consoleApi":1,"dashboardApi":1}"""),
            (await Json(await h.GetAsync(LegacyBase, tokens["viewer"]))).ToJsonString());

        // Changes: 401 without sign-in, 403 naming console:install without either permission, on both paths
        foreach (var path in new[] { Base, LegacyBase })
        {
            Assert.Equal(401, (int)(await h.PostAsync($"{path}/installed", null, new { name = Tickets })).StatusCode);
            var refused = await h.PostAsync($"{path}/installed", tokens["viewer"], new { name = Tickets });
            Assert.Equal(403, (int)refused.StatusCode);
            Assert.Contains("console:install", (await Json(refused))["error"]!.GetValue<string>());
            Assert.Equal(403, (int)(await h.DeleteAsync($"{path}/installed/{Tickets}", tokens["viewer"])).StatusCode);
        }

        // Either permission passes on either path
        Assert.Equal(201, (int)(await h.PostAsync($"{LegacyBase}/installed", tokens["newInstaller"], new { name = Tickets, version = "1.0.0" })).StatusCode);
        Assert.Equal(200, (int)(await h.DeleteAsync($"{Base}/installed/{Tickets}", tokens["oldInstaller"])).StatusCode);
        Assert.Equal(201, (int)(await h.PostAsync($"{Base}/installed", tokens["oldInstaller"], new { name = Tickets, version = "1.0.0" })).StatusCode);
        Assert.Equal(200, (int)(await h.PutAsync($"{LegacyBase}/installed/{Tickets}", tokens["oldInstaller"], new { })).StatusCode);
        Assert.Equal(200, (int)(await h.DeleteAsync($"{LegacyBase}/installed/{Tickets}", tokens["newInstaller"])).StatusCode);
    }

    [Fact]
    public void TheRoutePermissions_ListBothPaths_WithTheSameEntries()
    {
        var services = new ServiceCollection();
        var cli = new CliBuilder(services);
        cli.AddAdmin();
        var byPath = cli.ServerOptions.RoutePermissions.ToDictionary(p => p.Path, p => (p.Read, p.Write));
        Assert.Equal(("admin:access", "console:install"), byPath[$"{V1}/console/marketplace"]);
        Assert.Equal(byPath[$"{V1}/console/marketplace"], byPath[$"{V1}/dashboard/marketplace"]);
        // Without the admin plugin's table, the core's: both paths are admin routes
        Assert.Equal(CliRoutePolicy.AdminAccess, CliRoutePolicy.Resolve("GET", $"{V1}/console/extensions").Permission);
        Assert.Equal(CliRoutePolicy.AdminAccess, CliRoutePolicy.Resolve("GET", $"{V1}/dashboard/extensions").Permission);
    }

    // ---------------------------------------------------------------------------------------------------- permissions

    [Fact]
    public void Matching_EitherName_AnyCase_AndTheWildcardForms()
    {
        foreach (var granted in new[] { "dashboard:install", "console:install", "Dashboard:Install", "dashboard:*", "console:*", "*:install", "*" })
        {
            foreach (var required in new[] { "console:install", "dashboard:install" })
            {
                Assert.True(CliPermissionMatcher.Matches(granted, required), $"{granted} -> {required}");
                Assert.True(CliConfigContext.PermissionMatches(granted, required), $"config: {granted} -> {required}");
                Assert.True(PermissionMatcher.Matches(granted, required), $"users: {granted} -> {required}");
            }
        }
        Assert.False(CliPermissionMatcher.Matches("dashboard:install", "console:read"));
        Assert.False(CliPermissionMatcher.Matches("dashboard:*", "config:write"));
        Assert.True(CliPermissionMatcher.HasPermission(["jobs:read", "dashboard:install"], "console:install"));
        Assert.True(CliConfigContext.HasCliPermission(["console:*"], "dashboard:install"));
        Assert.Equal("console:install", CliPermissionAliases.Canonical(" Dashboard:Install "));
        Assert.Equal("jobs:read", CliPermissionAliases.Canonical("jobs:read"));
        Assert.Equal(["console:install", "dashboard:install"], CliPermissionAliases.Equivalent("console:install"));
        Assert.Equal(["dashboard:*", "console:*"], CliPermissionAliases.Equivalent("dashboard:*"));
        Assert.Equal(["jobs:read"], CliPermissionAliases.Equivalent("jobs:read"));
        Assert.Equal(["jobs:read", "dashboard:install", "dashboard:*", "console:install", "console:*"],
            CliPermissionAliases.WithAliases(["jobs:read", "dashboard:install", "dashboard:*"]));
        Assert.Equal(["console:install", "dashboard:install"], CliPermissionAliases.WithAliases(["console:install", "dashboard:install"]));
    }

    [Fact]
    public async Task TheCatalog_ListsConsoleInstallOnly()
    {
        var (h, _, _, tokens) = await _servers.StartProtectedAsync([]);
        var names = (await Json(await h.GetAsync($"{V1}/permissions", tokens["root"]))).AsArray().Select(p => p!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("console:install", names);
        Assert.DoesNotContain("dashboard:install", names);
        Assert.Equal("console:install", CliRoutePolicy.ConsoleInstall);
    }

    [Fact]
    public async Task UsersGroups_AGroupHoldingTheOldName_OrDashboardStar_Installs_TheSessionListsConsoleInstall()
    {
        var (h, net, _, tokens) = await _servers.StartProtectedAsync(new()
        {
            ["old"] = ["admin:access", "commands:execute", "dashboard:install"],
            ["wild"] = ["admin:access", "dashboard:*"],
        });
        net.Publish(Tickets, V("1.0.0"));
        Assert.Equal(201, (int)(await h.PostAsync($"{Base}/installed", tokens["wild"], new { name = Tickets })).StatusCode);
        Assert.Equal(200, (int)(await h.DeleteAsync($"{Base}/installed/{Tickets}", tokens["old"])).StatusCode);
        // The terminal command checks console:install too
        var run = await ConfigCommands.RunAsync(h.Client, h.Service<ICliCommandRegistry>(), $"admin console install {Tickets}", tokens["old"]);
        Assert.StartsWith($"Installed {Tickets}@1.0.0", run.Text);

        var session = await Json(await h.GetAsync($"{V1}/sessions/current", tokens["old"]));
        Assert.Equal(J("""["admin:access","commands:execute","dashboard:install","console:install"]"""), session["permissions"]!.ToJsonString());
        var wild = await Json(await h.GetAsync($"{V1}/sessions/current", tokens["wild"]));
        Assert.Equal(J("""["admin:access","dashboard:*","console:*"]"""), wild["permissions"]!.ToJsonString());
    }

    [Fact]
    public async Task ApiTokens_ATokenScopedToEitherName_WorksForAUserGrantedTheOther()
    {
        var (h, net, _, tokens) = await _servers.StartProtectedAsync(new() { ["old"] = ["admin:access", "dashboard:install", "tokens:read"] });
        net.Publish(Tickets, V("1.0.0"));
        async Task<string> Create(string name, params string[] permissions)
        {
            var res = await h.PostAsync("tokens", tokens["old"], new { name, permissions });
            Assert.Equal(201, (int)res.StatusCode);
            return (await Json(res))["token"]!.GetValue<string>();
        }
        var newScope = await Create("new-scope", "admin:access", "console:install");
        var oldScope = await Create("old-scope", "admin:access", "dashboard:install");
        var readOnly = await Create("read-only", "admin:access");
        Assert.Equal(201, (int)(await h.PostAsync($"{Base}/installed", newScope, new { name = Tickets })).StatusCode);
        Assert.Equal(200, (int)(await h.DeleteAsync($"{LegacyBase}/installed/{Tickets}", oldScope)).StatusCode);
        Assert.Equal(403, (int)(await h.PostAsync($"{Base}/installed", readOnly, new { name = Tickets })).StatusCode);
    }

    [Fact]
    public async Task TheAnonymousAdminSet_BothNamesRefusedWithoutSignIn_UnderBothCommandNames()
    {
        Assert.Contains("console:install", CliCommandPermissions.SignInRequired);
        Assert.Contains("dashboard:install", CliCommandPermissions.SignInRequired);
        var options = new CliServerOptions();
        Assert.Equal(["dashboard:install"], CliCommandPermissions.RefusedAnonymously(options, ["dashboard:install"]));
        Assert.Equal(["console:install"], CliCommandPermissions.RefusedAnonymously(options, ["console:install"]));
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"));
        var h = await StartAsync(net);
        foreach (var line in new[] { $"admin console install {Tickets}", $"admin dashboard install {Tickets}" })
        {
            var (status, _, body) = await h.RunAnonymous(line);
            Assert.Equal(403, status);
            Assert.StartsWith("sign-in required: console:install", body.GetProperty("error").GetString());
        }
        Assert.StartsWith("No Console plugins installed", (await h.RunAnonymous("admin dashboard")).Text);
    }

    [Fact]
    public async Task AHostsAuthAdapter_GrantingEitherName_PassesACheckForTheOther()
    {
        foreach (var (granted, required) in new[] { ("dashboard:install", "console:install"), ("console:install", "dashboard:install") })
        {
            await using var h = await UsersTestHost.StartAsync(o => o.UseExternalAuth(_ => new ExternalAuthResult
            {
                User = new User { Id = "ext-host-user", Name = "host-user", Email = "host-user@external.com" },
                // What a host grants (RateBell grants CliRoutePolicy.DashboardInstall)
                Permissions = ["commands:execute", granted],
            }), configureCli: cli => cli
                .SetAllowedOrigins("http://app.test")
                .AddProcessor(new TestProcessor("needs", "needs a permission") { RequiredPermissions = [required] })
                .AddProcessor(new TestProcessor("other", "needs another permission") { RequiredPermissions = ["jobs:manage"] }));
            // The host's sign-in is a cookie: a change comes from the app's origin
            Task<HttpResponseMessage> Execute(string command) => h.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"{V1}/execute")
            {
                Headers = { { "Origin", "http://app.test" } },
                Content = System.Net.Http.Json.JsonContent.Create(new { command, value = "", args = new { }, chainCommands = Array.Empty<string>() }),
            });
            var needs = await Execute("needs");
            Assert.True(200 == (int)needs.StatusCode, $"{granted} -> {required}: {await needs.Content.ReadAsStringAsync()}");
            Assert.Contains("Executed needs", await needs.Content.ReadAsStringAsync());
            Assert.Equal(403, (int)(await Execute("other")).StatusCode);
        }
        // A principal a host builds itself
        var principal = new CliPrincipal("u", "u", ["dashboard:install"]);
        Assert.True(principal.Can("console:install"));
        Assert.False(principal.Can("jobs:read"));
        Assert.Empty(CliCommandPermissions.Missing(principal, ["console:install"]));
    }

    // ---------------------------------------------------------------------------------------------------- events

    [Fact]
    public async Task InstallUpdateAndRemove_PublishBothEvents_WithTheSamePayload()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0", "1.1.0"));
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets, version = "1.0.0" })).StatusCode);
        Assert.Equal(200, (int)(await h.Put(Tickets)).StatusCode);
        Assert.Equal(200, (int)(await h.Delete(Tickets)).StatusCode);
        List<CliEvent> current, legacy;
        lock (h.Events) current = [.. h.Events];
        lock (h.LegacyEvents) legacy = [.. h.LegacyEvents];
        Assert.Equal(["install", "update", "remove"], current.Select(e => e.Data!["action"]!.ToString()));
        Assert.All(current, e => Assert.Equal("console:extensions-changed", e.Type));
        Assert.All(legacy, e => Assert.Equal("dashboard:extensions-changed", e.Type));
        Assert.Equal(current.Select(e => JsonSerializer.Serialize(e.Data)), legacy.Select(e => JsonSerializer.Serialize(e.Data)));
        Assert.Equal(J($$"""{"action":"update","name":"{{Tickets}}","version":"1.1.0","id":"tickets","previousVersion":"1.0.0"}"""),
            JsonSerializer.Serialize(current[1].Data));
        Assert.Equal("admin:access", current[0].Audience?.Permission);
        Assert.Equal("admin:access", legacy[0].Audience?.Permission);
        // The audit log uses the new event names
        Assert.Equal(["console.plugin.install", "console.plugin.update", "console.plugin.remove"],
            h.Audit.Entries.Where(a => a.Event.EndsWith(".plugin.install") || a.Event.EndsWith(".plugin.update") || a.Event.EndsWith(".plugin.remove"))
                .Select(a => a.Event));
    }

    // ---------------------------------------------------------------------------------------------------- config provider

    [Fact]
    public async Task TheProvider_IsFoundUnderItsOldId_OverRest_TheConfigCommand_AndConfigChanged()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0", Config: Settings)], title: "Tickets");
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);

        var viaOld = await Json(await h.Get($"{ConfigApi}/dashboard-plugins"));
        Assert.Equal("console-plugins", viaOld["id"]!.GetValue<string>());
        Assert.Equal("Console plugins", viaOld["title"]!.GetValue<string>());
        Assert.Equal((await Json(await h.Get($"{ConfigApi}/console-plugins"))).ToJsonString(), viaOld.ToJsonString());
        var list = (await Json(await h.Get(ConfigApi)))["providers"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToList();
        Assert.Contains("console-plugins", list);
        Assert.DoesNotContain("dashboard-plugins", list);

        var patched = await h.Send(HttpMethod.Patch, $"{ConfigApi}/dashboard-plugins/tickets", new { changes = new { refreshSeconds = 45 } });
        Assert.Equal(200, (int)patched.StatusCode);
        Assert.Contains("refreshSeconds = 90", await h.Run("config set dashboard-plugins.tickets.refreshSeconds 90"));
        Assert.StartsWith("console-plugins.tickets  Tickets", await h.Run("config get dashboard-plugins.tickets"));
        Assert.Equal(J("""{"refreshSeconds":90}"""), (await Json(await h.Get($"{Base}/installed/{Tickets}/config")))["values"]!.ToJsonString());
        Assert.Contains("refreshSeconds", await h.Run("config reset dashboard-plugins.tickets.refreshSeconds"));
        List<CliEvent> changed;
        lock (h.ConfigEvents) changed = h.ConfigEvents.Where(e => e.Type == CliConfigConstants.ChangedEvent).ToList();
        Assert.Equal(3, changed.Count);
        Assert.All(changed, e => Assert.Equal("console-plugins", e.Data!["provider"]!.ToString()));
    }

    [Fact]
    public async Task TheHostsStoreSetForTheOldId_IsTheProvidersStore()
    {
        var store = new InMemoryConfigStore();
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0", Config: Settings)], title: "Tickets");
        var h = await StartAsync(net, configure: cli => cli.SetConfigStore(store, "dashboard-plugins"));
        Assert.Same(store, h.Service<CliConfigRegistry>().StoreOf("console-plugins"));
        Assert.Same(store, h.Service<CliConfigRegistry>().StoreOf("dashboard-plugins"));
        Assert.Equal(201, (int)(await h.Post(JsonNode.Parse($$$"""{"name":"{{{Tickets}}}","config":{"refreshSeconds":60}}""")!)).StatusCode);
        Assert.Equal(J("""{"refreshSeconds":60}"""), (await store.ReadAsync("console-plugins", "tickets")).ValuesToJson().ToJsonString());
    }

    [Fact]
    public async Task ValuesSavedUnderDashboardPlugins_AreCopiedToConsolePluginsOnce_TheOldValuesLeftInPlace()
    {
        var store = new InMemoryConfigStore();
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0", Config: Settings)], title: "Tickets");
        var dir = TempDir();
        var first = await StartAsync(net, dir, cli => cli.SetConfigStore(store));
        Assert.Equal(201, (int)(await first.Post(new { name = Tickets })).StatusCode);
        // As a server before the rename saved them
        await store.WriteAsync("dashboard-plugins", "tickets", new Dictionary<string, JsonNode?> { ["refreshSeconds"] = 120 });
        Assert.Equal(0, (await store.ReadAsync("console-plugins", "tickets")).Version);

        var logs = new LogList();
        var second = await StartAsync(net, dir, cli =>
        {
            cli.SetConfigStore(store);
            cli.Services.AddSingleton<ILoggerProvider>(logs);
        });
        await second.Service<CliConfigRegistry>().ReadyAsync();
        Assert.Equal(J("""{"refreshSeconds":120}"""), (await Json(await second.Get($"{Base}/installed/{Tickets}/config")))["values"]!.ToJsonString());
        Assert.Equal(J("""{"refreshSeconds":120}"""), (await store.ReadAsync("console-plugins", "tickets")).ValuesToJson().ToJsonString());
        Assert.Equal(J("""{"refreshSeconds":120}"""), (await store.ReadAsync("dashboard-plugins", "tickets")).ValuesToJson().ToJsonString());
        Assert.True(logs.Has("Information: [qcli-admin] copied the settings of Console plugin tickets from dashboard-plugins to console-plugins"),
            string.Join('\n', logs.Lines));

        // Reset under the new id: not copied again at the next start
        Assert.Contains("refreshSeconds", await second.Run("config reset console-plugins.tickets.refreshSeconds"));
        var third = await StartAsync(net, dir, cli => cli.SetConfigStore(store));
        await third.Service<CliConfigRegistry>().ReadyAsync();
        Assert.Equal(J("""{"refreshSeconds":30}"""), (await Json(await third.Get($"{Base}/installed/{Tickets}/config")))["values"]!.ToJsonString());
    }

    [Fact]
    public void TheRegistry_FindsAProviderByAnAlias_AndRefusesAnIdOrAliasAlreadyTaken()
    {
        var registry = new CliConfigRegistry();
        var provider = new ConsolePluginsConfigProvider();
        registry.Add(provider);
        Assert.Same(provider, registry.Find("console-plugins"));
        Assert.Same(provider, registry.Find("dashboard-plugins"));
        Assert.True(registry.Has("dashboard-plugins"));
        Assert.Throws<InvalidOperationException>(() => registry.Add(new ConsolePluginsConfigProvider()));
        Assert.Throws<InvalidOperationException>(() => registry.Add(new NamedProvider("dashboard-plugins")));
        Assert.Equal(["console-plugins"], registry.Providers.Select(p => p.Id));
    }

    private sealed class NamedProvider(string id) : ICliConfigProvider
    {
        public string Id => id;
        public string Title => id;

        public Task<IReadOnlyList<CliConfigSection>> GetSectionsAsync(CliConfigContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CliConfigSection>>([]);
    }

    // ---------------------------------------------------------------------------------------------------- data folder

    [Fact]
    public void Fresh_TheNewFolder_NothingCreated()
    {
        var dataDir = TempDir();
        Assert.Equal(Path.Combine(dataDir, "console-plugins"), ConsoleMarketplace.ResolvePluginsDir(dataDir));
        Assert.False(Directory.Exists(Path.Combine(dataDir, "console-plugins")));
    }

    [Fact]
    public void OnlyTheOldFolder_Renamed_WithOneLogLine()
    {
        var dataDir = TempDir();
        Directory.CreateDirectory(Path.Combine(dataDir, "dashboard-plugins"));
        File.WriteAllText(Path.Combine(dataDir, "dashboard-plugins", "installed.json"), """{"plugins":[]}""");
        var logs = new LogList();
        Assert.Equal(Path.Combine(dataDir, "console-plugins"), ConsoleMarketplace.ResolvePluginsDir(dataDir, logs));
        Assert.Equal("""{"plugins":[]}""", File.ReadAllText(Path.Combine(dataDir, "console-plugins", "installed.json")));
        Assert.False(Directory.Exists(Path.Combine(dataDir, "dashboard-plugins")));
        Assert.Equal([$"Information: [qcli-admin] moved the Console plugins folder {Path.Combine(dataDir, "dashboard-plugins")} to {Path.Combine(dataDir, "console-plugins")}"],
            logs.Lines);
    }

    [Fact]
    public void BothFolders_TheNewOneIsUsed_TheOldOneLeftAlone()
    {
        var dataDir = TempDir();
        Directory.CreateDirectory(Path.Combine(dataDir, "dashboard-plugins"));
        Directory.CreateDirectory(Path.Combine(dataDir, "console-plugins"));
        Assert.Equal(Path.Combine(dataDir, "console-plugins"), ConsoleMarketplace.ResolvePluginsDir(dataDir));
        Assert.True(Directory.Exists(Path.Combine(dataDir, "dashboard-plugins")));
    }

    [Fact]
    public async Task AServerStartedOnADataDirectoryOfTheOldVersion_LoadsItsInstalledPluginsFromTheMovedFolder()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"), title: "Tickets");
        var dataDir = TempDir();
        Task<Host> Boot() => StartAsync(net, setDir: false, configure: cli => cli.ConfigureServerPlugins(o => o.DataDir = dataDir));
        var first = await Boot();
        Assert.Equal(201, (int)(await first.Post(new { name = Tickets })).StatusCode);
        // What the old version left: the same files under the old folder name
        Directory.Move(Path.Combine(dataDir, "console-plugins"), Path.Combine(dataDir, "dashboard-plugins"));

        var second = await Boot();
        Assert.True(File.Exists(Path.Combine(dataDir, "console-plugins", "installed.json")));
        Assert.False(Directory.Exists(Path.Combine(dataDir, "dashboard-plugins")));
        var ids = (await Json(await second.Get($"{V1}/console/extensions")))["extensions"]!.AsArray().Select(e => e!["id"]!.GetValue<string>());
        Assert.Contains("tickets", ids);
        Assert.Equal(200, (int)(await second.Get("/qcli/modules/tickets/extension.js", auth: false)).StatusCode);
    }

    [Fact]
    public async Task AnExplicitDir_IsUsedAsGiven_EvenOneNamedDashboardPlugins()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"));
        var explicitDir = Path.Combine(TempDir(), "dashboard-plugins");
        var h = await StartAsync(net, explicitDir);
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);
        Assert.True(File.Exists(Path.Combine(explicitDir, "installed.json")));
        Assert.Equal(Path.GetFullPath(explicitDir), h.Service<ConsoleMarketplace>().Dir);
    }

    // ---------------------------------------------------------------------------------------------------- package names

    [Fact]
    public void IdDerivation_AndOfficialDetection()
    {
        foreach (var name in new[] { Jobs, LegacyJobs })
        {
            Assert.Equal("jobs", ConsoleMarketplace.OfficialModuleId(name));
            Assert.Equal("jobs", ConsoleMarketplace.PluginId(name, "other-id"));
        }
        Assert.Null(ConsoleMarketplace.OfficialModuleId("@acme/console-module-jobs"));
        Assert.Equal("tickets", ConsoleMarketplace.PluginId("@acme/console-module-tickets"));
        Assert.Equal("tickets", ConsoleMarketplace.PluginId("@acme/console-plugin-tickets"));
        Assert.Equal("tickets", ConsoleMarketplace.PluginId("@acme/cli-dashboard-tickets"));
        Assert.Equal([Jobs, LegacyJobs], ConsoleMarketplace.ModulePackageNames("jobs"));
        Assert.True(ConsoleMarketplace.SamePlugin(Jobs, LegacyJobs));
        Assert.True(ConsoleMarketplace.SamePlugin(LegacyJobs, Jobs));
        Assert.False(ConsoleMarketplace.SamePlugin(Jobs, "@qodalis/console-module-audit"));
        Assert.False(ConsoleMarketplace.SamePlugin("@acme/a", "@acme/b"));
        Assert.True(ConsoleMarketplace.IsConsoleKind("dashboard"));
        Assert.True(ConsoleMarketplace.IsConsoleKind("console"));
        Assert.False(ConsoleMarketplace.IsConsoleKind("server"));
    }

    [Fact]
    public void ModuleIdentity_FromABuildOfEitherPackageName()
    {
        IFileProvider Build(string? banner, string? packageJson)
        {
            var dir = TempDir();
            File.WriteAllText(Path.Combine(dir, "extension.js"), $"{banner}\nexport default {{}};");
            if (packageJson != null) File.WriteAllText(Path.Combine(dir, "package.json"), packageJson);
            return new PhysicalFileProvider(dir);
        }
        // The banner names the package whatever npm package carries the build
        Assert.Equal((Jobs, "2.0.0"), CliBuilder.ConsoleModuleIdentity(Build($"/*! {Jobs} 2.0.0 */", null)));
        Assert.Equal((LegacyJobs, "1.0.0"), CliBuilder.ConsoleModuleIdentity(Build($"/*! {LegacyJobs} 1.0.0 */", null)));
        // Without a banner: the package.json of a Console module under either name, nothing else
        Assert.Equal((Jobs, "2.0.0"), CliBuilder.ConsoleModuleIdentity(Build(null, $$"""{"name":"{{Jobs}}","version":"2.0.0"}""")));
        Assert.Equal((LegacyJobs, "1.0.0"), CliBuilder.ConsoleModuleIdentity(Build(null, $$"""{"name":"{{LegacyJobs}}","version":"1.0.0"}""")));
        Assert.Null(CliBuilder.ConsoleModuleIdentity(Build(null, """{"name":"@acme/other","version":"1.0.0"}""")));
    }

    [Fact]
    public async Task APageAddedInCodeFromEitherPackageName_IsAddedInCode_ForBothNames()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Jobs, V("1.0.0"), title: "Jobs", aliases: [LegacyJobs]);
        var h = await StartAsync(net, configure: cli => cli.AddConsoleExtension(new CliConsoleExtension
        {
            Id = "jobs", Title = "Jobs", Entry = "/qcli/modules/jobs/extension.js", Package = LegacyJobs, Version = "1.0.0",
        }));
        var item = (await Json(await h.Get($"{Base}/plugins")))["items"]!.AsArray().Single(i => i!["name"]!.GetValue<string>() == Jobs)!;
        Assert.Equal(J("""{"version":"1.0.0","source":"code"}"""), item["installed"]!.ToJsonString());
        var refused = await h.Post(new { name = Jobs });
        Assert.Equal(409, (int)refused.StatusCode);
        Assert.StartsWith("already added in code", (await Json(refused))["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task ARecordUnderTheOldName_IsOfferedTheUpdateToTheNewPackage_UpdatingReplacesTheRecordAndFolder()
    {
        var net = new FakeMarketplaceNet();
        // What an older marketplace listed: the old name
        net.Publish(LegacyJobs, V("1.0.0"), title: "Jobs");
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = LegacyJobs })).StatusCode);
        Assert.True(File.Exists(Path.Combine(h.Dir, "@qodalis+cli-dashboard-module-jobs", "1.0.0", "extension.js")));

        // The marketplace now: the new name, the old one an alias, the same version
        lock (net.Plugins) net.Plugins.Remove(LegacyJobs);
        net.Publish(Jobs, V("1.0.0"), title: "Jobs", aliases: [LegacyJobs]);
        var installed = Assert.Single((await Json(await h.Get($"{Base}/installed"))).AsArray())!;
        Assert.Equal((LegacyJobs, "1.0.0", "jobs", true),
            (installed["name"]!.GetValue<string>(), installed["version"]!.GetValue<string>(), installed["id"]!.GetValue<string>(), installed["updateAvailable"]!.GetValue<bool>()));
        var item = (await Json(await h.Get($"{Base}/plugins")))["items"]!.AsArray().Single(i => i!["name"]!.GetValue<string>() == Jobs)!;
        Assert.Equal(J("""{"version":"1.0.0","source":"marketplace"}"""), item["installed"]!.ToJsonString());
        Assert.True(item["updateAvailable"]!.GetValue<bool>());
        // Installing the new name while the old one is installed: it is the same plugin
        Assert.Equal(J($$"""{"error":"already installed: {{LegacyJobs}}@1.0.0"}"""), (await Json(await h.Post(new { name = Jobs }))).ToJsonString());
        // The update checker offers it
        var checkedResult = await Json(await h.Send(HttpMethod.Post, $"{V1}/updates/check"));
        var offered = Assert.Single(checkedResult["consolePlugins"]!.AsArray())!;
        Assert.Equal(("dashboard", Jobs, "1.0.0", "1.0.0", "marketplace"),
            (offered["kind"]!.GetValue<string>(), offered["name"]!.GetValue<string>(), offered["current"]!.GetValue<string>(),
                offered["latest"]!.GetValue<string>(), offered["source"]!.GetValue<string>()));

        lock (h.Events) h.Events.Clear();
        var updated = await h.Put(Uri.EscapeDataString(LegacyJobs));
        Assert.Equal(200, (int)updated.StatusCode);
        var plugin = (await Json(updated))["plugin"] ?? await Json(updated);
        Assert.Equal((Jobs, "1.0.0", "jobs"), (plugin["name"]!.GetValue<string>(), plugin["version"]!.GetValue<string>(), plugin["id"]!.GetValue<string>()));
        Assert.False(Directory.Exists(Path.Combine(h.Dir, "@qodalis+cli-dashboard-module-jobs")));
        Assert.True(File.Exists(Path.Combine(h.Dir, "@qodalis+console-module-jobs", "1.0.0", "extension.js")));
        var records = JsonNode.Parse(File.ReadAllText(Path.Combine(h.Dir, "installed.json")))!["plugins"]!.AsArray();
        Assert.Equal([(Jobs, "jobs")], records.Select(p => (p!["name"]!.GetValue<string>(), p["id"]!.GetValue<string>())));
        List<CliEvent> events;
        lock (h.Events) events = [.. h.Events];
        Assert.Equal(J($$"""{"action":"update","name":"{{Jobs}}","version":"1.0.0","id":"jobs","previousVersion":"1.0.0"}"""),
            JsonSerializer.Serialize(Assert.Single(events).Data));
        var after = Assert.Single((await Json(await h.Get($"{Base}/installed"))).AsArray())!;
        Assert.Equal((Jobs, false), (after["name"]!.GetValue<string>(), after["updateAvailable"]!.GetValue<bool>()));
        Assert.Empty((await Json(await h.Get($"{V1}/updates")))["consolePlugins"]!.AsArray());
        Assert.Equal(200, (int)(await h.Get("/qcli/modules/jobs/extension.js", auth: false)).StatusCode);
        // Either name finds it now
        Assert.Equal(200, (int)(await h.Get($"{Base}/installed/{Uri.EscapeDataString(LegacyJobs)}/config")).StatusCode);
    }

    // ---------------------------------------------------------------------------------------------------- updates, API, kind

    [Fact]
    public async Task Updates_BothListsInTheResult_TheSameItems_AFileWrittenBeforeTheRenameIsRead()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"));
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);
        net.Publish(Tickets, V("1.0.0", "1.1.0"));
        var checkedResult = await Json(await h.Send(HttpMethod.Post, $"{V1}/updates/check"));
        Assert.Single(checkedResult["consolePlugins"]!.AsArray());
        Assert.Equal(checkedResult["consolePlugins"]!.ToJsonString(), checkedResult["dashboardPlugins"]!.ToJsonString());

        var file = Path.Combine(TempDir(), "updates.json");
        var item = $$"""{"kind":"dashboard","name":"{{Tickets}}","package":"{{Tickets}}","title":"T","current":"1.0.0","latest":"1.1.0","source":"marketplace","updateAvailable":true,"canUpdate":true}""";
        File.WriteAllText(file, $$"""{"checkedAt":"2026-11-30T00:00:00.000Z","server":null,"dashboardPlugins":[{{item}}],"serverPlugins":[],"codePlugins":[]}""");
        var result = new UpdateChecker(new UpdateCheckerSources { ServerVersion = () => null, File = file }).Result();
        var read = Assert.Single(result.ConsolePlugins);
        Assert.Equal((Tickets, "1.1.0", "dashboard"), (read.Name, read.Latest, read.Kind));
        var json = JsonNode.Parse(JsonSerializer.Serialize(result))!;
        Assert.Equal(json["consolePlugins"]!.ToJsonString(), json["dashboardPlugins"]!.ToJsonString());
        Assert.Equal(1, result.Count);
    }

    [Fact]
    public async Task TheConsoleApi_ConsoleApiWinsOverDashboardApi_DashboardApiAloneStillCounts()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0", ConsoleApi: 2, DashboardApi: 1)]);
        net.Publish("@acme/cli-dashboard-reports", [new FakeVersion("1.0.0", ConsoleApi: 1, DashboardApi: 2)]);
        net.Publish("@acme/cli-dashboard-legacy", [new FakeVersion("1.0.0", DashboardApi: 2)]);
        var h = await StartAsync(net);
        Assert.Equal(J("""{"error":"needs Console API 2"}"""), (await Json(await h.Post(new { name = Tickets }))).ToJsonString());
        Assert.Equal(201, (int)(await h.Post(new { name = "@acme/cli-dashboard-reports" })).StatusCode);
        Assert.Equal(J("""{"error":"needs Console API 2"}"""), (await Json(await h.Post(new { name = "@acme/cli-dashboard-legacy" }))).ToJsonString());
        // The server asks the marketplace with the old query, which every marketplace understands
        Assert.Equal(200, (int)(await h.Get($"{Base}/plugins")).StatusCode);
        Assert.Contains(net.Calls, c => c.Contains("/plugins?") && c.Contains("kind=dashboard") && c.Contains("dashboardApi=1"));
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
    public async Task TheTerminal_EverySubCommandUnderBothNames()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0", "1.1.0"), title: "Tickets");
        var h = await StartAsync(net);
        var command = h.Service<ICliCommandRegistry>().FindProcessor("admin")!.Processors!.Single(p => p.Command == "console");
        Assert.Equal(["dashboard"], command.Aliases!);
        Assert.StartsWith($"Installed {Tickets}@1.0.0: the Console page \"Tickets\" (/x/tickets).", await h.Run($"admin dashboard install {Tickets}@1.0.0"));
        Assert.Contains($"1 Console plugin(s) from {Market}", await h.Run("admin console"));
        Assert.Equal(await h.Run("admin console list"), await h.Run("admin dashboard list"));
        Assert.Equal(await h.Run("admin console search tickets"), await h.Run("admin dashboard search tickets"));
        Assert.Equal(await h.Run($"admin console info {Tickets}"), await h.Run($"admin dashboard info {Tickets}"));
        Assert.Contains("1.1.0", await h.Run($"admin dashboard update {Tickets}"));
        Assert.Contains(Tickets, await h.Run($"admin dashboard remove {Tickets} --yes"));
        Assert.StartsWith("No Console plugins installed", await h.Run("admin console"));
    }

    [Fact]
    public async Task AProtectedServer_ChecksConsoleInstall_ForAdminDashboardInstallToo()
    {
        var (h, net, _, tokens) = await _servers.StartProtectedAsync(new()
        {
            ["viewer"] = ["admin:access", "commands:execute"],
            ["old"] = ["admin:access", "commands:execute", "dashboard:install"],
        });
        net.Publish(Tickets, V("1.0.0"));
        var registry = h.Service<ICliCommandRegistry>();
        var refused = await ConfigCommands.RunAsync(h.Client, registry, $"admin dashboard install {Tickets}", tokens["viewer"]);
        Assert.Equal(403, refused.Status);
        Assert.Contains("console:install", refused.Body.GetProperty("error").GetString());
        Assert.StartsWith($"Installed {Tickets}@1.0.0", (await ConfigCommands.RunAsync(h.Client, registry, $"admin dashboard install {Tickets}", tokens["old"])).Text);
    }
}
