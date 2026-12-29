using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Plugins;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The Docker plugin added through its server-plugin entry (<c>qd.AddPlugin&lt;DockerPluginEntry&gt;(...)</c>), the port of the
/// plugin-entry tests of Node's <c>docker-audit-settings.test.ts</c>: the missing endpoint makes it <c>needs-configuration</c>,
/// the settings are the plugin's config provider and are read on every call, and the audit goes to the server's audit store.
/// </summary>
[Collection("ServerPlugins")]
public sealed class DockerPluginEntryTests : IAsyncLifetime
{
    private readonly List<string> _dirs = [];
    private readonly List<IHost> _hosts = [];
    private readonly List<FakeEngine> _engines = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
        foreach (var engine in _engines) await engine.DisposeAsync();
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
        var dir = Path.Combine(Path.GetTempPath(), $"qd-docker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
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

    private async Task<FakeEngine> EngineAsync()
    {
        var engine = await new FakeEngine().ListenAsync();
        _engines.Add(engine);
        return engine;
    }

    private static async Task<(int Status, JsonNode? Body)> GetAsync(IHost host, string path)
    {
        var res = await host.GetTestClient().GetAsync($"{DockerHarness.Api}{path}");
        var text = await res.Content.ReadAsStringAsync();
        return ((int)res.StatusCode, text.Length > 0 ? JsonNode.Parse(text) : null);
    }

    private static async Task<(int Status, JsonNode? Body)> PostAsync(IHost host, string path)
    {
        var res = await host.GetTestClient().PostAsync($"{DockerHarness.Api}{path}", null);
        var text = await res.Content.ReadAsStringAsync();
        return ((int)res.StatusCode, text.Length > 0 ? JsonNode.Parse(text) : null);
    }

    [Fact]
    public async Task WithoutAnEndpoint_ItNeedsConfiguration_ItsSettingsAreThere_AndItServesNoHost()
    {
        var host = await StartAsync(qd => qd.AddPlugin<DockerPluginEntry>(new { }));
        var plugins = host.Services.GetRequiredService<QdServerPlugins>();
        await plugins.CheckSettingsAsync();
        var state = plugins.States().Single();
        Assert.Equal(("docker", QdServerPluginStatuses.NeedsConfiguration, "docker"), (state.Name, state.Status, state.Settings));
        Assert.Equal(["settings.endpoint"], state.Missing);
        var provider = host.Services.GetServices<IQdConfigProvider>().Single(p => p.Id == "docker");
        var sections = await provider.GetSectionsAsync(new QdConfigContext(null, _ => true));
        Assert.Equal(DockerPluginEntry.Settings.Select(s => s.Key).ToList(), sections[0].Entries.Select(e => e.Key).ToList());
        // no host is served (unlike Node, the commands and routes stay registered: they answer 409 that the plugin needs configuration; the service itself knows no host)
        Assert.Equal("unknown Docker host: local", (await ErrorOf(host)));
    }

    private static async Task<string?> ErrorOf(IHost host)
    {
        var service = host.Services.GetRequiredService<DockerService>();
        try
        {
            await service.ListContainersAsync();
            return null;
        }
        catch (DockerEngineException ex)
        {
            return ex.Message;
        }
    }

    [Fact]
    public async Task WithAnEndpoint_ItServesRoutesCommandsAndPermissions_SettingsChangesApplyLive()
    {
        var engine = await EngineAsync();
        var host = await StartAsync(qd => qd.AddPlugin<DockerPluginEntry>(new { endpoint = engine.Endpoint, allowUnprotected = true }));
        var plugins = host.Services.GetRequiredService<QdServerPlugins>();
        await plugins.CheckSettingsAsync();
        var state = plugins.States().Single();
        Assert.Equal(("docker", QdServerPluginStatuses.Loaded, QdServerPluginSources.Code, "docker"), (state.Name, state.Status, state.Source, state.Settings));
        var containers = await GetAsync(host, "/containers");
        Assert.Equal((200, 8), (containers.Status, containers.Body!["containers"]!.AsArray().Count));
        Assert.NotNull(host.Services.GetRequiredService<ICliCommandRegistry>().FindProcessor("docker"));
        Assert.Contains(host.Services.GetRequiredService<Qodalis.Server.Security.IQdPermissionCatalog>().All, p => p.Name == "docker:exec");
        await host.Services.GetRequiredService<IQdConfigService>().UpdateAsync("docker", "settings",
            new QdConfigUpdateRequest
            {
                Changes = new Dictionary<string, JsonNode?> { ["readOnly"] = true, ["hide"] = new JsonArray("internal-*") },
            }, new QdConfigContext(null, _ => true));
        var stop = await PostAsync(host, "/containers/web/stop");
        Assert.Equal("the Docker plugin is read-only", stop.Body!["error"]!.GetValue<string>());
        Assert.Equal(7, (await GetAsync(host, "/containers")).Body!["containers"]!.AsArray().Count);
    }

    private sealed class MemoryAudit : IAuditStore
    {
        public List<AuditEntry> Entries { get; } = [];

        public Task LogAsync(AuditEntry entry)
        {
            lock (Entries) Entries.Add(entry);
            return Task.CompletedTask;
        }

        public Task<List<AuditEntry>> GetEntriesAsync(AuditQueryOptions? options = null)
        {
            lock (Entries) return Task.FromResult(Entries.ToList());
        }

        public Task ClearAsync()
        {
            lock (Entries) Entries.Clear();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ItRecordsAuditEntriesThroughTheServersAuditStore()
    {
        var engine = await EngineAsync();
        var audit = new MemoryAudit();
        var host = await StartAsync(qd =>
        {
            qd.Services.AddSingleton<IAuditStore>(audit);
            qd.AddPlugin<DockerPluginEntry>(new { endpoint = engine.Endpoint, allowUnprotected = true });
        });
        var res = await PostAsync(host, "/containers/web/restart");
        Assert.Equal(200, res.Status);
        var entry = Assert.Single(audit.Entries);
        Assert.Equal(("docker.container.restart", "anonymous", "docker:local/container/web"), (entry.Event, entry.Username, entry.Target));
        Assert.True(entry.Timestamp > 0);
    }
}
