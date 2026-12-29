using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugins;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests;

/// <summary>A plugin entry of the tests' own, for plugins added in code.</summary>
public sealed class CodeGreeterEntry : IQdPluginEntry
{
    public static bool Fail;

    public void Register(QdPluginContext context)
    {
        var settings = context.Settings(new QdPluginSettingsOptions
        {
            Title = "Greeter",
            Settings =
            [
                new QdConfigSettingDefinition { Key = "greeting", Type = QdConfigEntryTypes.String, Default = "Hi" },
                new QdConfigSettingDefinition { Key = "token", Type = QdConfigEntryTypes.Secret, Required = true },
                new QdConfigSettingDefinition { Key = "name", Type = QdConfigEntryTypes.String, Required = true },
            ],
        });
        context.Services.AddSingleton(new CodeGreeterContext(context.Source, context.Options.ToJsonString()));
        if (Fail) throw new InvalidOperationException("greeter asked to fail");
        context.Builder.AddProcessor(new CodeGreeterProcessor(() => $"{settings.GetValue("settings", "greeting")} {settings.GetValue("settings", "name")}"));
    }
}

public sealed record CodeGreeterContext(string Source, string Options);

/// <summary>A code plugin that asks to share its assemblies (the host has them: nothing is shared).</summary>
public sealed class SharingCodeEntry : IQdPluginEntry
{
    public sealed record Answer(bool Shared);

    public void Register(QdPluginContext context) => context.Services.AddSingleton(new Answer(context.ShareAssemblies()));
}

public sealed class CodeGreeterProcessor(Func<string> text) : CliCommandProcessor
{
    public override string Command { get; set; } = "code-greeter";
    public override string Description { get; set; } = "Greets";

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) => Task.FromResult(text());
}

/// <summary>Plugins installed at runtime (installed.json, the fixture assembly through its own context) and added in code.</summary>
[Collection("ServerPlugins")]
public class ServerPluginsTests : IAsyncLifetime
{
    public const string FixturePackage = "Qodalis.Server.Plugin.TestFixture";

    public static string FixtureDll => Path.Combine(AppContext.BaseDirectory, "server-plugin-fixture", $"{FixturePackage}.dll");

    private readonly List<string> _dirs = [];
    private readonly List<IHost> _hosts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        CodeGreeterEntry.Fail = false;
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
        var dir = Path.Combine(Path.GetTempPath(), $"qd-server-plugins-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    /// <summary>Installs the fixture as the marketplace would: its assembly in server-plugins/&lt;package&gt;/&lt;version&gt;, a record.</summary>
    public static void InstallFixture(string dataDir, string name = "fixture", string package = FixturePackage, string version = "1.0.0",
        bool copy = true, IEnumerable<QdServerPluginRecord>? more = null)
    {
        var plugins = new QdServerPlugins(new QdServerPluginsOptions { DataDir = dataDir });
        var dir = plugins.VersionDir(package, version);
        if (copy)
        {
            Directory.CreateDirectory(dir);
            File.Copy(FixtureDll, Path.Combine(dir, $"{package}.dll"), overwrite: true);
        }
        plugins.Save([.. more ?? [], Record(name, package, version, Directory.Exists(dir) ? QdServerPlugins.FileManifest(dir) : null)]);
    }

    public static QdServerPluginRecord Record(string name, string package, string version, IReadOnlyDictionary<string, string>? files = null) => new()
    {
        Name = name, Package = package, Version = version, Integrity = "sha512-AAAA", Title = "Fixture", Files = files,
        InstalledAt = "2026-11-26T10:00:00.000Z", InstalledBy = "admin",
    };

    private async Task<IHost> StartAsync(string dataDir, Action<QdBuilder>? configure = null)
    {
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.ConfigureServerPlugins(o => o.DataDir = dataDir);
                configure?.Invoke(qd);
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        _hosts.Add(host);
        // Its own settings check after start publishes the states: done before a test reads them or starts another server
        await host.Services.GetRequiredService<QdServerPlugins>().StartupCheck.WaitAsync(TimeSpan.FromSeconds(10));
        return host;
    }

    private static ICliCommandProcessor? Processor(IHost host, string name) =>
        host.Services.GetRequiredService<ICliCommandRegistry>().FindProcessor(name);

    private static async Task<QdServerPlugins> Checked(IHost host)
    {
        var plugins = host.Services.GetRequiredService<QdServerPlugins>();
        await plugins.CheckSettingsAsync();
        return plugins;
    }

    private static Task SetAsync(IHost host, string provider, string key, JsonNode? value) =>
        host.Services.GetRequiredService<IQdConfigService>().UpdateAsync(provider, "settings",
            new QdConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { [key] = value } }, new QdConfigContext(null, _ => true));

    // ---------------------------------------------------------------- installed at runtime

    [Fact]
    public void TheFixture_IsBuiltNextToTheTests_AndNotLoadedByThem()
    {
        Assert.True(File.Exists(FixtureDll));
        Assert.DoesNotContain(AssemblyLoadContext.Default.Assemblies, a => a.GetName().Name == FixturePackage);
        Assert.False(QdPluginLoadContext.HostHas(FixturePackage));
        Assert.True(QdPluginLoadContext.HostHas("Qodalis.Server.Abstractions"));
    }

    [Fact]
    public void FindAssembly_TakesTheCopyOfTheCallersLoadContext_NeverAnotherPlugins()
    {
        var other = TempDir();
        var mine = TempDir();
        File.Copy(FixtureDll, Path.Combine(other, $"{FixturePackage}.dll"));
        File.Copy(FixtureDll, Path.Combine(mine, $"{FixturePackage}.dll"));
        var otherContext = new QdPluginLoadContext("other", other);
        var mineContext = new QdPluginLoadContext("mine", mine);
        try
        {
            // Another plugin loaded its copy first: the AppDomain lists it
            var theirs = otherContext.LoadFromAssemblyPath(Path.Combine(other, $"{FixturePackage}.dll"));
            Assert.Contains(AppDomain.CurrentDomain.GetAssemblies(), a => a == theirs);

            var found = QdPluginLoadContext.FindAssembly(FixturePackage, mineContext);
            Assert.NotNull(found);
            Assert.NotSame(theirs, found);
            Assert.Same(mineContext, AssemblyLoadContext.GetLoadContext(found!));
            // Asked again (now loaded), the same copy; asked by code of that copy, too
            Assert.Same(found, QdPluginLoadContext.FindAssembly(FixturePackage, mineContext));
            Assert.Same(found, QdPluginLoadContext.FindAssembly(FixturePackage, found!));
            // The host's own assemblies come from the host; an unknown one is null
            Assert.Same(typeof(QdServerPlugins).Assembly, QdPluginLoadContext.FindAssembly("Qodalis.Server", mineContext));
            Assert.Null(QdPluginLoadContext.FindAssembly("Acme.Nowhere", mineContext));
        }
        finally
        {
            otherContext.Unload();
            mineContext.Unload();
        }
    }

    [Fact]
    public void ASharedFolder_LendsItsAssemblies_ToAnotherPlugin_LoadedInThatPluginsOwnContext()
    {
        // A driver's folder holds an assembly the consumer and the host lack; the consumer's folder is empty
        var driver = TempDir();
        var consumer = TempDir();
        File.Copy(FixtureDll, Path.Combine(driver, $"{FixturePackage}.dll"));
        var shared = new QdPluginSharedAssemblies();
        var withShare = new QdPluginLoadContext("consumer", consumer, shared);
        var without = new QdPluginLoadContext("alone", consumer);
        try
        {
            Assert.Null(QdPluginLoadContext.FindAssembly(FixturePackage, withShare));
            Assert.True(shared.Add(driver));
            Assert.False(shared.Add(driver + Path.DirectorySeparatorChar + "."));
            Assert.Equal([Path.GetFullPath(driver)], shared.Dirs);

            var found = QdPluginLoadContext.FindAssembly(FixturePackage, withShare);
            Assert.NotNull(found);
            // Loaded in the consumer's own context (bound to its copies), from the driver's folder
            Assert.Same(withShare, AssemblyLoadContext.GetLoadContext(found!));
            Assert.Equal(Path.Combine(Path.GetFullPath(driver), $"{FixturePackage}.dll"), found!.Location);
            // The host's assemblies still come from the host; a context without the shared folders does not see them
            Assert.Same(typeof(QdServerPlugins).Assembly, QdPluginLoadContext.FindAssembly("Qodalis.Server", withShare));
            Assert.Null(QdPluginLoadContext.FindAssembly(FixturePackage, without));
            Assert.Null(QdPluginLoadContext.FindAssembly("Acme.Nowhere", withShare));
            // A plugin's failed lookup never loads a shared assembly in the server's own context
            Assert.DoesNotContain(AssemblyLoadContext.Default.Assemblies, a => a.GetName().Name == FixturePackage);
        }
        finally
        {
            withShare.Unload();
            without.Unload();
        }
    }

    [Fact]
    public async Task AnInstalledPlugin_SharesItsFolder_WhenItAsks_APluginTheHostLoads_SharesNothing()
    {
        var dir = TempDir();
        InstallFixture(dir);
        Directory.CreateDirectory(Path.Combine(dir, "plugin-data", "fixture"));
        File.WriteAllText(Path.Combine(dir, "plugin-data", "fixture", "share"), "");
        var host = await StartAsync(dir, qd => qd.AddPlugin<SharingCodeEntry>(id: "sharing"));
        var plugins = host.Services.GetRequiredService<QdServerPlugins>();
        Assert.Equal([plugins.VersionDir(FixturePackage, "1.0.0")], plugins.SharedAssemblyDirs);
        Assert.False(host.Services.GetRequiredService<SharingCodeEntry.Answer>().Shared);

        // Without the file, nothing is shared
        var plain = TempDir();
        InstallFixture(plain);
        var next = await StartAsync(plain);
        Assert.Empty(next.Services.GetRequiredService<QdServerPlugins>().SharedAssemblyDirs);
    }

    [Fact]
    public async Task AnInstalledPlugin_LoadsThroughItsOwnContext_WithTheHostsContracts_AndRunsItsCommand()
    {
        var dir = TempDir();
        InstallFixture(dir);
        var host = await StartAsync(dir);

        var processor = Processor(host, "fixture-hello");
        Assert.NotNull(processor);
        var assembly = processor!.GetType().Assembly;
        var context = Assert.IsType<QdPluginLoadContext>(AssemblyLoadContext.GetLoadContext(assembly));
        Assert.True(context.IsCollectible);
        Assert.Equal("qd-plugin:fixture", context.Name);
        // One copy of the contracts: the plugin's base class is the host's
        Assert.Same(typeof(CliCommandProcessor), processor.GetType().BaseType);
        Assert.Equal("Hello from qd-plugin:fixture", await processor.HandleAsync(new CliProcessCommand { Command = "fixture-hello" }));

        var installed = host.Services.GetRequiredService<QdInstalledPlugins>().All.Single(p => p.Id == FixturePackage);
        Assert.Equal((QdInstalledPlugin.MarketplaceSource, "1.0.0", "Fixture"), (installed.Source, installed.Version, installed.Name));
        // Its data directory, created
        Assert.True(Directory.Exists(Path.Combine(dir, "plugin-data", "fixture")));
    }

    [Fact]
    public async Task ARequiredSettingWithoutAValue_IsNeedsConfiguration_WithTheMissingKeys_ThenLoadedOnceSet()
    {
        var dir = TempDir();
        InstallFixture(dir);
        var host = await StartAsync(dir);
        var plugins = await Checked(host);
        var state = plugins.States().Single();
        Assert.Equal((QdServerPluginStatuses.NeedsConfiguration, QdServerPluginSources.Marketplace), (state.Status, state.Source));
        Assert.Equal(["settings.apiKey"], state.Missing);
        // Its settings are there to be filled in: required, the secret hidden
        var view = await host.Services.GetRequiredService<IQdConfigService>().GetAsync("fixture", new QdConfigContext(null, _ => true));
        var apiKey = view.Sections.Single().Entries.Single(e => e.Key == "apiKey");
        Assert.True(apiKey.Required);
        Assert.False(apiKey.IsSet);

        await SetAsync(host, "fixture", "apiKey", "s3cret");
        await plugins.CheckSettingsAsync();
        state = plugins.States().Single();
        Assert.Equal(QdServerPluginStatuses.Loaded, state.Status);
        Assert.Null(state.Missing);
        Assert.Null(state.Error);
    }

    [Fact]
    public async Task APluginThatThrows_IsRolledBack_Failed_AndItsErrorKept_ThenClearedOnceItLoads()
    {
        var dir = TempDir();
        InstallFixture(dir);
        Directory.CreateDirectory(Path.Combine(dir, "plugin-data", "fixture"));
        File.WriteAllText(Path.Combine(dir, "plugin-data", "fixture", "fail"), "");
        var host = await StartAsync(dir);

        var state = host.Services.GetRequiredService<QdServerPlugins>().States().Single();
        Assert.Equal((QdServerPluginStatuses.Failed, "fixture asked to fail"), (state.Status, state.Error));
        Assert.Null(Processor(host, "fixture-hello"));
        // The service it added before throwing is gone; its settings stay, so what made it fail can be corrected
        Assert.Single(host.Services.GetServices<IQdConfigProvider>(), p => p.Id == "fixture");
        Assert.Equal("fixture", state.Settings);
        Assert.DoesNotContain(host.Services.GetRequiredService<QdInstalledPlugins>().All, p => p.Id == FixturePackage);
        var plugins = new QdServerPlugins(new QdServerPluginsOptions { DataDir = dir });
        Assert.Equal("fixture asked to fail", plugins.Records().Single().Error);

        File.Delete(Path.Combine(dir, "plugin-data", "fixture", "fail"));
        var again = await StartAsync(dir);
        Assert.NotNull(Processor(again, "fixture-hello"));
        Assert.Null(plugins.Records().Single().Error);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("added")]
    [InlineData("removed")]
    [InlineData("no manifest")]
    public async Task FilesChangedSinceInstall_AreNotLoaded_Failed(string change)
    {
        var dir = TempDir();
        InstallFixture(dir);
        var plugins = new QdServerPlugins(new QdServerPluginsOptions { DataDir = dir });
        var versionDir = plugins.VersionDir(FixturePackage, "1.0.0");
        var record = plugins.Records().Single();
        Assert.Equal([$"{FixturePackage}.dll"], record.Files!.Keys);
        Assert.StartsWith("sha256-", record.Files![$"{FixturePackage}.dll"]);
        switch (change)
        {
            case "changed":
                File.AppendAllText(Path.Combine(versionDir, $"{FixturePackage}.dll"), "x");
                break;
            case "added":
                File.WriteAllBytes(Path.Combine(versionDir, "Evil.dll"), [1, 2, 3]);
                break;
            case "removed":
                plugins.Save([Record("fixture", FixturePackage, "1.0.0",
                    new Dictionary<string, string>(record.Files!) { ["Acme.Dep.dll"] = "sha256-AAAA" })]);
                break;
            default:
                plugins.Save([Record("fixture", FixturePackage, "1.0.0")]);
                break;
        }
        var host = await StartAsync(dir);
        var state = host.Services.GetRequiredService<QdServerPlugins>().States().Single();
        Assert.Equal((QdServerPluginStatuses.Failed, "files changed since install"), (state.Status, state.Error));
        Assert.Null(Processor(host, "fixture-hello"));
        Assert.Equal("files changed since install", new QdServerPlugins(new QdServerPluginsOptions { DataDir = dir }).Records().Single().Error);
    }

    [Fact]
    public async Task TheFilesystemApi_NeverServesTheDataDirectory_EvenBelowAnAllowedPath()
    {
        var root = TempDir();
        var dataDir = Path.Combine(root, "qd-data");
        InstallFixture(dataDir);
        File.WriteAllText(Path.Combine(root, "notes.txt"), "hi");
        var host = await StartAsync(dataDir, qd => qd.AddFileSystem(o => o.AllowedPaths.Add(root)));
        var client = host.GetTestClient();
        Assert.Equal(200, (int)(await client.GetAsync($"/api/qd/fs/cat?path={Uri.EscapeDataString(Path.Combine(root, "notes.txt"))}")).StatusCode);
        foreach (var path in new[] { dataDir, Path.Combine(dataDir, "server-plugins", "installed.json") })
        {
            var res = await client.GetAsync($"/api/qd/fs/{(path == dataDir ? "ls" : "cat")}?path={Uri.EscapeDataString(path)}");
            Assert.Equal(403, (int)res.StatusCode);
        }
        var validator = host.Services.GetRequiredService<Qodalis.Server.FileSystem.FileSystemPathValidator>();
        Assert.NotNull(validator.Validate(Path.Combine(root, "notes.txt")));
        Assert.Null(validator.Validate(Path.Combine(dataDir, "plugin-settings.json")));
    }

    [Fact]
    public async Task AtStartup_TheFoldersOfVersionsNoLongerListed_AreDeleted_BeforeAnythingLoads()
    {
        var dir = TempDir();
        InstallFixture(dir);
        var plugins = new QdServerPlugins(new QdServerPluginsOptions { DataDir = dir });
        void Folder(string relative)
        {
            var path = Path.Combine(plugins.Dir, relative);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "Old.dll"), "x");
        }
        Folder(Path.Combine(FixturePackage, "0.9.0"));                // updated while it was loaded
        Folder(Path.Combine(FixturePackage, "1.0.0.0a1b2c3d.tmp"));   // an interrupted install
        Folder(Path.Combine("Acme.Removed", "2.0.0"));                // removed while it was loaded
        Directory.CreateDirectory(Path.Combine(plugins.Dir, "Acme.Empty"));

        var host = await StartAsync(dir);
        Assert.NotNull(Processor(host, "fixture-hello"));
        Assert.Equal([FixturePackage], Directory.GetDirectories(plugins.Dir).Select(Path.GetFileName));
        Assert.Equal(["1.0.0"], Directory.GetDirectories(Path.Combine(plugins.Dir, FixturePackage)).Select(Path.GetFileName));
        Assert.True(File.Exists(Path.Combine(plugins.Dir, QdServerPlugins.InstalledFile)));
    }

    [Fact]
    public void WithAnUnreadableList_NoFolderIsDeleted()
    {
        var dir = TempDir();
        InstallFixture(dir);
        var plugins = new QdServerPlugins(new QdServerPluginsOptions { DataDir = dir });
        Directory.CreateDirectory(Path.Combine(plugins.Dir, "Acme.Old", "1.0.0"));
        File.WriteAllText(Path.Combine(plugins.Dir, QdServerPlugins.InstalledFile), "{ not json");
        Assert.Empty(plugins.RemoveStaleVersions());
        Assert.True(Directory.Exists(Path.Combine(plugins.Dir, "Acme.Old", "1.0.0")));
        Assert.True(Directory.Exists(plugins.VersionDir(FixturePackage, "1.0.0")));
    }

    [Fact]
    public async Task MissingFiles_Fail_WithoutStoppingTheServer_OrTheOtherPlugins()
    {
        var dir = TempDir();
        InstallFixture(dir, more: [Record("gone", "Acme.Gone", "1.0.0")]);
        var host = await StartAsync(dir);
        var states = host.Services.GetRequiredService<QdServerPlugins>().States();
        var gone = states.Single(s => s.Name == "gone");
        Assert.Equal(QdServerPluginStatuses.Failed, gone.Status);
        Assert.StartsWith("not installed in", gone.Error);
        Assert.NotNull(Processor(host, "fixture-hello"));
        Assert.StartsWith("not installed in", new QdServerPlugins(new QdServerPluginsOptions { DataDir = dir })
            .Records().Single(r => r.Name == "gone").Error);
    }

    [Fact]
    public async Task APackageTheHostAddsInCode_IsSkipped()
    {
        var dir = TempDir();
        InstallFixture(dir, name: "weather", package: "Qodalis.Server.Plugin.Weather", copy: false);
        var host = await StartAsync(dir, qd => qd.AddModule(new Qodalis.Server.Plugin.Weather.WeatherModule()));
        var state = host.Services.GetRequiredService<QdServerPlugins>().States().Single();
        Assert.Equal((QdServerPluginStatuses.Skipped, "already installed by the host"), (state.Status, state.Error));
    }

    [Fact]
    public async Task APackageTheHostOnlyReferences_LoadsTheHostsCopy()
    {
        // The host has Qodalis.Server.Plugin.Weather (a dependency) without adding it: the install turns its entry on, from the
        // host's copy (nothing in the plugin's folder)
        var dir = TempDir();
        InstallFixture(dir, name: "weather", package: "Qodalis.Server.Plugin.Weather", copy: false);
        var host = await StartAsync(dir);
        var state = host.Services.GetRequiredService<QdServerPlugins>().States().Single();
        Assert.Equal((QdServerPluginStatuses.Loaded, null), (state.Status, state.Error));
        Assert.NotNull(Processor(host, "weather"));
        Assert.Same(typeof(Qodalis.Server.Plugin.Weather.WeatherPluginEntry).Assembly,
            Processor(host, "weather")!.GetType().Assembly);
    }

    [Fact]
    public async Task TheFilesystemFromTheMarketplace_TurnsTheServersEntryOn()
    {
        // On .NET the filesystem package is part of the server: its install loads the server's FileSystemPluginEntry
        var dir = TempDir();
        InstallFixture(dir, name: "filesystem", package: "Qodalis.Server.Plugin.FileSystem", copy: false);
        var host = await StartAsync(dir);
        var state = host.Services.GetRequiredService<QdServerPlugins>().States().Single();
        Assert.Equal(QdServerPluginStatuses.NeedsConfiguration, state.Status);
        Assert.NotNull(QdServerPlugins.HostEntry("filesystem", "Qodalis.Server.Plugin.FileSystem"));
        Assert.Null(QdServerPlugins.HostEntry("filesystem", "Acme.Missing"));
        Assert.Null(QdServerPlugins.HostEntry("other", "Qodalis.Server.Plugin.Weather"));
    }

    [Fact]
    public async Task ABrokenInstalledList_LoadsNothing_AndDisabledPluginsLoadNone()
    {
        var dir = TempDir();
        Directory.CreateDirectory(Path.Combine(dir, QdServerPlugins.DirName));
        File.WriteAllText(Path.Combine(dir, QdServerPlugins.DirName, QdServerPlugins.InstalledFile), "{ not json");
        var host = await StartAsync(dir);
        Assert.Empty(host.Services.GetRequiredService<QdServerPlugins>().States());

        var other = TempDir();
        InstallFixture(other);
        var off = await StartAsync(other, qd => qd.ConfigureServerPlugins(o => o.Enabled = false));
        Assert.Empty(off.Services.GetRequiredService<QdServerPlugins>().States());
        Assert.Null(Processor(off, "fixture-hello"));
    }

    [Fact]
    public void PathsOutsideThePluginsDirectory_AreRefused()
    {
        var plugins = new QdServerPlugins(new QdServerPluginsOptions { DataDir = TempDir() });
        Assert.Throws<ArgumentException>(() => plugins.VersionDir("..", "1.0.0"));
        Assert.Throws<ArgumentException>(() => plugins.VersionDir("Acme", "../../x"));
        Assert.Throws<ArgumentException>(() => plugins.VersionDir("Acme/../..", "1.0.0"));
        Assert.EndsWith(Path.Combine("server-plugins", "Acme.Tools", "1.2.3"), plugins.VersionDir("Acme.Tools", "1.2.3"));
    }

    // ---------------------------------------------------------------- added in code

    [Fact]
    public async Task AddPlugin_RunsTheSameEntry_OptionsAreDefaultsWithSourceCode_SavedSettingsOverrideThem()
    {
        var dir = TempDir();
        var host = await StartAsync(dir, qd => qd.AddPlugin<CodeGreeterEntry>(new { greeting = "Hello", name = "Ana" }, id: "greeter"));

        var context = host.Services.GetRequiredService<CodeGreeterContext>();
        Assert.Equal(QdServerPluginSources.Code, context.Source);
        Assert.Equal("{\"greeting\":\"Hello\",\"name\":\"Ana\"}", context.Options);
        Assert.Equal("Hello Ana", await Processor(host, "code-greeter")!.HandleAsync(new CliProcessCommand { Command = "code-greeter" }));

        var config = host.Services.GetRequiredService<IQdConfigService>();
        var entries = (await config.GetAsync("greeter", new QdConfigContext(null, _ => true))).Sections.Single().Entries;
        Assert.Equal(("Hello", QdConfigSources.Code, QdConfigOrigins.Code), (entries[0].Value!.GetValue<string>(), entries[0].Source, entries[0].Origin));
        Assert.Equal(("Ana", QdConfigSources.Code, true), (entries[2].Value!.GetValue<string>(), entries[2].Source, entries[2].Required));
        Assert.Equal((QdConfigSources.Default, QdConfigOrigins.Default, true), (entries[1].Source, entries[1].Origin, entries[1].Required));
        Assert.Null(entries[1].Value);

        var plugins = await Checked(host);
        var state = plugins.States().Single();
        Assert.Equal((QdServerPluginStatuses.NeedsConfiguration, QdServerPluginSources.Code, "greeter"), (state.Status, state.Source, state.Name));
        Assert.Equal(["settings.token"], state.Missing);

        await SetAsync(host, "greeter", "greeting", "Salut");
        await SetAsync(host, "greeter", "token", "t");
        Assert.Equal("Salut Ana", await Processor(host, "code-greeter")!.HandleAsync(new CliProcessCommand { Command = "code-greeter" }));
        entries = (await config.GetAsync("greeter", new QdConfigContext(null, _ => true))).Sections.Single().Entries;
        Assert.Equal(QdConfigOrigins.Setting, entries[0].Origin);
        Assert.Equal((QdConfigOrigins.Setting, true, null), (entries[1].Origin, entries[1].IsSet, entries[1].Value));
        await plugins.CheckSettingsAsync();
        Assert.Equal(QdServerPluginStatuses.Loaded, plugins.States().Single().Status);
    }

    [Fact]
    public async Task PluginSettings_AreKeptInPluginSettingsJson_WhileTheServerKeepsSettingsInMemory_AndWinAfterARestart()
    {
        var dir = TempDir();
        var host = await StartAsync(dir, qd => qd.AddPlugin<CodeGreeterEntry>(new { name = "Ana" }, id: "greeter"));
        await SetAsync(host, "greeter", "name", "Ion");
        await SetAsync(host, "greeter", "token", "t0k3n");
        var file = Path.Combine(dir, QdServerPlugins.SettingsFile);
        Assert.True(File.Exists(file));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

        var again = await StartAsync(dir, qd => qd.AddPlugin<CodeGreeterEntry>(new { name = "Ana" }, id: "greeter"));
        await again.Services.GetRequiredService<QdConfigRegistry>().ReadyAsync();
        Assert.Equal("Hi Ion", await Processor(again, "code-greeter")!.HandleAsync(new CliProcessCommand { Command = "code-greeter" }));
        var entries = (await again.Services.GetRequiredService<IQdConfigService>().GetAsync("greeter", new QdConfigContext(null, _ => true))).Sections.Single().Entries;
        Assert.Equal(("Ion", QdConfigOrigins.Setting), (entries[2].Value!.GetValue<string>(), entries[2].Origin));
        Assert.Equal(QdServerPluginStatuses.Loaded, (await Checked(again)).States().Single().Status);

        // A host with a store of its own keeps the plugins' settings there instead
        var other = TempDir();
        var stored = await StartAsync(other, qd =>
        {
            qd.SetConfigStore(new JsonFileConfigStore(Path.Combine(other, "host.json")));
            qd.AddPlugin<CodeGreeterEntry>(id: "greeter");
        });
        await SetAsync(stored, "greeter", "name", "Ana");
        Assert.False(File.Exists(Path.Combine(other, QdServerPlugins.SettingsFile)));
        Assert.Contains("greeter", File.ReadAllText(Path.Combine(other, "host.json")));
    }

    [Fact]
    public async Task TheInstalledList_AndInstalledJson_CarryStatusMissingAndSettings()
    {
        var dir = TempDir();
        InstallFixture(dir);
        var host = await StartAsync(dir, qd => qd.AddPlugin<CodeGreeterEntry>(id: "greeter"));
        await Checked(host);
        var all = host.Services.GetRequiredService<QdInstalledPlugins>().All;
        var fixture = all.Single(p => p.Id == FixturePackage);
        Assert.Equal((QdInstalledPlugin.MarketplaceSource, QdServerPluginStatuses.NeedsConfiguration, "fixture"), (fixture.Source, fixture.Status, fixture.Settings));
        Assert.Equal(["settings.apiKey"], fixture.Missing);
        var code = all.Single(p => p.Id == typeof(CodeGreeterEntry).Assembly.GetName().Name);
        Assert.Equal((QdInstalledPlugin.CodeSource, QdServerPluginStatuses.NeedsConfiguration, "greeter"), (code.Source, code.Status, code.Settings));
        Assert.Equal(["settings.token", "settings.name"], code.Missing);
        var json = System.Text.Json.JsonSerializer.Serialize(fixture);
        Assert.Contains("\"status\":\"needs-configuration\"", json);
        Assert.Contains("\"settings\":\"fixture\"", json);

        var record = new QdServerPlugins(new QdServerPluginsOptions { DataDir = dir }).Records().Single();
        Assert.Equal((QdServerPluginStatuses.NeedsConfiguration, "fixture", null), (record.Status, record.Settings, record.Error));
        Assert.Equal(["settings.apiKey"], record.Missing);

        await SetAsync(host, "fixture", "apiKey", "k");
        await host.Services.GetRequiredService<QdServerPlugins>().CheckSettingsAsync();
        Assert.Equal((QdServerPluginStatuses.Loaded, null), (fixture.Status, fixture.Missing));
        record = new QdServerPlugins(new QdServerPluginsOptions { DataDir = dir }).Records().Single();
        Assert.Equal((QdServerPluginStatuses.Loaded, null), (record.Status, record.Missing));
    }

    [Fact]
    public void TheLoadOrder_MatchesTheOtherServers()
    {
        Assert.Equal((10, 20, 30, 50, 70), (QdPluginOrder.Auth, QdPluginOrder.ConfigStore, QdPluginOrder.Core, QdPluginOrder.Default, QdPluginOrder.Source));
    }

    [Fact]
    public void DatabaseDrivers_LoadBeforeEveryOtherPlugin()
    {
        // users-efcore declares 5, the first of the others
        Assert.Equal(1, QdPluginOrder.Driver);
        Assert.True(QdPluginOrder.Driver < 5);
    }

    [Fact]
    public async Task AddPlugin_SectionOptions_AndAFailingCodePlugin_IsIsolated()
    {
        var host = await StartAsync(TempDir(), qd => qd.AddPlugin(new CodeGreeterEntry(), JsonNode.Parse("{\"settings\":{\"name\":\"Bo\"}}"), "greeter"));
        Assert.Equal("Hi Bo", await Processor(host, "code-greeter")!.HandleAsync(new CliProcessCommand { Command = "code-greeter" }));

        CodeGreeterEntry.Fail = true;
        var failed = await StartAsync(TempDir(), qd => qd.AddPlugin<CodeGreeterEntry>(id: "greeter"));
        var state = failed.Services.GetRequiredService<QdServerPlugins>().States().Single();
        Assert.Equal((QdServerPluginStatuses.Failed, "greeter asked to fail", QdServerPluginSources.Code), (state.Status, state.Error, state.Source));
        Assert.Null(Processor(failed, "code-greeter"));
        Assert.Null(failed.Services.GetService<CodeGreeterContext>());
        Assert.Throws<ArgumentException>(() => new QdBuilder(new ServiceCollection()).AddPlugin<CodeGreeterEntry>("not an object"));
    }

    [Fact]
    public async Task CodeAndInstalledPlugins_RunInTheirDeclaredOrder()
    {
        // The fixture declares Order = Source (700): it runs after a code plugin of the default order
        var dir = TempDir();
        InstallFixture(dir);
        var host = await StartAsync(dir, qd => qd.AddPlugin<CodeGreeterEntry>(id: "greeter"));
        var providers = host.Services.GetServices<IQdConfigProvider>().Select(p => p.Id).ToList();
        Assert.True(providers.IndexOf("greeter") < providers.IndexOf("fixture"));
        Assert.Equal(["greeter", "fixture"], host.Services.GetRequiredService<QdServerPlugins>().States().Select(s => s.Name));
    }
}
