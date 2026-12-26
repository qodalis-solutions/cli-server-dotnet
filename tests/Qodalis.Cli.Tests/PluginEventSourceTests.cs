using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Plugin.Jobs;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>
/// The events a plugin publishes carry the plugin's id (its assembly's name) as source; the server's own stay <c>core</c> and
/// the ones <c>events publish</c> sends <c>manual</c>.
/// </summary>
public sealed class PluginEventSourceTests
{
    private sealed class OkJob : ICliJob
    {
        public Task ExecuteAsync(ICliJobExecutionContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task TheJobsScheduler_PublishesAsTheJobsPlugin()
    {
        await using var bus = new CliEventBus();
        using var recorder = new EventRecorder(bus);
        var scheduler = new CliJobScheduler(new InMemoryJobStorageProvider(), bus, NullLogger<CliJobScheduler>.Instance);
        scheduler.Register(new OkJob(), new CliJobOptions { Id = "ok", Interval = TimeSpan.FromHours(1) });
        await scheduler.TriggerAsync("ok");

        Assert.Equal("Qodalis.Cli.Plugin.Jobs", (await recorder.WaitAsync("job:started")).Source);
        Assert.Equal("Qodalis.Cli.Plugin.Jobs", (await recorder.WaitAsync("job:completed")).Source);
    }

    [Fact]
    public async Task TheJobsApi_PublishesAsTheJobsPlugin()
    {
        var manager = new Mock<ICliJobManager>();
        manager.Setup(m => m.GetJobAsync("custom", It.IsAny<CancellationToken>())).ReturnsAsync(new CliJobInfo { Id = "custom", Name = "custom" });
        await using var bus = new CliEventBus();
        using var recorder = new EventRecorder(bus);
        await new CliJobsController(manager.Object, bus).TriggerJob("custom", CancellationToken.None);
        Assert.Equal("Qodalis.Cli.Plugin.Jobs", Assert.Single(recorder.Events).Source);
    }

    [Fact]
    public async Task TheUsersAndAuditPlugins_PublishAsThemselves()
    {
        await using var host = await UsersTestHost.StartAsync();
        using var recorder = new EventRecorder(host.Service<ICliEventBus>());
        await host.RootTokenAsync();

        Assert.Equal("Qodalis.Cli.Plugin.Users", (await recorder.WaitAsync("session:opened")).Source);
        Assert.Equal("Qodalis.Cli.Plugin.Audit", (await recorder.WaitAsync("audit:recorded")).Source);
    }

    [Fact]
    public async Task TheAdminPlugin_PublishesLogEntriesAsItself()
    {
        await using var host = await ConfigTestHost.StartAsync(admin: true);
        using var recorder = new EventRecorder(host.Service<ICliEventBus>(), "log:entry");
        host.Service<ILoggerFactory>().CreateLogger("Demo.Worker").LogWarning("disk low");
        Assert.Equal("Qodalis.Cli.Plugin.Admin", (await recorder.WaitAsync("log:entry", e => (string?)e.Data["message"] == "disk low")).Source);
    }

    [Fact]
    public async Task TheServersOwnEventsStayCore_AndHandPublishedOnesAreManual()
    {
        await using var host = await ConfigTestHost.StartAsync();
        using var recorder = new EventRecorder(host.Service<ICliEventBus>());
        await host.Client.PostAsJsonAsync("/api/v1/qcli/execute", new { command = "events", chainCommands = new[] { "catalog" }, rawCommand = "events catalog" });
        await host.Client.PostAsJsonAsync("/api/v1/qcli/execute", new
        {
            command = "events", chainCommands = new[] { "publish" }, rawCommand = "events publish x:y", positionals = new[] { "x:y" }, value = "x:y",
        });

        var executed = recorder.OfType("command:executed");
        Assert.Equal(2, executed.Count);
        Assert.All(executed, e => Assert.Equal("core", e.Source));
        Assert.Equal("manual", Assert.Single(recorder.OfType("x:y")).Source);
        // the host's own reference to the bus publishes as core
        await host.Service<ICliEventBus>().PublishAsync("host:done");
        Assert.Equal("core", Assert.Single(recorder.OfType("host:done")).Source);
    }
}
