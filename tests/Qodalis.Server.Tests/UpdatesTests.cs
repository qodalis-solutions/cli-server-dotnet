using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Notifications;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>A marketplace's annotated list in memory: what it answers, failures to come, a gate holding the calls.</summary>
internal sealed class FakeUpdateSearch
{
    public List<JsonObject> Items { get; set; } = [];
    public ConcurrentQueue<Exception> Failures { get; } = new();
    public ConcurrentQueue<List<JsonObject>> Answers { get; } = new();
    public ConcurrentQueue<(int Page, int PageSize)> Calls { get; } = new();
    public SemaphoreSlim Called { get; } = new(0);
    public TaskCompletionSource? Gate { get; set; }

    public async Task<JsonObject> SearchAsync(int page, int pageSize, CancellationToken cancellationToken)
    {
        Calls.Enqueue((page, pageSize));
        Called.Release();
        if (Gate != null) await Gate.Task;
        if (Failures.TryDequeue(out var failure)) throw failure;
        var items = Answers.TryDequeue(out var answer) ? answer : Items;
        return new JsonObject
        {
            ["items"] = new JsonArray(items.Select(i => (JsonNode?)i.DeepClone()).ToArray()),
            ["total"] = items.Count, ["page"] = page, ["pageSize"] = pageSize,
        };
    }

    public async Task WaitForCallAsync() => Assert.True(await Called.WaitAsync(TimeSpan.FromSeconds(10)), "the plugin store was not asked");
}

/// <summary>The NuGet flat container's <c>qodalis.server/index.json</c> in memory.</summary>
internal sealed class FakeNuGetFeed : HttpMessageHandler
{
    public const string Feed = "https://nuget.test/v3-flatcontainer";
    public string[]? Versions { get; set; } = ["1.0.0-beta.33"];
    public bool Down { get; set; }
    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>When set, a request waits for it (a check that is slow, so that another copy meets its lock).</summary>
    public Task? Gate { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.AbsoluteUri;
        Calls.Enqueue(url);
        if (Gate != null) await Gate;
        if (Down) throw new HttpRequestException("connection refused");
        if (url != $"{Feed}/qodalis.server/index.json" || Versions == null)
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        var body = new JsonObject { ["versions"] = new JsonArray(Versions.Select(v => (JsonNode?)v).ToArray()) };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}

/// <summary>The jobs plugin's registry as the update checker sees it: what was registered.</summary>
internal sealed class FakeJobRegistry : IQdJobRegistry
{
    public List<(IQdJob Job, QdJobOptions Options)> Registered { get; } = [];

    public bool IsRegistered(string id) => Registered.Any(r => r.Options.Id == id);

    public string Register(IQdJob job, QdJobOptions options)
    {
        Registered.Add((job, options));
        return options.Id!;
    }

    public bool Unregister(string id) => Registered.RemoveAll(r => r.Options.Id == id) > 0;
}

internal sealed class FakeJobContext : IQdJobExecutionContext
{
    public List<string> Lines { get; } = [];
    public IQdJobLogger Logger => new LineLogger(Lines);
    public IServiceProvider Services { get; } = new ServiceCollection().BuildServiceProvider();
    public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();
    public void Discard() { }

    private sealed class LineLogger(List<string> lines) : IQdJobLogger
    {
        public void Debug(string message) => lines.Add(message);
        public void Info(string message) => lines.Add(message);
        public void Warning(string message) => lines.Add(message);
        public void Error(string message) => lines.Add(message);
    }
}

/// <summary>
/// The update checker: Console and server plugins installed from the marketplace with a newer version (Update),
/// plugins added in code (Update in code, with the install commands per platform), the server package (NuGet), the
/// notifications it publishes and resolves, failures keeping the last items, joining a running check, its persisted
/// result, its schedule (a job of the jobs plugin, else a timer), <c>/api/v1/qd/updates</c> with its permissions, the
/// <c>updates_list</c> MCP tool, and the jobs scheduler scheduling a job registered after it started.
/// </summary>
public sealed class UpdatesTests : IAsyncLifetime
{
    private const string Url = "/api/v1/qd/updates";
    private const string Tickets = "@acme/console-plugin-tickets";
    private const string JobsModule = "@qodalis/console-module-jobs";

    private readonly MarketplaceTestServers _servers = new();
    private readonly List<IAsyncDisposable> _hosts = [];
    private readonly List<IDisposable> _disposables = [];
    private readonly List<string> _dirs = [];
    private static readonly QdNotificationViewer Everyone = QdNotificationViewer.Anonymous;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var d in _disposables) d.Dispose();
        foreach (var host in _hosts) await host.DisposeAsync();
        await _servers.DisposeAsync();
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
        var dir = Path.Combine(Path.GetTempPath(), $"qd-updates-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private UpdateChecker Checker(FakeUpdateSearch? server = null, FakeUpdateSearch? dashboard = null, FakeNuGetFeed? nuget = null,
        QdNotificationService? notifications = null, string? file = null, string? version = "1.0.0-beta.33", AdminUpdateCheckOptions? options = null,
        TimeProvider? time = null, IQdJobRegistry? jobs = null, List<(string, string)>? serverInstalled = null, List<(string, string)>? dashboardInstalled = null)
    {
        var checker = new UpdateChecker(new UpdateCheckerSources
        {
            ServerSearch = server == null ? null : server.SearchAsync,
            ServerInstalled = () => serverInstalled ?? [],
            ConsoleSearch = dashboard == null ? null : dashboard.SearchAsync,
            ConsoleInstalled = () => dashboardInstalled ?? [],
            ServerVersion = () => version,
            NuGetFeed = FakeNuGetFeed.Feed,
            HttpHandler = nuget ?? new FakeNuGetFeed(),
            Notifications = notifications == null ? null : () => notifications,
            Jobs = jobs == null ? null : () => jobs,
            File = file,
            Time = time,
        }, options);
        _disposables.Add(checker);
        return checker;
    }

    private static JsonObject ServerItem(string name, (string Version, string Source)? installed, string latest = "1.2.0", string? package = null,
        bool allowed = true, string? blockedReason = null, string? title = null, JsonObject? platforms = null)
    {
        package ??= $"Qodalis.Server.Plugin.{char.ToUpperInvariant(name[0])}{name[1..]}";
        var item = new JsonObject
        {
            ["name"] = name,
            ["title"] = title ?? $"{char.ToUpperInvariant(name[0])}{name[1..]}",
            ["icon"] = "🌤️",
            ["platforms"] = platforms ?? new JsonObject
            {
                ["dotnet"] = new JsonObject { ["package"] = package, ["latest"] = latest },
                ["node"] = new JsonObject { ["package"] = $"@qodalis/server-plugin-{name}", ["latest"] = latest },
                ["python"] = new JsonObject { ["package"] = $"qodalis-server-plugin-{name}", ["latest"] = "1.2.0b1", ["install"] = $"pip install qodalis-server-plugin-{name}==1.2.0b1" },
            },
            ["platform"] = new JsonObject { ["package"] = package, ["latest"] = latest, ["installed"] = installed?.Version, ["compatible"] = true },
            ["installed"] = installed == null ? null : new JsonObject { ["version"] = installed.Value.Version, ["source"] = installed.Value.Source },
            ["updateAvailable"] = installed != null,
            ["allowed"] = allowed,
        };
        if (blockedReason != null) item["blockedReason"] = blockedReason;
        return item;
    }

    private static JsonObject DashboardItem(string name, (string Version, string Source)? installed, string latest, bool allowed = true, string? title = null) => new()
    {
        ["name"] = name, ["title"] = title ?? name, ["kind"] = "dashboard", ["version"] = latest, ["latest"] = latest,
        ["installed"] = installed == null ? null : new JsonObject { ["version"] = installed.Value.Version, ["source"] = installed.Value.Source },
        ["updateAvailable"] = installed != null, ["allowed"] = allowed,
    };

    private static string J(object? value) => JsonSerializer.Serialize(value);

    // ---------------------------------------------------------------- the checker

    [Fact]
    public async Task ServerPlugins_MarketplaceInstallsUpdateHere_CodeAddedOnesInCode_WithTheInstallCommandPerPlatform()
    {
        var server = new FakeUpdateSearch
        {
            Items =
            [
                ServerItem("weather", ("1.0.0", "marketplace")),
                ServerItem("jobs", ("0.9.0", "code"), title: "Jobs", platforms: new JsonObject
                {
                    ["dotnet"] = new JsonObject { ["package"] = "Qodalis.Server.Plugin.Jobs", ["latest"] = "1.2.0" },
                    ["node"] = new JsonObject { ["package"] = "@qodalis/server-plugin-jobs", ["latest"] = "1.2.0" },
                    ["python"] = new JsonObject { ["package"] = "qodalis-server-plugin-jobs", ["latest"] = "1.2.0b1" },
                }),
                ServerItem("other", null),
                ServerItem("shady", ("1.0.0", "marketplace"), latest: "1.1.0", allowed: false, blockedReason: "unverified publisher"),
            ],
        };
        var notifications = new QdNotificationService();
        var c = Checker(server, notifications: notifications);
        var result = await c.CheckAsync();

        Assert.Equal((1, 100), server.Calls.Single());
        Assert.Equal(J(new
        {
            kind = "server", name = "weather", package = "Qodalis.Server.Plugin.Weather", title = "Weather", icon = "🌤️", current = "1.0.0", latest = "1.2.0",
            source = "marketplace", updateAvailable = true, canUpdate = true,
        }), J(result.ServerPlugins[0]));
        var shady = result.ServerPlugins[1];
        Assert.Equal(("shady", false, "unverified publisher", "1.1.0"), (shady.Name, shady.CanUpdate, shady.Reason, shady.Latest));
        var jobs = Assert.Single(result.CodePlugins);
        Assert.Equal(("server", "jobs", "Qodalis.Server.Plugin.Jobs", "code", "0.9.0", "1.2.0", false, "update in code"),
            (jobs.Kind, jobs.Name, jobs.Package, jobs.Source, jobs.Current, jobs.Latest, jobs.CanUpdate, jobs.Reason));
        // this platform's command first, then the others' (the marketplace's own command when it gives one)
        Assert.Equal(["dotnet", "node", "python"], jobs.Install!.Keys);
        Assert.Equal(J(new Dictionary<string, string>
        {
            ["dotnet"] = "dotnet add package Qodalis.Server.Plugin.Jobs --version 1.2.0",
            ["node"] = "npm install @qodalis/server-plugin-jobs@1.2.0",
            ["python"] = "pip install --upgrade qodalis-server-plugin-jobs==1.2.0b1",
        }), J(jobs.Install));
        Assert.Equal(3, result.Count);
        Assert.Equal(("core", "Qodalis.Server", "1.0.0-beta.33", "1.0.0-beta.33", false, "nuget"),
            (result.Server!.Kind, result.Server.Package, result.Server.Current, result.Server.Latest, result.Server.UpdateAvailable, result.Server.Source));
        Assert.NotNull(result.CheckedAt);
        Assert.Null(result.Error);
        Assert.False(result.Checking);

        Assert.Equal(["update:code:server:Qodalis.Server.Plugin.Jobs", "update:server:shady", "update:server:weather"],
            notifications.List(Everyone).Items.Select(n => n.Key).Order());
        var weather = notifications.Get("update:server:weather")!;
        Assert.Equal(("update", "info", "Update available: Weather 1.2.0", "/plugins?tab=updates", "updates:read", "Qodalis.Server.Plugin.Weather 1.0.0 → 1.2.0."),
            (weather.Kind, weather.Severity, weather.Title, weather.Link, weather.RequiredPermission, weather.Message));
        Assert.Equal(J(new { kind = "server", name = "weather", package = "Qodalis.Server.Plugin.Weather", current = "1.0.0", latest = "1.2.0", source = "marketplace", canUpdate = true }),
            weather.Data!.ToJsonString());
        Assert.Equal("Qodalis.Server.Plugin.Shady 1.0.0 → 1.1.0. unverified publisher", notifications.Get("update:server:shady")!.Message);
        var code = notifications.Get("update:code:server:Qodalis.Server.Plugin.Jobs")!;
        Assert.Equal("Update in code: Jobs 1.2.0", code.Title);
        Assert.Equal("Qodalis.Server.Plugin.Jobs 0.9.0 → 1.2.0. The host adds it in code: dotnet add package Qodalis.Server.Plugin.Jobs --version 1.2.0, then restart.", code.Message);
    }

    [Fact]
    public async Task ConsolePlugins_MarketplaceInstalls_AndPagesAddedInCode_WithTheNpmCommand()
    {
        var dashboard = new FakeUpdateSearch
        {
            Items =
            [
                DashboardItem(Tickets, ("1.0.0", "marketplace"), "1.1.0", title: "Tickets"),
                DashboardItem(JobsModule, ("1.0.0", "code"), "1.3.0", title: "Jobs"),
                DashboardItem("@acme/not-installed", null, "2.0.0"),
            ],
        };
        var notifications = new QdNotificationService();
        var result = await Checker(dashboard: dashboard, notifications: notifications).CheckAsync();
        var tickets = Assert.Single(result.ConsolePlugins);
        Assert.Equal(("dashboard", Tickets, Tickets, "Tickets", "1.0.0", "1.1.0", "marketplace", true), (tickets.Kind, tickets.Name, tickets.Package, tickets.Title,
            tickets.Current, tickets.Latest, tickets.Source, tickets.CanUpdate));
        Assert.Null(tickets.Install);
        var jobs = Assert.Single(result.CodePlugins);
        Assert.Equal(J(new Dictionary<string, string> { ["node"] = $"npm install {JobsModule}@1.3.0" }), J(jobs.Install));
        Assert.Equal(2, result.Count);
        Assert.Equal([$"update:code:dashboard:{JobsModule}", $"update:dashboard:{Tickets}"], notifications.List(Everyone).Items.Select(n => n.Key).Order());
    }

    [Fact]
    public async Task TheServerPackage_NewerOnNuGet_IsAnUpdateAndANotification_PrereleasesCompareAsSemver()
    {
        var nuget = new FakeNuGetFeed { Versions = ["1.0.0-beta.9", "1.0.0-beta.40", "1.0.0-beta.33", "0.9.0"] };
        var notifications = new QdNotificationService();
        var result = await Checker(nuget: nuget, notifications: notifications).CheckAsync();
        Assert.Equal(J(new
        {
            kind = "core", name = "Qodalis.Server", package = "Qodalis.Server", title = "Server", icon = (string?)null, current = "1.0.0-beta.33",
            latest = "1.0.0-beta.40", source = "nuget", updateAvailable = true, canUpdate = false,
            reason = "update the server packages in code (every Qodalis.Server* package shares the version)",
            install = new Dictionary<string, string> { ["dotnet"] = "dotnet add package Qodalis.Server --version 1.0.0-beta.40" },
        }), J(result.Server));
        Assert.Equal(1, result.Count);
        Assert.Equal($"{FakeNuGetFeed.Feed}/qodalis.server/index.json", nuget.Calls.Single());
        var n = notifications.Get("update:core:Qodalis.Server")!;
        Assert.Equal(("Server update available: 1.0.0-beta.40", "Qodalis.Server 1.0.0-beta.33 → 1.0.0-beta.40. Update the server packages in code and restart."),
            (n.Title, n.Message));

        // the server updated: the notification is resolved
        nuget.Versions = ["1.0.0-beta.33"];
        Assert.False((await Checker(nuget: nuget, notifications: notifications).CheckAsync()).Server!.UpdateAvailable);
        Assert.Null(notifications.Get("update:core:Qodalis.Server"));

        // a package NuGet does not have: no newest version, no error
        nuget.Versions = null;
        var unknown = await Checker(nuget: nuget).CheckAsync();
        Assert.Equal((null, false, null), (unknown.Server!.Latest, unknown.Server.UpdateAvailable, unknown.Error));
    }

    [Fact]
    public async Task ResolvesTheNotificationsOfUpdatesThatNoLongerApply()
    {
        var server = new FakeUpdateSearch { Items = [ServerItem("weather", ("1.0.0", "marketplace"))] };
        var notifications = new QdNotificationService();
        var c = Checker(server, notifications: notifications);
        await c.CheckAsync();
        Assert.NotNull(notifications.Get("update:server:weather"));
        var current = ServerItem("weather", ("1.2.0", "marketplace"));
        current["updateAvailable"] = false;
        server.Answers.Enqueue([current]);
        var result = await c.CheckAsync();
        Assert.Empty(result.ServerPlugins);
        Assert.Null(notifications.Get("update:server:weather"));
    }

    [Fact]
    public async Task AMarketplaceThatDoesNotAnswer_KeepsTheLastItemsAndTheirNotifications_AndSaysWhy()
    {
        var server = new FakeUpdateSearch { Items = [ServerItem("weather", ("1.0.0", "marketplace")), ServerItem("jobs", ("0.9.0", "code"))] };
        var dashboard = new FakeUpdateSearch { Items = [DashboardItem(Tickets, ("1.0.0", "marketplace"), "1.1.0")] };
        var notifications = new QdNotificationService();
        var c = Checker(server, dashboard, notifications: notifications);
        await c.CheckAsync();
        server.Failures.Enqueue(new ConsoleMarketplaceException(502, "plugin store unreachable"));
        dashboard.Failures.Enqueue(new ConsoleMarketplaceException(502, "plugin store unreachable"));
        var result = await c.CheckAsync();
        Assert.Equal("Console plugins: plugin store unreachable; server plugins: plugin store unreachable", result.Error);
        Assert.Equal(["weather"], result.ServerPlugins.Select(i => i.Name));
        Assert.Equal([Tickets], result.ConsolePlugins.Select(i => i.Name));
        Assert.Equal(["jobs"], result.CodePlugins.Select(i => i.Name));
        Assert.Equal(3, result.Count);
        Assert.NotNull(notifications.Get("update:server:weather"));
        Assert.NotNull(notifications.Get($"update:dashboard:{Tickets}"));
        Assert.NotNull(notifications.Get("update:code:server:Qodalis.Server.Plugin.Jobs"));

        // only one category down: the other one's answer applies
        server.Answers.Enqueue([]);
        dashboard.Failures.Enqueue(new HttpRequestException("boom"));
        var partly = await c.CheckAsync();
        Assert.Equal("Console plugins: boom", partly.Error);
        Assert.Empty(partly.ServerPlugins);
        Assert.Empty(partly.CodePlugins);
        Assert.Equal([Tickets], partly.ConsolePlugins.Select(i => i.Name));
        Assert.Null(notifications.Get("update:server:weather"));
        Assert.NotNull(notifications.Get($"update:dashboard:{Tickets}"));
    }

    [Fact]
    public async Task NuGetDown_SaysSo_AndKeepsTheLastServerItem()
    {
        var nuget = new FakeNuGetFeed { Versions = ["1.0.0-beta.40"] };
        var c = Checker(nuget: nuget);
        await c.CheckAsync();
        nuget.Down = true;
        var result = await c.CheckAsync();
        Assert.Equal("server package: NuGet feed unreachable", result.Error);
        Assert.Equal(("1.0.0-beta.40", true, 1), (result.Server!.Latest, result.Server.UpdateAvailable, result.Count));
    }

    [Fact]
    public async Task JoinsACheckAlreadyRunning()
    {
        var server = new FakeUpdateSearch { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var c = Checker(server);
        var first = c.CheckAsync();
        await server.WaitForCallAsync();
        Assert.True(c.Result().Checking);
        var second = c.CheckAsync();
        server.Gate.SetResult();
        var (a, b) = (await first, await second);
        Assert.Single(server.Calls);
        Assert.Equal(J(a), J(b));
        Assert.False(c.Result().Checking);
    }

    [Fact]
    public async Task KeepsTheLastResultAcrossARestart_TheRunningVersionReadAgain()
    {
        var file = Path.Combine(TempDir(), "data", UpdateChecker.FileName);
        var server = new FakeUpdateSearch { Items = [ServerItem("weather", ("1.0.0", "marketplace"))] };
        await Checker(server, nuget: new FakeNuGetFeed { Versions = ["1.0.0-beta.40"] }, file: file).CheckAsync();
        var saved = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.False(saved.ContainsKey("checking"));
        Assert.Equal(2, saved["count"]!.GetValue<int>());

        var again = Checker(server, file: file).Result();
        Assert.Equal((2, false, "weather", "1.0.0-beta.40", true), (again.Count, again.Checking, again.ServerPlugins.Single().Name, again.Server!.Latest,
            again.Server.UpdateAvailable));
        // the server was updated in code since: its running version is read again
        var updated = Checker(server, file: file, version: "1.0.0-beta.40").Result();
        Assert.Equal((1, "1.0.0-beta.40", false), (updated.Count, updated.Server!.Current, updated.Server.UpdateAvailable));

        // before the first check
        var empty = Checker(server, file: Path.Combine(TempDir(), "none.json")).Result();
        Assert.Equal("{\"checkedAt\":null,\"checking\":false,\"server\":null,\"consolePlugins\":[],\"serverPlugins\":[],\"codePlugins\":[],\"count\":0}", J(empty));
        // a damaged file is ignored
        var bad = Path.Combine(TempDir(), "bad.json");
        File.WriteAllText(bad, "{ nope");
        Assert.Null(Checker(server, file: bad).Result().CheckedAt);
    }

    [Fact]
    public async Task RefreshInstalled_DropsUpdatedOrRemovedMarketplacePlugins_WithoutAskingTheMarketplace()
    {
        var installed = new List<(string, string)> { ("weather", "1.0.0"), ("radar", "2.0.0") };
        var server = new FakeUpdateSearch { Items = [ServerItem("weather", ("1.0.0", "marketplace")), ServerItem("radar", ("2.0.0", "marketplace"), latest: "2.1.0")] };
        var notifications = new QdNotificationService();
        var c = Checker(server, notifications: notifications, serverInstalled: installed);
        await c.CheckAsync();
        c.RefreshInstalled();
        Assert.Equal(2, c.Result().ServerPlugins.Count);
        installed[0] = ("weather", "1.2.0");
        installed.RemoveAt(1);
        c.RefreshInstalled();
        Assert.Equal((0, 0), (c.Result().ServerPlugins.Count, c.Result().Count));
        Assert.Null(notifications.Get("update:server:weather"));
        Assert.Null(notifications.Get("update:server:radar"));
        Assert.Single(server.Calls);
    }

    [Fact]
    public async Task Schedule_AJobOfTheJobsPlugin_TheFirstCheckAfterTheInitialDelay()
    {
        var clock = new JobTestClock(DateTimeOffset.Parse("2026-11-26T10:00:00Z"));
        var jobs = new FakeJobRegistry();
        var server = new FakeUpdateSearch();
        var c = Checker(server, time: clock, jobs: jobs);
        c.Start();
        c.Start();
        var (job, options) = Assert.Single(jobs.Registered);
        Assert.Equal(("updates:check", "updates:check", "system", TimeSpan.FromHours(6)), (options.Id, options.Name, options.Group, options.Interval));
        Assert.Equal(["system", "updates"], options.Tags);
        Assert.Empty(server.Calls);

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Null(c.CurrentCheck);
        clock.Advance(TimeSpan.FromSeconds(1));
        await server.WaitForCallAsync();
        await (c.CurrentCheck ?? Task.CompletedTask);

        // the job runs the check; a failed check fails the job
        var context = new FakeJobContext();
        await job.ExecuteAsync(context, CancellationToken.None);
        Assert.Equal(2, server.Calls.Count);
        Assert.Equal(["0 update(s) available"], context.Lines);
        server.Failures.Enqueue(new ConsoleMarketplaceException(502, "plugin store unreachable"));
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => job.ExecuteAsync(new FakeJobContext(), CancellationToken.None));
        Assert.Equal("server plugins: plugin store unreachable", failed.Message);
        // no timer of its own besides the first check's (fired)
        Assert.Equal(0, clock.ArmedTimers);
        c.Stop();
    }

    [Fact]
    public async Task Schedule_ATimerWithoutTheJobsPlugin_AFreshLastResultWaits_DisabledNothing()
    {
        var clock = new JobTestClock(DateTimeOffset.Parse("2026-11-26T10:00:00Z"));
        var server = new FakeUpdateSearch();
        var c = Checker(server, time: clock);
        c.Start();
        clock.Advance(TimeSpan.FromSeconds(60));
        await server.WaitForCallAsync();
        await (c.CurrentCheck ?? Task.CompletedTask);
        clock.Advance(TimeSpan.FromHours(6) - TimeSpan.FromSeconds(60));
        await server.WaitForCallAsync();
        await (c.CurrentCheck ?? Task.CompletedTask);
        Assert.Equal(2, server.Calls.Count);
        c.Stop();
        Assert.Equal(0, clock.ArmedTimers);

        // checked an hour ago (the last result kept in the file): the first check waits until it is due
        var file = Path.Combine(TempDir(), UpdateChecker.FileName);
        await Checker(new FakeUpdateSearch(), file: file, time: clock).CheckAsync();
        clock.Advance(TimeSpan.FromHours(1));
        var fresh = new FakeUpdateSearch();
        var later = Checker(fresh, file: file, time: clock);
        later.Start();
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(later.CurrentCheck);
        clock.Advance(TimeSpan.FromHours(5) - TimeSpan.FromMinutes(10));
        await fresh.WaitForCallAsync();
        await (later.CurrentCheck ?? Task.CompletedTask);
        later.Stop();

        // periodic checks off: nothing scheduled, Check now still works
        var jobs = new FakeJobRegistry();
        var off = new FakeUpdateSearch();
        var disabled = Checker(off, time: clock, jobs: jobs, options: new AdminUpdateCheckOptions { Enabled = false });
        disabled.Start();
        Assert.Equal(0, clock.ArmedTimers);
        Assert.Empty(jobs.Registered);
        await disabled.CheckAsync();
        Assert.Single(off.Calls);
        Assert.Throws<ArgumentException>(() => new AdminUpdateCheckOptions { Interval = TimeSpan.Zero }.Validate());
    }

    [Fact]
    public void NotificationKeys()
    {
        static QdUpdateItem Item(string kind, string name, string package, string source) =>
            new() { Kind = kind, Name = name, Package = package, Title = name, Source = source };
        Assert.Equal($"update:dashboard:{Tickets}", UpdateChecker.NotificationKey(Item("dashboard", Tickets, Tickets, "marketplace")));
        Assert.Equal("update:server:weather", UpdateChecker.NotificationKey(Item("server", "weather", "p", "marketplace")));
        Assert.Equal($"update:code:dashboard:{JobsModule}", UpdateChecker.NotificationKey(Item("dashboard", JobsModule, JobsModule, "code")));
        Assert.Equal("update:code:server:Qodalis.Server.Plugin.Jobs", UpdateChecker.NotificationKey(Item("server", "jobs", "Qodalis.Server.Plugin.Jobs", "code")));
        Assert.Equal("update:core:Qodalis.Server", UpdateChecker.NotificationKey(Item("core", "Qodalis.Server", "Qodalis.Server", "nuget")));
    }

    // ---------------------------------------------------------------- the API

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string? token)
    {
        var req = new HttpRequestMessage(method, path);
        if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(req);
    }

    private static async Task<JsonNode> Json(HttpResponseMessage res, int status = 200)
    {
        var text = await res.Content.ReadAsStringAsync();
        Assert.True(status == (int)res.StatusCode, $"expected {status}, got {(int)res.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }

    [Fact]
    public async Task Api_FindsANewerConsolePluginAndAPageAddedInCode_UpdateClearsIt()
    {
        var dataDir = TempDir();
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0")], title: "Tickets");
        net.Publish(JobsModule, [new FakeVersion("1.0.0"), new FakeVersion("1.3.0")], title: "Jobs");
        var h = await _servers.StartAsync(net, configure: qd =>
        {
            qd.ConfigureServerPlugins(o => o.DataDir = dataDir);
            qd.AddConsoleExtension(new QdConsoleExtension { Id = "jobs", Title = "Jobs", Entry = "/qd/modules/jobs/extension.js", Package = JobsModule, Version = "1.0.0" });
        });
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);

        // before any check
        var before = await Json(await h.Get(Url));
        Assert.Equal((null, 0, 0), (before["checkedAt"]?.GetValue<string>(), before["count"]!.GetValue<int>(), before["consolePlugins"]!.AsArray().Count));
        Assert.Null(before["server"]);

        net.Publish(Tickets, [new FakeVersion("1.0.0"), new FakeVersion("1.1.0")], title: "Tickets");
        var checkedResult = await Json(await h.Send(HttpMethod.Post, $"{Url}/check"));
        var tickets = checkedResult["consolePlugins"]!.AsArray().Single()!;
        Assert.Equal((Tickets, "1.0.0", "1.1.0", "marketplace", true), (tickets["name"]!.GetValue<string>(), tickets["current"]!.GetValue<string>(),
            tickets["latest"]!.GetValue<string>(), tickets["source"]!.GetValue<string>(), tickets["canUpdate"]!.GetValue<bool>()));
        var code = checkedResult["codePlugins"]!.AsArray().Single()!;
        Assert.Equal((JobsModule, "1.3.0", "code", $"npm install {JobsModule}@1.3.0"), (code["name"]!.GetValue<string>(), code["latest"]!.GetValue<string>(),
            code["source"]!.GetValue<string>(), code["install"]!["node"]!.GetValue<string>()));
        Assert.Equal(2, checkedResult["count"]!.GetValue<int>());
        // the NuGet feed has no Qodalis.Server here: the server item without a newest version
        Assert.Equal(("core", false), (checkedResult["server"]!["kind"]!.GetValue<string>(), checkedResult["server"]!["updateAvailable"]!.GetValue<bool>()));
        var get = await h.Get(Url);
        Assert.Equal("no-store", get.Headers.CacheControl?.ToString());
        var got = await Json(get);
        Assert.Equal((2, false), (got["count"]!.GetValue<int>(), got["checking"]!.GetValue<bool>()));
        Assert.True(File.Exists(Path.Combine(dataDir, UpdateChecker.FileName)));

        var notes = (await Json(await h.Get(Qodalis.Server.Abstractions.Notifications.QdNotificationConstants.Path)))["items"]!.AsArray()
            .Select(n => n!["key"]!.GetValue<string>()).ToList();
        Assert.Contains($"update:dashboard:{Tickets}", notes);
        Assert.Contains($"update:code:dashboard:{JobsModule}", notes);

        // updated from the Console: gone from the list, its notification resolved
        Assert.Equal(200, (int)(await h.Put(Uri.EscapeDataString(Tickets))).StatusCode);
        var after = await Json(await h.Get(Url));
        Assert.Equal((1, 0), (after["count"]!.GetValue<int>(), after["consolePlugins"]!.AsArray().Count));
        Assert.Null(h.Service<QdNotificationService>().Get($"update:dashboard:{Tickets}"));
    }

    [Fact]
    public async Task TheCommand_TheLastResult_CheckNow_RowsOpenTheUpdate()
    {
        var net = new FakeMarketplaceNet();
        net.Publish(Tickets, [new FakeVersion("1.0.0")], title: "Tickets");
        net.Publish(JobsModule, [new FakeVersion("1.0.0"), new FakeVersion("1.3.0")], title: "Jobs");
        var h = await _servers.StartAsync(net, configure: qd =>
        {
            qd.ConfigureServerPlugins(o => o.DataDir = TempDir());
            qd.AddConsoleExtension(new QdConsoleExtension { Id = "jobs", Title = "Jobs", Entry = "/qd/modules/jobs/extension.js", Package = JobsModule, Version = "1.0.0" });
        });
        Assert.Equal(201, (int)(await h.Post(new { name = Tickets })).StatusCode);

        Assert.Equal((0, string.Join('\n',
            "Last checked: never",
            "Updates: 0",
            "Not checked yet: admin updates check asks the plugin store now.",
            "Check now: admin updates check")), await h.Plain("admin updates"));
        var before = JsonNode.Parse((await h.Plain("admin updates --json")).Text)!;
        Assert.Equal((null, 0), (before["checkedAt"]?.GetValue<string>(), before["count"]!.GetValue<int>()));

        net.Publish(Tickets, [new FakeVersion("1.0.0"), new FakeVersion("1.1.0")], title: "Tickets");
        var (exit, text) = await h.Plain("admin updates check");
        var lines = text.Split('\n');
        Assert.Equal(0, exit);
        Assert.Equal("Checked.", lines[0]);
        Assert.Matches(@"^Last checked: \d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$", lines[1]);
        Assert.Equal("Updates: 2", lines[2]);
        Assert.Equal("Kind | Name | Package | Current | Latest | Update with", lines[3]);
        Assert.Equal($"Console plugin | {Tickets} | {Tickets} | 1.0.0 | 1.1.0 | admin console update {Tickets}", lines[4]);
        Assert.Equal($"Console plugin | {JobsModule} | {JobsModule} | 1.0.0 | 1.3.0 | update in code", lines[5]);
        Assert.Equal("Check now: admin updates check", lines[^1]);

        var v2 = await h.Stream("admin updates");
        var table = v2.Blocks.OfType<TableOutput>().Single();
        Assert.Equal([$"admin console update {Tickets}", null], table.RowCommands!);
        Assert.Equal(("updateWith", "code"), (table.Columns![5].Key, table.Columns[5].Type));
        var checkedV2 = await h.Stream("admin updates check");
        Assert.Equal(("progress-1", "Checked."), (Assert.IsType<ProgressOutput>(checkedV2.Blocks[0]).Id, ((ProgressOutput)checkedV2.Blocks[0]).Label));
        Assert.Equal(2, JsonNode.Parse((await h.Plain("admin updates check --json")).Text)!["count"]!.GetValue<int>());
    }

    [Fact]
    public async Task TheCommand_ProtectedServer_UpdatesReadOrPluginsInstall()
    {
        var net = new FakeMarketplaceNet();
        var host = await UsersTestHost.StartAsync(o => o.MinPasswordLength = 4,
            configureQd: qd =>
            {
                qd.ConfigureServerPlugins(o => o.DataDir = TempDir());
                qd.AddAdmin(o => o.Marketplace = new ConsoleMarketplaceOptions { Url = FakeMarketplaceNet.Market, HttpHandler = net, NuGetFeed = FakeNuGetFeed.Feed });
            },
            configureApp: app => app.UseQodalisAdmin());
        _hosts.Add(host);
        var root = await host.RootTokenAsync();
        var viewer = await host.UserWithPermissionsAsync(root, "viewer", "admin:access", "commands:execute");
        var reader = await host.UserWithPermissionsAsync(root, "reader", "admin:access", "updates:read", "commands:execute");
        var registry = host.Service<Qodalis.Server.Services.ICliCommandRegistry>();
        Assert.Equal((1, "Error: forbidden: missing permission updates:read"), await Qodalis.Server.Tests.Config.ConfigCommands.PlainAsync(host.Client, registry, "admin updates", viewer));
        Assert.Equal((1, "Error: forbidden: missing permission updates:read"), await Qodalis.Server.Tests.Config.ConfigCommands.PlainAsync(host.Client, registry, "admin updates check", viewer));
        Assert.Equal(0, (await Qodalis.Server.Tests.Config.ConfigCommands.PlainAsync(host.Client, registry, "admin updates", reader)).ExitCode);
    }

    [Fact]
    public async Task Api_NeedsTheAdminSignIn_404WithoutTheMarketplace()
    {
        var h = await _servers.StartAsync(configure: qd => qd.ConfigureServerPlugins(o => o.DataDir = TempDir()));
        Assert.Equal(401, (int)(await h.Get(Url, auth: false)).StatusCode);
        Assert.Equal(401, (int)(await h.Client.PostAsync($"{Url}/check", null)).StatusCode);
        var off = await _servers.StartAsync(enabled: false, configure: qd => qd.ConfigureServerPlugins(o => o.DataDir = TempDir()));
        Assert.Equal(404, (int)(await off.Get(Url)).StatusCode);
        Assert.Null(off.Server.Services.GetService<UpdateChecker>());
    }

    [Fact]
    public async Task Api_ProtectedServer_UpdatesReadOrPluginsInstall_TheUpdateNotificationsOnlyForThem()
    {
        var dataDir = TempDir();
        var net = new FakeMarketplaceNet();
        var host = await UsersTestHost.StartAsync(o => o.MinPasswordLength = 4,
            configureQd: qd =>
            {
                qd.ConfigureServerPlugins(o => o.DataDir = dataDir);
                qd.AddAdmin(o => o.Marketplace = new ConsoleMarketplaceOptions { Url = FakeMarketplaceNet.Market, HttpHandler = net, NuGetFeed = FakeNuGetFeed.Feed });
                qd.AddMcp();
            },
            configureApp: app => app.UseQodalisAdmin());
        _hosts.Add(host);
        var root = await host.RootTokenAsync();
        var tokens = new Dictionary<string, string>
        {
            ["viewer"] = await host.UserWithPermissionsAsync(root, "viewer", "admin:access", "commands:execute"),
            ["reader"] = await host.UserWithPermissionsAsync(root, "reader", "admin:access", "updates:read", "commands:execute"),
            ["installer"] = await host.UserWithPermissionsAsync(root, "installer", "admin:access", "plugins:install"),
        };
        Assert.Equal(401, (int)(await Send(host.Client, HttpMethod.Get, Url, null)).StatusCode);
        var refused = await Json(await Send(host.Client, HttpMethod.Get, Url, tokens["viewer"]), 403);
        Assert.Equal("forbidden: missing permission updates:read", refused["error"]!.GetValue<string>());
        await Json(await Send(host.Client, HttpMethod.Post, $"{Url}/check", tokens["viewer"]), 403);
        await Json(await Send(host.Client, HttpMethod.Get, Url, tokens["reader"]));
        await Json(await Send(host.Client, HttpMethod.Get, Url, tokens["installer"]));
        Assert.NotNull((await Json(await Send(host.Client, HttpMethod.Post, $"{Url}/check", tokens["reader"])))["checkedAt"]);

        // the update notifications reach only those who may read the updates
        host.Service<QdNotificationService>().Notify(new QdNotificationInput
        {
            Key = "update:server:x", Kind = "update", Severity = "info", Title = "Update available: X 2.0.0", RequiredPermission = "updates:read",
        });
        async Task<List<string>> Kinds(string who) => (await Json(await Send(host.Client, HttpMethod.Get, QdNotificationConstants.Path, tokens[who])))["items"]!
            .AsArray().Select(n => n!["kind"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain("update", await Kinds("viewer"));
        Assert.Contains("update", await Kinds("reader"));

        // updates_list: the same permissions
        var denied = await Mcp.CallAsync(host.Client, "updates_list", null, tokens["viewer"]);
        Assert.True(denied.GetProperty("isError").GetBoolean());
        Assert.Equal("forbidden: missing permission updates:read", Mcp.Text(denied));
        var listed = await Mcp.CallAsync(host.Client, "updates_list", null, tokens["reader"]);
        Assert.False(listed.GetProperty("isError").GetBoolean());
        Assert.StartsWith("0 update(s) available; last checked ", Mcp.Text(listed));
        Assert.Equal(0, listed.GetProperty("structuredContent").GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task McpTool_AnswersTheLastResult_OrChecksFirst()
    {
        var net = new FakeMarketplaceNet();
        var h = await _servers.StartAsync(net, configure: qd =>
        {
            qd.ConfigureServerPlugins(o => o.DataDir = TempDir());
            qd.AddMcp();
        });
        var last = await Mcp.CallAsync(h.Client, "updates_list", null, h.Token);
        Assert.Equal("0 update(s) available; last checked never", Mcp.Text(last));
        var checkedNow = await Mcp.CallAsync(h.Client, "updates_list", new { check = true }, h.Token);
        Assert.False(checkedNow.GetProperty("isError").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, checkedNow.GetProperty("structuredContent").GetProperty("checkedAt").ValueKind);
    }

    [Fact]
    public async Task WithTheJobsPluginMounted_TheCheckIsTheSystemJobUpdatesCheck()
    {
        var h = await _servers.StartAsync(configure: qd =>
        {
            qd.ConfigureServerPlugins(o => o.DataDir = TempDir());
            qd.ConfigureJobs(_ => { });
        });
        var job = h.Service<QdJobScheduler>().Jobs[UpdateChecker.JobId];
        Assert.Equal(("updates:check", "system", TimeSpan.FromHours(6), JobStatus.Active), (job.Options.Name, job.Options.Group, job.Options.Interval, job.Status));
        Assert.NotNull(job.NextRunAt);
    }

    // ---------------------------------------------------------------- the jobs scheduler

    [Fact]
    public async Task JobsScheduler_AJobRegisteredAfterStart_IsScheduledAtOnce()
    {
        var clock = new JobTestClock(DateTimeOffset.Parse("2026-11-26T10:00:00Z"));
        using var scheduler = new QdJobScheduler(new InMemoryJobStorageProvider(), new QdEventBus(), NullLogger<QdJobScheduler>.Instance, null, clock);
        await scheduler.StartAsync(CancellationToken.None);
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IQdJobRegistry registry = scheduler;
        Assert.Equal("late", registry.Register(new SignalJob(ran), new QdJobOptions { Id = "late", Name = "late", Interval = TimeSpan.FromSeconds(1) }));
        Assert.True(registry.IsRegistered("late"));
        Assert.NotNull(scheduler.Jobs["late"].NextRunAt);
        clock.Advance(TimeSpan.FromSeconds(1.5));
        await ran.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Throws<InvalidOperationException>(() => registry.Register(new SignalJob(ran), new QdJobOptions { Id = "late", Interval = TimeSpan.FromSeconds(1) }));
        await scheduler.StopAsync(CancellationToken.None);
    }

    private sealed class SignalJob(TaskCompletionSource ran) : IQdJob
    {
        public Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken)
        {
            ran.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
