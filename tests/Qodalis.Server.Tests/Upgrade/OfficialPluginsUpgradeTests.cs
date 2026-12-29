using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Notifications;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugins;
using Qodalis.Server.Upgrade;

namespace Qodalis.Server.Tests.Upgrade;

/// <summary>
/// The reinstall of the official plugins a 3.0.0 server installed at run time, with a fake package source: each is installed under its new name once, a failure of one
/// does not stop the others or the start and is reported through a notification, and the next start installs only what is left.
/// </summary>
public sealed class OfficialPluginsUpgradeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"qd-official-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private sealed class FakeInstaller(params string[] failing) : IOfficialPluginInstaller
    {
        public List<string> Installed { get; } = [];
        public List<string> Asked { get; } = [];
        public bool Enabled => true;

        public Task<(string Package, string Version)> InstallAsync(string name, CancellationToken cancellationToken)
        {
            Asked.Add(name);
            if (failing.Contains(name)) throw new HttpRequestException("registry unreachable");
            Installed.Add(name);
            return Task.FromResult(($"Qodalis.Server.Plugin.{char.ToUpperInvariant(name[0])}{name[1..]}", "3.1.0"));
        }
    }

    private QdServerPlugins Start()
    {
        var plugins = new QdServerPlugins(new QdServerPluginsOptions { DataDir = _dir });
        plugins.Load(new QdBuilder(new ServiceCollection()));
        return plugins;
    }

    private void WriteInstalled30()
    {
        var dir = Path.Combine(_dir, "server-plugins");
        Directory.CreateDirectory(dir);
        var records = new[] { "weather", "jobs", "docs" }.Select(n => (JsonNode?)new JsonObject
        {
            ["name"] = n, ["package"] = $"Qodalis.Cli.Plugin.{char.ToUpperInvariant(n[0])}{n[1..]}", ["version"] = "3.0.0", ["integrity"] = "sha512-x",
            ["installedAt"] = "2026-12-01T00:00:00Z", ["installedBy"] = "root",
        }).ToArray();
        File.WriteAllText(Path.Combine(dir, "installed.json"), new JsonObject { ["plugins"] = new JsonArray(records) }.ToJsonString());
    }

    private static async Task RunAsync(QdServerPlugins plugins, FakeInstaller installer, Notifications.QdNotificationService notifications)
    {
        var startup = new OfficialPluginsUpgradeStartup(plugins, installer, notifications);
        await startup.StartAsync(default);
        await startup.Completion;
    }

    [Fact]
    public async Task EachOfficialPlugin_IsInstalledUnderItsNewNameOnce_AFailureStopsNeitherTheOthersNorTheStart_AndTheNextStartDoesOnlyWhatIsLeft()
    {
        WriteInstalled30();
        var notifications = new Notifications.QdNotificationService();

        // First start: jobs fails, the others are installed, the start goes on
        var first = new FakeInstaller("jobs");
        var plugins = Start();
        Assert.Equal(["docs", "jobs", "weather"], plugins.PendingUpgrades.Select(p => p.Name).Order());
        await RunAsync(plugins, first, notifications);
        Assert.Equal(["docs", "jobs", "weather"], first.Asked.Order());
        Assert.Equal(["docs", "weather"], first.Installed.Order());
        Assert.Equal(["jobs"], QdPluginUpgrade.ReadPending(Path.Combine(_dir, "server-plugins")).Select(p => p.Name));
        var note = notifications.Get(Qodalis.Server.Abstractions.Notifications.QdNotificationKeys.PluginFailedPrefix + "jobs");
        Assert.NotNull(note);
        Assert.Contains("Qodalis.Server.Plugin.Jobs", note!.Message);
        Assert.Contains("registry unreachable", note.Message);
        Assert.Null(notifications.Get(Qodalis.Server.Abstractions.Notifications.QdNotificationKeys.PluginFailedPrefix + "weather"));

        // Second start: only jobs is asked for, now it works, its notification goes
        var second = new FakeInstaller();
        await RunAsync(Start(), second, notifications);
        Assert.Equal(["jobs"], second.Asked);
        Assert.Null(notifications.Get(Qodalis.Server.Abstractions.Notifications.QdNotificationKeys.PluginFailedPrefix + "jobs"));
        Assert.Empty(QdPluginUpgrade.ReadPending(Path.Combine(_dir, "server-plugins")));

        // Third start: nothing to do
        var third = new FakeInstaller();
        await RunAsync(Start(), third, notifications);
        Assert.Empty(third.Asked);
    }

    [Fact]
    public void ABrokenInstalledFile_IsLoggedAndLeftAsItIs_AndAGoodOneIsRewrittenThroughATemporaryFile()
    {
        var dir = Path.Combine(_dir, "server-plugins");
        Directory.CreateDirectory(dir);
        var installed = Path.Combine(dir, "installed.json");
        File.WriteAllText(installed, "{\"plugins\": [{\"name\": \"weather\", \"pack");
        var lines = new List<string>();
        var pending = QdPluginUpgrade.Prepare(dir, lines.Add);
        Assert.Empty(pending);
        Assert.Contains(lines, l => l.Contains("installed.json") && l.Contains("could not be read"));
        Assert.Equal("{\"plugins\": [{\"name\": \"weather\", \"pack", File.ReadAllText(installed));

        WriteInstalled30();
        var moved = QdPluginUpgrade.Prepare(dir, _ => { });
        Assert.Equal(3, moved.Count);
        Assert.Empty(JsonNode.Parse(File.ReadAllText(installed))!["plugins"]!.AsArray());
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }
}
