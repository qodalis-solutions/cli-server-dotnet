using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The Docker plugin's audit entries (every change; event, target, details, properties; failures with
/// <c>properties.error</c>; nothing for reads or validation errors; no command output) and its settings read on every call
/// (the non-command parts of Node's <c>docker-audit-settings.test.ts</c>).
/// </summary>
public sealed class DockerAuditTests
{
    private static async Task<List<AuditEntry>> DockerEntries(DockerHarness h) => (await h.AuditAsync()).Where(a => a.Event.StartsWith("docker.")).ToList();

    private static string Prop(AuditEntry e, string key) => JsonSerializer.Serialize(e.Properties![key]);

    public static IEnumerable<object?[]> Changes() =>
    [
        ["POST", "/containers/web/restart", null, "docker.container.restart", "docker:local/container/web", "restart container web", """{"container":"web"}"""],
        ["POST", "/containers/web/stop", null, "docker.container.stop", "docker:local/container/web", "stop container web", """{"container":"web"}"""],
        ["POST", "/containers/worker/start", null, "docker.container.start", "docker:local/container/worker", "start container worker", """{"container":"worker"}"""],
        ["POST", "/containers/web/kill", null, "docker.container.kill", "docker:local/container/web", "kill container web", """{"container":"web"}"""],
        ["POST", "/containers/web/pause", null, "docker.container.pause", "docker:local/container/web", "pause container web", """{"container":"web"}"""],
        ["POST", "/containers/cache/unpause", null, "docker.container.unpause", "docker:local/container/cache", "unpause container cache", """{"container":"cache"}"""],
        ["DELETE", "/admin/containers/worker", null, "docker.container.remove", "docker:local/container/worker", "remove container worker", """{"container":"worker","force":false,"volumes":false}"""],
        ["POST", "/admin/containers/prune", null, "docker.containers.prune", "docker:local/containers/stopped", "prune stopped containers", """{"removed":1,"reclaimedBytes":3145728}"""],
        ["DELETE", "/admin/images/busybox:musl", null, "docker.image.remove", "docker:local/image/busybox:musl", "remove image busybox:musl", """{"image":"busybox:musl","force":false}"""],
        ["POST", "/admin/images/prune", """{"all":true}""", "docker.images.prune", "docker:local/images/unused", "prune every unused image", """{"all":true,"removed":1,"reclaimedBytes":310000000}"""],
        ["POST", "/admin/volumes", """{"name":"qd-v","driver":"local"}""", "docker.volume.create", "docker:local/volume/qd-v", "create volume qd-v", """{"volume":"qd-v","driver":"local"}"""],
        ["DELETE", "/admin/volumes/old_data", null, "docker.volume.remove", "docker:local/volume/old_data", "remove volume old_data", """{"volume":"old_data","force":false}"""],
        ["POST", "/admin/volumes/prune", null, "docker.volumes.prune", "docker:local/volumes/unused", "prune unused volumes", """{"removed":2,"reclaimedBytes":5242880}"""],
        ["POST", "/admin/networks", """{"name":"qd-n","internal":true}""", "docker.network.create", "docker:local/network/qd-n", "create network qd-n", """{"network":"qd-n","driver":"bridge","internal":true}"""],
        ["DELETE", "/admin/networks/backnet", null, "docker.network.remove", "docker:local/network/backnet", "remove network backnet", """{"network":"backnet"}"""],
        ["POST", "/admin/networks/prune", null, "docker.networks.prune", "docker:local/networks/unused", "prune unused networks", """{"removed":1}"""],
        ["POST", "/stacks/jobs/restart", null, "docker.stack.restart", "docker:local/stack/jobs", "restart stack jobs", """{"stack":"jobs","containers":2,"failed":0}"""],
        ["POST", "/admin/stacks/jobs/down", null, "docker.stack.down", "docker:local/stack/jobs", "take down stack jobs", """{"stack":"jobs","containers":2,"removedContainers":2,"removedNetworks":1,"errors":0}"""],
        ["POST", "/exec/web", """{"command":["echo","hi"],"user":"root"}""", "docker.exec.run", "docker:local/container/web", "run in web: echo hi", """{"container":"web","command":["echo","hi"],"user":"root","exitCode":0}"""],
    ];

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task AChange_WritesItsAuditEntry(string method, string path, string? body, string evt, string target, string details, string properties)
    {
        await using var h = await DockerHarness.StartAsync();
        var api = new DockerApi(h);
        var res = method == "DELETE" ? await api.Del(path) : await api.Post(path, body == null ? null : JsonNode.Parse(body));
        Assert.InRange(res.Status, 200, 299);
        var entries = await DockerEntries(h);
        var entry = Assert.Single(entries);
        Assert.Equal((evt, "anonymous", "anonymous", target, details), (entry.Event, entry.Username, entry.Actor, entry.Target, entry.Details));
        Assert.True(entry.Timestamp > 0);
        Assert.Equal("\"local\"", Prop(entry, "host"));
        foreach (var (key, value) in JsonNode.Parse(properties)!.AsObject()) Assert.Equal(value!.ToJsonString(), Prop(entry, key));
    }

    [Fact]
    public async Task APull_IsRecordedWhenItEnds_SuccessAndFailureWithTheError_AStackPullToo()
    {
        await using var h = await DockerHarness.StartAsync();
        var api = new DockerApi(h);
        await api.Post("/images/pull", new { image = "busybox:musl" });
        await DockerHarness.UntilAsync(() => DockerEntries(h).Result.Count == 1);
        var first = (await DockerEntries(h))[0];
        Assert.Equal(("docker.image.pull", "docker:local/image/busybox:musl", "pull image busybox:musl", "\"busybox:musl\""), (first.Event, first.Target, first.Details, Prop(first, "image")));
        await api.Post("/images/pull", new { image = "broken/image" });
        await DockerHarness.UntilAsync(() => DockerEntries(h).Result.Count == 2);
        var second = (await DockerEntries(h))[1];
        Assert.Equal(("docker:local/image/broken/image:latest", "pull image broken/image:latest (failed: unexpected EOF)", "\"unexpected EOF\""), (second.Target, second.Details, Prop(second, "error")));
        await api.Post("/stacks/jobs/pull");
        await DockerHarness.UntilAsync(() => DockerEntries(h).Result.Count == 3);
        var third = (await DockerEntries(h))[2];
        Assert.Equal(("docker.stack.pull", "docker:local/stack/jobs", "\"jobs\"", """["shop/jobs:2.3"]"""), (third.Event, third.Target, Prop(third, "stack"), Prop(third, "images")));
        Assert.Equal(3, (await api.Get("/operations"))["operations"]!.AsArray().Count);
    }

    [Fact]
    public async Task AFailure_IsRecordedWithPropertiesError_AndTheDetailsSayIt()
    {
        await using var h = await DockerHarness.StartAsync();
        Assert.Equal(409, (await new DockerApi(h).Post("/containers/worker/pause")).Status);
        var entry = Assert.Single(await DockerEntries(h));
        Assert.Equal("docker.container.pause", entry.Event);
        Assert.Equal(("\"local\"", "\"worker\""), (Prop(entry, "host"), Prop(entry, "container")));
        Assert.Contains("is not running", (string)entry.Properties!["error"]!);
        Assert.Contains("(failed: ", entry.Details);
    }

    [Fact]
    public async Task ReadsHiddenContainersAndValidationErrors_WriteNothing_RefusalsAreRecordedWithTheError_TheOutputOfAnExecIsNeverRecorded()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Settings = s => s with { Protect = ["postgres*"], Hide = ["internal-*"] } });
        var api = new DockerApi(h);
        await api.Get("/containers");
        await api.Get("/containers/web/logs");
        await api.Post("/containers/internal-agent/stop");
        await api.Post("/exec/web", new { command = Array.Empty<string>() });
        await api.Post("/admin/volumes", new { name = "" });
        Assert.Empty(await DockerEntries(h));
        Assert.Equal(409, (await api.Post("/containers/postgres-prod/stop")).Status);
        var refused = Assert.Single(await DockerEntries(h));
        Assert.Equal(("docker.container.stop", "docker:local/container/postgres-prod", "stop container postgres-prod (failed: container postgres-prod is protected)", "\"container postgres-prod is protected\""),
            (refused.Event, refused.Target, refused.Details, Prop(refused, "error")));
        h.Settings = h.Settings with { ReadOnly = true };
        Assert.Equal(403, (await api.Post("/containers/web/stop")).Status);
        var entries = await DockerEntries(h);
        Assert.Equal(2, entries.Count);
        Assert.Equal(("docker.container.stop", "docker:local/container/web", "\"the Docker plugin is read-only\""), (entries[1].Event, entries[1].Target, Prop(entries[1], "error")));
        await h.Services.GetRequiredService<IAuditStore>().ClearAsync();
        h.Settings = h.Settings with { ReadOnly = false };
        await api.Post("/exec/web", new { command = new[] { "echo", "hi" } });
        Assert.DoesNotContain("hello from the container", JsonSerializer.Serialize(await h.AuditAsync()));
    }

    [Fact]
    public async Task NoAuditLog_NoEntriesAndNoFailure()
    {
        await using var h = await DockerHarness.StartAsync();
        // a service on a provider without an audit store
        var bare = new DockerService(h.Service.Options, new ServiceCollection().BuildServiceProvider());
        Assert.True((await bare.ContainerActionAsync(null, "web", "restart", new DockerCaller())).Ok);
    }

    private sealed class ThrowingAudit : IAuditStore
    {
        public Task LogAsync(AuditEntry entry) => throw new InvalidOperationException("disk full");
        public Task<List<AuditEntry>> GetEntriesAsync(AuditQueryOptions? options = null) => Task.FromResult(new List<AuditEntry>());
        public Task ClearAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task AFailingSink_NeverFailsTheAction()
    {
        await using var h = await DockerHarness.StartAsync();
        var services = new ServiceCollection().AddSingleton<IAuditStore>(new ThrowingAudit()).BuildServiceProvider();
        var throwing = new DockerService(h.Service.Options, services);
        Assert.True((await throwing.ContainerActionAsync(null, "web", "restart", new DockerCaller())).Ok);
    }

    private sealed class ListLogger(List<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task Settings_AreReadOnEveryCall_HideProtectReadOnlyApplyWithoutARestart_AnInvalidHostIsDroppedAndLoggedOnce()
    {
        var logs = new List<string>();
        await using var h = await DockerHarness.StartAsync();
        var service = new DockerService(new DockerPluginOptions { Settings = () => h.Settings, StatsGap = TimeSpan.Zero }, new ServiceCollection().BuildServiceProvider(), new ListLogger(logs));
        Assert.Equal(8, (await service.ListContainersAsync()).Containers.Count);
        h.Settings = h.Settings with { Hide = ["web"] };
        Assert.Equal(7, (await service.ListContainersAsync()).Containers.Count);
        h.Settings = h.Settings with { Protect = ["db"] };
        Assert.Equal(409, (await Assert.ThrowsAsync<DockerEngineException>(() => service.ContainerActionAsync(null, "db", "stop"))).Status);
        h.Settings = h.Settings with { ReadOnly = true };
        Assert.Equal(403, (await Assert.ThrowsAsync<DockerEngineException>(() => service.ContainerActionAsync(null, "cache", "unpause"))).Status);
        h.Settings = h.Settings with
        {
            Hosts = new Dictionary<string, DockerHostConfig?>
            {
                ["Bad Name"] = new() { Endpoint = "tcp://a:1" }, ["local"] = new() { Endpoint = "tcp://b:1" }, ["nourl"] = new() { Endpoint = "ftp://x" },
            },
        };
        await service.ListHostsAsync();
        await service.ListHostsAsync();
        Assert.Equal(3, logs.Count);
        Assert.Equal("docker: ignoring the host \"Bad Name\": invalid or reserved name", logs[0]);
        Assert.Equal("docker: ignoring the host \"local\": invalid or reserved name", logs[1]);
        Assert.StartsWith("docker: ignoring the host \"nourl\": ", logs[2]);
    }
}
