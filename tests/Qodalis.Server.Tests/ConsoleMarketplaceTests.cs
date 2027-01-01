using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugins;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

using Host = Qodalis.Server.Tests.MarketplaceTestHost;

namespace Qodalis.Server.Tests;

/// <summary>
/// Console plugins from the marketplace (admin plugin): browsing with annotations, the trust policy (verified,
/// listed, off), the Console API, downloads from jsDelivr then unpkg checked against the marketplace's sha384 (a
/// mismatch stores nothing), an unreachable marketplace, install / update / remove, live registration and serving at
/// /qd/modules/&lt;id&gt;/, persistence across a restart, id clashes, path-traversal-safe names, permissions on a
/// protected server, audit and events, and the <c>admin console</c> command. A fake marketplace and CDN: no network.
/// </summary>
public sealed class ConsoleMarketplaceTests : IAsyncLifetime
{
    private const string Market = FakeMarketplaceNet.Market;
    private const string Api = Market + "/api/v1/qd/marketplace";
    private const string Jsdelivr = FakeMarketplaceNet.Jsdelivr;
    private const string Unpkg = FakeMarketplaceNet.Unpkg;
    private const string V1 = "/api/v1/qd";
    private const string Base = V1 + "/console/marketplace";
    private const string Tickets = "@acme/console-plugin-tickets";
    private const string Jobs = "@qodalis/console-module-jobs";

    private readonly MarketplaceTestServers _servers = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _servers.DisposeAsync();

    private string TempDir() => _servers.TempDir();

    private static FakeVersion[] V(params string[] versions) => versions.Select(v => new FakeVersion(v)).ToArray();

    private static string[] Entries(string dir) =>
        Directory.Exists(dir) ? Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()! : [];

    private static async Task<JsonNode> Json(HttpResponseMessage res) => JsonNode.Parse(await res.Content.ReadAsStringAsync())!;

    private static async Task<string?> Error(HttpResponseMessage res) => (await Json(res))["error"]?.GetValue<string>();

    private Task<Host> StartAsync(FakeMarketplaceNet? net = null, string? dir = null, string? install = null,
        Action<QdBuilder>? configure = null, bool enabled = true, string? contentRoot = null, bool setDir = true) =>
        _servers.StartAsync(net, dir, install, configure, enabled, contentRoot, setDir);

    private Task<(UsersTestHost Host, FakeMarketplaceNet Net, string Dir, Dictionary<string, string> Tokens)> StartProtectedAsync(
        Dictionary<string, string[]> users) => _servers.StartProtectedAsync(users);

    private static List<string> ExtensionIds(JsonNode body) =>
        body["extensions"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).ToList();

    private static async Task<JsonObject?> Extension(Host h, string id) =>
        (await Json(await h.Get($"{V1}/console/extensions")))["extensions"]!.AsArray()
        .FirstOrDefault(e => e!["id"]!.GetValue<string>() == id)?.AsObject();

    // ---------------------------------------------------------------- helpers

    [Fact]
    public void DerivesThePageId_OfficialModulesBySuffix_ElseTheExtensionId_ElseThePackageName()
    {
        Assert.Equal("jobs", ConsoleMarketplace.PluginId("@qodalis/console-module-jobs"));
        Assert.Equal("data-explorer", ConsoleMarketplace.PluginId("@qodalis/console-module-data-explorer", "other"));
        Assert.Equal("helpdesk", ConsoleMarketplace.PluginId("@acme/console-plugin-tickets", "helpdesk"));
        Assert.Equal("tickets", ConsoleMarketplace.PluginId("@acme/console-plugin-tickets", "Bad Id"));
        Assert.Equal("crm", ConsoleMarketplace.PluginId("@acme/console-plugin-crm"));
        Assert.Equal("my-page-v2", ConsoleMarketplace.PluginId("my.page_v2"));
        Assert.Null(ConsoleMarketplace.PluginId("___"));
    }

    [Fact]
    public void KeepsNamesInsideTheStorageDirectory_ScopedNamesBecomeScopePlusName_TraversalIsRefused()
    {
        Assert.Equal("@acme+tickets", ConsoleMarketplace.DirName("@acme/tickets"));
        Assert.Equal("tickets", ConsoleMarketplace.DirName("tickets"));
        foreach (var bad in new[] { "../etc", "..", ".hidden", "@acme/../../x", "a/b", "@acme/x/y", "UPPER", "a\\b", "", new string('x', 215), "@/x", "a\0b", "x\n" })
        {
            Assert.False(ConsoleMarketplace.IsValidName(bad), bad);
            Assert.Equal("invalid package name", Assert.Throws<ConsoleMarketplaceException>(() => ConsoleMarketplace.DirName(bad)).Message);
        }
    }

    [Fact]
    public void ComparesVersionsAsSemver_PrereleasesBeforeTheirRelease()
    {
        var sorted = new[] { "1.0.0", "1.0.0-beta.10", "1.0.0-beta.2", "0.9.9", "1.0.0-alpha", "1.10.0", "1.2.0" }
            .Order(Comparer<string>.Create(ConsoleMarketplace.CompareVersions));
        Assert.Equal(["0.9.9", "1.0.0-alpha", "1.0.0-beta.2", "1.0.0-beta.10", "1.0.0", "1.2.0", "1.10.0"], sorted);
    }

    [Fact]
    public void ReadsTheDotnetServerPackageFromEitherForm_Sha384AsSri()
    {
        Assert.Equal("Qodalis.Server.Plugin.Jobs", ConsoleMarketplace.DotnetServerPackage(JsonNode.Parse("""{"node":"@qodalis/server-plugin-jobs","dotnet":"Qodalis.Server.Plugin.Jobs"}""")));
        Assert.Equal("Y", ConsoleMarketplace.DotnetServerPackage(JsonNode.Parse("""[{"ecosystem":"npm","name":"x"},{"ecosystem":"nuget","name":"Y","install":"dotnet add package Y"}]""")));
        Assert.Null(ConsoleMarketplace.DotnetServerPackage(null));
        Assert.Null(ConsoleMarketplace.DotnetServerPackage(JsonNode.Parse("""{"node":"x"}""")));
        Assert.Equal(FakeMarketplaceNet.IntegrityOf("abc"u8.ToArray()), ConsoleMarketplace.Sha384Integrity("abc"u8));
    }

    [Fact]
    public void RefusesAnInvalidMarketplaceUrlOrPolicy()
    {
        Assert.StartsWith("invalid plugin store url", Assert.Throws<ArgumentException>(() => new ConsoleMarketplaceOptions { Url = "ftp://x" }.Validate()).Message);
        Assert.StartsWith("invalid plugin store install policy", Assert.Throws<ArgumentException>(() => new ConsoleMarketplaceOptions { Install = "everyone" }.Validate()).Message);
        new ConsoleMarketplaceOptions { Enabled = false, Url = "ftp://x" }.Validate();
        Assert.Throws<ArgumentException>(() => new ConsoleMarketplace(new ConsoleMarketplaceOptions { Url = "x" }, "/tmp", new QdConsoleExtensions([]), () => []));
    }

    [Fact]
    public async Task TheDefaultDirectory_IsConsolePluginsInTheServersDataDir()
    {
        var root = TempDir();
        var dataDir = Path.Combine(root, "data");
        var h = await StartAsync(setDir: false, configure: qd => qd.ConfigureServerPlugins(o => o.DataDir = dataDir));
        Assert.Equal(Path.Combine(Path.GetFullPath(dataDir), "console-plugins"), h.Service<ConsoleMarketplace>().Dir);
        Assert.Equal(PluginsFolder.DataDirHint, h.Service<ConsoleMarketplace>().FolderHint);
        // An explicit Dir wins
        var dir = Path.Combine(root, "mine");
        var own = await StartAsync(dir: dir, configure: qd => qd.ConfigureServerPlugins(o => o.DataDir = dataDir));
        Assert.Equal(Path.GetFullPath(dir), own.Service<ConsoleMarketplace>().Dir);
        Assert.Equal(PluginsFolder.MarketplaceDirHint, own.Service<ConsoleMarketplace>().FolderHint);
    }

    [Fact]
    public void PluginsFolder_NamesTheFolderTheReasonAndTheHint_OnlyForFileSystemErrorsOnIt()
    {
        var folder = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "app", "qd-data", "console-plugins"));
        var parent = Path.GetDirectoryName(folder)!;
        var message = $"cannot write the plugins folder {folder}: permission denied (EACCES). {PluginsFolder.DataDirHint}";
        Assert.Equal(message, PluginsFolder.ErrorFor(new UnauthorizedAccessException($"Access to the path '{parent}' is denied."), folder, PluginsFolder.DataDirHint));
        Assert.Equal(message, PluginsFolder.ErrorFor(new UnauthorizedAccessException($"Access to the path '{Path.Combine(folder, "installed.json")}' is denied."), folder, PluginsFolder.DataDirHint));
        Assert.Equal($"cannot write the plugins folder {folder}: read-only file system (EROFS). {PluginsFolder.DataDirHint}",
            PluginsFolder.ErrorFor(new IOException($"Read-only file system : '{folder}'", 30), folder, PluginsFolder.DataDirHint));
        Assert.Contains("no space left on device (ENOSPC)", PluginsFolder.ErrorFor(new IOException($"No space left on device : '{folder}'", 28), folder, PluginsFolder.DataDirHint));
        // Not about the folder: another path, an IOException without a path, anything else
        Assert.Null(PluginsFolder.ErrorFor(new UnauthorizedAccessException("Access to the path '/etc/other' is denied."), folder, PluginsFolder.DataDirHint));
        Assert.Null(PluginsFolder.ErrorFor(new IOException("Unable to read data from the transport connection", 104), folder, PluginsFolder.DataDirHint));
        Assert.Null(PluginsFolder.ErrorFor(new InvalidOperationException("boom"), folder, PluginsFolder.DataDirHint));
    }

    [Fact]
    public void PluginsFolder_FindsAFolderThatCannotBeCreatedOrWritten_WithoutCreatingIt()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return; // needs Unix permissions and a non-root user
        var root = TempDir();
        var folder = Path.Combine(root, "a", "b");
        Assert.Null(PluginsFolder.UnwritableCode(folder));
        Assert.False(Directory.Exists(Path.Combine(root, "a")));
        Assert.Empty(Directory.GetFileSystemEntries(root));
        try
        {
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Assert.Equal("EACCES", PluginsFolder.UnwritableCode(folder));
            Assert.Equal($"the plugin store cannot write the plugins folder {folder}: permission denied (EACCES). Installing, updating and removing plugins will fail. {PluginsFolder.DataDirHint}.",
                PluginsFolder.UnwritableWarning([(folder, PluginsFolder.DataDirHint)]));
            Assert.Null(PluginsFolder.UnwritableWarning([]));
        }
        finally
        {
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void QdDataDir_MovesTheDataDirectory_WhenDataDirIsNotSet()
    {
        var root = TempDir();
        // The environment is not changed: other tests run in parallel
        Assert.Equal(Path.GetFullPath(root), QdServerPluginsOptions.ResolveDataDir(null, root));
        Assert.Equal(Path.GetFullPath(Path.Combine(root, "own")), QdServerPluginsOptions.ResolveDataDir(Path.Combine(root, "own"), root));
        Assert.Equal(Path.Combine(Directory.GetCurrentDirectory(), "qd-data"), QdServerPluginsOptions.ResolveDataDir(null, null));
        Assert.Equal(Path.Combine(Directory.GetCurrentDirectory(), "qd-data"), QdServerPluginsOptions.ResolveDataDir("", ""));
        Assert.Equal("QD_DATA_DIR", QdServerPluginsOptions.DataDirEnvironmentVariable);
        var own = Path.Combine(root, "own");
        Assert.Equal(Path.Combine(Path.GetFullPath(own), "server-plugins"), new QdServerPlugins(new QdServerPluginsOptions { DataDir = own }).Dir);
    }

    [Fact]
    public async Task UnwritableFolder_InstallUpdateAndRemove_Answer500NamingTheFolder_AndTheCommandPrintsIt()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return; // needs Unix permissions and a non-root user
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0", "1.1.0"), title: "Tickets");
        var parent = TempDir();
        var dataDir = Path.Combine(parent, "qd-data");
        var h = await StartAsync(net, setDir: false, install: "verified", configure: qd => qd.ConfigureServerPlugins(o => o.DataDir = dataDir));
        var folder = Path.Combine(dataDir, "console-plugins");
        var expected = $"cannot write the plugins folder {folder}: permission denied (EACCES). {PluginsFolder.DataDirHint}";
        try
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var install = await h.Post(new { name = Tickets, version = "1.0.0" });
            Assert.Equal(500, (int)install.StatusCode);
            Assert.Equal(expected, await Error(install));
            Assert.Equal($"Error: {expected}", await h.Run($"admin console install {Tickets}@1.0.0"));

            // Installed while writable, then the folder turns read-only
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.Equal(201, (int)(await h.Post(new { name = Tickets, version = "1.0.0" })).StatusCode);
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var update = await h.Put(Tickets);
            Assert.Equal(500, (int)update.StatusCode);
            Assert.Equal(expected, await Error(update));
            var remove = await h.Delete(Tickets);
            Assert.Equal(500, (int)remove.StatusCode);
            Assert.Equal(expected, await Error(remove));
        }
        finally
        {
            var all = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            File.SetUnixFileMode(parent, all);
            if (Directory.Exists(folder)) File.SetUnixFileMode(folder, all);
        }
    }

    [Fact]
    public async Task UnwritableExplicitDir_NamesTheMarketplacesDir()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return; // needs Unix permissions and a non-root user
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"), title: "Tickets");
        var parent = TempDir();
        var dir = Path.Combine(parent, "plugins");
        var h = await StartAsync(net, dir: dir);
        try
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var res = await h.Post(new { name = Tickets });
            Assert.Equal(500, (int)res.StatusCode);
            Assert.Equal($"cannot write the plugins folder {dir}: permission denied (EACCES). {PluginsFolder.MarketplaceDirHint}", await Error(res));
        }
        finally
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // ---------------------------------------------------------------- browsing

    [Fact]
    public async Task GetRoot_ReportsTheMarketplace_ThePolicy_AndTheConsoleApi()
    {
        var h = await StartAsync();
        var res = await h.Get(Base);
        Assert.Equal(200, (int)res.StatusCode);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        Assert.Equal("""{"marketplaceUrl":"https://market.test","install":"verified","consoleApi":2}""", await res.Content.ReadAsStringAsync());
        Assert.Equal(401, (int)(await h.Get(Base, auth: false)).StatusCode);
    }

    [Fact]
    public async Task GetPlugins_ProxiesKindDashboard_AndAnnotatesEachItem()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Jobs, V("1.0.0", "1.1.0"), icon: "⏱️", title: "Jobs", serverPackages: new JsonObject { ["dotnet"] = "Qodalis.Server.Plugin.Jobs" });
        net.Publish(Tickets, V("2.0.0"), verified: false);
        net.Publish("@acme/console-plugin-next", [new FakeVersion("3.0.0", DashboardApi: 3)]);
        net.Publish("@acme/web-thing", V("1.0.0"), kind: "web");
        var h = await StartAsync(net);
        var res = await h.Get($"{Base}/plugins?query=&page=1&pageSize=10");
        Assert.Equal(200, (int)res.StatusCode);
        var listUrl = new Uri(net.Calls.First(c => c.StartsWith($"{Api}/plugins?", StringComparison.Ordinal)));
        var query = System.Web.HttpUtility.ParseQueryString(listUrl.Query);
        Assert.Equal("dashboard", query["kind"]);
        Assert.Equal("2", query["dashboardApi"]);
        Assert.Equal("10", query["pageSize"]);
        var body = await Json(res);
        Assert.Equal(3, body["total"]!.GetValue<int>());
        Assert.Equal(1, body["page"]!.GetValue<int>());
        Assert.Equal(10, body["pageSize"]!.GetValue<int>());
        var byName = body["items"]!.AsArray().ToDictionary(i => i!["name"]!.GetValue<string>(), i => i!.AsObject());
        Assert.Equal(new[] { "@acme/console-plugin-next", Jobs, Tickets }.Order(), byName.Keys.Order());
        var jobs = byName[Jobs];
        Assert.Equal("dashboard", jobs["kind"]!.GetValue<string>());
        Assert.True(jobs["publisher"]!["verified"]!.GetValue<bool>());
        Assert.Null(jobs["installed"]);
        Assert.True(jobs.ContainsKey("installed"));
        Assert.False(jobs["updateAvailable"]!.GetValue<bool>());
        Assert.True(jobs["allowed"]!.GetValue<bool>());
        Assert.False(jobs.ContainsKey("blockedReason"));
        Assert.Equal("""{"serverPackage":"Qodalis.Server.Plugin.Jobs","installed":false}""", jobs["requires"]!.ToJsonString());
        Assert.False(byName[Tickets]["allowed"]!.GetValue<bool>());
        Assert.Equal("unverified publisher", byName[Tickets]["blockedReason"]!.GetValue<string>());
        Assert.True(byName[Tickets].ContainsKey("requires"));
        Assert.Null(byName[Tickets]["requires"]);
        Assert.Equal("needs Console API 3", byName["@acme/console-plugin-next"]["blockedReason"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheStoreLists_AreKeptInTheCache_RefreshAsksAgain_AtMostOncePerTenSeconds()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Jobs, V("1.0.0"));
        var h = await StartAsync(net);
        int Asked() => net.Calls.Count(c => c.Contains("/plugins?"));
        await h.Get($"{Base}/plugins");
        await h.Get($"{Base}/plugins");
        Assert.Equal(1, Asked());
        await h.Get($"{Base}/plugins?refresh=1");
        Assert.Equal(2, Asked());
        await h.Get($"{Base}/plugins?refresh=1"); // ignored: refreshed in the last 10 seconds
        Assert.Equal(2, Asked());
    }

    [Fact]
    public async Task AMarketplaceIgnoringTheKindFilter_OnlyItsConsolePlugins_CountedOnTheirOwn()
    {
        var net = new FakeMarketplaceNet { IgnoresKind = true };
        net.Publish(Jobs, V("1.0.0"));
        foreach (var name in new[] { "@acme/web-one", "@acme/web-two", "@acme/web-three" }) net.Publish(name, V("1.0.0"), kind: "web");
        var h = await StartAsync(net);

        var body = await Json(await h.Get($"{Base}/plugins"));
        Assert.Equal([Jobs], body["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()));
        Assert.Equal(1, body["total"]!.GetValue<int>());

        // Only web plugins: an empty list with nothing counted
        lock (net.Plugins) net.Plugins.Remove(Jobs);
        var none = await Json(await h.Get($"{Base}/plugins?refresh=1"));
        Assert.Empty(none["items"]!.AsArray());
        Assert.Equal(0, none["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task RequiresInstalled_FollowsTheServerPluginsTheServerHas()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Jobs, V("1.0.0"), serverPackages: JsonNode.Parse("""[{"ecosystem":"npm","name":"@qodalis/server-plugin-admin"},{"ecosystem":"nuget","name":"Qodalis.Server.Plugin.Admin","install":"dotnet add package Qodalis.Server.Plugin.Admin"}]"""));
        var h = await StartAsync(net);
        var item = (await Json(await h.Get($"{Base}/plugins")))["items"]![0]!;
        Assert.Equal("""{"serverPackage":"Qodalis.Server.Plugin.Admin","installed":true}""", item["requires"]!.ToJsonString());
    }

    [Fact]
    public async Task InstallListed_AllowsUnverifiedPublishers_InstallOff_BlocksEverything()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("2.0.0"), verified: false);
        var listed = await StartAsync(net, install: "listed");
        Assert.True((await Json(await listed.Get($"{Base}/plugins")))["items"]![0]!["allowed"]!.GetValue<bool>());
        var off = await StartAsync(net, install: "off");
        Assert.Equal("off", (await Json(await off.Get(Base)))["install"]!.GetValue<string>());
        var item = (await Json(await off.Get($"{Base}/plugins")))["items"]![0]!;
        Assert.False(item["allowed"]!.GetValue<bool>());
        Assert.Equal("install disabled", item["blockedReason"]!.GetValue<string>());
    }

    [Fact]
    public async Task GetPluginByName_DetailsAndVersions_Annotated_ScopedNamesRawOrEncoded()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0"), new FakeVersion("1.1.0", Status: "flagged"), new FakeVersion("2.0.0", DashboardApi: 3)]);
        var h = await StartAsync(net);
        foreach (var path in new[] { $"{Base}/plugins/{Tickets}", $"{Base}/plugins/{Uri.EscapeDataString(Tickets)}" })
        {
            var res = await h.Get(path);
            Assert.Equal(200, (int)res.StatusCode);
            var body = await Json(res);
            Assert.Equal(Tickets, body["name"]!.GetValue<string>());
            Assert.Null(body["installed"]);
            Assert.True(body["allowed"]!.GetValue<bool>());
            Assert.False(body["updateAvailable"]!.GetValue<bool>());
            var versions = body["versions"]!.AsArray().ToDictionary(v => v!["version"]!.GetValue<string>(), v => v!);
            Assert.True(versions["1.0.0"]["allowed"]!.GetValue<bool>());
            Assert.Equal(["dist/extension.js", "dist/extension.css"], versions["1.0.0"]["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()));
            Assert.False(versions["1.1.0"]["allowed"]!.GetValue<bool>());
            Assert.Equal("version flagged", versions["1.1.0"]["blockedReason"]!.GetValue<string>());
            Assert.Equal("needs Console API 3", versions["2.0.0"]["blockedReason"]!.GetValue<string>());
        }
        Assert.Equal("plugin not found: @acme/missing", await Error(await h.Get($"{Base}/plugins/@acme/missing")));
        Assert.Equal(400, (int)(await h.Get($"{Base}/plugins/..%2F..%2Fetc")).StatusCode);
    }

    [Fact]
    public async Task AnUnreachableMarketplace_Is502_MarketplaceUnreachable()
    {
        var net = new FakeMarketplaceNet { MarketplaceDown = true };
        var h = await StartAsync(net);
        foreach (var res in new[] { await h.Get($"{Base}/plugins"), await h.Get($"{Base}/plugins/{Tickets}"), await h.Post(new { name = Tickets }) })
        {
            Assert.Equal(502, (int)res.StatusCode);
            Assert.Equal("""{"error":"plugin store unreachable"}""", await res.Content.ReadAsStringAsync());
        }
        Assert.Empty(Entries(h.Dir));
        // a marketplace answering 500 counts as unreachable too
        var broken = await StartAsync(new FakeMarketplaceNet { MarketplaceStatus = HttpStatusCode.InternalServerError });
        Assert.Equal(502, (int)(await broken.Get($"{Base}/plugins")).StatusCode);
    }

    [Fact]
    public async Task RejectsBadPagingParameters()
    {
        var h = await StartAsync();
        Assert.Equal("invalid page", await Error(await h.Get($"{Base}/plugins?page=0")));
        Assert.Equal("invalid pageSize", await Error(await h.Get($"{Base}/plugins?pageSize=101")));
        Assert.Equal("invalid page", await Error(await h.Get($"{Base}/plugins?page=x")));
    }

    // ---------------------------------------------------------------- install, update, remove

    [Fact]
    public async Task InstallsTheNewestFittingVersion_Verified_Stored_RegisteredLive_AndServedFromThisServer()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Jobs, [new FakeVersion("1.0.0"), new FakeVersion("1.1.0"), new FakeVersion("2.0.0", DashboardApi: 3), new FakeVersion("1.2.0", Status: "pending")],
            title: "Jobs", icon: "⏱️");
        var h = await StartAsync(net);
        Assert.Null(await Extension(h, "jobs"));

        var res = await h.Post(new { name = Jobs });
        Assert.Equal(201, (int)res.StatusCode);
        var body = (await Json(res)).AsObject();
        Assert.Equal(["name", "version", "title", "icon", "id", "installedAt", "installedBy", "hasConfig"], body.Select(p => p.Key));
        Assert.Equal(Jobs, body["name"]!.GetValue<string>());
        Assert.Equal("1.1.0", body["version"]!.GetValue<string>());
        Assert.Equal("Jobs", body["title"]!.GetValue<string>());
        Assert.Equal("⏱️", body["icon"]!.GetValue<string>());
        Assert.Equal("jobs", body["id"]!.GetValue<string>());
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$", body["installedAt"]!.GetValue<string>());
        Assert.Equal("admin", body["installedBy"]!.GetValue<string>());

        // stored: <dir>/<safe-name>/<version>/{extension.js,extension.css} and installed.json, no staging leftovers
        Assert.Equal(["extension.css", "extension.js"], Entries(Path.Combine(h.Dir, "@qodalis+console-module-jobs", "1.1.0")));
        Assert.Equal(["@qodalis+console-module-jobs", "installed.json"], Entries(h.Dir));
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(h.Dir, "installed.json")))!["plugins"]!.AsArray();
        var record = Assert.Single(saved)!.AsObject();
        Assert.Equal(["name", "version", "id", "title", "icon", "files", "installedAt", "installedBy"], record.Select(p => p.Key));
        Assert.Equal(body["installedAt"]!.GetValue<string>(), record["installedAt"]!.GetValue<string>());
        Assert.Equal(["extension.js:dist/extension.js", "extension.css:dist/extension.css"],
            record["files"]!.AsArray().Select(f => $"{f!["file"]}:{f["path"]}"));
        Assert.All(record["files"]!.AsArray(), f =>
        {
            Assert.StartsWith("sha384-", f!["integrity"]!.GetValue<string>());
            Assert.True(f["size"]!.GetValue<long>() > 0);
        });
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(h.Dir, "installed.json")));
        // downloaded from jsDelivr (unpkg not needed)
        Assert.Equal([$"{Jsdelivr}/{Jobs}@1.1.0/dist/extension.js", $"{Jsdelivr}/{Jobs}@1.1.0/dist/extension.css"], net.CdnCalls());

        // live in the extensions list, marked as from the marketplace
        var page = (await Extension(h, "jobs"))!;
        Assert.Equal(["id", "title", "icon", "entry", "styles", "version", "package", "source"], page.Select(p => p.Key));
        Assert.Equal(Jobs, page["package"]!.GetValue<string>());
        Assert.Equal("Jobs", page["title"]!.GetValue<string>());
        Assert.Equal("⏱️", page["icon"]!.GetValue<string>());
        Assert.Equal("1.1.0", page["version"]!.GetValue<string>());
        Assert.Equal("marketplace", page["source"]!.GetValue<string>());
        var entry = page["entry"]!.GetValue<string>();
        Assert.Matches(@"^/qd/modules/jobs/extension\.js\?v=[0-9a-f]{12}$", entry);
        var style = Assert.Single(page["styles"]!.AsArray())!.GetValue<string>();
        Assert.Matches(@"^/qd/modules/jobs/extension\.css\?v=[0-9a-f]{12}$", style);

        // served from this server's origin, no sign-in, with an ETag
        var js = await h.Get(entry, auth: false);
        Assert.Equal(200, (int)js.StatusCode);
        Assert.Equal("text/javascript", js.Content.Headers.ContentType!.MediaType);
        // the entry's ?v= is the file's own hash: that URL never changes its content (immutable); the bare URL is revalidated
        Assert.Equal("public, max-age=31536000, immutable", js.Headers.CacheControl?.ToString());
        Assert.Equal("no-cache", (await h.Get("/qd/modules/jobs/extension.js", auth: false)).Headers.CacheControl?.ToString());
        Assert.Contains("version: '1.1.0'", await js.Content.ReadAsStringAsync());
        var conditional = new HttpRequestMessage(HttpMethod.Get, "/qd/modules/jobs/extension.js");
        conditional.Headers.TryAddWithoutValidation("If-None-Match", js.Headers.ETag!.ToString());
        Assert.Equal(304, (int)(await h.Client.SendAsync(conditional)).StatusCode);
        Assert.Equal("text/css", (await h.Get(style, auth: false)).Content.Headers.ContentType!.MediaType);
        Assert.Equal(404, (int)(await h.Get("/qd/modules/jobs/installed.json", auth: false)).StatusCode);
        Assert.Equal(404, (int)(await h.Get("/qd/modules/jobs/..%2F..%2Finstalled.json", auth: false)).StatusCode);
        Assert.Equal(404, (int)(await h.Get("/qd/modules/other/extension.js", auth: false)).StatusCode);

        // audit and event
        var audit = Assert.Single(h.Audit.Entries);
        Assert.Equal("console.plugin.install", audit.Event);
        Assert.Equal("admin", audit.Username);
        Assert.Equal("admin", audit.Actor);
        Assert.Equal(Jobs, audit.Target);
        Assert.Equal($"{Jobs}@1.1.0", audit.Details);
        Assert.Equal("name=@qodalis/console-module-jobs,version=1.1.0,id=jobs", string.Join(',', audit.Properties!.Select(p => $"{p.Key}={p.Value}")));
        var e = Assert.Single(h.Events);
        Assert.Equal("console:extensions-changed", e.Type);
        Assert.Equal("admin:access", e.Audience.Permission);
        Assert.Equal("action=install,name=@qodalis/console-module-jobs,version=1.1.0,id=jobs", Data(e));

        // GET /installed, the list item now annotated
        var installed = await Json(await h.Get($"{Base}/installed"));
        var expected = body.DeepClone().AsObject();
        expected["updateAvailable"] = false;
        Assert.Equal(new JsonArray(expected).ToJsonString(), installed.ToJsonString());
        Assert.Equal("1.1.0", (await Json(await h.Get($"{Base}/plugins")))["items"]![0]!["installed"]!["version"]!.GetValue<string>());
    }

    private static string Data(QdEvent e) => string.Join(',', e.Data.Where(p => p.Key != "timestamp").Select(p => $"{p.Key}={p.Value}"));

    [Fact]
    public async Task InstallsAGivenVersion_RefusesUnknownUnlistedInvalidAndTooNewVersions()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0"), new FakeVersion("1.1.0", Status: "flagged"), new FakeVersion("2.0.0", DashboardApi: 3)]);
        var h = await StartAsync(net);
        Assert.Equal($"version not found: {Tickets}@9.9.9", await Error(await h.Post(new { name = Tickets, version = "9.9.9" })));
        Assert.Equal(404, (int)(await h.Post(new { name = Tickets, version = "1.1.0" })).StatusCode);
        Assert.Equal("needs Console API 3", await Error(await h.Post(new { name = Tickets, version = "2.0.0" })));
        Assert.Equal("invalid version", await Error(await h.Post(new { name = Tickets, version = "../1" })));
        Assert.Equal("invalid version", await Error(await h.Post(new { name = Tickets, version = 1 })));
        Assert.Equal("invalid package name", await Error(await h.Post(new { })));
        Assert.Equal("invalid package name", await Error(await h.Post(new { name = 5 })));
        Assert.Equal("plugin not found: @acme/missing", await Error(await h.Post(new { name = "@acme/missing" })));
        var ok = await h.Post(new { name = Tickets, version = "1.0.0" });
        Assert.Equal(201, (int)ok.StatusCode);
        var body = await Json(ok);
        Assert.Equal("1.0.0", body["version"]!.GetValue<string>());
        Assert.Equal("tickets", body["id"]!.GetValue<string>());
        Assert.Equal("console-plugin-tickets", body["title"]!.GetValue<string>());
        Assert.True(body.AsObject().ContainsKey("icon"));
        Assert.Null(body["icon"]);
        Assert.Equal($"already installed: {Tickets}@1.0.0", await Error(await h.Post(new { name = Tickets })));
    }

    [Fact]
    public async Task AcceptsAPluginNeedingApi2_AndRefusesOneNeedingApi3()
    {
        var net = new FakeMarketplaceNet();
        net.Publish("@acme/console-plugin-two", [new FakeVersion("1.0.0", ConsoleApi: 2)]);
        net.Publish("@acme/console-plugin-three", [new FakeVersion("1.0.0", ConsoleApi: 3)]);
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = "@acme/console-plugin-two" })).StatusCode);
        Assert.Equal("needs Console API 3", await Error(await h.Post(new { name = "@acme/console-plugin-three" })));
    }

    [Fact]
    public async Task RefusesAPluginNeedingANewerApi_AWebPlugin_AndAVersionWithBadFileRecords()
    {
        var net = new FakeMarketplaceNet();
        net.Publish("@acme/console-plugin-next", [new FakeVersion("3.0.0", DashboardApi: 3)]);
        net.Publish("@acme/web-thing", V("1.0.0"), kind: "web");
        net.Publish("@acme/console-plugin-bad", V("1.0.0"));
        net.Plugins["@acme/console-plugin-bad"]["versions"]![0]!["files"]![0]!["path"] = "../../evil.js";
        var h = await StartAsync(net);
        Assert.Equal("needs Console API 3", await Error(await h.Post(new { name = "@acme/console-plugin-next" })));
        Assert.Equal("not a Console plugin: @acme/web-thing", await Error(await h.Post(new { name = "@acme/web-thing" })));
        var bad = await h.Post(new { name = "@acme/console-plugin-bad" });
        Assert.Equal(502, (int)bad.StatusCode);
        Assert.Equal("invalid plugin store record: files", await Error(bad));
        Assert.Empty(Entries(h.Dir));
    }

    [Fact]
    public async Task TrustPolicy_VerifiedRefusesUnverifiedPublishersWith403_ListedAllowsThem_OffRefusesAll()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"), verified: false);
        var verified = await StartAsync(net);
        var refused = await verified.Post(new { name = Tickets });
        Assert.Equal(403, (int)refused.StatusCode);
        Assert.Equal("publisher not verified", await Error(refused));
        Assert.Empty(Entries(verified.Dir));
        Assert.Empty(net.CdnCalls());

        var listed = await StartAsync(net, install: "listed");
        Assert.Equal(201, (int)(await listed.Post(new { name = Tickets })).StatusCode);

        var off = await StartAsync(net, install: "off");
        var disabled = await off.Post(new { name = Tickets });
        Assert.Equal(403, (int)disabled.StatusCode);
        Assert.Equal("install disabled", await Error(disabled));
    }

    [Fact]
    public async Task AnIntegrityMismatchOnEveryCdn_Is502_AndStoresNothing()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0", Jsdelivr: "tampered", Unpkg: "tampered too")]);
        var h = await StartAsync(net);
        var res = await h.Post(new { name = Tickets });
        Assert.Equal(502, (int)res.StatusCode);
        Assert.Equal("integrity mismatch: dist/extension.js", await Error(res));
        Assert.Empty(Entries(h.Dir));
        Assert.Empty(h.Audit.Entries);
        Assert.Empty(h.Events);
        Assert.Null(await Extension(h, "tickets"));
    }

    [Fact]
    public async Task FallsBackToUnpkg_WhenJsdelivrFailsOrServesOtherBytes_BothFailingIsDownloadFailed()
    {
        var net = new FakeMarketplaceNet();
        net.Publish("@acme/console-plugin-a", [new FakeVersion("1.0.0", Jsdelivr: null)]);
        net.Publish("@acme/console-plugin-b", [new FakeVersion("1.0.0", Jsdelivr: "tampered")]);
        net.Publish("@acme/console-plugin-c", [new FakeVersion("1.0.0", Css: null, Jsdelivr: null, Unpkg: null)]);
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = "@acme/console-plugin-a" })).StatusCode);
        Assert.Contains($"{Unpkg}/@acme/console-plugin-a@1.0.0/dist/extension.js", net.Calls);
        Assert.Equal(201, (int)(await h.Post(new { name = "@acme/console-plugin-b" })).StatusCode);
        Assert.NotEqual("tampered", await File.ReadAllTextAsync(Path.Combine(h.Dir, "@acme+console-plugin-b", "1.0.0", "extension.js")));
        var failed = await h.Post(new { name = "@acme/console-plugin-c" });
        Assert.Equal(502, (int)failed.StatusCode);
        Assert.Equal("download failed: dist/extension.js", await Error(failed));
        Assert.False(Directory.Exists(Path.Combine(h.Dir, "@acme+console-plugin-c")));
    }

    [Fact]
    public async Task RefusesFilesOver5Mb_AsTheRecordSaysOrAsTheCdnServes()
    {
        var net = new FakeMarketplaceNet();
        var big = new string('x', 5 * 1024 * 1024 + 1);
        net.Publish(Tickets, [new FakeVersion("1.0.0", Js: big, Css: null)]);
        // The record claims a small file, the CDNs serve a big one
        net.Publish("@acme/console-plugin-liar", [new FakeVersion("1.0.0", Css: null)]);
        net.Plugins["@acme/console-plugin-liar"]["versions"]![0]!["files"]![0]!["integrity"] = FakeMarketplaceNet.IntegrityOf(Encoding.UTF8.GetBytes(big));
        net.Files[$"{Jsdelivr}/@acme/console-plugin-liar@1.0.0/dist/extension.js"] = Encoding.UTF8.GetBytes(big);
        net.Files[$"{Unpkg}/@acme/console-plugin-liar@1.0.0/dist/extension.js"] = Encoding.UTF8.GetBytes(big);
        var h = await StartAsync(net);
        var res = await h.Post(new { name = Tickets });
        Assert.Equal(502, (int)res.StatusCode);
        Assert.Equal("file too large: dist/extension.js", await Error(res));
        Assert.Equal("download failed: dist/extension.js", await Error(await h.Post(new { name = "@acme/console-plugin-liar" })));
        Assert.Empty(Entries(h.Dir));
    }

    [Fact]
    public async Task EveryMarketplaceCall_AsksForConsolePlugins()
    {
        // The marketplace answers /plugins/{name} and its versions only for the kind asked for (default web)
        var net = new FakeMarketplaceNet { FilesOnlyInVersionRecord = true };
        net.Publish(Tickets, [new FakeVersion("1.0.0")]);
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);
        Assert.Equal(200, (int)(await h.Get($"{Base}/plugins/{Uri.EscapeDataString(Tickets)}")).StatusCode);
        var calls = net.Calls.Where(c => c.StartsWith(Market, StringComparison.Ordinal)).Select(c => new Uri(c)).ToList();
        Assert.Contains(calls, c => Uri.UnescapeDataString(c.AbsolutePath) == $"/api/v1/qd/marketplace/plugins/{Tickets}");
        Assert.Contains(calls, c => Uri.UnescapeDataString(c.AbsolutePath) == $"/api/v1/qd/marketplace/plugins/{Tickets}/versions/1.0.0");
        Assert.All(calls, c => Assert.Equal("dashboard", System.Web.HttpUtility.ParseQueryString(c.Query)["kind"]));
    }

    [Fact]
    public async Task ReadsTheFilesFromTheVersionRecord_WhenTheDetailsLeaveThemOut()
    {
        var net = new FakeMarketplaceNet { FilesOnlyInVersionRecord = true };
        net.Publish(Tickets, [new FakeVersion("1.0.0", Css: null)]);
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);
        Assert.Contains(net.Calls, c => Uri.UnescapeDataString(c) == $"{Api}/plugins/{Tickets}/versions/1.0.0?kind=dashboard");
        Assert.Equal(["extension.js"], Entries(Path.Combine(h.Dir, "@acme+console-plugin-tickets", "1.0.0")));
    }

    [Fact]
    public async Task APageAddedInCode_IsInstalledWithSourceCode_AndItsInstallIsRefused()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Jobs, V("1.0.0", "1.1.0"));
        net.Publish("@qodalis/console-module-users", V("1.1.0"));
        net.Publish(Tickets, V("2.0.0"));
        net.Publish("@acme/console-plugin-billing", V("1.0.0"), extensionId: "billing");
        var h = await StartAsync(net, configure: qd =>
        {
            qd.AddConsoleExtension(new QdConsoleExtension { Id = "jobs", Title = "Jobs", Entry = "/qd/modules/jobs/extension.js", Package = Jobs, Version = "1.0.0" });
            // no package: an official module's page by its id
            qd.AddConsoleExtension(new QdConsoleExtension { Id = "users", Title = "Users", Entry = "/qd/modules/users/extension.js" });
            // a third-party page without a package is not matched by its id
            qd.AddConsoleExtension(new QdConsoleExtension { Id = "billing", Title = "Billing", Entry = "/x/billing.js" });
        });
        var items = (await Json(await h.Get($"{Base}/plugins")))["items"]!.AsArray().ToDictionary(i => i!["name"]!.GetValue<string>(), i => i!);
        Assert.Equal(("1.0.0", "code", true), (items[Jobs]["installed"]!["version"]!.GetValue<string>(), items[Jobs]["installed"]!["source"]!.GetValue<string>(), items[Jobs]["updateAvailable"]!.GetValue<bool>()));
        var users = items["@qodalis/console-module-users"];
        Assert.Equal(("code", false), (users["installed"]!["source"]!.GetValue<string>(), users["updateAvailable"]!.GetValue<bool>()));
        Assert.Null(users["installed"]!["version"]);
        Assert.Null(items[Tickets]["installed"]);
        Assert.Null(items["@acme/console-plugin-billing"]["installed"]);
        Assert.Equal("code", (await Json(await h.Get($"{Base}/plugins/{Jobs}")))["installed"]!["source"]!.GetValue<string>());
        var res = await h.Post(new { name = Jobs });
        Assert.Equal(409, (int)res.StatusCode);
        Assert.Equal($"already added in code: {Jobs}@1.0.0", await Error(res));
        Assert.Empty(Entries(h.Dir));
        // not a marketplace install: nothing to update or remove here
        Assert.Equal(404, (int)(await h.Put(Uri.EscapeDataString(Jobs))).StatusCode);
        Assert.Equal(404, (int)(await h.Delete(Uri.EscapeDataString(Jobs))).StatusCode);
    }

    [Fact]
    public async Task AnIdTakenByAnotherExtension_Is409()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Jobs, V("1.0.0"));
        net.Publish("@acme/console-plugin-billing", V("1.0.0"), extensionId: "billing");
        var h = await StartAsync(net, configure: qd => qd.AddConsoleExtension(new QdConsoleExtension { Id = "jobs", Title = "Jobs", Entry = "/qd/modules/jobs/extension.js" }));
        var res = await h.Post(new { name = Jobs });
        Assert.Equal(409, (int)res.StatusCode);
        // jobs is the official module's page: added in code
        Assert.Equal($"already added in code: {Jobs}", await Error(res));
        Assert.Empty(Entries(h.Dir));
        // the extension's own id; a second package with that id clashes with the first
        Assert.Equal("billing", (await Json(await h.Post(new { name = "@acme/console-plugin-billing" })))["id"]!.GetValue<string>());
        net.Publish("@other/billing-page", V("1.0.0"), extensionId: "billing");
        Assert.Equal(409, (int)(await h.Post(new { name = "@other/billing-page" })).StatusCode);
    }

    [Fact]
    public async Task PathTraversalInNames_IsRefusedBeforeAnythingIsFetchedOrWritten()
    {
        var h = await StartAsync();
        foreach (var name in new[] { "../../etc/passwd", "..", "@acme/../x", "a/b/c", "/abs", "C:\\x" })
        {
            var res = await h.Post(new { name });
            Assert.Equal(400, (int)res.StatusCode);
            Assert.Equal("invalid package name", await Error(res));
        }
        Assert.Equal(400, (int)(await h.Put("..%2F..%2Fetc")).StatusCode);
        Assert.Equal(400, (int)(await h.Delete("..%2F..")).StatusCode);
        Assert.Empty(h.Net.Calls);
        Assert.Empty(Entries(h.Dir));
    }

    [Fact]
    public async Task UpdatesToTheNewestVersion_NewFiles_SamePageId_OldVersionDeleted_AuditedAndPublished()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"));
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);
        var oldEntry = (await Extension(h, "tickets"))!["entry"]!.GetValue<string>();

        // nothing newer: unchanged
        var same = await h.Put(Tickets);
        Assert.Equal(200, (int)same.StatusCode);
        Assert.Equal("1.0.0", (await Json(same))["version"]!.GetValue<string>());
        Assert.Single(h.Audit.Entries);

        net.Publish(Tickets, V("1.0.0", "1.2.0"));
        Assert.True((await Json(await h.Get($"{Base}/installed")))[0]!["updateAvailable"]!.GetValue<bool>());
        var item = (await Json(await h.Get($"{Base}/plugins")))["items"]![0]!;
        Assert.Equal(("1.0.0", "marketplace"), (item["installed"]!["version"]!.GetValue<string>(), item["installed"]!["source"]!.GetValue<string>()));
        Assert.True(item["updateAvailable"]!.GetValue<bool>());

        var res = await h.Put(Uri.EscapeDataString(Tickets));
        Assert.Equal(200, (int)res.StatusCode);
        var body = await Json(res);
        Assert.Equal(Tickets, body["name"]!.GetValue<string>());
        Assert.Equal("1.2.0", body["version"]!.GetValue<string>());
        Assert.Equal("tickets", body["id"]!.GetValue<string>());
        Assert.Equal(["1.2.0"], Entries(Path.Combine(h.Dir, "@acme+console-plugin-tickets")));
        var pages = (await Json(await h.Get($"{V1}/console/extensions")))["extensions"]!.AsArray().Where(e => e!["id"]!.GetValue<string>() == "tickets").ToList();
        var page = Assert.Single(pages)!;
        Assert.Equal("1.2.0", page["version"]!.GetValue<string>());
        Assert.NotEqual(oldEntry, page["entry"]!.GetValue<string>());
        Assert.Contains("version: '1.2.0'", await (await h.Get("/qd/modules/tickets/extension.js", auth: false)).Content.ReadAsStringAsync());
        var audit = h.Audit.Entries[1];
        Assert.Equal("console.plugin.update", audit.Event);
        Assert.Equal($"{Tickets} 1.0.0 -> 1.2.0", audit.Details);
        Assert.Equal("1.0.0", audit.Properties!["previousVersion"]);
        Assert.Equal(["install", "update"], h.Events.Select(e => e.Data["action"]!.ToString()));
        Assert.Equal($"action=update,name={Tickets},version=1.2.0,id=tickets,previousVersion=1.0.0", Data(h.Events[1]));
        Assert.Equal(["1.2.0"], JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(h.Dir, "installed.json")))!["plugins"]!.AsArray()
            .Select(p => p!["version"]!.GetValue<string>()));

        // back to a given version
        Assert.Equal("1.0.0", (await Json(await h.Put(Tickets, new { version = "1.0.0" })))["version"]!.GetValue<string>());
        // a failed update keeps the installed version
        net.Publish(Tickets, [new FakeVersion("1.0.0"), new FakeVersion("1.3.0", Jsdelivr: "bad", Unpkg: "bad")]);
        Assert.Equal(502, (int)(await h.Put(Tickets)).StatusCode);
        Assert.Equal("1.0.0", (await Json(await h.Get($"{Base}/installed")))[0]!["version"]!.GetValue<string>());
        Assert.Equal(200, (int)(await h.Get("/qd/modules/tickets/extension.js", auth: false)).StatusCode);
        Assert.Equal("not installed: @acme/other", await Error(await h.Put("@acme/other")));
    }

    [Fact]
    public async Task RemovesAPlugin_PageUnregistered_FilesDeleted_AuditedAndPublished()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"));
        net.Publish(Jobs, V("1.0.0"));
        var h = await StartAsync(net);
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);
        Assert.Equal(201, (int)(await h.Post(new { name = Jobs })).StatusCode);
        var res = await h.Delete(Tickets);
        Assert.Equal(200, (int)res.StatusCode);
        var body = await Json(res);
        Assert.Equal("1.0.0", body["version"]!.GetValue<string>());
        Assert.Equal("tickets", body["id"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(h.Dir, "@acme+console-plugin-tickets")));
        Assert.True(File.Exists(Path.Combine(h.Dir, "@qodalis+console-module-jobs", "1.0.0", "extension.js")));
        var ids = ExtensionIds(await Json(await h.Get($"{V1}/console/extensions")));
        Assert.Contains("jobs", ids);
        Assert.DoesNotContain("tickets", ids);
        Assert.Equal(404, (int)(await h.Get("/qd/modules/tickets/extension.js", auth: false)).StatusCode);
        Assert.Equal(["console.plugin.install", "console.plugin.install", "console.plugin.remove"], h.Audit.Entries.Select(a => a.Event));
        Assert.Equal($"action=remove,name={Tickets},version=1.0.0,id=tickets", Data(h.Events[2]));
        Assert.Equal([Jobs], JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(h.Dir, "installed.json")))!["plugins"]!.AsArray()
            .Select(p => p!["name"]!.GetValue<string>()));
        Assert.Equal($"not installed: {Tickets}", await Error(await h.Delete(Tickets)));
    }

    [Fact]
    public async Task ConcurrentInstallsOfOnePlugin_OneWins_TheOtherIs409()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"));
        var h = await StartAsync(net);
        var results = await Task.WhenAll(h.Post(new { name = Tickets }), h.Post(new { name = Tickets }));
        Assert.Equal([201, 409], results.Select(r => (int)r.StatusCode).Order());
    }

    // ---------------------------------------------------------------- restart

    [Fact]
    public async Task ReloadsInstalledPluginsOnStart_Offline_AndServesThemAgain()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"), icon: "🎫", title: "Tickets");
        var first = await StartAsync(net);
        Assert.Equal(201, (int)(await first.Post(new { name = Tickets })).StatusCode);

        var offline = new FakeMarketplaceNet { MarketplaceDown = true };
        var second = await StartAsync(offline, dir: first.Dir);
        var page = (await Extension(second, "tickets"))!;
        Assert.Equal("Tickets", page["title"]!.GetValue<string>());
        Assert.Equal("🎫", page["icon"]!.GetValue<string>());
        Assert.Equal("1.0.0", page["version"]!.GetValue<string>());
        Assert.Equal("marketplace", page["source"]!.GetValue<string>());
        Assert.Equal(200, (int)(await second.Get(page["entry"]!.GetValue<string>(), auth: false)).StatusCode);
        // installed still listed; updateAvailable left out while the marketplace is unreachable
        var installed = Assert.Single((await Json(await second.Get($"{Base}/installed"))).AsArray())!.AsObject();
        Assert.Equal(["name", "version", "title", "icon", "id", "installedAt", "installedBy", "hasConfig"], installed.Select(p => p.Key));
        Assert.Equal("admin", installed["installedBy"]!.GetValue<string>());
        // and removable without the marketplace
        Assert.Equal(200, (int)(await second.Delete(Tickets)).StatusCode);
        Assert.Empty(offline.CdnCalls());
    }

    [Fact]
    public async Task SkipsPluginsWhoseFilesChangedOnDiskOrWhoseIdIsTaken_AndSurvivesABrokenInstalledJson()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"));
        net.Publish(Jobs, V("1.0.0"));
        var first = await StartAsync(net);
        Assert.Equal(201, (int)(await first.Post(new { name = Tickets })).StatusCode);
        Assert.Equal(201, (int)(await first.Post(new { name = Jobs })).StatusCode);
        await File.WriteAllTextAsync(Path.Combine(first.Dir, "@acme+console-plugin-tickets", "1.0.0", "extension.js"), "alert(\"tampered\")");

        var second = await StartAsync(net, dir: first.Dir,
            configure: qd => qd.AddConsoleExtension(new QdConsoleExtension { Id = "jobs", Title = "Host jobs", Entry = "/jobs.js" }));
        var extensions = (await Json(await second.Get($"{V1}/console/extensions")))["extensions"]!.AsArray();
        Assert.DoesNotContain(extensions, e => e!["source"] != null);
        Assert.Equal("Host jobs", extensions.First(e => e!["id"]!.GetValue<string>() == "jobs")!["title"]!.GetValue<string>());
        Assert.Equal(404, (int)(await second.Get("/qd/modules/tickets/extension.js", auth: false)).StatusCode);

        await File.WriteAllTextAsync(Path.Combine(first.Dir, "installed.json"), "{ not json");
        var third = await StartAsync(net, dir: first.Dir);
        Assert.Equal("[]", (await Json(await third.Get($"{Base}/installed"))).ToJsonString());
    }

    [Fact]
    public async Task APluginWhosePageTheServerAddsInCodeSinceItsInstall_IsRemovedAtStart()
    {
        // Installed while no server plugin served the page; a server plugin installed since (jobs) adds it in code: its
        // page is used, and the marketplace copy is removed (not left on disk, listed nowhere, unremovable)
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"));
        net.Publish(Jobs, V("1.0.0"));
        var first = await StartAsync(net);
        Assert.Equal(201, (int)(await first.Post(new { name = Tickets })).StatusCode);
        Assert.Equal(201, (int)(await first.Post(new { name = Jobs })).StatusCode);

        var second = await StartAsync(net, dir: first.Dir, configure: qd => qd.AddConsoleExtension(
            new QdConsoleExtension { Id = "jobs", Title = "Server jobs", Entry = "/qd/modules/jobs/extension.js", Package = Jobs, Version = "0.9.0" }));
        Assert.Equal([Tickets], (await Json(await second.Get($"{Base}/installed"))).AsArray().Select(p => p!["name"]!.GetValue<string>()));
        Assert.DoesNotContain(Jobs, File.ReadAllText(Path.Combine(first.Dir, "installed.json")));
        Assert.False(Directory.Exists(Path.Combine(first.Dir, "@qodalis+console-module-jobs")));
        Assert.Equal("Server jobs", (await Extension(second, "jobs"))!["title"]!.GetValue<string>());
        Assert.NotNull(await Extension(second, "tickets"));
    }

    [Fact]
    public async Task TurnedOff_ServesNoMarketplaceRoutes_HasNoCommand_AndLoadsNothing()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0"));
        var first = await StartAsync(net);
        Assert.Equal(201, (int)(await first.Post(new { name = Tickets })).StatusCode);

        var off = await StartAsync(net, dir: first.Dir, enabled: false);
        Assert.Equal(404, (int)(await off.Get(Base)).StatusCode);
        Assert.Equal(404, (int)(await off.Post(new { name = Tickets })).StatusCode);
        Assert.DoesNotContain(off.Service<ICliCommandRegistry>().FindProcessor("admin")!.Processors!, p => p.Command == "console");
        Assert.Null(await Extension(off, "tickets"));
        Assert.Equal(404, (int)(await off.Get("/qd/modules/tickets/extension.js", auth: false)).StatusCode);
    }

    // ---------------------------------------------------------------- permissions on a protected server

    [Fact]
    public async Task OnAProtectedServer_ReadingNeedsAdminAccess_ChangesNeedConsoleInstall()
    {
        var (h, net, _, tokens) = await StartProtectedAsync(new()
        {
            ["viewer"] = ["admin:access"],
            ["installer"] = ["admin:access", "console:install"],
            ["outsider"] = ["files:read"],
        });
        net.Publish(Tickets, V("1.0.0"));
        Assert.Equal(401, (int)(await h.GetAsync(Base)).StatusCode);
        Assert.Equal(403, (int)(await h.GetAsync(Base, tokens["outsider"])).StatusCode);
        Assert.Equal(200, (int)(await h.GetAsync($"{Base}/plugins", tokens["viewer"])).StatusCode);
        Assert.Equal(200, (int)(await h.GetAsync($"{Base}/installed", tokens["viewer"])).StatusCode);

        var denied = await h.PostAsync($"console/marketplace/installed", tokens["viewer"], new { name = Tickets });
        Assert.Equal(403, (int)denied.StatusCode);
        Assert.Contains("console:install", await denied.Content.ReadAsStringAsync());
        Assert.Equal(403, (int)(await h.SendAsync(HttpMethod.Put, $"{Base}/installed/{Tickets}", tokens["viewer"], new { })).StatusCode);
        Assert.Equal(403, (int)(await h.SendAsync(HttpMethod.Delete, $"{Base}/installed/{Tickets}", tokens["viewer"])).StatusCode);

        var ok = await h.PostAsync("console/marketplace/installed", tokens["installer"], new { name = Tickets });
        Assert.Equal(201, (int)ok.StatusCode);
        Assert.Equal("installer", (await Json(ok))["installedBy"]!.GetValue<string>());
        Assert.Equal(200, (int)(await h.SendAsync(HttpMethod.Delete, $"{Base}/installed/{Tickets}", tokens["root"])).StatusCode);
        // the users plugin's audit log has both
        var audit = await h.Service<IAuditStore>().GetEntriesAsync();
        Assert.Contains(audit, a => a.Event == "console.plugin.install" && a.Actor == "installer" && a.ActorId != null);
        Assert.Contains(audit, a => a.Event == "console.plugin.remove" && a.Actor == "root");
        // console:install is in the catalog
        var catalog = (await Json(await h.GetAsync($"{V1}/permissions", tokens["root"]))).AsArray();
        Assert.Contains(catalog, p => p!.ToJsonString() ==
            """{"name":"console:install","description":"Install, update and remove Console plugins from the plugin store","group":"Server","surface":"cli"}""");
    }

    [Fact]
    public async Task OnAProtectedServer_TheFilesOfInstalledPluginsAreServedWithoutSignIn()
    {
        var (h, net, _, tokens) = await StartProtectedAsync([]);
        net.Publish(Tickets, V("1.0.0"));
        Assert.Equal(201, (int)(await h.PostAsync("console/marketplace/installed", tokens["root"], new { name = Tickets })).StatusCode);
        Assert.Equal(200, (int)(await h.GetAsync("/qd/modules/tickets/extension.js")).StatusCode);
    }

    [Fact]
    public async Task OnAProtectedServer_TheCommand_InstallUpdateRemoveNeedConsoleInstall_ListAndSearchAdminAccess()
    {
        var (h, net, _, tokens) = await StartProtectedAsync(new()
        {
            ["viewer"] = ["admin:access", "commands:execute"],
            ["installer"] = ["admin:access", "commands:execute", "console:install"],
        });
        net.Publish(Tickets, V("1.0.0"));
        var registry = h.Service<ICliCommandRegistry>();
        var dashboard = registry.FindProcessor("admin")!.Processors!.Single(p => p.Command == "console");
        Assert.Equal(["list -", "search -", "info -", "config -", "install console:install", "update console:install", "remove console:install"],
            dashboard.Processors!.Select(p => $"{p.Command} {(p.RequiredPermissions == null ? "-" : string.Join(",", p.RequiredPermissions))}"));
        Assert.Equal(200, (await ConfigCommands.RunAsync(h.Client, registry, "admin console search", tokens["viewer"])).Status);
        Assert.Equal(403, (await ConfigCommands.RunAsync(h.Client, registry, $"admin console install {Tickets}", tokens["viewer"])).Status);
        var installed = await ConfigCommands.PlainAsync(h.Client, registry, $"admin console install {Tickets}", tokens["installer"]);
        Assert.Equal($"Installed {Tickets}@1.0.0: the Console page \"console-plugin-tickets\" (/x/tickets).\nInfo: admin console info {Tickets}", installed.Text);
        Assert.Equal("installer", (await Json(await h.GetAsync($"{Base}/installed", tokens["root"])))[0]!["installedBy"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------- the admin console command

    [Fact]
    public async Task TheCommand_ListSearchInstallNameAtVersionUpdateRemove()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, V("1.0.0", "1.1.0"), title: "Tickets", serverPackages: new JsonObject { ["dotnet"] = "Acme.Cli.Plugin.Tickets" });
        net.Publish("@other/console-plugin-crm", V("0.1.0"), verified: false);
        var h = await StartAsync(net);

        Assert.Equal($"No Console plugins installed (plugin store {Market}, install: verified; admin console search <query> finds some).", await h.Run("admin console"));
        Assert.Equal(string.Join('\n',
            "Package | Version | Publisher | Verified | Status | Detail",
            $"{Tickets} | 1.1.0 | @acme | yes | installable | needs server plugin Acme.Cli.Plugin.Tickets",
            "@other/console-plugin-crm | 0.1.0 | @other | no | blocked | unverified publisher"), await h.Run("admin console search"));
        Assert.Equal("No Console plugins match \"nothing-like-this\".", await h.Run("admin console search nothing-like-this"));

        Assert.Equal($"Installed {Tickets}@1.0.0: the Console page \"Tickets\" (/x/tickets).\nInfo: admin console info {Tickets}",
            await h.Run($"admin console install {Tickets}@1.0.0"));
        Assert.Equal($"Error: already installed: {Tickets}@1.0.0", await h.Run($"admin console install {Tickets}"));
        Assert.Equal("Error: publisher not verified", await h.Run("admin console install @other/console-plugin-crm"));
        Assert.Equal("Error: invalid package name", await h.Run("admin console install ../../etc"));
        Assert.Equal("Error: name one package: admin console install <name>[@version]", await h.Run("admin console install a b"));

        var list = (await h.Run("admin console list")).Split('\n');
        Assert.Equal($"1 Console plugin(s) from {Market} (install: verified)", list[0]);
        Assert.Equal("ID | Package | Version | Update | Installed | By", list[1]);
        Assert.Matches($@"^tickets \| {Regex.Escape(Tickets)} \| 1\.0\.0 \| yes \| \d{{4}}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{{3}}Z \| admin$", list[2]);
        Assert.Equal($"Update {Tickets}: admin console update {Tickets}", list[3]);
        var json = JsonNode.Parse(await h.Run("admin console --json"))!.AsArray();
        Assert.Equal(Tickets, json[0]!["name"]!.GetValue<string>());
        Assert.Equal("1.0.0", json[0]!["version"]!.GetValue<string>());
        Assert.True(json[0]!["updateAvailable"]!.GetValue<bool>());
        Assert.Contains("| update available | installed 1.0.0", await h.Run("admin console search tickets"));

        Assert.Equal($"Updated {Tickets} from 1.0.0 to 1.1.0.", await h.Run($"admin console update {Tickets}"));
        Assert.Equal($"{Tickets} is already at 1.1.0, the newest version.", await h.Run($"admin console update {Tickets}"));
        Assert.Equal("Error: not installed: @acme/none", await h.Run("admin console update @acme/none"));
        Assert.Equal($"Removed {Tickets}@1.1.0 (the page tickets).", await h.Run($"admin console remove {Tickets} --yes"));
        Assert.Equal($"Error: not installed: {Tickets}", await h.Run($"admin console remove {Tickets}"));
        Assert.Equal(["console.plugin.install admin", "console.plugin.update admin", "console.plugin.remove admin"],
            h.Audit.Entries.Select(a => $"{a.Event} {a.Username}"));
    }

    [Fact]
    public async Task TheCommand_ReportsAnUnreachableMarketplace()
    {
        var h = await StartAsync(new FakeMarketplaceNet { MarketplaceDown = true });
        Assert.Equal("Error: plugin store unreachable", await h.Run("admin console search"));
        Assert.Equal("Error: plugin store unreachable", await h.Run($"admin console install {Tickets}"));
    }
}
