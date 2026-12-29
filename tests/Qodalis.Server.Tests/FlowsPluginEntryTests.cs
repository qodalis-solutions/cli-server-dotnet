using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.EfCore;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugins;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests;

/// <summary>The flows plugin from its entry point (<c>qd.AddPlugin&lt;FlowsPluginEntry&gt;()</c>): settings, the memory and SQLite stores, the attention notice, the prune job, shutdown.</summary>
[Collection("ServerPlugins")]
public sealed class FlowsPluginEntryTests : IAsyncLifetime
{
    private const string Api = "/api/v1/qd";
    private readonly List<string> _dirs = [];
    private readonly List<IHost> _hosts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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

    private async Task<IHost> StartAsync(Action<QdBuilder> configure)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-flows-entry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.AllowAnonymousAdmin();
                qd.ConfigureServerPlugins(o => o.DataDir = dir);
                configure(qd);
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        _hosts.Add(host);
        await host.Services.GetRequiredService<QdConfigRegistry>().ReadyAsync();
        return host;
    }

    private static async Task<IReadOnlyList<QdServerPluginState>> States(IHost host)
    {
        var plugins = host.Services.GetRequiredService<QdServerPlugins>();
        await plugins.CheckSettingsAsync();
        return plugins.States();
    }

    private static async Task<JsonNode?> Call(IHost host, HttpMethod method, string path, string? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await host.GetTestClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    private const string Hello = """{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"done","type":"control.end","config":{"output":{"ok":true}}}],"edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]}""";

    private static async Task<string> RunHello(IHost host)
    {
        var made = await Call(host, HttpMethod.Post, $"{Api}/flows", $$"""{"name":"hello","definition":{{Hello}}}""");
        Assert.Equal("hello", made!["name"]!.GetValue<string>());
        await Call(host, HttpMethod.Post, $"{Api}/flows/hello/publish", "{}");
        var run = await Call(host, HttpMethod.Post, $"{Api}/flows/hello/run", "{}");
        for (var i = 0; i < 200; i++)
        {
            var r = (await Call(host, HttpMethod.Get, $"{Api}/flows/runs/{run!["runId"]}"))!;
            if (r["status"]!.GetValue<string>() == "completed") return r["status"]!.GetValue<string>();
            await Task.Delay(25);
        }
        throw new TimeoutException("the run did not complete");
    }

    private static async Task<List<QdAttentionItem>> Attention(IHost host)
    {
        var items = new List<QdAttentionItem>();
        foreach (var provider in host.Services.GetServices<IQdAttentionProvider>().Where(p => p.Source == "flows")) items.AddRange(await provider.GetAsync(CancellationToken.None));
        return items;
    }

    [Fact]
    public async Task DefaultSettings_Loaded_InMemory_TheSharedService_TheAttentionNotice_TheSettingsAreTheEntrys()
    {
        var host = await StartAsync(qd => qd.AddPlugin<FlowsPluginEntry>());
        var state = (await States(host)).Single();
        Assert.Equal(("flows", QdServerPluginStatuses.Loaded), (state.Name, state.Status));
        Assert.IsType<InMemoryFlowsStore>(host.Services.GetRequiredService<IFlowsStore>());
        Assert.NotNull(host.Services.GetService<FlowsService>());
        Assert.Equal("completed", await RunHello(host));
        var notice = Assert.Single(await Attention(host), i => i.Id == "flows.memory");
        Assert.Equal(("warning", "Flows are kept in memory and are lost on restart"), (notice.Level, notice.Title));

        var view = await host.Services.GetRequiredService<IQdConfigService>().GetAsync("flows", new QdConfigContext(null, _ => true));
        var entries = view.Sections.SelectMany(sec => sec.Entries).ToDictionary(e => e.Key, e => e.Value);
        Assert.Equal(["definitionFiles", "definitionDirectory", "definitionMode", "httpAllowedHosts", "cacheNamespaces", "maxRunSeconds", "maxRunDays", "maxRunSteps", "runRetentionDays", "workerIntervalMs", "maxParallelRuns"], entries.Keys.ToArray());
        Assert.Equal(0, entries["httpAllowedHosts"]!.AsArray().Count);
        Assert.Equal([86400, 30, 10000, 30, 2000, 10], new[] { "maxRunSeconds", "maxRunDays", "maxRunSteps", "runRetentionDays", "workerIntervalMs", "maxParallelRuns" }.Select(k => entries[k]!.GetValue<int>()).ToArray());
        Assert.Equal(FlowsPluginEntry.Settings.Select(s => s.Key).ToArray(), entries.Keys.ToArray());
    }

    [Fact]
    public async Task ASettingChanged_AppliesWithoutARestart()
    {
        var host = await StartAsync(qd => qd.AddPlugin<FlowsPluginEntry>(new { workerIntervalMs = 300, runRetentionDays = 7 }));
        var settings = host.Services.GetRequiredService<FlowsServiceSettings>();
        Assert.Equal((300, 7, 86400, 10), (settings.WorkerIntervalMs, settings.RunRetentionDays, settings.MaxRunSeconds, settings.MaxParallelRuns));
        await host.Services.GetRequiredService<IQdConfigService>().UpdateAsync("flows", "settings",
            new QdConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { ["maxRunSeconds"] = 120, ["httpAllowedHosts"] = new JsonArray("example.com") } }, new QdConfigContext(null, _ => true));
        Assert.Equal(120, settings.MaxRunSeconds);
        Assert.Equal(["example.com"], settings.HttpAllowedHosts!());
        Assert.All(FlowsPluginEntry.Settings, s => Assert.False(s.RequiresRestart));
    }

    [Fact]
    public async Task WithTheDatabaseStorageEntry_ItUsesSqlite_RaisesNoNotice_AndTheDailyPruneIsAJobOfTheJobsPlugin()
    {
        var host = await StartAsync(qd =>
        {
            qd.AddPlugin<JobsPluginEntry>();
            qd.AddPlugin<FlowsEfCorePluginEntry>(new { connectionString = "flows.db" });
            qd.AddPlugin<FlowsPluginEntry>();
        });
        Assert.All(await States(host), s => Assert.Equal(QdServerPluginStatuses.Loaded, s.Status));
        Assert.Equal(["jobs", "flows-efcore", "flows"], (await States(host)).Select(s => s.Name).ToArray());
        Assert.IsType<EfCoreFlowsStore<FlowsDbContext>>(host.Services.GetRequiredService<IFlowsStore>());
        Assert.Equal("completed", await RunHello(host));
        Assert.DoesNotContain(await Attention(host), i => i.Id == "flows.memory");
        // the daily prune is a job of the jobs plugin
        Assert.True(host.Services.GetRequiredService<IQdJobRegistry>().IsRegistered("flows:prune-runs"));
        var jobs = (await Call(host, HttpMethod.Get, $"{Api}/jobs"))!;
        var jobList = jobs is JsonArray array ? array : jobs["items"]!.AsArray();
        var prune = jobList.Single(j => j!["id"]!.GetValue<string>() == "flows:prune-runs")!;
        Assert.Equal("Flows: prune runs", prune["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task ADatabaseStorageEntryWhoseConnectionDoesNotExist_NeedsConfiguration_AndTheFlowsStayInMemory()
    {
        var host = await StartAsync(qd =>
        {
            qd.AddPlugin<FlowsEfCorePluginEntry>(new { connection = "ghost" });
            qd.AddPlugin<FlowsPluginEntry>();
        });
        var states = await States(host);
        Assert.Equal(QdServerPluginStatuses.NeedsConfiguration, states.Single(s => s.Name == "flows-efcore").Status);
        Assert.Equal(QdServerPluginStatuses.Loaded, states.Single(s => s.Name == "flows").Status);
        Assert.IsType<InMemoryFlowsStore>(host.Services.GetRequiredService<IFlowsStore>());
        Assert.Contains(await Attention(host), i => i.Id == "flows.memory");
    }

    [Fact]
    public async Task WithoutTheJobsPlugin_ThePruneIsATimer_AndNoJobIsRegistered()
    {
        var host = await StartAsync(qd => qd.AddPlugin<FlowsPluginEntry>());
        Assert.Null(host.Services.GetService<IQdJobRegistry>());
        Assert.Equal("completed", await RunHello(host));
    }

    [Fact]
    public async Task Shutdown_DrainsThePlugin_NoRunIsAdvancedAfterwards()
    {
        var host = await StartAsync(qd => qd.AddPlugin<FlowsPluginEntry>());
        Assert.Equal("completed", await RunHello(host));
        var worker = host.Services.GetRequiredService<FlowWorker>();
        await host.StopAsync();
        Assert.Equal(0, worker.Running);
    }

    [Fact]
    public void TheEntry_IsTheFlowsPluginAfterMessaging_WithTheOptionalPluginsItUses()
    {
        var attribute = typeof(FlowsPluginEntry).Assembly.GetCustomAttributes(typeof(QdPluginAttribute), false).Cast<QdPluginAttribute>().Single(a => a.EntryType == typeof(FlowsPluginEntry));
        Assert.Equal(("flows", 60), (attribute.Id, attribute.Order));
        var entry = new FlowsPluginEntry();
        Assert.Equal(["flows"], entry.Provides);
        Assert.Equal(["jobs", "messaging"], entry.Optional!.Keys.ToArray());
    }
}
