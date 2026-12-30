using System.Net.Http.Headers;
using System.Reflection;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Plugins;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Abstractions.Security;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Users.Extensions;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugins;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The setup wizard of a server plugin installed from the Plugin store (the admin plugin's routes and <see cref="PluginSetupService"/>): <c>setup</c> written at
/// install and listed, the plan before and after the plugin loads, answers kept until it loads (a typed secret in the vault, never in the file) and written through its
/// settings after, validation errors, finish and skip, grants through the group directory, cleanup on removal, and the audit event. Ported from server-node's
/// <c>admin-plugin-setup.test.ts</c> and <c>plugin-setup-answers.test.ts</c>; no network, no NuGet.
/// </summary>
[Collection("ServerPlugins")]
public class PluginSetupWizardTests : IAsyncLifetime
{
    private const string Base = ServerPluginMarketplace.ApiPath;
    private const string Fixture = ServerPluginsTests.FixturePackage;
    private const string SetupUrl = Base + "/installed/fixture/setup";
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

    // ------------------------------------------------------------------ the package

    /// <summary>What the wizard reads before the plugin loads (the keys beyond the fixture's own are only in the manifest).</summary>
    private static readonly JsonObject WideManifest = JsonNode.Parse("""
        {
          "config": { "entries": [
            { "key": "cache", "type": "connection", "default": null, "connection": { "kind": "redis", "optional": true } },
            { "key": "apiKey", "type": "secret", "default": null, "sensitive": true, "required": true },
            { "key": "region", "type": "string", "default": null, "required": true, "validation": { "pattern": "^[a-z]{2}$" } },
            { "key": "days", "type": "number", "default": 3, "validation": { "min": 1, "max": 9 } },
            { "key": "debug", "type": "boolean", "default": false, "advanced": true }
          ] },
          "setup": {
            "intro": "Probe needs a region.", "intros": { "ro": "Probe are nevoie de o regiune." }, "docs": "https://example.com/probe",
            "permissions": [ { "name": "probe:read", "description": "See probe", "groups": ["viewers", "ghosts"] } ]
          }
        }
        """)!.AsObject();

    /// <summary>What the fixture declares itself: after it loads, the wizard works through its settings.</summary>
    private static readonly JsonObject FixtureManifest = JsonNode.Parse("""
        {
          "config": { "entries": [
            { "key": "greeting", "type": "string", "default": "Hello" },
            { "key": "apiKey", "type": "secret", "default": null, "sensitive": true, "required": true }
          ] }
        }
        """)!.AsObject();

    private void PublishFixture(JsonObject? manifest)
    {
        var other = manifest == null ? null : new Dictionary<string, byte[]> { ["qodalis.json"] = System.Text.Encoding.UTF8.GetBytes(manifest.ToJsonString()) };
        var package = FakeServerMarketplaceNet.Nupkg(Fixture, "1.0.0", new() { [$"{Fixture}.dll"] = FixtureBytes },
            [("Qodalis.Server", "[1.0.0-beta.1, )")], other: other);
        _net.AddPackage(Fixture, "1.0.0", package);
        _net.Publish("fixture", Fixture, [FakeServerMarketplaceNet.Version("1.0.0", package)]);
    }

    private sealed class GroupsFake : IQdGroupDirectory
    {
        public bool ReadOnly { get; set; }

        public readonly Dictionary<string, List<string>> Groups = new() { ["viewers"] = ["admin:access"], ["installers"] = ["probe:read"], ["admin"] = ["*"] };

        public Task<IReadOnlyList<QdDirectoryGroup>> ListGroupsAsync() =>
            Task.FromResult<IReadOnlyList<QdDirectoryGroup>>([.. Groups.Select(g => new QdDirectoryGroup(g.Key, null, [.. g.Value], g.Key == "admin"))]);

        public Task<QdDirectoryGroup?> GetGroupAsync(string name) =>
            Task.FromResult(Groups.TryGetValue(name, out var p) ? new QdDirectoryGroup(name, null, [.. p], name == "admin") : null);

        public Task AddPermissionsAsync(string groupName, IReadOnlyList<string> permissions, QdPrincipal caller)
        {
            Groups[groupName] = [.. Groups[groupName].Concat(permissions).Distinct()];
            return Task.CompletedTask;
        }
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

    /// <summary>A vault that cannot be written (no master key): every write throws, the reads go to the real one.</summary>
    public class ReadOnlyVault : DispatchProxy
    {
        public IQdSecrets Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name is "SetAsync" or "PutAsync") throw new QdSecretNoKeyException();
            try
            {
                return method.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw ex.InnerException;
            }
        }

        public static IQdSecrets Wrap(IQdSecrets inner)
        {
            var proxy = Create<IQdSecrets, ReadOnlyVault>();
            ((ReadOnlyVault)(object)proxy).Inner = inner;
            return proxy;
        }
    }

    private string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-setup-wizard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    /// <summary>A server; a request with <c>X-Test-User: name:perm,perm</c> is that signed-in account (the users plugin's job in production).</summary>
    private async Task<(IHost Host, HttpClient Client, string Token)> StartAsync(string dataDir, GroupsFake? groups = null, bool readOnlyVault = false)
    {
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.ConfigureServerPlugins(o => o.DataDir = dataDir);
                qd.Services.AddSingleton<IAuditStore>(new AuditList(_audit));
                if (groups != null) qd.Services.AddSingleton<IQdGroupDirectory>(groups);
                qd.AddAdmin(o =>
                {
                    o.Username = "admin";
                    o.Password = "pass";
                    o.JwtSecret = "setup-wizard-test-secret-long-enough-for-hmac-sha";
                    o.Marketplace = new ConsoleMarketplaceOptions
                    {
                        Enabled = true, Url = FakeServerMarketplaceNet.Market, NuGetFeed = FakeServerMarketplaceNet.Feed,
                        Dir = Path.Combine(dataDir, "console-plugins"), HttpHandler = _net, Install = "listed",
                    };
                });
            }));
            if (readOnlyVault)
                web.ConfigureServices(s =>
                {
                    var real = s.First(d => d.ServiceType == typeof(IQdSecrets));
                    var inner = (IQdSecrets)(real.ImplementationInstance ?? throw new InvalidOperationException("the vault is registered as an instance"));
                    s.Remove(real);
                    s.AddSingleton(ReadOnlyVault.Wrap(inner));
                });
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseQodalisAdmin();
                app.Use(async (context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-User", out var who) && who.ToString().Split(':', 2) is [var name, var perms])
                        context.SetQdPrincipal(new QdPrincipal($"id-{name}", name, perms.Split(',', StringSplitOptions.RemoveEmptyEntries)));
                    await next();
                });
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        _hosts.Add(host);
        await host.Services.GetRequiredService<QdServerPlugins>().StartupCheck.WaitAsync(TimeSpan.FromSeconds(10));
        var client = host.GetTestClient();
        var login = await client.PostAsJsonAsync("/api/v1/qd/auth/login", new { username = "admin", password = "pass" });
        return (host, client, JsonNode.Parse(await login.Content.ReadAsStringAsync())!["token"]!.GetValue<string>());
    }

    private static async Task<(int Status, JsonNode? Body)> Send(HttpClient client, string token, HttpMethod method, string path, object? body = null,
        string? user = null, string? language = null)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (user != null) req.Headers.Add("X-Test-User", user);
        if (language != null) req.Headers.AcceptLanguage.ParseAdd(language);
        if (body != null) req.Content = JsonContent.Create(body);
        var res = await client.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        return ((int)res.StatusCode, string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text));
    }

    private static string AnswersFile(string dataDir) => Path.Combine(dataDir, "server-plugins", "setup-answers.json");

    private static JsonNode? InstalledRecord(string dataDir) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(dataDir, "server-plugins", "installed.json")))!["plugins"]![0];

    private async Task<(IHost Host, HttpClient Client, string Token, string Dir)> InstalledAsync(JsonObject? manifest = null, GroupsFake? groups = null,
        bool readOnlyVault = false)
    {
        PublishFixture(manifest ?? WideManifest);
        var dir = TempDir();
        var (host, client, token) = await StartAsync(dir, groups, readOnlyVault);
        var res = await Send(client, token, HttpMethod.Post, Base + "/installed", new { name = "fixture" });
        Assert.Equal(202, res.Status);
        return (host, client, token, dir);
    }

    private static JsonNode? Entry(JsonNode? view, string key) => view!["entries"]!.AsArray().First(e => e!["key"]!.GetValue<string>() == key);

    // ------------------------------------------------------------------ state

    [Fact]
    public async Task Install_writes_pending_on_the_result_and_the_list_and_a_plugin_without_setup_has_none()
    {
        PublishFixture(WideManifest);
        var dir = TempDir();
        var (_, client, token) = await StartAsync(dir);
        var res = await Send(client, token, HttpMethod.Post, Base + "/installed", new { name = "fixture" });
        Assert.Equal(202, res.Status);
        Assert.Equal("pending", res.Body!["setup"]!.GetValue<string>());
        Assert.Equal("pending", InstalledRecord(dir)!["setup"]!["state"]!.GetValue<string>());
        Assert.Equal("admin", InstalledRecord(dir)!["setup"]!["by"]!.GetValue<string>());
        var list = await Send(client, token, HttpMethod.Get, Base + "/installed");
        Assert.Equal("pending", list.Body![0]!["setup"]!.GetValue<string>());
        Assert.Equal(404, (await Send(client, token, HttpMethod.Get, Base + "/installed/nothing/setup")).Status);

        // the same package without qodalis.json: no setup anywhere
        var plainDir = TempDir();
        var plain = new FakeServerMarketplaceNet();
        PublishFixture(null);
        var (_, plainClient, plainToken) = await StartAsync(plainDir);
        var installed = await Send(plainClient, plainToken, HttpMethod.Post, Base + "/installed", new { name = "fixture" });
        Assert.Equal(202, installed.Status);
        Assert.False(((JsonObject)installed.Body!).ContainsKey("setup"));
        var view = await Send(plainClient, plainToken, HttpMethod.Get, SetupUrl);
        Assert.Equal(404, view.Status);
        Assert.Equal("no-setup", view.Body!["code"]!.GetValue<string>());
        Assert.NotNull(plain);
    }

    [Fact]
    public async Task A_record_from_before_the_wizard_has_no_setup()
    {
        var (_, client, token, dir) = await InstalledAsync();
        var file = Path.Combine(dir, "server-plugins", "installed.json");
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        ((JsonObject)json["plugins"]![0]!).Remove("setup");
        File.WriteAllText(file, json.ToJsonString());
        Assert.Equal(404, (await Send(client, token, HttpMethod.Get, SetupUrl)).Status);
    }

    // ------------------------------------------------------------------ the plan before the plugin loads

    [Fact]
    public async Task The_plan_lists_the_steps_entries_missing_and_the_intro_in_the_request_language()
    {
        var (_, client, token, _) = await InstalledAsync();
        var res = await Send(client, token, HttpMethod.Get, SetupUrl);
        Assert.Equal(200, res.Status);
        var view = res.Body!;
        Assert.Equal("fixture", view["name"]!.GetValue<string>());
        Assert.Equal("pending", view["state"]!.GetValue<string>());
        Assert.Equal("Probe needs a region.", view["intro"]!.GetValue<string>());
        Assert.Equal("https://example.com/probe", view["docs"]!.GetValue<string>());
        Assert.Equal(["connections", "secrets", "settings"], view["steps"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()));
        Assert.Equal(["region", "days", "debug"], view["steps"]![2]!["keys"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.Equal(["cache", "apiKey", "region", "days", "debug"], view["entries"]!.AsArray().Select(e => e!["key"]!.GetValue<string>()));
        Assert.Equal(["apiKey", "region"], view["missing"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.False(view["applied"]!.GetValue<bool>());
        Assert.True(view["preload"]!.GetValue<bool>());
        Assert.True(view["restartRequired"]!.GetValue<bool>());
        Assert.Equal(3, Entry(view, "days")!["value"]!.GetValue<int>());
        Assert.False(Entry(view, "apiKey")!["isSet"]!.GetValue<bool>());
        // this server has no users plugin: no permissions step
        Assert.False(((JsonObject)view).ContainsKey("permissions"));
        var ro = await Send(client, token, HttpMethod.Get, SetupUrl, language: "ro-RO,ro;q=0.9");
        Assert.Equal("Probe are nevoie de o regiune.", ro.Body!["intro"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ answers before the plugin loads

    [Fact]
    public async Task Answers_are_validated_against_the_manifest()
    {
        var (_, client, token, dir) = await InstalledAsync();
        var res = await Send(client, token, HttpMethod.Put, SetupUrl,
            new { values = new Dictionary<string, object?> { ["region"] = "EUROPE", ["days"] = 50, ["nope"] = 1, ["cache"] = "ghost-redis", ["debug"] = "yes" } });
        Assert.Equal(400, res.Status);
        var errors = (JsonObject)res.Body!["errors"]!;
        Assert.Equal(["cache", "days", "debug", "nope", "region"], errors.Select(e => e.Key).OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal("unknown setting", errors["nope"]!.GetValue<string>());
        Assert.Equal("there is no connection ghost-redis", errors["cache"]!.GetValue<string>());
        Assert.False(File.Exists(AnswersFile(dir)));
        // none is fine for an optional connection, empty is the default connection
        Assert.Equal(200, (await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { cache = "none" } })).Status);
        Assert.Equal(200, (await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { cache = "" } })).Status);
    }

    [Fact]
    public async Task Plain_answers_stay_in_the_file_and_a_typed_secret_goes_to_the_vault_owned_by_the_plugin()
    {
        var (host, client, token, dir) = await InstalledAsync();
        var res = await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { region = "eu", days = 5, apiKey = "sk-very-secret" } });
        Assert.Equal(200, res.Status);
        Assert.Empty(res.Body!["missing"]!.AsArray());
        Assert.Equal("eu", Entry(res.Body, "region")!["value"]!.GetValue<string>());
        Assert.True(Entry(res.Body, "apiKey")!["isSet"]!.GetValue<bool>());
        Assert.Null(Entry(res.Body, "apiKey")!["value"]);
        var text = File.ReadAllText(AnswersFile(dir));
        Assert.DoesNotContain("sk-very-secret", text);
        var kept = JsonNode.Parse(text)!["plugins"]!["fixture"]!;
        Assert.Equal("eu", kept["region"]!["value"]!.GetValue<string>());
        Assert.Equal(5, kept["days"]!["value"]!.GetValue<int>());
        Assert.Equal("setup:fixture:apiKey", kept["apiKey"]!["secret"]!.GetValue<string>());
        var secrets = host.Services.GetRequiredService<IQdSecrets>();
        Assert.Equal("sk-very-secret", await secrets.GetAsync("setup:fixture:apiKey"));
        Assert.Equal("fixture", (await secrets.DescribeAsync("setup:fixture:apiKey"))!.Owner);
        // null clears an answer
        await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new Dictionary<string, object?> { ["days"] = null } });
        Assert.Null(JsonNode.Parse(File.ReadAllText(AnswersFile(dir)))!["plugins"]!["fixture"]!["days"]);
    }

    [Fact]
    public async Task A_secret_reference_is_kept_and_one_that_does_not_exist_is_refused()
    {
        var (host, client, token, _) = await InstalledAsync();
        await host.Services.GetRequiredService<IQdSecrets>().SetAsync("shared-key", "abc");
        Assert.Equal(400, (await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { apiKey = new { secretRef = "ghost" } } })).Status);
        var ok = await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { apiKey = new { secretRef = "shared-key" } } });
        Assert.Equal(200, ok.Status);
        Assert.True(Entry(ok.Body, "apiKey")!["isSet"]!.GetValue<bool>());
        Assert.Equal("shared-key", Entry(ok.Body, "apiKey")!["secretRef"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_vault_that_cannot_be_written_answers_409_vault_read_only_and_keeps_nothing_of_the_step()
    {
        var (_, client, token, dir) = await InstalledAsync(readOnlyVault: true);
        var res = await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { region = "eu", apiKey = "x" } });
        Assert.True(res.Status == 409, res.Body?.ToJsonString());
        Assert.Equal("vault-read-only", res.Body!["code"]!.GetValue<string>());
        Assert.False(File.Exists(AnswersFile(dir)));
    }

    [Fact]
    public async Task Finish_lists_the_missing_keys_then_marks_done_once_nothing_is_missing_and_never_reverts()
    {
        var (_, client, token, dir) = await InstalledAsync();
        var missing = await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { region = "eu" }, finish = true });
        Assert.Equal(400, missing.Status);
        Assert.Equal("setup-incomplete", missing.Body!["error"]!.GetValue<string>());
        Assert.Equal("setup-incomplete", missing.Body["code"]!.GetValue<string>());
        Assert.Equal(["apiKey"], missing.Body["missing"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.Equal("pending", InstalledRecord(dir)!["setup"]!["state"]!.GetValue<string>());
        var done = await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { apiKey = "k" }, finish = true });
        Assert.Equal(200, done.Status);
        Assert.Equal("done", done.Body!["state"]!.GetValue<string>());
        Assert.Equal("done", InstalledRecord(dir)!["setup"]!["state"]!.GetValue<string>());
        Assert.Equal("done", (await Send(client, token, HttpMethod.Post, SetupUrl + "/skip")).Body!["state"]!.GetValue<string>());
        Assert.Equal("done", (await Send(client, token, HttpMethod.Get, Base + "/installed")).Body![0]!["setup"]!.GetValue<string>());
    }

    [Fact]
    public async Task Skip_marks_it_skipped_and_a_finish_afterwards_turns_it_done()
    {
        var (_, client, token, dir) = await InstalledAsync();
        var res = await Send(client, token, HttpMethod.Post, SetupUrl + "/skip");
        Assert.Equal(200, res.Status);
        Assert.Equal("skipped", res.Body!["state"]!.GetValue<string>());
        Assert.Equal("skipped", InstalledRecord(dir)!["setup"]!["state"]!.GetValue<string>());
        var done = await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { region = "eu", apiKey = "k" }, finish = true });
        Assert.Equal("done", done.Body!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Every_save_is_audited_with_the_keys_changed_and_never_a_value()
    {
        var (_, client, token, _) = await InstalledAsync();
        Assert.Equal(200, (await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { region = "eu", apiKey = "sk-very-secret" } })).Status);
        Assert.Equal(200, (await Send(client, token, HttpMethod.Post, SetupUrl + "/skip")).Status);
        var entries = _audit.Where(a => a.Event == "server.plugin.setup").ToList();
        Assert.Equal(2, entries.Count);
        Assert.Equal("fixture", entries[0].Target);
        Assert.Equal("admin", entries[0].Actor);
        Assert.Equal(["region", "apiKey"], (IEnumerable<string>)entries[0].Properties!["keys"]!);
        Assert.DoesNotContain("sk-very-secret", System.Text.Json.JsonSerializer.Serialize(_audit));
    }

    [Fact]
    public async Task A_required_connection_is_missing_while_empty_and_a_name_or_none_is_a_value()
    {
        var manifest = JsonNode.Parse("""
            { "config": { "entries": [
              { "key": "db", "type": "connection", "default": null, "required": true, "connection": { "kind": "sql" } },
              { "key": "cache", "type": "connection", "default": null, "required": true, "connection": { "kind": "redis", "optional": true } }
            ] } }
            """)!.AsObject();
        var (_, client, token, _) = await InstalledAsync(manifest);
        var view = await Send(client, token, HttpMethod.Get, SetupUrl);
        Assert.Equal(["db", "cache"], view.Body!["missing"]!.AsArray().Select(k => k!.GetValue<string>()));
        var fin = await Send(client, token, HttpMethod.Put, SetupUrl, new { finish = true });
        Assert.Equal(400, fin.Status);
        Assert.Equal(["db", "cache"], fin.Body!["missing"]!.AsArray().Select(k => k!.GetValue<string>()));
        // none stands in for a connection the person leaves out; db has none to pick on this server
        var cache = await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { cache = "none" } });
        Assert.Equal(200, cache.Status);
        Assert.Equal(["db"], cache.Body!["missing"]!.AsArray().Select(k => k!.GetValue<string>()));
    }

    // ------------------------------------------------------------------ across the restart

    [Fact]
    public async Task Kept_answers_are_applied_when_the_plugin_loads_then_the_wizard_writes_through_its_settings()
    {
        var (host, client, token, dir) = await InstalledAsync(FixtureManifest);
        Assert.Equal(200, (await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { greeting = "Hej", apiKey = "sk-live" } })).Status);
        await host.StopAsync();

        var (next, nextClient, nextToken) = await StartAsync(dir);
        Assert.Equal(QdServerPluginStatuses.Loaded, next.Services.GetRequiredService<QdServerPlugins>().States()[0].Status);
        Assert.False(File.Exists(AnswersFile(dir)));
        var secrets = next.Services.GetRequiredService<IQdSecrets>();
        Assert.Null(await secrets.DescribeAsync("setup:fixture:apiKey"));
        var view = (await Send(nextClient, nextToken, HttpMethod.Get, SetupUrl)).Body!;
        Assert.True(view["applied"]!.GetValue<bool>());
        Assert.Empty(view["missing"]!.AsArray());
        Assert.Equal("Hej", Entry(view, "greeting")!["value"]!.GetValue<string>());
        Assert.True(Entry(view, "apiKey")!["isSet"]!.GetValue<bool>());
        // after load: written through the provider, nothing kept
        var res = await Send(nextClient, nextToken, HttpMethod.Put, SetupUrl, new { values = new { greeting = "Hallo" } });
        Assert.Equal(200, res.Status);
        Assert.Equal("Hallo", Entry(res.Body, "greeting")!["value"]!.GetValue<string>());
        Assert.False(File.Exists(AnswersFile(dir)));
        var bad = await Send(nextClient, nextToken, HttpMethod.Put, SetupUrl, new { values = new { nope = 1 } });
        Assert.Equal(400, bad.Status);
        Assert.NotNull(bad.Body!["errors"]!["nope"]);
    }

    [Fact]
    public async Task Answers_of_keys_no_settings_declare_are_dropped_with_their_setup_secrets()
    {
        var (host, _, _, dir) = await InstalledAsync(FixtureManifest);
        await host.Services.GetRequiredService<IQdSecrets>().SetAsync("setup:fixture:ghost", "x", new QdSecretSetOptions { OwnerSet = true, Owner = "fixture" });
        await new QdSetupAnswers(Path.Combine(dir, "server-plugins")).PutAsync("fixture", new Dictionary<string, QdPluginSetupAnswer?>
        {
            ["greeting"] = QdPluginSetupAnswer.OfValue(JsonValue.Create("Hej")),
            ["ghost"] = QdPluginSetupAnswer.OfSecret("setup:fixture:ghost"),
            ["nothing"] = QdPluginSetupAnswer.OfValue(JsonValue.Create(1)),
        });
        await host.StopAsync();
        var (next, nextClient, nextToken) = await StartAsync(dir);
        Assert.False(File.Exists(AnswersFile(dir)));
        Assert.Null(await next.Services.GetRequiredService<IQdSecrets>().DescribeAsync("setup:fixture:ghost"));
        Assert.Equal("Hej", Entry((await Send(nextClient, nextToken, HttpMethod.Get, SetupUrl)).Body, "greeting")!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_plugin_that_fails_to_load_keeps_its_answers_for_the_next_start()
    {
        PublishFixture(FixtureManifest);
        var dir = TempDir();
        var (host, client, token) = await StartAsync(dir);
        await Send(client, token, HttpMethod.Post, Base + "/installed", new { name = "fixture" });
        Assert.Equal(200, (await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { greeting = "Hej" } })).Status);
        await host.StopAsync();
        // the assembly is gone: the plugin cannot load
        foreach (var dll in Directory.GetFiles(Path.Combine(dir, "server-plugins"), $"{Fixture}.dll", SearchOption.AllDirectories)) File.Delete(dll);
        var (next, _, _) = await StartAsync(dir);
        Assert.NotEqual(QdServerPluginStatuses.Loaded, next.Services.GetRequiredService<QdServerPlugins>().States()[0].Status);
        Assert.Equal("Hej", new QdSetupAnswers(Path.Combine(dir, "server-plugins")).Get("fixture")["greeting"].Value!.GetValue<string>());
    }

    [Fact]
    public void An_early_plugin_is_one_loading_at_the_config_store_order_or_before()
    {
        Assert.True(QdServerPlugins.IsEarlyOrder(QdPluginOrder.ConfigStore));
        Assert.True(QdServerPlugins.IsEarlyOrder(QdPluginOrder.Auth));
        Assert.False(QdServerPlugins.IsEarlyOrder(QdPluginOrder.ConfigStore + 1));
        Assert.Equal(20, QdPluginOrder.ConfigStore);
    }

    [Fact]
    public async Task An_early_plugin_takes_no_answers_before_its_first_load()
    {
        var manifest = (JsonObject)WideManifest.DeepClone();
        manifest["order"] = 20;
        var (_, client, token, dir) = await InstalledAsync(manifest);
        var view = await Send(client, token, HttpMethod.Get, SetupUrl);
        Assert.False(view.Body!["preload"]!.GetValue<bool>());
        var res = await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { region = "eu" } });
        Assert.Equal(409, res.Status);
        Assert.Equal("needs-load", res.Body!["code"]!.GetValue<string>());
        Assert.False(File.Exists(AnswersFile(dir)));
    }

    [Fact]
    public async Task A_plugin_that_reads_a_boot_setting_while_it_registers_sees_the_kept_answer_on_its_first_load()
    {
        var manifest = (JsonObject)FixtureManifest.DeepClone();
        manifest["config"]!["entries"]!.AsArray().Add(JsonNode.Parse("""{ "key": "mode", "type": "string", "default": "none" }"""));
        var (host, client, token, dir) = await InstalledAsync(manifest);
        Directory.CreateDirectory(Path.Combine(dir, "plugin-data", "fixture"));
        File.WriteAllText(Path.Combine(dir, "plugin-data", "fixture", "boot"), "");
        Assert.Equal(200, (await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { mode = "fast", greeting = "Hej" } })).Status);
        await host.StopAsync();

        var (next, nextClient, nextToken) = await StartAsync(dir);
        var processor = next.Services.GetRequiredService<Qodalis.Server.Services.ICliCommandRegistry>().FindProcessor("fixture-boot");
        Assert.NotNull(processor);
        Assert.Equal("fast", await processor!.HandleAsync(new Qodalis.Server.Abstractions.CliProcessCommand { Command = "fixture-boot" }));
        // applied once: the file is empty of them, the plain setting reached its provider too, and the wizard reads both
        Assert.False(File.Exists(AnswersFile(dir)));
        var view = (await Send(nextClient, nextToken, HttpMethod.Get, SetupUrl)).Body!;
        Assert.Equal("fast", Entry(view, "mode")!["value"]!.GetValue<string>());
        Assert.Equal("Hej", Entry(view, "greeting")!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_rejected_answer_is_dropped_and_the_rest_applied()
    {
        var (host, _, _, dir) = await InstalledAsync(FixtureManifest);
        await host.Services.GetRequiredService<IQdSecrets>().SetAsync("setup:fixture:apiKey", "sk-live", new QdSecretSetOptions { OwnerSet = true, Owner = "fixture" });
        await new QdSetupAnswers(Path.Combine(dir, "server-plugins")).PutAsync("fixture", new Dictionary<string, QdPluginSetupAnswer?>
        {
            ["greeting"] = QdPluginSetupAnswer.OfValue(JsonValue.Create(5)),
            ["apiKey"] = QdPluginSetupAnswer.OfSecret("setup:fixture:apiKey"),
        });
        await host.StopAsync();
        var (next, nextClient, nextToken) = await StartAsync(dir);
        Assert.Equal(QdServerPluginStatuses.Loaded, next.Services.GetRequiredService<QdServerPlugins>().States()[0].Status);
        Assert.False(File.Exists(AnswersFile(dir)));
        var view = (await Send(nextClient, nextToken, HttpMethod.Get, SetupUrl)).Body!;
        Assert.Equal("Hello", Entry(view, "greeting")!["value"]!.GetValue<string>());
        Assert.True(Entry(view, "apiKey")!["isSet"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_answers_file_is_private_merges_per_plugin_and_goes_away_when_empty()
    {
        var dir = TempDir();
        var answers = new QdSetupAnswers(dir);
        await answers.PutAsync("a", new Dictionary<string, QdPluginSetupAnswer?> { ["x"] = QdPluginSetupAnswer.OfValue(JsonValue.Create(1)), ["y"] = QdPluginSetupAnswer.OfSecretRef("shared") });
        await answers.PutAsync("a", new Dictionary<string, QdPluginSetupAnswer?> { ["x"] = null, ["z"] = QdPluginSetupAnswer.OfSecret("setup:a:z") });
        await answers.PutAsync("b", new Dictionary<string, QdPluginSetupAnswer?> { ["k"] = QdPluginSetupAnswer.OfValue(JsonValue.Create("v")) });
        var kept = answers.Get("a");
        Assert.Equal(["y", "z"], kept.Keys.Order());
        Assert.Equal("shared", kept["y"].SecretRef);
        Assert.Equal("setup:a:z", kept["z"].Secret);
        var file = Path.Combine(dir, "setup-answers.json");
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        await answers.DeleteAsync("a");
        await answers.DeleteAsync("b");
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void The_package_reader_never_throws_for_a_corrupt_or_oversized_entry()
    {
        var ignored = new List<string>();
        // oversized: the declared length is not trusted, the bytes are counted
        using (var big = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.ZipArchive(big, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                using (var w = zip.CreateEntry(QdPluginManifestFile.FileName).Open()) w.Write(new byte[QdPluginManifestFile.MaxBytes + 10]);
            big.Position = 0;
            using var read = new System.IO.Compression.ZipArchive(big, System.IO.Compression.ZipArchiveMode.Read);
            Assert.Null(QdPluginManifestFile.ReadFrom(read, ignored.Add));
        }
        // corrupt: the entry names a compression method nobody knows (both its headers), so opening it fails
        using (var bad = new MemoryStream())
        {
            using (var zip = new System.IO.Compression.ZipArchive(bad, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
                using (var w = zip.CreateEntry(QdPluginManifestFile.FileName).Open()) w.Write("{ \"a\": 1 }"u8);
            var bytes = bad.ToArray();
            for (var i = 0; i < bytes.Length - 10; i++)
            {
                if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 3 && bytes[i + 3] == 4) bytes[i + 8] = 99;
                if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 1 && bytes[i + 3] == 2) bytes[i + 10] = 99;
            }
            using var read = new System.IO.Compression.ZipArchive(new MemoryStream(bytes), System.IO.Compression.ZipArchiveMode.Read);
            Assert.Null(QdPluginManifestFile.ReadFrom(read, ignored.Add));
        }
        Assert.Equal(2, ignored.Count);
        Assert.Contains("larger", ignored[0]);
        // a good one is read
        using var ok = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ok, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            using (var w = zip.CreateEntry(QdPluginManifestFile.FileName).Open()) w.Write("{}"u8);
        ok.Position = 0;
        using var good = new System.IO.Compression.ZipArchive(ok, System.IO.Compression.ZipArchiveMode.Read);
        Assert.Equal("{}"u8.ToArray(), QdPluginManifestFile.ReadFrom(good));
    }

    [Fact]
    public void The_manifest_reader_ignores_malformed_and_oversized_files_and_reads_the_order()
    {
        var ignored = new List<string>();
        Assert.Null(QdPluginManifestFile.Parse("not json"u8, ignored.Add));
        Assert.Null(QdPluginManifestFile.Parse("[1]"u8, ignored.Add));
        Assert.Null(QdPluginManifestFile.Parse(new byte[QdPluginManifestFile.MaxBytes + 1], ignored.Add));
        Assert.Equal(3, ignored.Count);
        var manifest = QdPluginManifestFile.Parse("""{ "order": 20, "config": { "entries": [] } }"""u8, ignored.Add)!;
        Assert.Equal(20d, QdPluginManifestFile.OrderOf(manifest));
        Assert.Equal(20.5, QdPluginManifestFile.OrderOf(JsonNode.Parse("""{ "order": 20.5 }""")!.AsObject()));
        Assert.True(QdServerPlugins.IsEarlyOrder(20));
        Assert.False(QdServerPlugins.IsEarlyOrder(20.5));
        Assert.Equal((double)QdPluginOrder.Default, QdPluginManifestFile.OrderOf(new JsonObject()));
        var dir = TempDir();
        Assert.Null(QdPluginManifestFile.ReadFrom(dir, ignored.Add));
        File.WriteAllText(Path.Combine(dir, QdPluginManifestFile.FileName), """{ "setup": { "intro": "x" } }""");
        Assert.Equal("x", QdPluginManifestFile.ReadFrom(dir, ignored.Add)!["setup"]!["intro"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ removal

    [Fact]
    public async Task Removing_the_plugin_deletes_its_kept_answers_and_its_setup_secrets()
    {
        var (host, client, token, dir) = await InstalledAsync();
        Assert.Equal(200, (await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { region = "eu", apiKey = "sk-live" } })).Status);
        Assert.True(File.Exists(AnswersFile(dir)));
        Assert.Equal(202, (await Send(client, token, HttpMethod.Delete, Base + "/installed/fixture")).Status);
        Assert.False(File.Exists(AnswersFile(dir)));
        Assert.Null(await host.Services.GetRequiredService<IQdSecrets>().DescribeAsync("setup:fixture:apiKey"));
    }

    // ------------------------------------------------------------------ grants

    private const string Installer = "installer:admin:access,plugins:install,groups:update,groups:read,probe:read";

    private static string[] Names(JsonNode? list) => [.. list!.AsArray().Select(n => n!["name"]!.GetValue<string>())];

    [Fact]
    public async Task The_permissions_step_is_offered_only_to_a_caller_who_may_grant()
    {
        var groups = new GroupsFake();
        var (_, client, token, _) = await InstalledAsync(groups: groups);
        var full = (await Send(client, token, HttpMethod.Get, SetupUrl, user: Installer)).Body!;
        Assert.Equal(["connections", "secrets", "settings", "permissions"], full["steps"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()));
        var permission = full["permissions"]![0]!;
        Assert.Equal("probe:read", permission["name"]!.GetValue<string>());
        Assert.Equal("See probe", permission["description"]!.GetValue<string>());
        Assert.Equal(["installers"], permission["groups"]!.AsArray().Select(g => g!.GetValue<string>()));
        Assert.Equal(["viewers"], permission["suggested"]!.AsArray().Select(g => g!.GetValue<string>()));
        Assert.Contains("viewers", Names(full["groups"]));
        Assert.DoesNotContain("admin", Names(full["groups"]));
        foreach (var user in new[] { "bare:admin:access,plugins:install,probe:read", "poor:admin:access,plugins:install,groups:update,groups:read" })
        {
            var view = (await Send(client, token, HttpMethod.Get, SetupUrl, user: user)).Body!;
            Assert.DoesNotContain("permissions", view["steps"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()));
            Assert.False(((JsonObject)view).ContainsKey("permissions"));
        }
    }

    [Fact]
    public async Task A_grant_adds_the_permission_to_the_groups_keeping_the_ones_they_hold_and_is_audited()
    {
        var groups = new GroupsFake();
        var (_, client, token, _) = await InstalledAsync(groups: groups);
        var res = await Send(client, token, HttpMethod.Put, SetupUrl, new { grants = new Dictionary<string, string[]> { ["probe:read"] = ["viewers"] } }, user: Installer);
        Assert.Equal(200, res.Status);
        Assert.Equal(["admin:access", "probe:read"], groups.Groups["viewers"].Order());
        Assert.Contains("viewers", res.Body!["permissions"]![0]!["groups"]!.AsArray().Select(g => g!.GetValue<string>()));
        Assert.Equal(["probe:read->viewers"], (IEnumerable<string>)_audit.Single(a => a.Event == "server.plugin.setup").Properties!["grants"]!);
    }

    [Fact]
    public async Task When_the_host_manages_the_groups_there_is_no_permissions_step_and_grants_answer_501()
    {
        var groups = new GroupsFake { ReadOnly = true };
        var (_, client, token, dir) = await InstalledAsync(groups: groups);
        var view = (await Send(client, token, HttpMethod.Get, SetupUrl, user: Installer)).Body!;
        Assert.DoesNotContain("permissions", view["steps"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()));
        Assert.False(((JsonObject)view).ContainsKey("permissions"));
        Assert.False(((JsonObject)view).ContainsKey("groups"));
        var res = await Send(client, token, HttpMethod.Put, SetupUrl,
            new { values = new { region = "eu" }, grants = new Dictionary<string, string[]> { ["probe:read"] = ["viewers"] } }, user: Installer);
        Assert.Equal(501, res.Status);
        Assert.Equal("Groups are managed by the host application", res.Body!["error"]!.GetValue<string>());
        // refused before anything is saved
        Assert.False(File.Exists(AnswersFile(dir)));
        Assert.Equal(["admin:access"], groups.Groups["viewers"]);
        // the same save without grants goes through
        Assert.Equal(200, (await Send(client, token, HttpMethod.Put, SetupUrl, new { values = new { region = "eu" } }, user: Installer)).Status);
    }

    [Fact]
    public async Task The_static_admin_may_grant_too()
    {
        var groups = new GroupsFake();
        var (_, client, token, _) = await InstalledAsync(groups: groups);
        var res = await Send(client, token, HttpMethod.Put, SetupUrl, new { grants = new Dictionary<string, string[]> { ["probe:read"] = ["viewers"] } });
        Assert.Equal(200, res.Status);
        Assert.Contains("probe:read", groups.Groups["viewers"]);
    }

    [Fact]
    public async Task A_grant_is_refused_for_an_undeclared_permission_one_the_caller_lacks_a_missing_groups_update_the_admin_group_and_a_missing_group()
    {
        var groups = new GroupsFake();
        var (_, client, token, _) = await InstalledAsync(groups: groups);
        async Task<int> Put(string user, string permission, string group) =>
            (await Send(client, token, HttpMethod.Put, SetupUrl, new { grants = new Dictionary<string, string[]> { [permission] = [group] } }, user: user)).Status;
        Assert.Equal(400, await Put(Installer, "other:write", "viewers"));
        Assert.Equal(400, await Put(Installer, "probe:read", "admin"));
        Assert.Equal(403, await Put("bare:admin:access,plugins:install,probe:read", "probe:read", "viewers"));
        Assert.Equal(400, await Put("poor:admin:access,plugins:install,groups:update,groups:read", "probe:read", "viewers"));
        Assert.Equal(404, await Put(Installer, "probe:read", "ghosts"));
        Assert.Equal(["admin:access"], groups.Groups["viewers"]);
    }

    [Fact]
    public async Task The_real_group_directory_of_the_users_plugin_adds_a_permission_the_caller_holds_and_refuses_the_admin_group()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd => qd.AddUsers(_ => { }));
        await using var provider = services.BuildServiceProvider();
        var directory = provider.GetRequiredService<IQdGroupDirectory>();
        var groupStore = provider.GetRequiredService<Qodalis.Server.Plugin.Users.Stores.IGroupStore>();
        await groupStore.CreateGroupAsync(new Qodalis.Server.Plugin.Users.Models.Group { Name = "viewers", Permissions = ["admin:access"] });
        await groupStore.CreateGroupAsync(new Qodalis.Server.Plugin.Users.Models.Group { Name = "admin", Permissions = ["*"] });

        // as the static admin (no stored account), holding everything: adds, keeps what the group held
        await directory.AddPermissionsAsync("viewers", ["probe:read"], new QdPrincipal(string.Empty, "admin", ["*"]));
        Assert.Equal(["admin:access", "probe:read"], (await directory.GetGroupAsync("viewers"))!.Permissions.Order());
        // a caller who does not hold the permission cannot hand it out
        var refused = await Assert.ThrowsAsync<QdGroupDirectoryException>(() =>
            directory.AddPermissionsAsync("viewers", ["probe:write"], new QdPrincipal("u1", "installer", ["groups:update", "probe:read"])));
        Assert.Equal(403, refused.Status);
        Assert.DoesNotContain("probe:write", (await directory.GetGroupAsync("viewers"))!.Permissions);
        // the admin group never changes
        var admin = await Assert.ThrowsAsync<QdGroupDirectoryException>(() =>
            directory.AddPermissionsAsync("admin", ["probe:read"], new QdPrincipal(string.Empty, "admin", ["*"])));
        Assert.Equal(409, admin.Status);
        // a group that does not exist
        var ghost = await Assert.ThrowsAsync<QdGroupDirectoryException>(() =>
            directory.AddPermissionsAsync("ghosts", ["probe:read"], new QdPrincipal(string.Empty, "admin", ["*"])));
        Assert.Equal(404, ghost.Status);
    }
}
