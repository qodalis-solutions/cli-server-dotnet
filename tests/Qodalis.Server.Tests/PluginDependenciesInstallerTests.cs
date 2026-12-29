using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Restart;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugins;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>
/// Plugin dependencies in the server marketplace (admin plugin): the plan of install, update and remove, installing a
/// plugin with what it requires (dependencies first, each package's integrity checked), <c>dependencies: false</c>,
/// conflicts (409 <c>dependency-conflict</c>), uninstall and update protection (<c>has-dependents</c>,
/// <c>breaks-dependents</c>, <c>force</c>), the installed list's fields, the dependency graph and <c>admin plugins deps</c>.
/// </summary>
[Collection("ServerPlugins")]
public class PluginDependenciesInstallerTests : IAsyncLifetime
{
    private const string Base = ServerPluginMarketplace.ApiPath;
    private static readonly byte[] FixtureBytes = File.ReadAllBytes(ServerPluginsTests.FixtureDll);

    private readonly List<string> _dirs = [];
    private readonly List<IHost> _hosts = [];
    private readonly FakeServerMarketplaceNet _net = new();
    private readonly List<AuditEntry> _audit = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
        foreach (var dir in _dirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-deps-market-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private sealed class AuditList(List<AuditEntry> entries) : IAuditStore
    {
        public Task LogAsync(AuditEntry entry)
        {
            lock (entries) entries.Add(entry);
            return Task.CompletedTask;
        }

        public Task<List<AuditEntry>> GetEntriesAsync(AuditQueryOptions? options = null) => Task.FromResult(entries.ToList());

        public Task ClearAsync()
        {
            entries.Clear();
            return Task.CompletedTask;
        }
    }

    private sealed record Started(IHost Host, HttpClient Client, string Token, string DataDir)
    {
        public Task<(int Status, JsonNode? Body)> Send(HttpMethod method, string path, object? body = null) => SendAsync(Client, Token, method, path, body);

        public Task<(int Status, JsonNode? Body)> Get(string path) => Send(HttpMethod.Get, path);

        public async Task<string> Run(string line) =>
            (await ConfigCommands.PlainAsync(Client, Host.Services.GetRequiredService<ICliCommandRegistry>(), line, Token)).Text;

        public Task<(int ExitCode, string Text)> Plain(string line) =>
            ConfigCommands.PlainAsync(Client, Host.Services.GetRequiredService<ICliCommandRegistry>(), line, Token);

        public Task<Qodalis.Server.Tests.Helpers.OutputCommands.Result> Stream(string line, Func<JsonElement, object?>? answer = null) =>
            Qodalis.Server.Tests.Helpers.OutputCommands.StreamAsync(Client, Host.Services.GetRequiredService<ICliCommandRegistry>(), line, answer, Token);

        public JsonArray InstalledJson() =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(DataDir, QdServerPlugins.DirName, QdServerPlugins.InstalledFile)))!["plugins"]!.AsArray();
    }

    private async Task<Started> StartAsync(string? dataDir = null, Action<QdBuilder>? configure = null)
    {
        dataDir ??= TempDir();
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.ConfigureServerPlugins(o => o.DataDir = dataDir);
                configure?.Invoke(qd);
                qd.Services.AddSingleton<IAuditStore>(new AuditList(_audit));
                qd.AddAdmin(o =>
                {
                    o.Username = "admin";
                    o.Password = "pass";
                    o.JwtSecret = "server-marketplace-test-secret-long-enough-for-hmac";
                    o.Marketplace = new ConsoleMarketplaceOptions
                    {
                        Enabled = true,
                        Url = FakeServerMarketplaceNet.Market,
                        NuGetFeed = FakeServerMarketplaceNet.Feed,
                        Dir = Path.Combine(dataDir, "console-plugins"),
                        HttpHandler = _net,
                        Install = "verified",
                    };
                });
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseQodalisAdmin();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        _hosts.Add(host);
        await host.Services.GetRequiredService<QdServerPlugins>().StartupCheck.WaitAsync(TimeSpan.FromSeconds(10));
        var client = host.GetTestClient();
        var login = await client.PostAsJsonAsync("/api/v1/qd/auth/login", new { username = "admin", password = "pass" });
        var token = JsonNode.Parse(await login.Content.ReadAsStringAsync())!["token"]!.GetValue<string>();
        return new Started(host, client, token, dataDir);
    }

    private static async Task<(int Status, JsonNode? Body)> SendAsync(HttpClient client, string token, HttpMethod method, string path, object? body = null)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null) req.Content = JsonContent.Create(body);
        var res = await client.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        return ((int)res.StatusCode, string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text));
    }

    private static string J(JsonNode? node) => node?.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "null";

    /// <summary>The .NET package of a shop plugin: <c>contacts</c> -&gt; <c>Acme.Contacts</c>.</summary>
    private static string PackageOf(string name) => $"Acme.{char.ToUpperInvariant(name[0])}{name[1..]}";

    private sealed record Declared(string Version, string? Requires = null, string? Optional = null, string? RequiresCapability = null, string? Provides = null,
        bool Tampered = false, bool? AutoInstall = null);

    /// <summary>Publishes a plugin (the fixture's assembly as its package) whose versions declare dependencies in the marketplace's record.</summary>
    private void Publish(string name, params Declared[] versions)
    {
        var package = PackageOf(name);
        var records = new List<JsonObject>();
        foreach (var d in versions)
        {
            var bytes = FakeServerMarketplaceNet.Nupkg(package, d.Version, new() { [$"{package}.dll"] = FixtureBytes });
            _net.AddPackage(package, d.Version, bytes);
            var v = FakeServerMarketplaceNet.Version(d.Version, bytes, integrity: d.Tampered ? FakeServerMarketplaceNet.Sha512Of([1, 2, 3]) : null,
                autoInstall: d.AutoInstall);
            if (d.Requires != null) v["requires"] = JsonNode.Parse(d.Requires);
            if (d.Optional != null) v["optional"] = JsonNode.Parse(d.Optional);
            if (d.RequiresCapability != null) v["requiresCapability"] = JsonNode.Parse(d.RequiresCapability);
            if (d.Provides != null) v["provides"] = JsonNode.Parse(d.Provides);
            records.Add(v);
        }
        _net.Publish(name, package, records);
    }

    private void Shop()
    {
        Publish("contacts", new Declared("1.1.0"), new Declared("1.3.0"));
        Publish("media", new Declared("1.0.0"));
        Publish("smtp", new Declared("1.0.0", Provides: """["messaging.email"]"""));
        Publish("store", new Declared("1.0.0", Requires: """{"contacts":">=1.2","media":"*"}""", Optional: """{"search":"*"}"""),
            new Declared("2.0.0", Requires: """{"contacts":">=1.2"}"""));
        Publish("site", new Declared("1.0.0", Requires: """{"store":"^1.0"}"""));
        Publish("mailer", new Declared("1.0.0", RequiresCapability: """["messaging.email"]"""));
        Publish("orphan", new Declared("1.0.0", Requires: """{"nowhere":"*"}"""));
        Publish("secure", new Declared("1.0.0", Requires: """{"vault":"*"}"""));
        Publish("vault", new Declared("1.0.0", AutoInstall: false));
        Publish("gallery", new Declared("1.0.0", Requires: """{"media":"*","broken":"*"}"""));
        Publish("broken", new Declared("1.0.0", Tampered: true));
    }

    private static string Plan(string action, string name, string? version = null) =>
        $"{Base}/plan?action={action}&name={name}{(version != null ? $"&version={version}" : "")}";

    // ---------------------------------------------------------------- the plan

    [Fact]
    public async Task Plan_Install_WhatIsInstalledWithIt_NewestInRange_OptionalAndCapabilityNeeds_Conflicts()
    {
        Shop();
        var h = await StartAsync();
        var (status, plan) = await h.Get(Plan("install", "store"));
        Assert.Equal(200, status);
        Assert.Equal(
            """{"action":"install","ok":true,"plugin":{"name":"store","version":"2.0.0"},"install":[{"name":"contacts","package":"Acme.Contacts","version":"1.3.0","range":">=1.2","requiredBy":["store"]}],"update":[],"satisfied":[],"optional":[],"capabilities":[],"conflicts":[],"dependents":[]}""",
            J(plan));
        var (_, v1) = await h.Get(Plan("install", "store", "1.0.0"));
        Assert.Equal(["contacts", "media"], v1!["install"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()));
        Assert.Equal("""[{"name":"search","range":"*","installed":false}]""", J(v1["optional"]));

        var (_, mailer) = await h.Get(Plan("install", "mailer"));
        Assert.False(mailer!["ok"]!.GetValue<bool>());
        Assert.Equal(
            """[{"id":"messaging.email","kind":"capability","reason":"capability","message":"mailer needs a plugin that provides messaging.email: none is installed (the plugin store has: smtp)","requiredBy":["mailer"]}]""",
            J(mailer["conflicts"]));
        var (_, orphan) = await h.Get(Plan("install", "orphan"));
        Assert.Equal(
            """[{"id":"nowhere","kind":"requires","reason":"missing","range":"*","message":"orphan needs nowhere *: the plugin store has no such plugin","requiredBy":["orphan"]}]""",
            J(orphan!["conflicts"]));
        var (_, secure) = await h.Get(Plan("install", "secure"));
        Assert.Equal(("vault", "needs-setup"), (secure!["conflicts"]![0]!["id"]!.GetValue<string>(), secure["conflicts"]![0]!["reason"]!.GetValue<string>()));

        Assert.Equal(400, (await h.Get(Plan("nope", "store"))).Status);
        Assert.Equal(404, (await h.Get(Plan("remove", "store"))).Status);
        Assert.Equal(404, (await h.Get(Plan("update", "store"))).Status);
    }

    [Fact]
    public async Task Plan_APluginTheHostHas_SatisfiesARequirement_OutOfRangeItIsAConflict()
    {
        Shop();
        Publish("portal", new Declared("1.0.0", Requires: """{"users":">=1.0"}"""));
        Publish("newer", new Declared("1.0.0", Requires: """{"users":">=2"}"""));
        var h = await StartAsync(configure: qd =>
            qd.AddInstalledPlugin(new QdInstalledPlugin { Id = "Qodalis.Server.Plugin.Users", Name = "Users", Version = "1.0.0-beta.35" }));
        var (_, portal) = await h.Get(Plan("install", "portal"));
        Assert.True(portal!["ok"]!.GetValue<bool>());
        Assert.Equal("""[{"name":"users","version":"1.0.0-beta.35","range":">=1.0","source":"host"}]""", J(portal["satisfied"]));
        var (_, newer) = await h.Get(Plan("install", "newer"));
        Assert.Equal(
            """[{"id":"users","kind":"requires","reason":"incompatible","range":">=2","found":"1.0.0-beta.35","message":"newer needs users >=2: the host has 1.0.0-beta.35 (update it in code)","requiredBy":["newer"]}]""",
            J(newer!["conflicts"]));
    }

    // ---------------------------------------------------------------- installing with dependencies

    [Fact]
    public async Task Install_WhatItRequiresFirst_Auto_EachPackageChecked_LoadedInThatOrderAtTheNextStart()
    {
        Shop();
        var h = await StartAsync();
        var (status, body) = await h.Send(HttpMethod.Post, $"{Base}/installed", new { name = "store", version = "1.0.0" });
        Assert.Equal(202, status);
        Assert.Equal(("store", "1.0.0"), (body!["name"]!.GetValue<string>(), body["version"]!.GetValue<string>()));
        Assert.Equal("""{"contacts":">=1.2","media":"*"}""", J(body["requires"]));
        Assert.Equal("""{"search":"*"}""", J(body["optional"]));
        Assert.Equal("""[{"name":"contacts","version":"1.3.0"},{"name":"media","version":"1.0.0"},{"name":"store","version":"1.0.0"}]""", J(body["installed"]));
        Assert.Equal(["contacts:1.3.0:True", "media:1.0.0:True", "store:1.0.0:False"],
            h.InstalledJson().Select(r => $"{r!["name"]}:{r["version"]}:{r["auto"]?.GetValue<bool>() ?? false}"));
        Assert.Equal("""{"contacts":">=1.2","media":"*"}""", J(h.InstalledJson()[2]!["requires"]));
        Assert.Equal(["Install contacts 1.3.0 (required by store)", "Install media 1.0.0 (required by store)", "Install store 1.0.0"],
            h.Host.Services.GetRequiredService<IQdServerRestart>().Pending().Select(p => p.Description));
        Assert.Equal(["Acme.Contacts@1.3.0", "Acme.Media@1.0.0", "Acme.Store@1.0.0"], _audit.Select(a => a.Details));

        var next = await StartAsync(h.DataDir);
        var order = next.Host.Services.GetRequiredService<QdInstalledPlugins>().All.Where(p => p.Source == QdInstalledPlugin.MarketplaceSource).Select(p => p.Id);
        Assert.Equal(["Acme.Contacts", "Acme.Media", "Acme.Store"], order);
        Assert.DoesNotContain(next.Host.Services.GetRequiredService<QdServerPlugins>().States(),
            s => s.Status is QdServerPluginStatuses.NeedsDependencies or QdServerPluginStatuses.Failed);
        var (_, installed) = await next.Get($"{Base}/installed");
        var contacts = installed!.AsArray().Single(p => p!["name"]!.GetValue<string>() == "contacts")!;
        Assert.True(contacts["auto"]!.GetValue<bool>());
        Assert.Equal("""["store"]""", J(contacts["dependents"]));
        var store = installed.AsArray().Single(p => p!["name"]!.GetValue<string>() == "store")!;
        Assert.Equal(["requires:contacts:ok:1.3.0", "requires:media:ok:1.0.0", "optional:search:missing:"],
            store["dependencies"]!.AsArray().Select(d => $"{d!["kind"]}:{d["id"]}:{d["status"]}:{d["version"]?.GetValue<string>()}"));
    }

    [Fact]
    public async Task DependenciesFalse_InstallsThePluginAlone_ItNeedsItsDependenciesAtTheNextStart()
    {
        Shop();
        var h = await StartAsync();
        var (status, body) = await h.Send(HttpMethod.Post, $"{Base}/installed", new { name = "store", dependencies = false });
        Assert.Equal(202, status);
        Assert.Equal("""[{"name":"store","version":"2.0.0"}]""", J(body!["installed"]));
        Assert.Equal(["store"], h.InstalledJson().Select(r => r!["name"]!.GetValue<string>()));
        var next = await StartAsync(h.DataDir);
        var (_, installed) = await next.Get($"{Base}/installed");
        var store = Assert.Single(installed!.AsArray())!;
        Assert.Equal(("store", "needs-dependencies"), (store["name"]!.GetValue<string>(), store["status"]!.GetValue<string>()));
        Assert.Equal(("contacts", "missing"), (store["dependencies"]![0]!["id"]!.GetValue<string>(), store["dependencies"]![0]!["status"]!.GetValue<string>()));
        var record = h.InstalledJson()[0]!;
        Assert.Equal("needs-dependencies", record["status"]!.GetValue<string>());
        Assert.Equal(("contacts", "missing"), (record["unmetDependencies"]![0]!["id"]!.GetValue<string>(), record["unmetDependencies"]![0]!["status"]!.GetValue<string>()));
        Assert.Equal(400, (await h.Send(HttpMethod.Post, $"{Base}/installed", new { name = "x", dependencies = "no" })).Status);
        Assert.Equal("invalid dependencies (true or false)", (await h.Send(HttpMethod.Post, $"{Base}/installed", new { name = "x", dependencies = "no" })).Body!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task AConflict_RefusesTheInstall_409DependencyConflictWithThePlan_NothingIsInstalled()
    {
        Shop();
        var h = await StartAsync();
        var (status, body) = await h.Send(HttpMethod.Post, $"{Base}/installed", new { name = "orphan" });
        Assert.Equal(409, status);
        Assert.Equal("dependency conflict: orphan needs nowhere *: the plugin store has no such plugin", body!["error"]!.GetValue<string>());
        Assert.Equal("dependency-conflict", body["code"]!.GetValue<string>());
        Assert.False(body["plan"]!["ok"]!.GetValue<bool>());
        Assert.Equal(("nowhere", "missing"), (body["plan"]!["conflicts"]![0]!["id"]!.GetValue<string>(), body["plan"]!["conflicts"]![0]!["reason"]!.GetValue<string>()));
        Assert.Empty(h.Host.Services.GetRequiredService<IQdServerRestart>().Pending());
    }

    [Fact]
    public async Task ADependencyThatFailsItsIntegrityCheck_StopsTheInstall_SayingWhatWasInstalledBeforeIt()
    {
        Shop();
        var h = await StartAsync();
        var (status, body) = await h.Send(HttpMethod.Post, $"{Base}/installed", new { name = "gallery" });
        Assert.Equal(502, status);
        Assert.Equal(
            """{"error":"broken (required by gallery): integrity mismatch: Acme.Broken@1.0.0; installed before it: media@1.0.0","code":"dependency-failed","failed":"broken","installed":[{"name":"media","version":"1.0.0"}]}""",
            J(body));
        Assert.Equal(["media"], h.InstalledJson().Select(r => r!["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task UpdatesAnInstalledDependencyOutOfRange_ToTheNewestVersionInRange()
    {
        Shop();
        var h = await StartAsync();
        Assert.Equal(202, (await h.Send(HttpMethod.Post, $"{Base}/installed", new { name = "contacts", version = "1.1.0" })).Status);
        var (_, plan) = await h.Get(Plan("install", "store"));
        Assert.Equal("""[{"name":"contacts","package":"Acme.Contacts","version":"1.3.0","from":"1.1.0","range":">=1.2","requiredBy":["store"]}]""", J(plan!["update"]));
        var (_, body) = await h.Send(HttpMethod.Post, $"{Base}/installed", new { name = "store" });
        Assert.Equal("""[{"name":"contacts","version":"1.3.0"},{"name":"store","version":"2.0.0"}]""", J(body!["installed"]));
        // Installed by hand first: not marked as a dependency
        Assert.Equal(["contacts:1.3.0:False", "store:2.0.0:False"],
            h.InstalledJson().Select(r => $"{r!["name"]}:{r["version"]}:{r["auto"]?.GetValue<bool>() ?? false}"));
    }

    // ---------------------------------------------------------------- protecting dependents

    [Fact]
    public async Task Remove_RefusedWhileAPluginRequiresIt_409HasDependents_UnlessForce()
    {
        Shop();
        var h = await StartAsync();
        Assert.Equal(202, (await h.Send(HttpMethod.Post, $"{Base}/installed", new { name = "store" })).Status);
        var (_, plan) = await h.Get(Plan("remove", "contacts"));
        Assert.Equal(
            """{"action":"remove","ok":false,"plugin":{"name":"contacts","version":"1.3.0"},"install":[],"update":[],"satisfied":[],"optional":[],"capabilities":[],"conflicts":[],"dependents":[{"name":"store","version":"2.0.0","range":">=1.2"}]}""",
            J(plan));
        var (status, refused) = await h.Send(HttpMethod.Delete, $"{Base}/installed/contacts");
        Assert.Equal(409, status);
        Assert.Equal(
            """{"error":"has dependents: store require contacts (force to remove it anyway)","code":"has-dependents","dependents":[{"name":"store","version":"2.0.0","range":">=1.2"}]}""",
            J(refused));
        Assert.Equal(400, (await h.Send(HttpMethod.Delete, $"{Base}/installed/contacts?force=nope")).Status);
        Assert.Equal(202, (await h.Send(HttpMethod.Delete, $"{Base}/installed/contacts?force=true")).Status);
        Assert.Equal(["store"], h.InstalledJson().Select(r => r!["name"]!.GetValue<string>()));
        // Nothing requires store
        Assert.Equal(202, (await h.Send(HttpMethod.Delete, $"{Base}/installed/store")).Status);
    }

    [Fact]
    public async Task ACapabilityOnlyItProvides_ProtectsItToo()
    {
        Shop();
        var h = await StartAsync();
        Assert.Equal(202, (await h.Send(HttpMethod.Post, $"{Base}/installed", new { name = "smtp" })).Status);
        Assert.Equal(202, (await h.Send(HttpMethod.Post, $"{Base}/installed", new { name = "mailer" })).Status);
        var (status, body) = await h.Send(HttpMethod.Delete, $"{Base}/installed/smtp");
        Assert.Equal(409, status);
        Assert.Equal("""[{"name":"mailer","version":"1.0.0","range":"*"}]""", J(body!["dependents"]));
    }

    [Fact]
    public async Task Update_RefusedWhenItLeavesADependentsRange_409BreaksDependents_UnlessForce()
    {
        Shop();
        var h = await StartAsync();
        Assert.Equal(202, (await h.Send(HttpMethod.Post, $"{Base}/installed", new { name = "site" })).Status);
        Assert.Equal(["contacts:1.3.0", "media:1.0.0", "store:1.0.0", "site:1.0.0"], h.InstalledJson().Select(r => $"{r!["name"]}:{r["version"]}"));
        var (_, plan) = await h.Get(Plan("update", "store"));
        Assert.False(plan!["ok"]!.GetValue<bool>());
        Assert.Equal("""{"name":"store","version":"2.0.0"}""", J(plan["plugin"]));
        Assert.Equal("""[{"name":"contacts","version":"1.3.0","range":">=1.2","source":"marketplace"}]""", J(plan["satisfied"]));
        Assert.Equal("""[{"name":"site","version":"1.0.0","range":"^1.0"}]""", J(plan["dependents"]));
        Assert.Equal("""[{"id":"site","kind":"dependent","reason":"breaks-dependent","range":"^1.0","found":"2.0.0","message":"site needs store ^1.0, not 2.0.0"}]""",
            J(plan["conflicts"]));
        var (status, refused) = await h.Send(HttpMethod.Put, $"{Base}/installed/store", new { });
        Assert.Equal(409, status);
        Assert.Equal(("breaks-dependents", false), (refused!["code"]!.GetValue<string>(), refused["plan"]!["ok"]!.GetValue<bool>()));
        Assert.Equal(400, (await h.Send(HttpMethod.Put, $"{Base}/installed/store", new { force = "yes" })).Status);
        var (forcedStatus, forced) = await h.Send(HttpMethod.Put, $"{Base}/installed/store", new { force = true });
        Assert.Equal(202, forcedStatus);
        Assert.Equal(("2.0.0", "1.0.0", true), (forced!["version"]!.GetValue<string>(), forced["previousVersion"]!.GetValue<string>(), forced["auto"]!.GetValue<bool>()));
        Assert.Equal("""[{"name":"store","version":"2.0.0"}]""", J(forced["installed"]));
    }

    // ---------------------------------------------------------------- the graph and the commands

    [Fact]
    public async Task TheGraph_NodesCodeMarketplaceHostMissing_EdgesWithTheirStatus_TheInstalledListFields_AndAdminPluginsDeps()
    {
        var log = new List<string>();
        var h = await StartAsync(configure: qd => qd
            .AddInstalledPlugin(new QdInstalledPlugin { Id = "Qodalis.Server.Plugin.Contacts", Name = "Contacts", Version = "1.3.0" })
            .AddPlugin(new DepsEntry(log, "store") { Requires = new Dictionary<string, string> { ["contacts"] = ">=1.2" }, Optional = new Dictionary<string, string> { ["search"] = "*" } }, id: "store")
            .AddPlugin(new DepsEntry(log, "mailer") { RequiresCapability = ["messaging.email"] }, id: "mailer")
            .AddPlugin(new DepsEntry(log, "users") { Provides = ["auth"] }, id: "users")
            .AddPlugin(new DepsEntry(log, "users-efcore") { Requires = new Dictionary<string, string> { ["users"] = "before:*" } }, id: "users-efcore"));
        var version = QdInstalledPlugin.FromAssembly(typeof(DepsEntry).Assembly).Version!;
        var package = typeof(DepsEntry).Assembly.GetName().Name!;
        var (status, graph) = await h.Get("/api/v1/qd/plugins/dependencies");
        Assert.Equal(200, status);
        JsonNode Node(string id) => graph!["nodes"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == id)!;
        Assert.Equal($$"""{"id":"store","package":"{{package}}","version":"{{version}}","status":"loaded","source":"code","provides":["store"]}""", J(Node("store")));
        Assert.Equal("""["users","auth"]""", J(Node("users")["provides"]));
        Assert.Equal("""{"id":"contacts","package":"Qodalis.Server.Plugin.Contacts","version":"1.3.0","status":"loaded","source":"host","provides":["contacts"]}""", J(Node("contacts")));
        Assert.Equal("needs-dependencies", Node("mailer")["status"]!.GetValue<string>());
        Assert.Equal("""{"id":"search","status":"missing","provides":[]}""", J(Node("search")));
        Assert.Equal("""{"id":"messaging.email","status":"missing","provides":[]}""", J(Node("messaging.email")));
        var edges = graph!["edges"]!.AsArray().Select(J).ToList();
        Assert.Contains("""{"from":"store","to":"contacts","kind":"requires","range":">=1.2","status":"ok","version":"1.3.0"}""", edges);
        Assert.Contains("""{"from":"store","to":"search","kind":"optional","range":"*","status":"missing","message":"needs search: not installed"}""", edges);
        Assert.Contains("""{"from":"mailer","to":"messaging.email","kind":"capability","capability":"messaging.email","status":"missing","message":"needs a plugin that provides messaging.email: none is installed"}""", edges);
        Assert.Contains($$"""{"from":"users-efcore","to":"users","kind":"requires","range":"*","order":"before","status":"ok","version":"{{version}}"}""", edges);

        // the installed list carries the new fields; every item has its pluginId, a host package its dependents
        var (_, installed) = await h.Get("/api/v1/qd/plugins/installed");
        var items = installed!.AsArray().Select(p => p!.AsObject()).ToList();
        var contacts = items.Single(p => p["id"]!.GetValue<string>() == "Qodalis.Server.Plugin.Contacts");
        Assert.Equal(("contacts", """["store"]"""), (contacts["pluginId"]!.GetValue<string>(), J(contacts["dependents"])));
        Assert.Equal("qodalis-server", items.Single(p => p["id"]!.GetValue<string>() == "Qodalis.Server")["pluginId"]!.GetValue<string>());
        Assert.All(items, p => Assert.Equal(JsonValueKind.String, p["pluginId"]!.GetValueKind()));
        // One listing per package: the tests' assembly is described by its first plugin listed (mailer, listed when it was found blocked)
        var mine = items.Single(p => p["id"]!.GetValue<string>() == package);
        Assert.Equal(("mailer", "needs-dependencies", """["messaging.email"]"""),
            (mine["pluginId"]!.GetValue<string>(), mine["status"]!.GetValue<string>(), J(mine["requiresCapability"])));

        // admin plugins deps
        Assert.Equal(string.Join('\n', $"store {version}", "Status: loaded", "Source: code", "Required by: none",
            "Dependency | Kind | Status | Detail", "contacts >=1.2 | requires | ok | 1.3.0",
            "search | optional | missing | needs search: not installed"), await h.Run("admin plugins deps store"));
        Assert.Equal(string.Join('\n', $"users {version}", "Status: loaded", "Source: code", "Required by: users-efcore", "Requires nothing."),
            await h.Run("admin plugins deps users"));
        var all = await h.Run("admin plugins deps");
        Assert.Contains("store", all);
        Assert.Contains("users-efcore", all);
        Assert.Contains("\n1 plugin(s) need other plugins: mailer: messaging.email (missing)", all);
        var registry = h.Host.Services.GetRequiredService<ICliCommandRegistry>();
        var unknown = await ConfigCommands.RunAsync(h.Client, registry, "admin plugins deps nope", h.Token);
        Assert.Equal("Error: unknown plugin: nope (admin plugins deps lists them)", unknown.Text);
        Assert.Equal((1, "error"), (unknown.Body.GetProperty("exitCode").GetInt32(), unknown.Body.GetProperty("outputs")[0].GetProperty("style").GetString()));
        var two = await ConfigCommands.RunAsync(h.Client, registry, "admin plugins deps a b", h.Token);
        Assert.Equal(("Error: name one plugin: admin plugins deps [id]", 1), (two.Text, two.Body.GetProperty("exitCode").GetInt32()));
        Assert.Equal(0, (await ConfigCommands.RunAsync(h.Client, registry, "admin plugins deps store", h.Token)).Body.GetProperty("exitCode").GetInt32());
        var json = JsonNode.Parse(await h.Run("admin plugins deps users --json"))!;
        Assert.Equal(("users", """["users-efcore"]"""), (json["node"]!["id"]!.GetValue<string>(), J(json["dependents"])));
    }

    [Fact]
    public async Task AdminPluginsInstall_WithThePluginsItRequires_NoDeps_RemoveAndUpdateRefuseWithoutForce()
    {
        Shop();
        var h = await StartAsync();
        // The plan first (other plugins come with it), then the install (a request that cannot answer goes ahead: default yes)
        var store = (await h.Run("admin plugins install store@1.0.0")).Split('\n');
        Assert.Equal(["Plugin | Action | Version | From | Detail", "store | install | 1.0.0 |  | "], store[..2]);
        Assert.Contains(store, l => l.StartsWith("contacts | install | 1.3.0 |  | required by store (", StringComparison.Ordinal));
        Assert.Contains(store, l => l.StartsWith("media | install | 1.0.0 |  | required by ", StringComparison.Ordinal));
        Assert.Equal(["Installed store: Acme.Store@1.0.0.", "With the plugins it requires: contacts 1.3.0, media 1.0.0.",
            "Restart required: Restart the server to apply it: admin restart (or the Console).", "Restart: admin restart"], store[^4..]);
        Assert.Equal(string.Join('\n', "Installed site: Acme.Site@1.0.0.", "Not installed with it (--no-deps): store.",
            "Restart required: Restart the server to apply it: admin restart (or the Console).", "Restart: admin restart"),
            await h.Run("admin plugins install site --no-deps"));
        Assert.Equal("Error: dependency conflict: orphan needs nowhere *: the plugin store has no such plugin\nInstall it alone with --no-deps (it then waits for its dependencies).",
            await h.Run("admin plugins install orphan"));
        Assert.Equal("Error: has dependents: store require contacts (force to remove it anyway)", await h.Run("admin plugins remove contacts"));
        Assert.Equal("Error: breaks dependents: site needs store ^1.0, not 2.0.0 (force to update anyway)", await h.Run("admin plugins update store"));
        Assert.Contains("Updated store from 1.0.0 to 2.0.0.", await h.Run("admin plugins update store --force"));
        Assert.Contains("Removed contacts", await h.Run("admin plugins remove contacts --force"));
    }

    // ---------------------------------------------------------------- output v2: the plan, --dry-run, the confirms

    private static readonly string[] PlanHeader = ["Plugin | Action | Version | From | Detail"];

    [Fact]
    public async Task DryRun_ThePlanOnly_NothingChanged()
    {
        Shop();
        var h = await StartAsync();
        var (exit, text) = await h.Plain("admin plugins install store@1.0.0 --dry-run");
        var lines = text.Split('\n');
        Assert.Equal(0, exit);
        Assert.Equal([.. PlanHeader, "store | install | 1.0.0 |  | "], lines[..2]);
        Assert.Contains(lines, l => l.StartsWith("contacts | install | 1.3.0 |  | required by store (>=1.2)", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("search | optional |  |  | not installed (*)", StringComparison.Ordinal));
        Assert.Equal("The plan can be carried out: Nothing was changed (--dry-run).", lines[^1]);
        Assert.Equal(0, (await h.Get($"{Base}/installed")).Body!.AsArray().Count);

        // the plugin alone: the table anyway
        Assert.Equal((0, string.Join('\n', PlanHeader[0], "smtp | install | 1.0.0 |  | ", "The plan can be carried out: Nothing was changed (--dry-run).")),
            await h.Plain("admin plugins install smtp --dry-run"));
        var v2 = await h.Stream("admin plugins install smtp --dry-run");
        var table = Assert.IsType<TableOutput>(v2.Blocks[0]);
        Assert.Equal(("action", "status", "info"), (table.Columns![1].Key, table.Columns[1].Type, table.Columns[1].Tones!["install"]));
        Assert.Equal(("info", "The plan can be carried out"), (Assert.IsType<CalloutOutput>(v2.Blocks[1]).Tone, ((CalloutOutput)v2.Blocks[1]).Title));

        var orphan = await h.Plain("admin plugins install orphan --dry-run");
        Assert.Equal(1, orphan.ExitCode);
        Assert.Contains("\nnowhere | conflict |  |  | ", orphan.Text);
        Assert.Matches(@"\nThe plan cannot be carried out as is: .*nowhere", orphan.Text);

        var json = JsonNode.Parse((await h.Plain("admin plugins install store@1.0.0 --dry-run --json")).Text)!;
        Assert.Equal(("install", true, "store"), (json["action"]!.GetValue<string>(), json["ok"]!.GetValue<bool>(), json["plugin"]!["name"]!.GetValue<string>()));
        Assert.Equal(1, (await h.Plain("admin plugins install orphan --dry-run --json")).ExitCode);
        Assert.Equal((0, "Installed alone (--no-deps): nothing else is installed with it. Nothing was changed (--dry-run)."),
            await h.Plain("admin plugins install store --no-deps --dry-run"));
        Assert.Equal(0, (await h.Get($"{Base}/installed")).Body!.AsArray().Count);
    }

    [Fact]
    public async Task DryRun_RemoveWithDependents_AndUpdate()
    {
        Shop();
        var h = await StartAsync();
        await h.Run("admin plugins install store@1.0.0");
        var remove = await h.Plain("admin plugins remove contacts --dry-run");
        Assert.Equal(1, remove.ExitCode);
        Assert.Contains("\nstore | requires it | 1.0.0 |  | >=1.2\n", remove.Text);
        Assert.EndsWith("The plan cannot be carried out as is: Installed plugins require it: store (>=1.2); --force removes it anyway.", remove.Text);
        var update = await h.Plain("admin plugins update store --dry-run");
        Assert.Equal(0, update.ExitCode);
        Assert.StartsWith($"{PlanHeader[0]}\nstore | update | 2.0.0 | 1.0.0 | ", update.Text);
        Assert.Equal((1, "Error: not installed: nope"), await h.Plain("admin plugins remove nope --dry-run"));
    }

    [Fact]
    public async Task Install_Confirms_WithADefaultYes_DeclinedInstallsNothing()
    {
        Shop();
        var h = await StartAsync();
        var declined = await h.Stream("admin plugins install store@1.0.0", _ => false);
        var prompt = Assert.Single(declined.Prompts);
        Assert.Equal(("Install store 1.0.0 with 2 other plugin(s)?", true), (prompt.GetProperty("message").GetString(), prompt.GetProperty("default").GetBoolean()));
        Assert.Equal(0, declined.ExitCode);
        Assert.StartsWith(PlanHeader[0], declined.Text);
        Assert.EndsWith("\nNot installed.", declined.Text);
        Assert.Equal(0, (await h.Get($"{Base}/installed")).Body!.AsArray().Count);

        // alone: no table, still asked; --yes does not ask
        var alone = await h.Stream("admin plugins install smtp", _ => true);
        Assert.Equal("Install smtp 1.0.0?", Assert.Single(alone.Prompts).GetProperty("message").GetString());
        var progress = Assert.IsType<ProgressOutput>(alone.Blocks[0]);
        Assert.Equal(("progress-1", "Installed smtp: Acme.Smtp@1.0.0."), (progress.Id, progress.Label));
        var json = JsonNode.Parse((await h.Plain("admin plugins install media --yes --json")).Text)!;
        Assert.Equal(("media", true), (json["name"]!.GetValue<string>(), json["restartRequired"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task Update_Confirms_WithADefaultYes()
    {
        Shop();
        var h = await StartAsync();
        await h.Run("admin plugins install store@1.0.0");
        var declined = await h.Stream("admin plugins update store", _ => false);
        Assert.Equal("Update store from 1.0.0 to 2.0.0?", Assert.Single(declined.Prompts).GetProperty("message").GetString());
        Assert.EndsWith("Not updated.", declined.Text);
        var json = JsonNode.Parse((await h.Plain("admin plugins update store --json")).Text)!;
        Assert.Equal(("2.0.0", "1.0.0"), (json["version"]!.GetValue<string>(), json["previousVersion"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Remove_Confirms_WithoutADefault()
    {
        Shop();
        var h = await StartAsync();
        await h.Run("admin plugins install smtp");
        var declined = await h.Stream("admin plugins remove smtp", _ => false);
        var prompt = Assert.Single(declined.Prompts);
        Assert.Equal("Remove the server plugin smtp 1.0.0?", prompt.GetProperty("message").GetString());
        Assert.False(prompt.TryGetProperty("default", out _));
        Assert.Equal((0, "Not removed."), (declined.ExitCode, declined.Text));
        Assert.Equal((1, "This command needs an answer (Remove the server plugin smtp 1.0.0?). Run it in an interactive terminal, or pass --yes"),
            await h.Plain("admin plugins remove smtp"));
        var json = JsonNode.Parse((await h.Plain("admin plugins remove smtp -y --json")).Text)!;
        Assert.Equal("smtp", json["name"]!.GetValue<string>());
        Assert.Equal((1, "Error: not installed: smtp"), await h.Plain("admin plugins remove smtp --yes"));
    }
}
