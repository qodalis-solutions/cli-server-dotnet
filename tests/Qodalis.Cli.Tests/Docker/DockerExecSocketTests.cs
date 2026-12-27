using System.Text.Json;
using Qodalis.Cli.Plugin.Docker;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests.Docker;

/// <summary>
/// The exec WebSocket (<c>/ws/v1/qcli/docker/exec</c>), the port of cli-server-node's <c>docker-exec-socket.test.ts</c>: the
/// shell socket's message protocol over the fake exec stream, both paths, the parameters, the refusals (the text of the REST
/// error), tickets and <c>docker:exec</c> on a protected server, the session ending when the permission is removed, and the
/// audit entry. Real WebSocket upgrades against the test server.
/// </summary>
public sealed class DockerExecSocketTests
{
    private const string Path = "/ws/v1/qcli/docker/exec";

    private static Task<WsSession> Open(DockerHarness h, string query, string path = Path, string? origin = null) =>
        WsSession.OpenAsync(h.Users.Host, $"{path}?{query}", origin);

    private static async Task<(IReadOnlyList<JsonElement> Messages, (int? Code, string? Reason) Close)> Refused(DockerHarness h, string query)
    {
        await using var s = await Open(h, query);
        var close = await s.ClosedAsync();
        return (s.Messages, close);
    }

    private static string Raw(JsonElement m) => m.GetRawText();

    [Fact]
    public async Task SpeaksTheShellProtocol_Ready_Stdout_StdinEchoed_Exit_AndTheSessionEndsTheSocketWith1000()
    {
        await using var h = await DockerHarness.StartAsync();
        await using var s = await Open(h, "container=web");
        await s.UntilAsync(m => WsSession.Type(m) == "stdout");
        Assert.Equal("""{"type":"ready","shell":"sh","os":"linux"}""", Raw(s.Messages[0]));
        Assert.Equal("""{"type":"stdout","data":"welcome to the fake shell\r\n$ "}""", Raw(s.Messages[1]));
        await s.SendAsync(new { type = "stdin", data = "ls\r" });
        await s.UntilAsync(m => m.TryGetProperty("data", out var d) && d.GetString() == "echo: ls\r");
        await s.SendAsync(new { type = "stdin", data = "exit\r" });
        Assert.Equal((1000, "exit"), await s.ClosedAsync());
        Assert.Equal("""{"type":"stdout","data":"bye\r\n"}""", Raw(s.Messages[^2]));
        Assert.Equal("""{"type":"exit","code":0}""", Raw(s.Messages[^1]));
        // the exec: a TTY with stdin, the default shell command
        var create = h.Engine.Calls("POST", "/containers/")[0].Body!;
        Assert.True(create["AttachStdin"]!.GetValue<bool>() && create["AttachStdout"]!.GetValue<bool>() && create["AttachStderr"]!.GetValue<bool>() && create["Tty"]!.GetValue<bool>());
        Assert.Equal(["/bin/sh", "-c", "command -v bash >/dev/null 2>&1 && exec bash || exec sh"], create["Cmd"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(["TERM=xterm-256color"], create["Env"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Null(create["User"]);
        Assert.Equal(["ls\r", "exit\r"], h.Engine.Stdin);
    }

    [Fact]
    public async Task TheUnversionedPathToo_CmdUserColsAndRowsGoToTheEngine_ResizeMessagesResizeTheExec()
    {
        await using var h = await DockerHarness.StartAsync();
        await using var s = await Open(h, "container=web&cmd=" + Uri.EscapeDataString("bash -l") + "&user=app&cols=100&rows=30", "/ws/qcli/docker/exec");
        await s.UntilAsync(m => WsSession.Type(m) == "stdout");
        Assert.Contains("\"shell\":\"bash\"", Raw(s.Messages[0]));
        var create = h.Engine.Calls("POST", "/containers/")[0].Body!;
        Assert.Equal(["bash", "-l"], create["Cmd"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("app", create["User"]!.GetValue<string>());
        await DockerHarness.UntilAsync(() => h.Engine.Resizes.Count == 1);
        Assert.Equal(("100", "30"), (h.Engine.Resizes[0].W, h.Engine.Resizes[0].H));
        await s.SendAsync(new { type = "resize", cols = 120, rows = 40 });
        await DockerHarness.UntilAsync(() => h.Engine.Resizes.Count == 2);
        Assert.Equal(("120", "40"), (h.Engine.Resizes[1].W, h.Engine.Resizes[1].H));
    }

    [Fact]
    public async Task ClosingTheSocket_EndsTheExecStream()
    {
        await using var h = await DockerHarness.StartAsync();
        await using var s = await Open(h, "container=web");
        await s.UntilAsync(m => WsSession.Type(m) == "stdout");
        await s.CloseAsync();
        await s.ClosedAsync();
        await DockerHarness.UntilAsync(() => h.Engine.ExecSocketsClosed == 1);
        Assert.Empty(h.Engine.Stdin);
    }

    [Fact]
    public async Task ARefusal_IsOneErrorMessageWithTheRestErrorText_ThenANormalClose()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Settings = s => s with { Hide = ["internal-*"], Protect = ["postgres*"] } });
        async Task<string> Text(string query)
        {
            var (messages, close) = await Refused(h, query);
            Assert.Equal((1000, "error"), close);
            var message = Assert.Single(messages);
            Assert.Equal("error", WsSession.Type(message));
            return message.GetProperty("message").GetString()!;
        }
        Assert.Equal("container is required", await Text(""));
        Assert.Equal("no such container: nope", await Text("container=nope"));
        Assert.Equal("no such container: internal-agent", await Text("container=internal-agent"));
        Assert.Equal("unknown Docker host: nope", await Text("container=web&host=nope"));
        Assert.Equal("container postgres-prod is protected", await Text("container=postgres-prod"));
        Assert.Contains("is not running", await Text("container=worker"));
        Assert.Contains("paused", await Text("container=cache"));
        Assert.Equal("more than one container matches aa11bb", await Text("container=aa11bb"));
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["dead"] = new() { Endpoint = "tcp://127.0.0.1:1" } } };
        Assert.Equal("cannot reach Docker at dead: connection refused", await Text("container=web&host=dead"));
        h.Settings = h.Settings with { ReadOnly = true };
        Assert.Equal("the Docker plugin is read-only", await Text("container=web"));
        // refusals by protection and read-only mode are recorded, the others (not found, not running, unreachable) are not
        var entries = (await h.AuditAsync()).Where(a => a.Event.StartsWith("docker.")).ToList();
        Assert.Equal(
            [("docker.exec.session", "container postgres-prod is protected"), ("docker.exec.session", "the Docker plugin is read-only")],
            entries.Select(a => (a.Event, a.Properties!["error"]?.ToString()!)).ToList());
    }

    [Fact]
    public async Task AForeignOrigin_IsRefusedWithHttp403BeforeTheUpgrade_LikeTheShellSocket()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions());
        // the server's own origin list
        await using var guarded = await Qodalis.Cli.Tests.Helpers.UsersTestHost.StartAsync(
            o => o.ProtectServer = false,
            configureCli: cli =>
            {
                cli.SetAllowedOrigins("https://console.example");
                cli.AddDocker(o => o.Settings = () => h.Settings);
            });
        Assert.Equal(403, await guarded.RejectedUpgradeStatusAsync($"{Path}?container=web", "https://evil.example"));
    }

    [Fact]
    public async Task AProtectedServer_NoTicket4401_NoDockerExec4403_WithItASession_AndTheAuditEntryNamesTheUser()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Protect = true });
        var root = await h.Users.RootTokenAsync();
        var reader = await h.Users.UserWithPermissionsAsync(root, "reader", "commands:execute", "docker:read", "docker:manage", "docker:admin");
        var exec = await h.Users.UserWithPermissionsAsync(root, "exec", "commands:execute", "docker:exec");

        Assert.Equal(([], (4401, "login required")), Normalize(await Refused(h, "container=web")));
        Assert.Equal(([], (4401, "login required")), Normalize(await Refused(h, "container=web&ticket=bogus")));
        Assert.Equal(([], (4403, "forbidden")), Normalize(await Refused(h, $"container=web&ticket={await h.Users.TicketAsync(reader)}")));
        await using var s = await Open(h, $"container=web&ticket={await h.Users.TicketAsync(exec)}");
        await s.UntilAsync(m => WsSession.Type(m) == "stdout");
        await s.SendAsync(new { type = "stdin", data = "exit\r" });
        await s.ClosedAsync();
        var entry = Assert.Single((await h.AuditAsync()).Where(a => a.Event.StartsWith("docker.")));
        Assert.Equal(("docker.exec.session", "exec", "exec", "docker:local/container/web"), (entry.Event, entry.Username, entry.Actor, entry.Target));
        Assert.Equal("local", entry.Properties!["host"]?.ToString());
        Assert.Equal("web", entry.Properties["container"]?.ToString());
        Assert.Equal(JsonSerializer.Serialize(DockerService.DefaultShell), JsonSerializer.Serialize(entry.Properties["command"]));
    }

    private static (string[] Messages, (int? Code, string? Reason) Close) Normalize((IReadOnlyList<JsonElement> Messages, (int? Code, string? Reason) Close) r) =>
        (r.Messages.Select(Raw).ToArray(), r.Close);

    [Fact]
    public async Task TheExitMessage_CarriesTheExecsRealExitCode_ReadOnceTheEngineSaysItStopped_Polled()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Engine = new FakeEngine.Options { ExecRunningPolls = 2 } });
        await using var s = await Open(h, "container=web&cmd=" + Uri.EscapeDataString("sh -c 'exit 3'"));
        await s.UntilAsync(m => WsSession.Type(m) == "stdout");
        await s.SendAsync(new { type = "stdin", data = "exit\r" });
        Assert.Equal((1000, "exit"), await s.ClosedAsync());
        Assert.Equal("""{"type":"exit","code":3}""", Raw(s.Messages[^1]));
    }

    [Fact]
    public async Task RunsExactlyTheWordsOfTheSessionBlocksCmd_ShC_EchoA_Exit3()
    {
        await using var h = await DockerHarness.StartAsync();
        await using var s = await Open(h, "container=web&cmd=" + Uri.EscapeDataString("sh \"-c\" \"echo a; exit 3\""));
        await s.UntilAsync(m => WsSession.Type(m) == "stdout");
        Assert.Contains("\"shell\":\"sh\"", Raw(s.Messages[0]));
        var create = h.Engine.Calls("POST", "/containers/")[0].Body!;
        Assert.Equal(["sh", "-c", "echo a; exit 3"], create["Cmd"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public async Task AClientThatLeavesWhileTheSessionStarts_DoesNotLeaveTheExecAttached()
    {
        // the engine answers the start only once the client has left (a time would be outlasted by a busy machine)
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Engine = new FakeEngine.Options { ExecStartGate = gate.Task } });
        await using var s = await Open(h, "container=web");
        await DockerHarness.UntilAsync(() => h.Engine.Requests.Any(r => r.Path.EndsWith("/start")));
        await s.CloseAsync();
        await s.ClosedAsync();
        gate.SetResult();
        await DockerHarness.UntilAsync(() => h.Engine.ExecSocketsClosed == 1, 5000);
        Assert.DoesNotContain(s.Messages, m => WsSession.Type(m) == "ready");
    }

    [Fact]
    public async Task TheSignInRule_AnUnprotectedServerWithoutAllowUnprotected_Closes4401LoginRequired()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Settings = s => s with { AllowUnprotected = false } });
        Assert.Equal(([], (4401, "login required")), Normalize(await Refused(h, "container=web")));
    }

    [Fact]
    public async Task AProtectedServer_ATicketWithoutDockerExecIsRefusedOnTheUnversionedPathToo_4403()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Protect = true, Settings = s => s with { AllowUnprotected = false } });
        var root = await h.Users.RootTokenAsync();
        var reader = await h.Users.UserWithPermissionsAsync(root, "reader", "commands:execute", "docker:read");
        var exec = await h.Users.UserWithPermissionsAsync(root, "exec", "commands:execute", "docker:exec");
        const string path = "/ws/qcli/docker/exec";
        await using (var denied = await Open(h, $"container=web&ticket={await h.Users.TicketAsync(reader)}", path))
        {
            Assert.Equal((4403, "forbidden"), await denied.ClosedAsync());
            Assert.Empty(denied.Messages);
        }
        await using (var noTicket = await Open(h, "container=web", path))
            Assert.Equal((4401, "login required"), await noTicket.ClosedAsync());
        await using var ok = await Open(h, $"container=web&ticket={await h.Users.TicketAsync(exec)}", path);
        await ok.UntilAsync(m => WsSession.Type(m) == "ready");
    }

    [Fact]
    public async Task ASessionEnds4401PermissionRemoved_WhenItsUserLosesDockerExec_AndTheExecEnds()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Protect = true });
        var root = await h.Users.RootTokenAsync();
        var exec = await h.Users.UserWithPermissionsAsync(root, "exec", "commands:execute", "docker:exec");
        await using var s = await Open(h, $"container=web&ticket={await h.Users.TicketAsync(exec)}");
        await s.UntilAsync(m => WsSession.Type(m) == "stdout");

        Assert.Equal(200, (int)(await h.Users.PutAsync("groups/exec-group", root, new { permissions = new[] { "commands:execute" } })).StatusCode);
        Assert.Equal((4401, "permission removed"), await s.ClosedAsync(3000));
        await DockerHarness.UntilAsync(() => h.Engine.ExecSocketsClosed == 1);
        Assert.DoesNotContain(s.Messages, m => WsSession.Type(m) == "exit");
    }
}
