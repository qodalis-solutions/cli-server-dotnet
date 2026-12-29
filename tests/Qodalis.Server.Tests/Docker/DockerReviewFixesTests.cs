using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The second round of review fixes: the compose file read without following a link or blocking on a pipe (M1), roots per
/// host (M4), one change per stack, TLS paths hidden, the label and file folder rule, bounds against a hostile engine (L1),
/// connections swapped safely (L3), operations that are never dropped while running (L4), <c>GET /compose</c> (L5),
/// names that cannot reach the engine path (L6), MCP exec validation (L7), the plugin without an endpoint, the settings
/// order, a compose process killed with the server and the exec socket's rules.
/// </summary>
public sealed class DockerReviewFixesTests : ComposeTestBase
{
    // ---------------------------------------------------------------------------------------------------------
    // M1
    // ---------------------------------------------------------------------------------------------------------

    private static void MakeFifo(string path)
    {
        using var p = Process.Start(new ProcessStartInfo("mkfifo", path) { UseShellExecute = false })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact]
    public async Task M1_AFifoAtTheComposePath_AnswersNullQuickly_NeverHangs()
    {
        var root = Folder();
        Directory.CreateDirectory(Path.Combine(root, "app"));
        var fifo = Path.Combine(root, "app", "compose.yaml");
        MakeFifo(fifo);
        var read = Task.Run(() => (DockerCompose.Check(fifo, [root]), DockerCompose.Read(fifo, [root], DockerCompose.FileCap), DockerCompose.CheckStack(fifo, [root])));
        Assert.Same(read, await Task.WhenAny(read, Task.Delay(5000)));
        Assert.Equal((null, null, null), await read);
    }

    [Fact]
    public async Task M1_AFifoStack_IsNotAStackAndTheRoutesDoNotHang()
    {
        var (h, api) = await Start();
        MakeFifo(Path.Combine(StackFolder(h.ComposeRoot, "piped"), "compose.yaml"));
        var res = Task.Run(() => api.Get("/stacks/piped"));
        Assert.Same(res, await Task.WhenAny(res, Task.Delay(5000)));
        Assert.Equal(404, (await res).Status);
        Assert.DoesNotContain("piped", J.Strings((await api.Get("/stacks"))["stacks"], "name"));
    }

    private static string StackFolder(string root, string name)
    {
        var folder = Path.Combine(root, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    [Fact]
    public void M1_ASymlinkAsTheLastPartIsNotFollowed_ARegularFileIsOpened_AFileOverTheCapIsNot()
    {
        var root = Folder();
        var file = StackFile(root, "app");
        var link = Path.Combine(root, "app", "link.yaml");
        File.CreateSymbolicLink(link, file);
        using (var plain = DockerCompose.OpenRegular(file, DockerCompose.FileCap)) Assert.NotNull(plain);
        Assert.Null(DockerCompose.OpenRegular(link, DockerCompose.FileCap));
        File.WriteAllText(Path.Combine(root, "app", "big.yaml"), new string('x', 1000));
        Assert.Null(DockerCompose.OpenRegular(Path.Combine(root, "app", "big.yaml"), 999));
        Assert.Null(DockerCompose.OpenRegular(Path.Combine(root, "app", "missing.yaml"), 999));
        Assert.Equal("services: {}\n", DockerCompose.Read(file, [root], DockerCompose.FileCap));
    }

    // ---------------------------------------------------------------------------------------------------------
    // M4
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task M4_ForAHostNotInComposeHosts_NoRootFileIsUsedNoDownStackListed_DownWorksTheEngineApiWay()
    {
        var (h, api) = await Start();
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["other"] = new DockerHostConfig { Endpoint = h.Engine.Endpoint } } };
        var local = (await api.Get("/stacks"))["stacks"]!;
        Assert.Equal("down", J.Find(local, "name", "analytics")!["state"]!.ToString());
        Assert.NotNull(J.Find(local, "name", "shop")!["composeFile"]);
        var other = (await api.Get("/stacks?host=other"))["stacks"]!;
        Assert.Null(J.Find(other, "name", "analytics"));
        Assert.Null(J.Find(other, "name", "shop")!["composeFile"]);
        var detail = (await api.Get("/stacks/shop?host=other")).Body!;
        Assert.Null(detail["stack"]!["composeFile"]);
        Assert.Null(detail["composeFile"]);
        Assert.Equal(404, (await api.Get("/stacks/analytics?host=other")).Status);
        var down = await api.Post("/admin/stacks/shop/down?host=other", new { });
        Assert.Equal(200, down.Status);
        Assert.NotEmpty(J.Strings(down["removedContainers"]));
        Assert.Empty(NonVersionCalls(h));
        Assert.Equal("volumes needs a compose file", (await api.Post("/admin/stacks/shop/down?host=other", new { volumes = true })).Error);
    }

    // ---------------------------------------------------------------------------------------------------------
    // one change per stack, TLS files, the folder rule, env
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AWriteHoldsTheStack_AnotherWriteDownOrDeleteIs409_UntilItIsOver()
    {
        var root = Folder();
        var marker = Path.Combine(root, "started");
        var qd = Cli($"case \"$*\" in *--format*) echo '{{\"services\":{{}}}}'; exit 0;; esac; touch '{marker}'; sleep 1");
        var (h, api) = await Start(With(s => s with { ComposeRoots = [root], ComposeCommand = qd }));
        StackFile(root, "pp");
        var first = api.Put("/admin/stacks/pp/compose", new { content = "services: {}\n" });
        await DockerHarness.UntilAsync(() => File.Exists(marker));
        foreach (var res in new[] { await api.Put("/admin/stacks/pp/compose", new { content = "services: {}\n" }), await api.Post("/admin/stacks/pp/down", new { }), await api.Del("/admin/stacks/pp/compose"), await api.Post("/admin/stacks/pp/up", new { }) })
            Assert.Equal((409, "stack pp is already being updated"), (res.Status, res.Error));
        Assert.Equal(200, (await first).Status);
        // released: the next change is served; another stack was never blocked
        Assert.Equal(200, (await api.Put("/admin/stacks/pp/compose", new { content = "services: {}\n" })).Status);
    }

    [Fact]
    public async Task TheTlsFilePaths_AreReplacedInAnyComposeTextShown()
    {
        var root = Folder();
        var ca = "/etc/secret-ca/ca.pem";
        var qd = Path.Combine(Folder(), "echo-cli");
        File.WriteAllText(qd, "#!/bin/sh\necho \"called: $@\"\nexit 3\n");
        MakeExecutable(qd);
        var (h, api) = await Start(With(s => s with
        {
            ComposeRoots = [root], ComposeCommand = qd, ComposeHosts = ["local", "secure"],
            Hosts = new Dictionary<string, DockerHostConfig?> { ["secure"] = new DockerHostConfig { Endpoint = "tcp://127.0.0.1:2376", TlsCa = ca, TlsCert = "/etc/secret-ca/cert.pem", TlsKey = "/etc/secret-ca/key.pem" } },
        }));
        var info = await api.Get("/compose?host=secure");
        Assert.Equal(200, info.Status);
        var error = info["error"]!.ToString();
        Assert.Contains("--tlscacert <tls file>", error);
        Assert.DoesNotContain("secret-ca", info.Body!.ToJsonString());
    }

    [Fact]
    public async Task UpsFile_AndALabelFile_MustSitInARealFolderDirectlyUnderARoot()
    {
        var root = Folder();
        var outside = Folder();
        StackFile(root, "app");
        StackFile(outside, "real");
        var deep = StackFile(Path.Combine(root, "app"), "deeper", "compose.yaml");
        File.WriteAllText(Path.Combine(root, "top.yml"), "services: {}\n");
        Directory.CreateSymbolicLink(Path.Combine(root, "linked"), Path.Combine(outside, "real"));
        var (h, api) = await Start(With(s => s with { ComposeRoots = [root] }));
        foreach (var file in new[] { deep, Path.Combine(root, "top.yml"), Path.Combine(root, "linked", "compose.yaml") })
        {
            var res = await api.Post("/admin/stacks/nostack/up", new { file });
            Assert.Equal((400, "file must be a compose file under composeRoots"), (res.Status, res.Error));
        }
        Assert.Empty(UpCalls(h));
        // a file in a stack folder directly under the root is accepted
        Assert.Equal(202, (await api.Post("/admin/stacks/nostack/up", new { file = Path.Combine(root, "app", "compose.yaml") })).Status);
    }

    [Fact]
    public async Task ComposeEnv_ExcludesDockerAndComposeNames_InAnyCase()
    {
        var root = Folder();
        var dump = Path.Combine(root, "env.txt");
        var qd = Cli($"case \"$*\" in *--format*) echo '{{\"services\":{{}}}}'; exit 0;; esac; env > '{dump}'");
        var (h, api) = await Start(With(s => s with { ComposeRoots = [root], ComposeCommand = qd, ComposeEnv = ["docker_host", "Compose_Project_Name", "Docker_Context", "KEEP_ME"] }));
        StackFile(root, "app");
        h.Env["docker_host"] = "x";
        h.Env["Compose_Project_Name"] = "x";
        h.Env["Docker_Context"] = "x";
        h.Env["KEEP_ME"] = "yes";
        var op = await api.Post("/admin/stacks/app/up", new { });
        Assert.Equal(202, op.Status);
        await WaitOp(api, op["operation"]!["id"]!.ToString());
        var env = File.ReadAllLines(dump).Select(l => l.Split('=', 2)[0]).ToList();
        Assert.Contains("KEEP_ME", env);
        Assert.DoesNotContain(env, n => n.StartsWith("docker_", StringComparison.OrdinalIgnoreCase) || n.StartsWith("compose_project", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AComposeProcessKilledBecauseTheServerStops_IsRecordedAsTheServerStopped()
    {
        var root = Folder();
        var marker = Path.Combine(root, "started");
        var qd = Cli($"case \"$*\" in *--format*) echo '{{\"services\":{{}}}}'; exit 0;; esac; touch '{marker}'; sleep 30");
        var (h, api) = await Start(With(s => s with { ComposeRoots = [root], ComposeCommand = qd }));
        StackFile(root, "app");
        var op = await api.Post("/admin/stacks/app/up", new { });
        var id = op["operation"]!["id"]!.ToString();
        await DockerHarness.UntilAsync(() => File.Exists(marker));
        h.Service.Dispose();
        var done = await WaitOp(api, id);
        Assert.Equal(("failed", "the server stopped"), (done["state"]!.ToString(), done["error"]!.ToString()));
        var audit = (await h.AuditAsync()).Last(a => a.Event == "docker.stack.up");
        Assert.Equal("the server stopped", audit.Properties!["error"]?.ToString());
    }

    // ---------------------------------------------------------------------------------------------------------
    // L1
    // ---------------------------------------------------------------------------------------------------------

    private static byte[] Frame(byte kind, int claimedSize, byte[] payload)
    {
        var bytes = new List<byte> { kind, 0, 0, 0, (byte)(claimedSize >> 24), (byte)(claimedSize >> 16), (byte)(claimedSize >> 8), (byte)claimedSize };
        bytes.AddRange(payload);
        return [.. bytes];
    }

    [Fact]
    public void L1_AFramePayloadOverOneMegabyteIsCut_TheRestIsSkipped_TheNextFrameIsRead()
    {
        var decoder = new DockerFrameDecoder();
        var big = 3 * 1024 * 1024;
        var frames = new List<DockerFrame>();
        frames.AddRange(decoder.Push(Frame(1, big, new byte[1024])));
        var sent = 1024;
        while (sent < big)
        {
            var n = Math.Min(512 * 1024, big - sent);
            frames.AddRange(decoder.Push(new byte[n]));
            sent += n;
        }
        frames.AddRange(decoder.Push(Frame(2, 3, "abc"u8.ToArray())));
        Assert.Equal([DockerFrameDecoder.MaxFramePayload, 3], frames.Select(f => f.Payload.Length));
        Assert.Equal(DockerStreamKind.Stderr, frames[1].Kind);
        Assert.Null(decoder.Flush());
    }

    [Fact]
    public void L1_ALineThatNeverEnds_IsDroppedWhole_TheNextLineIsKept()
    {
        var splitter = new DockerLineSplitter(10);
        var lines = new List<string>();
        lines.AddRange(splitter.Push("short\r\nthis line is way too"));
        lines.AddRange(splitter.Push(" long and goes on"));
        lines.AddRange(splitter.Push(" forever\nok\n"));
        Assert.Equal(["short", "ok"], lines);
        Assert.Null(splitter.Finish());
    }

    [Fact]
    public void L1_ALogLineThatNeverEnds_IsCutWithAnEllipsis_AndTheBufferStaysSmall()
    {
        var assembler = new DockerLogAssembler(true, false);
        var lines = new List<DockerLogLine>();
        for (var i = 0; i < 100; i++) lines.AddRange(assembler.Push(new byte[100 * 1024].Select(_ => (byte)'a').ToArray()));
        lines.AddRange(assembler.Push("\nnext\n"u8));
        Assert.Equal(2, lines.Count);
        Assert.Equal(DockerShapes.MaxLogLineLength + 1, lines[0].Text.Length);
        Assert.EndsWith("…", lines[0].Text);
        Assert.Equal("next", lines[1].Text);
    }

    [Fact]
    public async Task L1_ABufferedAnswerOverTheCap_IsAConnectionStyleError()
    {
        await using var engine = await new FakeEngine().ListenAsync();
        using var client = new DockerEngine("local", new DockerHostConfig { Endpoint = engine.Endpoint }, TimeSpan.FromSeconds(5)) { MaxBodyBytes = 100 };
        var ex = await Assert.ThrowsAsync<DockerEngineException>(() => client.JsonAsync("GET", "/containers/json"));
        Assert.Equal((502, true, "cannot reach Docker at local: the engine sent more than 100 bytes"), (ex.Status, ex.IsConnection, ex.Message));
    }

    [Fact]
    public async Task L1_AnUpgradeRefusalBody_IsReadOnlyUpToTheCap()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            var stream = tcp.GetStream();
            var buffer = new byte[4096];
            await stream.ReadAsync(buffer);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 500 Internal Server Error\r\nContent-Length: 1000000000\r\n\r\n"));
            var chunk = Encoding.ASCII.GetBytes(new string('x', 8192));
            try
            {
                while (!stop.IsCancellationRequested) await stream.WriteAsync(chunk, stop.Token);
            }
            catch (Exception)
            {
                // the client went away
            }
        });
        try
        {
            using var client = new DockerEngine("raw", new DockerHostConfig { Endpoint = $"tcp://127.0.0.1:{port}" }, TimeSpan.FromSeconds(5));
            var ex = await Assert.ThrowsAsync<DockerEngineException>(() => client.UpgradeAsync("/exec/x/start", new { }));
            Assert.Equal(500, ex.Status);
            Assert.InRange(ex.Message.Length, 1, 64 * 1024);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            await server;
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // L3
    // ---------------------------------------------------------------------------------------------------------

    private sealed class StubEngine(string name, DockerHostConfig config) : IDockerEngine
    {
        public DockerHostConfig Config { get; } = config;
        public bool Disposed { get; private set; }
        public string Name => name;
        public string Display => Config.Endpoint;
        public bool IsUnixSocket => false;
        public DockerConnection Connection => new(null, Config.Endpoint, false, true, null, null, null);
        public void Dispose() => Disposed = true;
        public Task<EngineResponse> RequestAsync(string method, string path, EngineRequestOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<JsonNode?> JsonAsync(string method, string path, EngineRequestOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Stream> StreamAsync(string method, string path, EngineRequestOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Stream> UpgradeAsync(string path, object body, TimeSpan? timeout = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task L3_AChangedSettingSwapsTheClientAtomically_TheOldOneIsDisposedLater_ConcurrentCallsShareOneClient()
    {
        var settings = new DockerSettings { Endpoint = "tcp://one:2375" };
        var made = new List<StubEngine>();
        var hosts = new DockerHosts(() => settings, null, (n, c, _) =>
        {
            Thread.Sleep(20);
            var e = new StubEngine(n, c);
            lock (made) made.Add(e);
            return e;
        }) { RetireDelay = TimeSpan.FromMilliseconds(200) };
        var clients = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => hosts.Host(null).Client)));
        Assert.Single(made);
        Assert.All(clients, c => Assert.Same(made[0], c));
        settings = settings with { Endpoint = "tcp://two:2375" };
        var second = hosts.Host(null).Client;
        Assert.Equal(2, made.Count);
        Assert.NotSame(clients[0], second);
        Assert.False(made[0].Disposed); // an in-flight call may still use it
        await DockerHarness.UntilAsync(() => made[0].Disposed, 3000);
        Assert.False(made[1].Disposed);
    }

    // ---------------------------------------------------------------------------------------------------------
    // L4 and the operations list
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task L4_ARunningOperationIsNeverTrimmed_TheListHasEveryRunningOneAndTheNewestFinishedUpToFifty()
    {
        var root = Folder();
        var marker = Path.Combine(root, "started");
        // runs until the test disposes the service (which kills it): a fixed 30 s ended while 120 pulls were still going on a slow machine
        var qd = Cli($"case \"$*\" in *--format*) echo '{{\"services\":{{}}}}'; exit 0;; esac; touch '{marker}'; exec sleep 600");
        var (h, api) = await Start(With(s => s with { ComposeRoots = [root], ComposeCommand = qd }));
        StackFile(root, "slow");
        var up = await api.Post("/admin/stacks/slow/up", new { });
        var running = up["operation"]!["id"]!.ToString();
        await DockerHarness.UntilAsync(() => File.Exists(marker));
        for (var i = 0; i < 120; i++)
        {
            var pull = await api.Post("/images/pull", new { image = $"nginx:{i}" });
            await WaitOp(api, pull["operation"]!["id"]!.ToString());
        }
        var list = (await api.Get("/operations"))["operations"]!.AsArray();
        Assert.Equal(50, list.Count);
        Assert.Contains(list, o => o!["id"]!.ToString() == running);
        Assert.Equal("running", list.First(o => o!["id"]!.ToString() == running)!["state"]!.ToString());
        Assert.Equal(49, list.Count(o => o!["state"]!.ToString() == "done"));
        // newest first among the finished ones
        var done = list.Where(o => o!["state"]!.ToString() == "done").Select(o => int.Parse(o!["id"]!.ToString()[3..])).ToList();
        Assert.Equal(done.OrderByDescending(x => x), done);
        Assert.Equal(200, (await api.Get($"/operations/{running}")).Status);
        h.Service.Dispose();
    }

    // ---------------------------------------------------------------------------------------------------------
    // L5, L6, L7
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task L5_GetCompose_AnswersAvailableFalseWithTheError_WhenTheInvocationCannotBeBuilt_PerHost()
    {
        var root = Folder();
        var (h, api) = await Start(With(s => s with
        {
            ComposeRoots = [root], ComposeCommand = "docker-compose", ComposeHosts = ["local", "secure"],
            Hosts = new Dictionary<string, DockerHostConfig?> { ["secure"] = new DockerHostConfig { Endpoint = "tcp://127.0.0.1:2376" } },
        }));
        var res = await api.Get("/compose?host=secure");
        Assert.Equal(200, res.Status);
        J.Eq($$"""{"available":false,"roots":["{{root}}"],"error":"compose on a TLS host needs \"docker compose\"","bindMounts":[],"allowPrivileged":false}""", res.Body);
        // the other host has its own answer: the TLS refusal is not cached for it
        var local = await api.Get("/compose");
        Assert.Equal(200, local.Status);
        Assert.NotEqual("compose on a TLS host needs \"docker compose\"", local["error"]?.ToString());
        // and the same text again from the cache
        Assert.Equal(res["error"]!.ToString(), (await api.Get("/compose?host=secure"))["error"]!.ToString());
    }

    [Fact]
    public async Task L6_DotAndDotDotAreNeverSentToTheEnginePath()
    {
        await using var h = await DockerHarness.StartAsync();
        var service = h.Service;
        foreach (var name in new[] { ".", ".." })
        {
            var ex1 = await Assert.ThrowsAsync<DockerEngineException>(() => service.VolumeAsync(null, name));
            Assert.Equal((404, $"no such volume: {name}"), (ex1.Status, ex1.Message));
            Assert.Equal(404, (await Assert.ThrowsAsync<DockerEngineException>(() => service.RemoveVolumeAsync(null, name))).Status);
            var ex2 = await Assert.ThrowsAsync<DockerEngineException>(() => service.NetworkAsync(null, name));
            Assert.Equal((404, $"no such network: {name}"), (ex2.Status, ex2.Message));
            Assert.Equal(404, (await Assert.ThrowsAsync<DockerEngineException>(() => service.RemoveNetworkAsync(null, name))).Status);
            Assert.Equal(404, (await Assert.ThrowsAsync<DockerEngineException>(() => service.RemoveImageAsync(null, name))).Status);
        }
        Assert.DoesNotContain(h.Engine.Requests, r => r.Path.EndsWith("/..") || r.Path.EndsWith("/.") || r.Path is "/" or "");
    }

    [Fact]
    public async Task L7_McpDockerExec_ANonStringUserIsAValidationError()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Mcp = true });
        var res = JsonNode.Parse((await Mcp.RpcAsync(h.Client, "tools/call", new { name = "docker_exec", arguments = new { container = "web", command = new[] { "ls" }, user = 5 } })).GetRawText())!;
        // refused before anything runs: by the tool's schema or by the service's own validation
        Assert.True(res["error"] != null || res["result"]?["isError"]?.GetValue<bool>() == true);
        Assert.Empty(h.Engine.Calls("POST", "/containers/"));
    }

    // ---------------------------------------------------------------------------------------------------------
    // the plugin without an endpoint, the settings order
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheSettings_AreInNodesOrder()
    {
        Assert.Equal(
            ["endpoint", "tlsCa", "tlsCert", "tlsKey", "tlsVerify", "hosts", "readOnly", "hide", "protect", "composeRoots", "allowUnprotected", "bindMounts", "allowPrivileged", "composeCommand", "composeHosts", "composeEnv", "composeTimeoutSeconds", "statsIntervalSeconds", "statsHistoryHours", "timeoutSeconds"],
            DockerSettingsReader.Definitions.Select(d => d.Key));
    }

    [Fact]
    public async Task WithoutAnEndpoint_RoutesCommandsMcpAndTheSocketAnswerNeedsConfiguration()
    {
        const string text = "the Docker plugin needs configuration: set its endpoint";
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Mcp = true, Settings = s => s with { Endpoint = "" } });
        var api = new DockerApi(h);
        foreach (var res in new[] { await api.Get("/containers"), await api.Get("/hosts"), await api.Post("/containers/web/restart") })
            Assert.Equal((409, text), (res.Status, res.Error));
        Assert.Equal($"Error: {text}", (await ConfigCommands.PlainAsync(h.Client, h.Services.GetRequiredService<Qodalis.Server.Services.ICliCommandRegistry>(), "docker ps")).Text);
        var tool = JsonNode.Parse((await Mcp.RpcAsync(h.Client, "tools/call", new { name = "docker_list_containers", arguments = new { } })).GetRawText())!["result"]!;
        Assert.True(tool["isError"]!.GetValue<bool>());
        Assert.Contains(text, tool["content"]![0]!["text"]!.ToString());
        await using var s = await WsSession.OpenAsync(h.Users.Host, "/ws/v1/qd/docker/exec?container=web");
        Assert.Equal(text, Assert.Single(await Messages(s)).GetProperty("message").GetString());
        // set later (read on every call): served
        h.Settings = h.Settings with { Endpoint = h.Engine.Endpoint };
        Assert.Equal(200, (await api.Get("/containers")).Status);
    }

    private static async Task<IReadOnlyList<System.Text.Json.JsonElement>> Messages(WsSession s)
    {
        await s.ClosedAsync();
        return s.Messages;
    }

    // ---------------------------------------------------------------------------------------------------------
    // the exec socket and the routes
    // ---------------------------------------------------------------------------------------------------------

    private const string ExecPath = "/ws/v1/qd/docker/exec";

    [Fact]
    public async Task ExecSocket_UserOver256_IsRefusedWithUserMustBeAString()
    {
        await using var h = await DockerHarness.StartAsync();
        await using var s = await WsSession.OpenAsync(h.Users.Host, $"{ExecPath}?container=web&user={new string('u', 257)}");
        Assert.Equal((1000, "error"), await s.ClosedAsync());
        Assert.Equal("user must be a string", Assert.Single(s.Messages).GetProperty("message").GetString());
        Assert.Empty(h.Engine.Calls("POST", "/containers/"));
    }

    [Fact]
    public async Task ExecSocket_AContainerThatIsNotRunning_IsRefusedBeforeTheExecIsCreated()
    {
        await using var h = await DockerHarness.StartAsync();
        foreach (var (container, text) in new[] { ("worker", "container worker is not running"), ("cache", "container cache is paused, unpause it before exec") })
        {
            await using var s = await WsSession.OpenAsync(h.Users.Host, $"{ExecPath}?container={container}");
            Assert.Equal((1000, "error"), await s.ClosedAsync());
            Assert.Equal(text, Assert.Single(s.Messages).GetProperty("message").GetString());
        }
        Assert.Empty(h.Engine.Calls("POST", "/containers/"));
    }

    [Fact]
    public async Task ExecSocket_ACrossSiteOrigin_IsClosed4403BeforeTheSignInCheck_AnUnparsableOriginCounts()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Settings = s => s with { AllowUnprotected = false } });
        foreach (var origin in new[] { "https://evil.example", "null" })
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await WsSession.OpenAsync(h.Users.Host, $"{ExecPath}?container=web", origin));
            Assert.Contains("403", refused.Message); // the server's own origin rule answers before the plugin's
        }
        // no Origin: the sign-in rule answers
        await using var plain = await WsSession.OpenAsync(h.Users.Host, $"{ExecPath}?container=web");
        Assert.Equal((4401, "login required"), await plain.ClosedAsync());
    }

    [Fact]
    public async Task Routes_OptionsPasses_AnUnparsableOriginIsCrossSiteForAChange()
    {
        await using var h = await DockerHarness.StartAsync();
        async Task<int> Send(HttpMethod method, string origin)
        {
            var req = new HttpRequestMessage(method, DockerHarness.Api + "/containers/web/restart");
            req.Headers.Add("Origin", origin);
            return (int)(await h.Client.SendAsync(req)).StatusCode;
        }
        Assert.Equal(403, await Send(HttpMethod.Post, "null"));
        Assert.NotEqual(403, await Send(HttpMethod.Options, "https://evil.example"));
    }
}
