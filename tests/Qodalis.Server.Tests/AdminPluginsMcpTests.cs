using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Models;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugins;
using Qodalis.Server.Security;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Tests;

/// <summary>
/// The plugin tools of the admin plugin (<c>plugins_*</c>): the plugin store, the plan, install, update, remove and the settings of a plugin, as tools the
/// assistant and the MCP endpoint share. Each tool calls the service its <c>admin plugins</c> command uses; the plugin store and the NuGet feed are in-memory fakes.
/// </summary>
[Collection("ServerPlugins")]
public class AdminPluginsMcpTests : IAsyncLifetime
{
    private const string Fixture = ServerPluginsTests.FixturePackage;
    private static readonly byte[] FixtureBytes = File.ReadAllBytes(ServerPluginsTests.FixtureDll);
    private static readonly string[] Nine =
    [
        "plugins_search", "plugins_info", "plugins_installed", "plugins_plan", "plugins_install", "plugins_update", "plugins_remove", "plugins_settings_get",
        "plugins_settings_set",
    ];

    private readonly List<string> _dirs = [];
    private readonly List<IHost> _hosts = [];
    private readonly FakeServerMarketplaceNet _net = new();
    private static readonly QdPrincipal Root = new("root", "root", ["*"], "s1");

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

    private sealed record Started(IHost Host, ServerPluginMarketplace Market, IQdTools Tools);

    /// <summary>The fixture published as <c>fixture</c> 1.0.0 and 1.1.0, and <c>jobs</c>, which needs a server nobody has.</summary>
    private void Seed()
    {
        var dep = FakeServerMarketplaceNet.Nupkg("Acme.Dep", "2.0.0", new() { ["Acme.Dep.dll"] = [1, 2, 3], ["Qodalis.Server.Abstractions.dll"] = [9, 9] });
        _net.AddPackage("Acme.Dep", "2.0.0", dep);
        byte[] Package(string version) => FakeServerMarketplaceNet.Nupkg(Fixture, version,
            new() { [$"{Fixture}.dll"] = FixtureBytes, [$"{Fixture}.xml"] = "<doc/>"u8.ToArray() },
            [("Qodalis.Server", "[1.0.0-beta.1, )"), ("Acme.Dep", "[2.0.0, 3.0.0)"), ("Microsoft.Extensions.Logging.Abstractions", "10.0.0")]);
        var v1 = Package("1.0.0");
        var v11 = Package("1.1.0");
        _net.AddPackage(Fixture, "1.0.0", v1);
        _net.AddPackage(Fixture, "1.1.0", v11);
        JsonArray Deps() => [new JsonObject { ["id"] = "Acme.Dep", ["version"] = "2.0.0", ["integrity"] = FakeServerMarketplaceNet.Sha512Of(dep) }];
        _net.Publish("fixture", Fixture, [FakeServerMarketplaceNet.Version("1.0.0", v1, null, Deps()), FakeServerMarketplaceNet.Version("1.1.0", v11, null, Deps())]);
        _net.Publish("jobs", "Acme.Jobs", [FakeServerMarketplaceNet.Version("2.0.0", [1], ">=99.0.0")]);
        // A small shop: store requires contacts ^1.2 and media
        void Shop(string name, string[] versions, string? requires = null)
        {
            var package = $"Acme.{char.ToUpperInvariant(name[0])}{name[1..]}";
            var records = new List<JsonObject>();
            foreach (var version in versions)
            {
                var bytes = FakeServerMarketplaceNet.Nupkg(package, version, new() { [$"{package}.dll"] = FixtureBytes });
                _net.AddPackage(package, version, bytes);
                var v = FakeServerMarketplaceNet.Version(version, bytes);
                if (requires != null) v["requires"] = JsonNode.Parse(requires);
                records.Add(v);
            }
            _net.Publish(name, package, records);
        }
        Shop("contacts", ["1.3.0", "2.0.0"]);
        Shop("media", ["1.0.0"]);
        Shop("store", ["1.0.0"], """{"contacts":"^1.2","media":"*"}""");
    }

    private async Task<Started> ShopAsync()
    {
        var h = await StartAsync();
        var installed = await h.Tools.CallAsync(Root, "plugins_install", Args(new { name = "store" }));
        Assert.False(installed.IsError, installed.Text);
        return h;
    }

    private static IEnumerable<string> RowsOf(QdToolPreview? p) => Tables(p).SelectMany(t => t.Rows).Select(r => $"{r[0]}:{r[1]}");

    [Fact]
    public async Task An_install_with_withDependencies_false_lists_only_the_plugin_and_says_which_dependencies_are_left_out()
    {
        var h = await StartAsync();
        var withThem = await h.Tools.PreviewAsync(Root, "plugins_install", Args(new { name = "store" }));
        Assert.Contains("contacts:install", RowsOf(withThem));
        Assert.Contains("media:install", RowsOf(withThem));
        var alone = await h.Tools.PreviewAsync(Root, "plugins_install", Args(new { name = "store", withDependencies = false }));
        Assert.Equal(["store:install"], RowsOf(alone));
        var note = Callouts(alone).Single(c => c.Value.Contains("withDependencies is false"));
        Assert.Matches(@"left out: .*contacts 1\.3\.0.*media 1\.0\.0", note.Value);
        Assert.DoesNotContain(Callouts(alone), c => c.Tone == "danger");
    }

    [Fact]
    public async Task An_update_that_breaks_a_dependent_is_refused_in_the_preview_and_with_force_it_is_previewed_as_it_will_happen()
    {
        var h = await ShopAsync();
        var plain = await h.Tools.PreviewAsync(Root, "plugins_update", Args(new { name = "contacts", version = "2.0.0" }));
        Assert.Contains(Callouts(plain), c => c.Tone == "danger");
        var forced = await h.Tools.PreviewAsync(Root, "plugins_update", Args(new { name = "contacts", version = "2.0.0", force = true }));
        Assert.DoesNotContain(Callouts(forced), c => c.Tone == "danger");
        var note = Callouts(forced).Single(c => c.Value.StartsWith("force is true"));
        Assert.Contains("updated anyway", note.Value);
        Assert.Contains("store waits for its dependencies", note.Value);
        Assert.Contains(Callouts(forced), c => c.Title == "Restart required");
    }

    [Fact]
    public async Task A_removal_that_dependents_require_is_refused_in_the_preview_and_with_force_it_names_them()
    {
        var h = await ShopAsync();
        var plain = await h.Tools.PreviewAsync(Root, "plugins_remove", Args(new { name = "contacts" }));
        Assert.Contains(Callouts(plain), c => c.Tone == "danger");
        var forced = await h.Tools.PreviewAsync(Root, "plugins_remove", Args(new { name = "contacts", force = true }));
        Assert.DoesNotContain(Callouts(forced), c => c.Tone == "danger");
        var note = Callouts(forced).Single(c => c.Value.StartsWith("force is true"));
        Assert.Contains("store requires contacts", note.Value);
        Assert.Contains("removed anyway", note.Value);
    }

    private static QdStoredConfigProvider DemoSettings(string id = "demo") => new(new QdStoredConfigProviderOptions
    {
        Id = id,
        Title = "Demo",
        Sections =
        [
            new()
            {
                Id = "main",
                Title = "Main",
                Settings =
                [
                    new() { Key = "limit", Type = QdConfigEntryTypes.Number, Default = 5 },
                    new() { Key = "apiKey", Type = QdConfigEntryTypes.Secret },
                    new() { Key = "label", Type = QdConfigEntryTypes.String, Default = "x" },
                ],
            },
        ],
    });

    /// <summary>A server with the admin plugin and the fake plugin store; <paramref name="protectedServer"/> puts a sign-in in front (callers travel in process).</summary>
    private async Task<Started> StartAsync(bool protectedServer = true, bool allowAnonymousAdmin = false)
    {
        Seed();
        var dataDir = Path.Combine(Path.GetTempPath(), $"qd-plugins-tools-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        _dirs.Add(dataDir);
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.ConfigureServerPlugins(o => o.DataDir = dataDir);
                qd.AddConfigProvider(DemoSettings());
                qd.AddConfigProvider(DemoSettings("ai-demo"));
                qd.AddConfigProvider(DemoSettings("chat-ai-x"));
                if (protectedServer) qd.ServerOptions.RequireAuthentication = true;
                if (allowAnonymousAdmin) qd.AllowAnonymousAdmin();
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
        return new Started(host, host.Services.GetRequiredService<ServerPluginMarketplace>(), host.Services.GetRequiredService<IQdTools>());
    }

    private static JsonObject Args(object o) => JsonSerializer.SerializeToNode(o)!.AsObject();

    private static JsonObject Data(McpToolResult r) => r.Structured ?? throw new InvalidOperationException($"no structured result: {r.Text}");

    private static IEnumerable<TableOutput> Tables(QdToolPreview? p) => p!.Blocks.OfType<TableOutput>();

    private static IEnumerable<CalloutOutput> Callouts(QdToolPreview? p) => p!.Blocks.OfType<CalloutOutput>();

    // ---------------------------------------------------------------- classes and permissions

    [Fact]
    public async Task The_nine_tools_have_their_classes_hints_and_permissions()
    {
        var h = await StartAsync();
        var list = (await h.Tools.ListAsync(Root)).ToDictionary(t => t.Name);
        foreach (var name in Nine) Assert.True(list.ContainsKey(name), name);
        var classes = new Dictionary<string, QdToolClass>();
        foreach (var name in Nine) classes[name] = await h.Tools.ClassifyAsync(Root, name, Args(new { name = "x", plugin = "x", action = "install" }));
        Assert.Equal(new Dictionary<string, QdToolClass>
        {
            ["plugins_search"] = QdToolClass.Read,
            ["plugins_info"] = QdToolClass.Read,
            ["plugins_installed"] = QdToolClass.Read,
            ["plugins_plan"] = QdToolClass.Read,
            ["plugins_install"] = QdToolClass.Change,
            ["plugins_update"] = QdToolClass.Change,
            ["plugins_remove"] = QdToolClass.Destructive,
            ["plugins_settings_get"] = QdToolClass.Read,
            ["plugins_settings_set"] = QdToolClass.Change,
        }, classes);
        Assert.True(list["plugins_remove"].Annotations?.DestructiveHint);
        Assert.NotEqual(true, list["plugins_install"].Annotations?.ReadOnlyHint);
        Assert.True(list["plugins_search"].Annotations?.ReadOnlyHint);
        Assert.Equal(["admin:access", "plugins:install"], list["plugins_install"].RequiredPermissions);
        Assert.Equal(["admin:access"], list["plugins_search"].RequiredPermissions);
        Assert.Contains("config:read", list["plugins_settings_get"].RequiredPermissions);
        Assert.Contains("config:write", list["plugins_settings_set"].RequiredPermissions);
        foreach (var name in new[] { "plugins_install", "plugins_update", "plugins_remove" }) Assert.True(list[name].HasPreview, name);
    }

    [Fact]
    public async Task All_are_absent_without_admin_access_and_the_changes_need_plugins_install_too()
    {
        var h = await StartAsync();
        var none = new QdPrincipal("n", "n", ["commands:execute"], "s");
        var names = (await h.Tools.ListAsync(none)).Select(t => t.Name).ToList();
        foreach (var name in Nine) Assert.DoesNotContain(name, names);
        var viewer = new QdPrincipal("v", "v", ["admin:access"], "s");
        var seen = (await h.Tools.ListAsync(viewer)).Select(t => t.Name).ToList();
        foreach (var name in new[] { "plugins_search", "plugins_info", "plugins_installed", "plugins_plan" }) Assert.Contains(name, seen);
        foreach (var name in new[] { "plugins_install", "plugins_update", "plugins_remove", "plugins_settings_get", "plugins_settings_set" })
            Assert.DoesNotContain(name, seen);
        // a caller who cannot see a tool gets the same answer for its preview as for a tool that does not exist
        await Assert.ThrowsAsync<QdToolNotFoundException>(() => h.Tools.PreviewAsync(viewer, "plugins_install", Args(new { name = "fixture" })));
        await Assert.ThrowsAsync<QdToolNotFoundException>(() => h.Tools.PreviewAsync(viewer, "plugins_nope", Args(new { name = "fixture" })));
    }

    // ---------------------------------------------------------------- reading

    [Fact]
    public async Task Search_and_info_answer_what_the_service_answers()
    {
        var h = await StartAsync();
        var search = await h.Tools.CallAsync(Root, "plugins_search", Args(new { query = "fixture" }));
        Assert.False(search.IsError, search.Text);
        var direct = await h.Market.SearchAsync("fixture", pageSize: 50);
        var viaTool = Data(search)["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(direct["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()), viaTool);
        Assert.Equal(direct["total"]!.GetValue<int>(), Data(search)["total"]!.GetValue<int>());
        var info = await h.Tools.CallAsync(Root, "plugins_info", Args(new { name = "fixture" }));
        Assert.Equal("fixture", Data(info)["name"]!.GetValue<string>());
        Assert.NotEmpty(Data(info)["versions"]!.AsArray());
        Assert.True((await h.Tools.CallAsync(Root, "plugins_info", Args(new { name = "nope" }))).IsError);
    }

    [Fact]
    public async Task Plan_answers_the_plan_of_an_install_and_a_blocked_one_is_an_error_with_the_reason()
    {
        var h = await StartAsync();
        var plan = await h.Tools.CallAsync(Root, "plugins_plan", Args(new { name = "fixture", action = "install" }));
        Assert.False(plan.IsError, plan.Text);
        Assert.True(Data(plan)["ok"]!.GetValue<bool>());
        Assert.Equal("fixture", Data(plan)["plugin"]!["name"]!.GetValue<string>());
        var blocked = await h.Tools.CallAsync(Root, "plugins_plan", Args(new { name = "jobs", action = "install" }));
        Assert.True(blocked.IsError);
        Assert.Contains("99", blocked.Text);
    }

    // ---------------------------------------------------------------- install, update, remove

    [Fact]
    public async Task The_preview_of_install_lists_the_plugin_and_installs_nothing()
    {
        var h = await StartAsync();
        var preview = await h.Tools.PreviewAsync(Root, "plugins_install", Args(new { name = "fixture" }));
        Assert.NotNull(preview);
        Assert.Contains(Tables(preview).SelectMany(t => t.Rows), r => Equals(r[0], "fixture"));
        Assert.Contains(Callouts(preview), c => c.Value.Contains("restart", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(await h.Market.InstalledAsync());
    }

    [Fact]
    public async Task The_preview_of_a_blocked_install_says_why_in_a_callout_and_a_blocked_plan_makes_the_call_an_error()
    {
        var h = await StartAsync();
        var preview = await h.Tools.PreviewAsync(Root, "plugins_install", Args(new { name = "jobs" }));
        Assert.Contains(Callouts(preview), c => c.Tone == "danger");
        var r = await h.Tools.CallAsync(Root, "plugins_install", Args(new { name = "jobs" }));
        Assert.True(r.IsError);
        Assert.Contains("99", r.Text);
        Assert.Empty(await h.Market.InstalledAsync());
    }

    [Fact]
    public async Task Installs_reports_the_restart_updates_and_removes()
    {
        var h = await StartAsync();
        var installed = await h.Tools.CallAsync(Root, "plugins_install", Args(new { name = "fixture", version = "1.0.0" }));
        Assert.False(installed.IsError, installed.Text);
        Assert.True(Data(installed)["restartRequired"]!.GetValue<bool>());
        Assert.Equal("1.0.0", Data(installed)["version"]!.GetValue<string>());
        Assert.Single((await h.Tools.CallAsync(Root, "plugins_installed", Args(new { })))!.Structured!["plugins"]!.AsArray());
        Assert.True((await h.Tools.CallAsync(Root, "plugins_install", Args(new { name = "fixture" }))).IsError);

        var updatePreview = await h.Tools.PreviewAsync(Root, "plugins_update", Args(new { name = "fixture" }));
        Assert.NotEmpty(Tables(updatePreview));
        var updated = await h.Tools.CallAsync(Root, "plugins_update", Args(new { name = "fixture" }));
        Assert.False(updated.IsError, updated.Text);
        Assert.Equal("1.1.0", Data(updated)["version"]!.GetValue<string>());
        Assert.Equal("1.0.0", Data(updated)["previousVersion"]!.GetValue<string>());

        var removePreview = await h.Tools.PreviewAsync(Root, "plugins_remove", Args(new { name = "fixture" }));
        Assert.NotEmpty(Tables(removePreview));
        Assert.Single(await h.Market.InstalledAsync());
        var removed = await h.Tools.CallAsync(Root, "plugins_remove", Args(new { name = "fixture" }));
        Assert.False(removed.IsError, removed.Text);
        Assert.Empty(await h.Market.InstalledAsync());
        Assert.True((await h.Tools.CallAsync(Root, "plugins_remove", Args(new { name = "fixture" }))).IsError);
    }

    [Fact]
    public async Task The_restart_callout_shows_when_the_change_needs_a_restart_not_when_an_update_changes_nothing_not_on_a_refused_plan()
    {
        var h = await StartAsync();
        static int Restarts(QdToolPreview? p) => Callouts(p).Count(c => c.Title == "Restart required");
        Assert.Equal(1, Restarts(await h.Tools.PreviewAsync(Root, "plugins_install", Args(new { name = "fixture" }))));
        await h.Tools.CallAsync(Root, "plugins_install", Args(new { name = "fixture" }));
        Assert.Equal(0, Restarts(await h.Tools.PreviewAsync(Root, "plugins_update", Args(new { name = "fixture", version = "1.1.0" }))));
        var refused = await h.Tools.PreviewAsync(Root, "plugins_install", Args(new { name = "jobs" }));
        Assert.Contains(Callouts(refused), c => c.Tone == "danger");
        Assert.Equal(0, Restarts(refused));
    }

    [Fact]
    public async Task A_missing_name_is_trimmed_and_refused_not_sent_to_the_store_as_null()
    {
        var h = await StartAsync();
        var r = await h.Tools.CallAsync(Root, "plugins_info", Args(new { name = "  " }));
        Assert.True(r.IsError);
        Assert.DoesNotContain(_net.Calls, c => c.EndsWith("/None", StringComparison.Ordinal) || c.EndsWith("/null", StringComparison.Ordinal));
        var padded = await h.Tools.CallAsync(Root, "plugins_info", Args(new { name = " fixture " }));
        Assert.False(padded.IsError, padded.Text);
    }

    // ---------------------------------------------------------------- settings

    private static QdConfigContext AllContext => QdConfigContext.For(new QdConfigCaller("root", "root", ["*"]), "test");

    [Fact]
    public async Task Settings_get_never_returns_a_secret_value()
    {
        var h = await StartAsync();
        var config = h.Host.Services.GetRequiredService<IQdConfigService>();
        await config.UpdateAsync("demo", "main", new QdConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { ["apiKey"] = "sk-LIVE-123456", ["limit"] = 7 } }, AllContext);
        var r = await h.Tools.CallAsync(Root, "plugins_settings_get", Args(new { plugin = "demo" }));
        Assert.False(r.IsError, r.Text);
        Assert.DoesNotContain("sk-LIVE-123456", r.Text);
        Assert.DoesNotContain("sk-LIVE-123456", r.Structured!.ToJsonString());
        var values = Data(r)["values"]!;
        Assert.True(values["main.apiKey"]!["secret"]!.GetValue<bool>());
        Assert.True(values["main.apiKey"]!["set"]!.GetValue<bool>());
        Assert.Equal(7, values["main.limit"]!.GetValue<int>());
        Assert.Equal("x", values["main.label"]!.GetValue<string>());
        Assert.False((await h.Tools.CallAsync(Root, "plugins_settings_get", Args(new { plugin = "demo", section = "main" }))).IsError);
        Assert.True((await h.Tools.CallAsync(Root, "plugins_settings_get", Args(new { plugin = "nope" }))).IsError);
    }

    [Fact]
    public async Task Settings_set_refuses_a_plain_value_for_a_secret_and_stores_a_secret_reference()
    {
        var h = await StartAsync();
        var config = h.Host.Services.GetRequiredService<IQdConfigService>();
        var plain = await h.Tools.CallAsync(Root, "plugins_settings_set", Args(new { plugin = "demo", values = new Dictionary<string, object> { ["main.apiKey"] = "sk-PLAIN-999999" } }));
        Assert.True(plain.IsError);
        Assert.Contains("secret://", plain.Text);
        Assert.DoesNotContain("sk-PLAIN-999999", plain.Text + plain.Structured?.ToJsonString());
        var before = (await config.GetAsync("demo", AllContext)).Sections[0].Entries.First(e => e.Key == "apiKey");
        Assert.NotEqual(true, before.IsSet);

        await h.Host.Services.GetRequiredService<IQdSecrets>().PutAsync("db-pass", new QdSecretPut { Value = "vault-value-1" });
        var ok = await h.Tools.CallAsync(Root, "plugins_settings_set",
            Args(new { plugin = "demo", values = new Dictionary<string, object> { ["main.apiKey"] = "secret://db-pass", ["main.limit"] = 9 } }));
        Assert.False(ok.IsError, ok.Text);
        var after = await h.Tools.CallAsync(Root, "plugins_settings_get", Args(new { plugin = "demo" }));
        Assert.True(Data(after)["values"]!["main.apiKey"]!["set"]!.GetValue<bool>());
        Assert.Equal(9, Data(after)["values"]!["main.limit"]!.GetValue<int>());
        Assert.DoesNotContain("vault-value-1", after.Text + after.Structured!.ToJsonString());
        var entry = (await config.GetAsync("demo", AllContext)).Sections[0].Entries.First(e => e.Key == "apiKey");
        Assert.Equal("db-pass", entry.SecretRef);
    }

    [Fact]
    public async Task Settings_set_keeps_the_field_of_a_secret_reference()
    {
        var h = await StartAsync();
        await h.Host.Services.GetRequiredService<IQdSecrets>().PutAsync("prod/db", new QdSecretPut { Type = "login", Fields = new JsonObject { ["username"] = "u", ["password"] = "p-123456789" } });
        var ok = await h.Tools.CallAsync(Root, "plugins_settings_set", Args(new { plugin = "demo", values = new Dictionary<string, object> { ["main.apiKey"] = "secret://prod/db#password" } }));
        Assert.False(ok.IsError, ok.Text);
        var stored = await h.Host.Services.GetRequiredService<IEnumerable<IQdConfigProvider>>().OfType<QdStoredConfigProvider>().First(p => p.Id == "demo").ReadStoredAsync("main");
        Assert.Contains("secret://prod/db#password", stored.Values["apiKey"]?.ToJsonString() ?? "");
    }

    [Fact]
    public async Task Settings_set_refuses_an_unknown_key_and_changes_nothing()
    {
        var h = await StartAsync();
        var r = await h.Tools.CallAsync(Root, "plugins_settings_set", Args(new { plugin = "demo", values = new Dictionary<string, object> { ["main.limit"] = 3, ["main.nope"] = 1 } }));
        Assert.True(r.IsError);
        var got = await h.Tools.CallAsync(Root, "plugins_settings_get", Args(new { plugin = "demo" }));
        Assert.Equal(5, Data(got)["values"]!["main.limit"]!.GetValue<int>());
    }

    // ---------------------------------------------------------------- a server without sign-in, and fail closed

    private static McpToolContext Open(IServiceProvider services, QdPrincipal? principal = null) => new(principal, services);

    private static async Task<IReadOnlyDictionary<string, McpToolDefinition>> DefinitionsAsync(IServiceProvider services, McpToolContext context)
    {
        var provider = services.GetServices<IMcpToolProvider>().Single(p => p.Name == "plugins");
        return (await provider.GetToolsAsync(context, default)).ToDictionary(t => t.Name);
    }

    [Fact]
    public async Task Without_sign_in_and_without_allow_anonymous_admin_the_four_changes_and_their_previews_refuse_a_call_with_no_caller()
    {
        var h = await StartAsync(protectedServer: false);
        await h.Host.Services.GetRequiredService<IQdSecrets>().PutAsync("db-pass", new QdSecretPut { Value = "vault-value-1" });
        var context = Open(h.Host.Services);
        var tools = await DefinitionsAsync(h.Host.Services, context);
        var calls = new (string Name, JsonObject Args, string Permission)[]
        {
            ("plugins_install", Args(new { name = "fixture" }), "plugins:install"),
            ("plugins_update", Args(new { name = "fixture" }), "plugins:install"),
            ("plugins_remove", Args(new { name = "fixture" }), "plugins:install"),
            ("plugins_settings_set", Args(new { plugin = "demo", values = new Dictionary<string, object> { ["main.limit"] = 9, ["main.apiKey"] = "secret://db-pass" } }), "config:write"),
        };
        foreach (var (name, args, permission) in calls)
        {
            var r = await tools[name].CallAsync(args, context, default);
            Assert.True(r.IsError, name);
            Assert.Contains("sign-in required", r.Text);
            Assert.Contains(permission, r.Text);
            if (tools[name].PreviewAsync is { } preview)
            {
                var p = await preview(args, context, default);
                var block = Assert.Single(p.Blocks);
                var callout = Assert.IsType<CalloutOutput>(block);
                Assert.Equal("danger", callout.Tone);
                Assert.Contains("sign-in required", callout.Value);
            }
        }
        Assert.Empty(await h.Market.InstalledAsync());
        Assert.DoesNotContain(_net.Calls, c => c.Contains(".nupkg", StringComparison.OrdinalIgnoreCase) || c.Contains("/fixture/", StringComparison.OrdinalIgnoreCase) && c.Contains("1.0.0"));
        var config = h.Host.Services.GetRequiredService<IQdConfigService>();
        Assert.Equal(5, (int)(await config.GetAsync("demo", AllContext)).Sections[0].Entries.First(e => e.Key == "limit").Value!);
        // the reads keep working
        Assert.False((await tools["plugins_search"].CallAsync(Args(new { query = "fixture" }), context, default)).IsError);
        // and the tool service does not show the changes to a caller who is not signed in
        var visible = (await h.Tools.ListAsync(null)).Select(t => t.Name).ToList();
        foreach (var name in new[] { "plugins_install", "plugins_update", "plugins_remove", "plugins_settings_set" }) Assert.DoesNotContain(name, visible);
        await Assert.ThrowsAsync<QdToolNotFoundException>(() => h.Tools.PreviewAsync(null, "plugins_install", Args(new { name = "fixture" })));
    }

    [Fact]
    public async Task With_allow_anonymous_admin_an_anonymous_caller_installs()
    {
        var h = await StartAsync(protectedServer: false, allowAnonymousAdmin: true);
        var r = await h.Tools.CallAsync(null, "plugins_install", Args(new { name = "fixture" }));
        Assert.False(r.IsError, r.Text);
    }

    [Fact]
    public async Task A_signed_in_caller_is_not_refused_on_a_server_without_allow_anonymous_admin()
    {
        var h = await StartAsync(protectedServer: false);
        var context = Open(h.Host.Services, Root);
        var tools = await DefinitionsAsync(h.Host.Services, context);
        var r = await tools["plugins_install"].CallAsync(Args(new { name = "fixture" }), context, default);
        Assert.False(r.IsError, r.Text);
    }

    [Fact]
    public async Task A_host_that_cannot_say_what_an_anonymous_caller_may_do_refuses_the_four_changes_and_their_previews()
    {
        var h = await StartAsync(protectedServer: false, allowAnonymousAdmin: true);
        // the context carries no server options: there is no rule to read, so no anonymous call passes
        var bare = Open(new ServiceCollection().BuildServiceProvider());
        var tools = await DefinitionsAsync(h.Host.Services, Open(h.Host.Services, Root));
        foreach (var (name, args) in new (string, JsonObject)[]
        {
            ("plugins_install", Args(new { name = "fixture" })),
            ("plugins_update", Args(new { name = "fixture" })),
            ("plugins_remove", Args(new { name = "fixture" })),
            ("plugins_settings_set", Args(new { plugin = "demo", values = new Dictionary<string, object> { ["main.limit"] = 9 } })),
        })
        {
            var r = await tools[name].CallAsync(args, bare, default);
            Assert.True(r.IsError, name);
            Assert.Contains("sign-in required", r.Text);
            if (tools[name].PreviewAsync is { } preview)
                Assert.Equal("danger", Assert.IsType<CalloutOutput>(Assert.Single((await preview(args, bare, default)).Blocks)).Tone);
        }
        Assert.Empty(await h.Market.InstalledAsync());
    }

    [Fact]
    public async Task On_a_protected_server_a_call_with_no_caller_is_refused_even_with_allow_anonymous_admin()
    {
        var h = await StartAsync(protectedServer: true, allowAnonymousAdmin: true);
        var context = Open(h.Host.Services);
        var tools = await DefinitionsAsync(h.Host.Services, context);
        var r = await tools["plugins_install"].CallAsync(Args(new { name = "fixture" }), context, default);
        Assert.True(r.IsError);
        Assert.Contains("sign-in required", r.Text);
        Assert.Empty(await h.Market.InstalledAsync());
    }

    [Fact]
    public async Task The_assistants_own_settings_cannot_be_changed_through_a_provider_named_ai_or_ai_dash_anything()
    {
        var h = await StartAsync();
        var context = Open(h.Host.Services, Root);
        var tools = await DefinitionsAsync(h.Host.Services, context);
        var config = h.Host.Services.GetRequiredService<IQdConfigService>();
        var r = await tools["plugins_settings_set"].CallAsync(Args(new { plugin = "ai-demo", values = new Dictionary<string, object> { ["main.limit"] = 1 } }), context, default);
        Assert.True(r.IsError);
        Assert.Equal("The assistant cannot change its own settings.", r.Text);
        Assert.Equal(5, (int)(await config.GetAsync("ai-demo", AllContext)).Sections[0].Entries.First(e => e.Key == "limit").Value!);
        // a name that only contains "ai" is not the assistant's
        var other = await tools["plugins_settings_set"].CallAsync(Args(new { plugin = "chat-ai-x", values = new Dictionary<string, object> { ["main.limit"] = 1 } }), context, default);
        Assert.False(other.IsError, other.Text);
    }
}
