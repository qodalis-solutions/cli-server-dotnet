using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Plugins;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Models;
using Qodalis.Cli.Notifications;
using Qodalis.Cli.Plugins;

namespace Qodalis.Cli.Tests;

/// <summary>A code plugin of the dependency tests: records when it registers and runs <c>Run</c> with its context.</summary>
public class DepsEntry(List<string> log, string id, Action<CliPluginContext>? run = null) : ICliPluginEntry
{
    public IReadOnlyDictionary<string, string>? Requires { get; init; }
    public IReadOnlyDictionary<string, string>? Optional { get; init; }
    public IReadOnlyList<string>? RequiresCapability { get; init; }
    public IReadOnlyList<string>? Provides { get; init; }

    public void Register(CliPluginContext context)
    {
        log.Add(id);
        run?.Invoke(context);
    }
}

[CliPlugin(typeof(DepsEntryOrder10), Order = 10)]
public sealed class DepsEntryOrder10(List<string> log, string id, Action<CliPluginContext>? run = null) : DepsEntry(log, id, run);

[CliPlugin(typeof(DepsEntryOrder30), Order = 30)]
public sealed class DepsEntryOrder30(List<string> log, string id, Action<CliPluginContext>? run = null) : DepsEntry(log, id, run);

[CliPlugin(typeof(DepsEntryOrder90), Order = 90)]
public sealed class DepsEntryOrder90(List<string> log, string id, Action<CliPluginContext>? run = null) : DepsEntry(log, id, run);

/// <summary>
/// Plugin dependencies in the loader: dependencies load first, a plugin whose hard dependency is missing, incompatible
/// or did not load is <c>needs-dependencies</c> (registers nothing, listed, kept in installed.json, notified, resolved
/// once it loads), the effective order, host packages count as loaded, <c>context.Provide</c> and <c>context.Plugin</c>.
/// </summary>
[Collection("ServerPlugins")]
public class PluginDependenciesLoaderTests : IAsyncLifetime
{
    private readonly List<string> _dirs = [];
    private readonly List<IHost> _hosts = [];

    /// <summary>What the servers logged (category: message).</summary>
    private readonly List<string> _logs = [];

    private sealed class ListLoggerProvider(List<string> lines) : ILoggerProvider, ILogger
    {
        private string _category = "";

        public ILogger CreateLogger(string categoryName) => new ListLoggerProvider(lines) { _category = categoryName };

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (lines) lines.Add($"{_category}: {formatter(state, exception)}");
        }

        public void Dispose()
        {
        }
    }

    /// <summary>The version of every code plugin of these tests (the test assembly's).</summary>
    private static readonly string CodeVersion = CliInstalledPlugin.FromAssembly(typeof(DepsEntry).Assembly).Version!;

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
        var dir = Path.Combine(Path.GetTempPath(), $"qcli-deps-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private async Task<IHost> StartAsync(string? dataDir = null, Action<CliBuilder>? configure = null)
    {
        dataDir ??= TempDir();
        var host = await new HostBuilder().ConfigureLogging(l => l.AddProvider(new ListLoggerProvider(_logs))).ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddCli(cli =>
            {
                cli.ConfigureServerPlugins(o => o.DataDir = dataDir);
                cli.AllowAnonymousAdmin();
                configure?.Invoke(cli);
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseCli();
            });
        }).StartAsyncOrDispose();
        _hosts.Add(host);
        await host.Services.GetRequiredService<CliServerPlugins>().StartupCheck.WaitAsync(TimeSpan.FromSeconds(10));
        return host;
    }

    private static CliServerPluginState? StateOf(IHost host, string name) =>
        host.Services.GetRequiredService<CliServerPlugins>().States().FirstOrDefault(s => s.Name == name);

    private static string Json(object? value) => JsonSerializer.Serialize(value, new JsonSerializerOptions
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    private static Dictionary<string, string> Map(params (string Key, string Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value);

    // ---------------------------------------------------------------- loading

    [Fact]
    public async Task LoadsADependencyFirst_AndListsTheDeclarations_TheStatuses_AndTheDependents()
    {
        var log = new List<string>();
        var host = await StartAsync(configure: cli => cli
            .AddPlugin(new DepsEntry(log, "store") { Requires = Map(("contacts", ">=1.0")), Optional = Map(("search", "*")) }, id: "store")
            .AddPlugin(new DepsEntry(log, "contacts") { Provides = ["contacts.directory"] }, id: "contacts"));
        Assert.Equal(["contacts", "store"], log);
        var store = StateOf(host, "store")!;
        Assert.Equal(CliServerPluginStatuses.Loaded, store.Status);
        Assert.Equal(Map(("contacts", ">=1.0")), store.Requires);
        Assert.Equal(Map(("search", "*")), store.Optional);
        Assert.Equal(
            $$"""[{"kind":"requires","id":"contacts","range":">=1.0","status":"ok","version":"{{CodeVersion}}"},{"kind":"optional","id":"search","range":"*","status":"missing","message":"needs search: not installed"}]""",
            Json(store.Dependencies));
        var contacts = StateOf(host, "contacts")!;
        Assert.Equal(CliServerPluginStatuses.Loaded, contacts.Status);
        Assert.Equal(["contacts.directory"], contacts.Provides);
        Assert.Equal(["store"], contacts.Dependents);
        Assert.Null(contacts.Requires);
        // The test assembly's listing (one per package) describes the first of its plugins that loaded
        var listed = host.Services.GetRequiredService<CliInstalledPlugins>().All.Single(p => p.Id == typeof(DepsEntry).Assembly.GetName().Name);
        Assert.Equal(("contacts", "code"), (listed.PluginId, listed.Source));
        Assert.Equal(["contacts.directory"], listed.Provides);
        Assert.Equal(["store"], listed.Dependents);
        var json = JsonSerializer.SerializeToNode(listed)!.AsObject();
        Assert.Equal("contacts", json["pluginId"]!.GetValue<string>());
        Assert.False(json.ContainsKey("requires"));
    }

    [Fact]
    public async Task AMissingOrIncompatibleDependency_NeedsDependencies_NothingRegistered_Listed_Notified_TheOthersLoad()
    {
        var log = new List<string>();
        var registered = false;
        var host = await StartAsync(configure: cli => cli
            .AddPlugin(new DepsEntry(log, "store", _ => registered = true) { Requires = Map(("contacts", "*"), ("media", ">=2")), Optional = Map(("search", "*")) }, id: "store")
            .AddPlugin(new DepsEntry(log, "media"), id: "media")
            .AddPlugin(new DepsEntry(log, "notes"), id: "notes"));
        Assert.Equal(["media", "notes"], log);
        Assert.False(registered);
        var store = StateOf(host, "store")!;
        Assert.Equal(CliServerPluginStatuses.NeedsDependencies, store.Status);
        Assert.Null(store.Error);
        Assert.Equal(
            $$"""[{"kind":"requires","id":"contacts","range":"*","status":"missing","message":"needs contacts: not installed"},{"kind":"requires","id":"media","range":">=2","status":"incompatible","version":"{{CodeVersion}}","message":"needs media >=2: {{CodeVersion}} is installed"},{"kind":"optional","id":"search","range":"*","status":"missing","message":"needs search: not installed"}]""",
            Json(store.Dependencies));
        var package = typeof(DepsEntry).Assembly.GetName().Name!;
        var notification = host.Services.GetRequiredService<CliNotificationService>().Get("plugin.needs-dependencies:store")!;
        Assert.Equal(("plugin", "warning", "Plugin store needs other plugins", $"needs contacts: not installed\nneeds media >=2: {CodeVersion} is installed",
            $"/plugins/{Uri.EscapeDataString(package)}", "admin:access"),
            (notification.Kind, notification.Severity, notification.Title, notification.Message, notification.Link, notification.RequiredPermission));
        Assert.Equal(("store", package, "code"), (notification.Data!["plugin"]!.GetValue<string>(), notification.Data["package"]!.GetValue<string>(),
            notification.Data["source"]!.GetValue<string>()));
        Assert.Equal(2, notification.Data["dependencies"]!.AsArray().Count);
        // The log line lists what blocks it only (search is optional, kept in the state)
        List<string> lines;
        lock (_logs) lines = _logs.Where(l => l.Contains("needs dependencies", StringComparison.Ordinal)).ToList();
        Assert.Equal([$"Qodalis.Cli.Plugins: store needs dependencies: contacts (missing), media >=2 (found {CodeVersion})"], lines);
    }

    [Fact]
    public async Task ANeedsDependenciesCodePlugin_OfItsOwnPackage_IsListedWithItsStatus()
    {
        var log = new List<string>();
        var host = await StartAsync(configure: cli => cli.AddPlugin(new DepsEntry(log, "store") { Requires = Map(("contacts", "*")) }, id: "store"));
        var listed = host.Services.GetRequiredService<CliInstalledPlugins>().All.Single(p => p.Id == typeof(DepsEntry).Assembly.GetName().Name);
        Assert.Equal((CliServerPluginStatuses.NeedsDependencies, "store", "code"), (listed.Status, listed.PluginId, listed.Source));
        Assert.Equal("contacts", Assert.Single(listed.Dependencies!).Id);
    }

    [Fact]
    public async Task ADependencyThatFailsOrNeedsConfiguration_MakesItsDependentsNotLoaded_ACascade_OptionalOnesLoad()
    {
        var log = new List<string>();
        var host = await StartAsync(configure: cli => cli
            .AddPlugin(new DepsEntry(log, "site") { Requires = Map(("store", "*")) }, id: "site")
            .AddPlugin(new DepsEntry(log, "store") { Requires = Map(("contacts", "*")) }, id: "store")
            .AddPlugin(new DepsEntry(log, "contacts", _ => throw new InvalidOperationException("no database")), id: "contacts")
            .AddPlugin(new DepsEntry(log, "notes") { Optional = Map(("contacts", "*")) }, id: "notes")
            .AddPlugin(new DepsEntry(log, "mail") { Requires = Map(("smtp", "*")) }, id: "mail")
            .AddPlugin(new DepsEntry(log, "smtp", c => c.NeedsConfiguration("settings.host")), id: "smtp"));
        Assert.Equal(["contacts", "notes", "smtp"], log);
        Assert.Equal(CliServerPluginStatuses.Failed, StateOf(host, "contacts")!.Status);
        var store = StateOf(host, "store")!;
        Assert.Equal(CliServerPluginStatuses.NeedsDependencies, store.Status);
        Assert.Equal(("contacts", "not-loaded", "needs contacts: it did not load"), (store.Dependencies![0].Id, store.Dependencies[0].Status, store.Dependencies[0].Message));
        Assert.Equal(("store", "not-loaded"), (StateOf(host, "site")!.Dependencies![0].Id, StateOf(host, "site")!.Dependencies![0].Status));
        Assert.Equal(CliServerPluginStatuses.NeedsDependencies, StateOf(host, "site")!.Status);
        Assert.Equal(("smtp", "not-loaded"), (StateOf(host, "mail")!.Dependencies![0].Id, StateOf(host, "mail")!.Dependencies![0].Status));
        Assert.Equal(CliServerPluginStatuses.Loaded, StateOf(host, "notes")!.Status);
    }

    [Fact]
    public async Task TheEffectiveOrder_ADependencyOfAnEarlyPluginLoadsBeforeIt()
    {
        var log = new List<string>();
        await StartAsync(configure: cli => cli
            .AddPlugin(new DepsEntryOrder30(log, "other"), id: "other")
            .AddPlugin(new DepsEntryOrder10(log, "auth") { Requires = Map(("crypto", "*")) }, id: "auth")
            .AddPlugin(new DepsEntryOrder90(log, "crypto"), id: "crypto"));
        Assert.Equal(["crypto", "auth", "other"], log);
    }

    [Fact]
    public async Task WithoutDeclarations_TheOrderIsTheDeclaredOne()
    {
        var log = new List<string>();
        await StartAsync(configure: cli => cli
            .AddPlugin(new DepsEntryOrder90(log, "late"), id: "late")
            .AddPlugin(new DepsEntry(log, "a"), id: "a")
            .AddPlugin(new DepsEntryOrder10(log, "early"), id: "early")
            .AddPlugin(new DepsEntry(log, "b"), id: "b"));
        Assert.Equal(["early", "a", "b", "late"], log);
    }

    [Fact]
    public async Task AHostPackage_InstalledWithoutAnEntry_SatisfiesARequirement_ItsVersionIsChecked()
    {
        var log = new List<string>();
        var host = await StartAsync(configure: cli => cli
            .AddInstalledPlugin(new CliInstalledPlugin { Id = "Qodalis.Cli.Plugin.Contacts", Name = "Contacts", Version = "1.0.0-beta.35" })
            .AddPlugin(new DepsEntry(log, "portal") { Requires = Map(("contacts", ">=1.0")) }, id: "portal")
            .AddPlugin(new DepsEntry(log, "newer") { Requires = Map(("contacts", ">=1.0.0-beta.40")) }, id: "newer"));
        Assert.Equal(["portal"], log);
        var newer = StateOf(host, "newer")!;
        Assert.Equal(CliServerPluginStatuses.NeedsDependencies, newer.Status);
        Assert.Equal(("contacts", "incompatible", "1.0.0-beta.35"), (newer.Dependencies![0].Id, newer.Dependencies[0].Status, newer.Dependencies[0].Version));
        Assert.Contains(host.Services.GetRequiredService<CliServerPlugins>().HostPackages, h => h.Id == "contacts");
    }

    [Fact]
    public async Task ACapability_IsSatisfiedByAnyProvider_WhichLoadsFirst()
    {
        var log = new List<string>();
        var host = await StartAsync(configure: cli => cli
            .AddPlugin(new DepsEntry(log, "store") { RequiresCapability = ["messaging.email"] }, id: "store")
            .AddPlugin(new DepsEntry(log, "smtp") { Provides = ["messaging.email"] }, id: "smtp")
            .AddPlugin(new DepsEntry(log, "lonely") { RequiresCapability = ["payments"] }, id: "lonely"));
        Assert.Equal(["smtp", "store"], log);
        Assert.Equal("""[{"kind":"capability","id":"messaging.email","status":"ok","providedBy":["smtp"]}]""", Json(StateOf(host, "store")!.Dependencies));
        var lonely = StateOf(host, "lonely")!;
        Assert.Equal(CliServerPluginStatuses.NeedsDependencies, lonely.Status);
        Assert.Equal(("payments", "missing"), (lonely.Dependencies![0].Id, lonely.Dependencies[0].Status));
    }

    public sealed class SearchIndex
    {
        public int Query() => 42;
    }

    [Fact]
    public async Task Provide_SharesAService_Plugin_DescribesPluginsAndHostPackages()
    {
        var log = new List<string>();
        var seen = new Dictionary<string, CliPluginInfo?>();
        int? answer = null;
        var host = await StartAsync(configure: cli => cli
            .AddInstalledPlugin(new CliInstalledPlugin { Id = "Qodalis.Cli.Plugin.Contacts", Name = "Contacts", Version = "1.2.0" })
            .AddPlugin(new DepsEntry(log, "search", c => c.Provide("search.index", new SearchIndex())) { Provides = ["search.index"] }, id: "search")
            .AddPlugin(new DepsEntry(log, "broken", _ => throw new InvalidOperationException("boom")), id: "broken")
            .AddPlugin(new DepsEntry(log, "store", c =>
            {
                seen["search"] = c.Plugin("search");
                seen["broken"] = c.Plugin("broken");
                seen["contacts"] = c.Plugin("contacts");
                seen["unknown"] = c.Plugin("nope");
                seen["later"] = c.Plugin("late");
                answer = c.Builder.PluginServices.Get<SearchIndex>("search.index")?.Query();
                c.Provide("search.index", "replaced");
            }) { Optional = Map(("search", "*"), ("broken", "*")) }, id: "store")
            .AddPlugin(new DepsEntryOrder90(log, "late"), id: "late"));
        Assert.Equal(("search", CodeVersion, "loaded"), (seen["search"]!.Id, seen["search"]!.Version, seen["search"]!.Status));
        Assert.Equal(("broken", "failed"), (seen["broken"]!.Id, seen["broken"]!.Status));
        Assert.Equal(("contacts", "1.2.0", "loaded"), (seen["contacts"]!.Id, seen["contacts"]!.Version, seen["contacts"]!.Status));
        Assert.Null(seen["unknown"]);
        Assert.Null(seen["later"]);
        Assert.Equal(42, answer);
        // Replaced by another plugin; the registry is one of the server's services
        Assert.Equal("replaced", host.Services.GetRequiredService<CliPluginServices>().Get<string>("search.index"));
    }

    [Fact]
    public void AFieldOfTheEntry_WinsOverTheRecords()
    {
        var record = ServerPluginsTests.Record("store", "Acme.Store", "1.0.0");
        record.Requires = Map(("contacts", "*"));
        record.Provides = ["shop"];
        var entry = new DepsEntry([], "store") { Requires = new Dictionary<string, string>() };
        var d = CliPluginDependencyResolver.Normalize(record.Declaration(), CliServerPlugins.DeclarationOf(entry));
        Assert.Empty(d.Requires);
        Assert.Equal(["shop"], d.Provides);
    }

    // ---------------------------------------------------------------- installed.json

    private static CliServerPluginRecord InstallCopy(string dataDir, string name, IReadOnlyDictionary<string, string>? requires = null, bool copy = true)
    {
        var package = $"Acme.Deps.{name}";
        var plugins = new CliServerPlugins(new CliServerPluginsOptions { DataDir = dataDir });
        var dir = plugins.VersionDir(package, "1.0.0");
        if (copy)
        {
            Directory.CreateDirectory(dir);
            File.Copy(ServerPluginsTests.FixtureDll, Path.Combine(dir, $"{package}.dll"), overwrite: true);
        }
        var record = ServerPluginsTests.Record(name, package, "1.0.0", copy ? CliServerPlugins.FileManifest(dir) : null);
        record.Requires = requires;
        return record;
    }

    private static JsonArray Listed(string dataDir) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(dataDir, CliServerPlugins.DirName, CliServerPlugins.InstalledFile)))!["plugins"]!.AsArray();

    [Fact]
    public async Task InstalledJson_KeepsNeedsDependencies_WithTheUnmetDependencies_ClearedOnceTheyAreInstalled_DependenciesLoadFirst()
    {
        var dataDir = TempDir();
        var store = InstallCopy(dataDir, "store", Map(("contacts", ">=1.0")));
        store.Optional = Map(("search", "*"));
        new CliServerPlugins(new CliServerPluginsOptions { DataDir = dataDir }).Save([store]);
        var first = await StartAsync(dataDir);
        var state = StateOf(first, "store")!;
        Assert.Equal((CliServerPluginStatuses.NeedsDependencies, "marketplace"), (state.Status, state.Source));
        Assert.Equal(Map(("contacts", ">=1.0")), state.Requires);
        var record = Listed(dataDir)[0]!.AsObject();
        Assert.Equal("needs-dependencies", record["status"]!.GetValue<string>());
        Assert.Equal("""[{"kind":"requires","id":"contacts","range":">=1.0","status":"missing","message":"needs contacts >=1.0: not installed"}]""",
            record["unmetDependencies"]!.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal("""{"contacts":">=1.0"}""", record["requires"]!.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.NotNull(first.Services.GetRequiredService<CliNotificationService>().Get("plugin.needs-dependencies:store"));
        var listing = first.Services.GetRequiredService<CliInstalledPlugins>().All.Single(p => p.Id == "Acme.Deps.store");
        Assert.Equal((CliServerPluginStatuses.NeedsDependencies, "store"), (listing.Status, listing.PluginId));
        await first.StopAsync();

        // contacts installed: both load, contacts first; the status and the notification go
        var records = new CliServerPlugins(new CliServerPluginsOptions { DataDir = dataDir }).Records().ToList();
        new CliServerPlugins(new CliServerPluginsOptions { DataDir = dataDir }).Save([.. records, InstallCopy(dataDir, "contacts")]);
        var second = await StartAsync(dataDir);
        var order = second.Services.GetRequiredService<CliInstalledPlugins>().All.Select(p => p.Id).Where(id => id.StartsWith("Acme.Deps.", StringComparison.Ordinal)).ToList();
        Assert.Equal(["Acme.Deps.contacts", "Acme.Deps.store"], order);
        Assert.NotEqual(CliServerPluginStatuses.NeedsDependencies, StateOf(second, "store")!.Status);
        var after = Listed(dataDir)[0]!.AsObject();
        Assert.NotEqual("needs-dependencies", after["status"]?.GetValue<string>());
        Assert.False(after.ContainsKey("unmetDependencies"));
        Assert.Null(second.Services.GetRequiredService<CliNotificationService>().Get("plugin.needs-dependencies:store"));
        Assert.Equal(["store"], StateOf(second, "contacts")!.Dependents);
    }

    [Fact]
    public async Task APluginRequiringAnInstalledPackageThatCannotBePrepared_IsNotLoaded()
    {
        var dataDir = TempDir();
        new CliServerPlugins(new CliServerPluginsOptions { DataDir = dataDir })
            .Save([InstallCopy(dataDir, "store", Map(("contacts", "*"))), InstallCopy(dataDir, "contacts", copy: false)]);
        var host = await StartAsync(dataDir);
        Assert.Equal(CliServerPluginStatuses.Failed, StateOf(host, "contacts")!.Status);
        var store = StateOf(host, "store")!;
        Assert.Equal(CliServerPluginStatuses.NeedsDependencies, store.Status);
        Assert.Equal(("contacts", "not-loaded"), (store.Dependencies![0].Id, store.Dependencies[0].Status));
    }
}
