using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>The Docker plugin's MCP tools (the port of Node's <c>docker-mcp.test.ts</c>): the list, hints, permissions, results and the rules (hide, protect, read-only, audit).</summary>
public sealed class DockerMcpTests
{
    private static readonly string[] Manage = ["docker_start", "docker_stop", "docker_restart"];
    private static readonly string[] Read = ["docker_list_containers", "docker_inspect_container", "docker_logs", "docker_stats", "docker_list_images", "docker_list_stacks", "docker_system_info"];

    private static readonly string[] AllTools = [.. Read, .. Manage, "docker_exec"];
    private static readonly string[] ReadAndManage = [.. Read, .. Manage];

    private static bool Structured(string name) => Read.Contains(name) || Manage.Contains(name) || name == "docker_exec";

    private static Task<DockerHarness> Start(DockerHarnessOptions? options = null) =>
        DockerHarness.StartAsync(new DockerHarnessOptions { Mcp = true, Settings = options?.Settings, Engine = options?.Engine, Protect = options?.Protect ?? false });

    private static async Task<JsonNode> Tools(DockerHarness h, string? token = null)
    {
        var res = await Mcp.RpcAsync(h.Client, "tools/list", new { }, token);
        return JsonNode.Parse(res.GetProperty("result").GetProperty("tools").GetRawText())!;
    }

    private static async Task<JsonNode> Call(DockerHarness h, string name, object? args = null, string? token = null) =>
        JsonNode.Parse((await Mcp.RpcAsync(h.Client, "tools/call", new { name, arguments = args ?? new { } }, token)).GetRawText())!;

    private static List<string> Names(JsonNode tools) => (tools as JsonArray)!.Select(t => t!["name"]!.ToString()).Where(Structured).Order().ToList();

    [Fact]
    public async Task ListsTheStructuredTools_AndNoRemoveOrPruneTool_WithTheirHints()
    {
        await using var h = await Start();
        var provider = h.Services.GetServices<IMcpToolProvider>().OfType<DockerMcpToolProvider>().Single();
        var own = await provider.GetToolsAsync(new McpToolContext(null, h.Services), CancellationToken.None);
        // the provider's own tools: no remove and no prune tool among them
        Assert.Equal(AllTools.Order().ToList(), own.Select(t => t.Name).Order().ToList());
        var list = await Tools(h);
        Assert.Equal(AllTools.Order().ToList(), Names(list));
        foreach (var t in (list as JsonArray)!.Where(x => Read.Contains(x!["name"]!.ToString())))
            Assert.True(t!["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.True(J.Find(list, "name", "docker_exec")!["annotations"]!["destructiveHint"]!.GetValue<bool>());
        // Stopping and restarting interrupt what runs: destructive; start only brings it back
        Assert.True(J.Find(list, "name", "docker_stop")!["annotations"]!["destructiveHint"]!.GetValue<bool>());
        Assert.True(J.Find(list, "name", "docker_restart")!["annotations"]!["destructiveHint"]!.GetValue<bool>());
        var start = J.Find(list, "name", "docker_start")!;
        Assert.True(start["annotations"] == null || start["annotations"]!.AsObject().Count == 0);
    }

    [Fact]
    public async Task ReadTools_ReturnTheRestShapes()
    {
        await using var h = await Start(new DockerHarnessOptions { Settings = s => s with { Hide = ["internal-*"], Protect = ["postgres*"] } });
        var containers = (await Call(h, "docker_list_containers", new { all = false, stack = "jobs" }))["result"]!;
        Assert.False(containers["isError"]!.GetValue<bool>());
        Assert.Equal(["scheduler"], J.Strings(containers["structuredContent"]!["containers"], "name"));
        Assert.True(J.Same(JsonNode.Parse(containers["content"]![0]!["text"]!.ToString()), containers["structuredContent"]));
        var inspect = (await Call(h, "docker_inspect_container", new { container = "db" }))["result"]!["structuredContent"]!["container"]!;
        Assert.Contains("POSTGRES_PASSWORD=••••••", J.Strings(inspect["env"]));
        var logs = (await Call(h, "docker_logs", new { container = "web", tail = 1 }))["result"]!;
        Assert.Single(logs["structuredContent"]!["lines"]!.AsArray());
        Assert.Equal("2026-12-04T10:10:45.250000000Z 172.20.0.1 - - \"GET /health HTTP/1.1\" 200 2", logs["content"]![0]!["text"]!.ToString());
        var stats = (await Call(h, "docker_stats", new { containers = new[] { "web" } }))["result"]!["structuredContent"]!["stats"]![0]!;
        Assert.Equal(("web", 50), (stats["name"]!.ToString(), stats["cpuPercent"]!.GetValue<int>()));
        Assert.Equal(8, (await Call(h, "docker_list_images"))["result"]!["structuredContent"]!["images"]!.AsArray().Count);
        Assert.Equal(["analytics", "jobs", "shop"], J.Strings((await Call(h, "docker_list_stacks"))["result"]!["structuredContent"]!["stacks"], "name"));
        Assert.Equal("27.4.1", (await Call(h, "docker_system_info"))["result"]!["structuredContent"]!["version"]!.ToString());
        var bad = (await Call(h, "docker_list_containers", new { host = "nope" }))["result"]!;
        Assert.True(bad["isError"]!.GetValue<bool>());
        Assert.Equal("unknown Docker host: nope", bad["content"]![0]!["text"]!.ToString());
        Assert.True((await Call(h, "docker_inspect_container", new { container = "internal-agent" }))["result"]!["isError"]!.GetValue<bool>());
    }

    private static async Task<List<string>> Events(DockerHarness h) => (await h.AuditAsync()).Where(a => a.Event.StartsWith("docker.")).Select(a => a.Event).ToList();

    [Fact]
    public async Task StartStopRestart_ActOnTheContainerAndAuditIt_AProtectedOneOrReadOnlyIsRefused()
    {
        await using var h = await Start(new DockerHarnessOptions { Settings = s => s with { Protect = ["postgres*"] } });
        Assert.Equal("stop: web is running", (await Call(h, "docker_stop", new { container = "web" }))["result"]!["content"]![0]!["text"]!.ToString());
        Assert.False((await Call(h, "docker_restart", new { container = "db" }))["result"]!["isError"]!.GetValue<bool>());
        Assert.True((await Call(h, "docker_start", new { container = "worker" }))["result"]!["structuredContent"]!["ok"]!.GetValue<bool>());
        Assert.Equal(["docker.container.stop", "docker.container.restart", "docker.container.start"], await Events(h));
        var refused = (await Call(h, "docker_stop", new { container = "postgres-prod" }))["result"]!;
        Assert.True(refused["isError"]!.GetValue<bool>());
        Assert.Equal("container postgres-prod is protected", refused["content"]![0]!["text"]!.ToString());
        h.Settings = h.Settings with { ReadOnly = true };
        Assert.Equal("the Docker plugin is read-only", (await Call(h, "docker_restart", new { container = "web" }))["result"]!["content"]![0]!["text"]!.ToString());
    }

    [Fact]
    public async Task Exec_ReturnsTheOutputAndTheExitCode_AFailingCommandIsAnErrorResult_ArgumentsAreValidated()
    {
        await using var h = await Start();
        var ok = (await Call(h, "docker_exec", new { container = "web", command = new[] { "echo", "hi" } }))["result"]!;
        Assert.False(ok["isError"]!.GetValue<bool>());
        J.Eq("""{"exitCode":0,"stdout":"hello from the container\n","stderr":"warning: demo\n","truncated":false}""", ok["structuredContent"]);
        var failed = (await Call(h, "docker_exec", new { container = "web", command = new[] { "sh", "-c", "exit 3" } }))["result"]!;
        Assert.Equal((true, 3), (failed["isError"]!.GetValue<bool>(), failed["structuredContent"]!["exitCode"]!.GetValue<int>()));
        Assert.Equal(["docker.exec.run", "docker.exec.run"], await Events(h));
        var bad = await Call(h, "docker_exec", new { container = "web", command = "ls" });
        Assert.True(bad["error"] != null || bad["result"]?["isError"]?.GetValue<bool>() == true);
        Assert.NotNull((await Call(h, "docker_exec", new { container = "web" }))["error"]);
    }

    [Fact]
    public async Task OnAProtectedServer_TheToolsFollowThePermissions()
    {
        await using var h = await Start(new DockerHarnessOptions { Protect = true });
        var root = await h.Users.RootTokenAsync();
        var reader = await h.Users.UserWithPermissionsAsync(root, "reader", "commands:execute", "docker:read");
        var manager = await h.Users.UserWithPermissionsAsync(root, "manager", "commands:execute", "docker:read", "docker:manage");
        var exec = await h.Users.UserWithPermissionsAsync(root, "execer", "commands:execute", "docker:exec");
        var none = await h.Users.UserWithPermissionsAsync(root, "none", "commands:execute");
        Assert.Equal(Read.Order().ToList(), Names(await Tools(h, reader)));
        Assert.Equal(ReadAndManage.Order().ToList(), Names(await Tools(h, manager)));
        Assert.Equal(["docker_exec"], Names(await Tools(h, exec)));
        Assert.Empty(Names(await Tools(h, none)));
        var denied = await Call(h, "docker_stop", new { container = "web" }, reader);
        Assert.True(denied["error"] != null || denied["result"]?["isError"]?.GetValue<bool>() == true);
        Assert.False((await Call(h, "docker_stop", new { container = "web" }, manager))["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal(("docker.container.stop", "manager"), ((await h.AuditAsync()).First(a => a.Event.StartsWith("docker.")).Event, (await h.AuditAsync()).First(a => a.Event.StartsWith("docker.")).Username));
        Assert.Equal("root\n", (await Call(h, "docker_exec", new { container = "web", command = new[] { "id", "-un" } }, exec))["result"]!["structuredContent"]!["stdout"]!.ToString());
    }
}
