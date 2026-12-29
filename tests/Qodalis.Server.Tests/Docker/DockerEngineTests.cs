using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>The Engine client against the fake Engine API: buffered JSON, errors, streams, frames and the hijacked exec.</summary>
public sealed class DockerEngineTests : IAsyncLifetime
{
    private FakeEngine _engine = null!;
    private DockerEngine _client = null!;

    public async Task InitializeAsync()
    {
        _engine = await new FakeEngine().ListenAsync();
        _client = new DockerEngine("local", new DockerHostConfig { Endpoint = _engine.Endpoint }, TimeSpan.FromSeconds(30));
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _engine.DisposeAsync();
    }

    [Fact]
    public async Task ListsContainers_AsRawJson_AndMapsThem()
    {
        var list = (await _client.JsonAsync("GET", "/containers/json", new EngineRequestOptions { Query = new Dictionary<string, object?> { ["all"] = 1 } }))!.AsArray();
        Assert.Equal(8, list.Count);
        var web = DockerShapes.MapContainer(list.First(c => DockerShapes.ContainerName(c) == "web")!, false);
        Assert.Equal("shop", web.Stack);
        Assert.Equal("healthy", web.Health);
        Assert.Equal("/containers/json", _engine.Requests[0].Path);
        Assert.Equal("1", _engine.Requests[0].Query["all"]);
    }

    [Fact]
    public async Task EngineErrors_KeepTheirStatusAndMessage_AndA304IsAnAnswerOnRequest()
    {
        var ex = await Assert.ThrowsAsync<DockerEngineException>(() => _client.JsonAsync("GET", "/containers/nope/json"));
        Assert.Equal(404, ex.Status);
        Assert.Equal("No such container: nope", ex.Message);
        Assert.False(ex.IsConnection);

        var running = await _client.RequestAsync("POST", "/containers/web/start", new EngineRequestOptions { Allow304 = true });
        Assert.Equal(304, running.Status);
        await Assert.ThrowsAsync<DockerEngineException>(() => _client.RequestAsync("POST", "/containers/web/start"));
    }

    [Fact]
    public async Task AnUnreachableEngine_Is502WithTheHostName()
    {
        using var gone = new DockerEngine("remote", new DockerHostConfig { Endpoint = "tcp://127.0.0.1:1" }, TimeSpan.FromSeconds(5));
        var ex = await Assert.ThrowsAsync<DockerEngineException>(() => gone.JsonAsync("GET", "/version"));
        Assert.Equal(502, ex.Status);
        Assert.True(ex.IsConnection);
        Assert.Equal("cannot reach Docker at remote: connection refused", ex.Message);

        using var noSocket = new DockerEngine("sock", new DockerHostConfig { Endpoint = "unix:///nonexistent/docker.sock" });
        Assert.Equal("cannot reach Docker at sock: the socket does not exist", (await Assert.ThrowsAsync<DockerEngineException>(() => noSocket.JsonAsync("GET", "/version"))).Message);
    }

    [Fact]
    public async Task ARequestThatNeverAnswers_TimesOut()
    {
        await using var slow = await new FakeEngine(new FakeEngine.Options { Hang = new System.Text.RegularExpressions.Regex("/version") }).ListenAsync();
        using var client = new DockerEngine("slow", new DockerHostConfig { Endpoint = slow.Endpoint }, TimeSpan.FromSeconds(5));
        var ex = await Assert.ThrowsAsync<DockerEngineException>(() => client.JsonAsync("GET", "/version", new EngineRequestOptions { Timeout = TimeSpan.FromMilliseconds(200) }));
        Assert.Equal("cannot reach Docker at slow: timed out", ex.Message);
    }

    [Fact]
    public async Task Logs_AreFramed_AndDecode()
    {
        await using var stream = await _client.StreamAsync("GET", "/containers/web/logs", new EngineRequestOptions
        {
            Query = new Dictionary<string, object?> { ["stdout"] = 1, ["stderr"] = 1, ["tail"] = 3, ["timestamps"] = true },
        });
        var body = new MemoryStream();
        await stream.CopyToAsync(body);
        var frames = new DockerFrameDecoder().Push(body.ToArray()).ToList();
        Assert.Equal(3, frames.Count);
        var lines = DockerShapes.ParseLogs(body.ToArray(), false, true);
        Assert.Equal(3, lines.Count);
        Assert.All(lines, l => Assert.NotNull(l.Time));

        // A TTY container's lines are raw (all stdout)
        var tty = await _client.RequestAsync("GET", "/containers/toolbox/logs", new EngineRequestOptions { Query = new Dictionary<string, object?> { ["timestamps"] = 1 } });
        Assert.All(DockerShapes.ParseLogs(tty.Body, true, true), l => Assert.Equal("stdout", l.Stream));
    }

    [Fact]
    public void TheFrameDecoder_HandlesChunksAndPartialFrames()
    {
        var all = new byte[] { 1, 0, 0, 0, 0, 0, 0, 3, (byte)'a', (byte)'b', (byte)'c', 2, 0, 0, 0, 0, 0, 0, 2, (byte)'x', (byte)'y' };
        var decoder = new DockerFrameDecoder();
        var seen = new List<(DockerStreamKind, string)>();
        foreach (var b in all) foreach (var f in decoder.Push([b])) seen.Add((f.Kind, Encoding.UTF8.GetString(f.Payload)));
        Assert.Equal([(DockerStreamKind.Stdout, "abc"), (DockerStreamKind.Stderr, "xy")], seen);
        Assert.Null(decoder.Flush());
    }

    [Fact]
    public async Task PullProgress_StreamsAsJsonLines_AfterTheGateIsReleased()
    {
        _engine.HoldPulls();
        await using var stream = await _client.StreamAsync("POST", "/images/create", new EngineRequestOptions { Query = new Dictionary<string, object?> { ["fromImage"] = "nginx", ["tag"] = "1.27" } });
        var lines = new List<JsonNode>();
        var reader = DockerStreams.ReadJsonLinesAsync(stream).GetAsyncEnumerator();
        for (var i = 0; i < 4; i++)
        {
            Assert.True(await reader.MoveNextAsync());
            lines.Add(reader.Current);
        }
        var next = reader.MoveNextAsync().AsTask();
        await Task.Delay(100);
        Assert.False(next.IsCompleted);
        _engine.ReleasePulls();
        Assert.True(await next);
        await reader.DisposeAsync();
    }

    [Fact]
    public async Task Exec_IsHijacked_ForOutputAndForAnInteractiveSession()
    {
        var created = await _client.JsonAsync("POST", "/containers/web/exec", new EngineRequestOptions { Body = new { Cmd = new[] { "echo", "hi" }, AttachStdout = true, AttachStderr = true, Tty = false } });
        var id = created!["Id"]!.ToString();
        await using (var raw = await _client.UpgradeAsync($"/exec/{id}/start", new { Detach = false, Tty = false }))
        {
            var buffer = new MemoryStream();
            await raw.CopyToAsync(buffer);
            Assert.NotEmpty(new DockerFrameDecoder().Push(buffer.ToArray()));
        }
        var first = await _client.JsonAsync("GET", $"/exec/{id}/json");
        // not running (the fake says Running only for the first ExecRunningPolls polls, none by default)
        Assert.False(first!["Running"]!.GetValue<bool>());
        Assert.Equal(0, first["ExitCode"]!.GetValue<int>());

        var tty = await _client.JsonAsync("POST", "/containers/toolbox/exec", new EngineRequestOptions { Body = new { Cmd = new[] { "sh" }, AttachStdin = true, AttachStdout = true, AttachStderr = true, Tty = true } });
        var ttyId = tty!["Id"]!.ToString();
        await using var session = await _client.UpgradeAsync($"/exec/{ttyId}/start", new { Detach = false, Tty = true });
        var script = JsonNode.Parse(File.ReadAllText(Path.Combine(FakeEngine.EngineFixtures, "exec.json")))!["interactive"]!;
        var buf = new byte[4096];
        var read = await session.ReadAsync(buf);
        Assert.Equal(script["greeting"]!.ToString(), Encoding.UTF8.GetString(buf, 0, read));
        await session.WriteAsync(Encoding.UTF8.GetBytes("ls"));
        read = await session.ReadAsync(buf);
        Assert.Equal($"{script["echoPrefix"]}ls", Encoding.UTF8.GetString(buf, 0, read));
        await _client.RequestAsync("POST", $"/exec/{ttyId}/resize", new EngineRequestOptions { Query = new Dictionary<string, object?> { ["h"] = 30, ["w"] = 100 } });
        Assert.Equal(("30", "100"), (_engine.Resizes[0].H, _engine.Resizes[0].W));
        await session.WriteAsync(Encoding.UTF8.GetBytes(script["exitOn"]!.ToString()));
        read = await session.ReadAsync(buf);
        Assert.Equal(script["exitMessage"]!.ToString(), Encoding.UTF8.GetString(buf, 0, read));
        Assert.Equal(0, await session.ReadAsync(buf));
    }

    [Fact]
    public async Task AnUnknownExec_IsRefusedWithTheStatusText()
    {
        var ex = await Assert.ThrowsAsync<DockerEngineException>(() => _client.UpgradeAsync("/exec/nope/start", new { Detach = false }));
        Assert.Equal(404, ex.Status);
        Assert.Equal("Not Found", ex.Message);
    }

    [Fact]
    public async Task Events_StreamAndTheUnixSocketWorks()
    {
        var dir = Directory.CreateTempSubdirectory("qd-").FullName;
        try
        {
            await using var unix = await new FakeEngine(new FakeEngine.Options { SocketPath = Path.Combine(dir, "e.sock") }).ListenAsync();
            using var client = new DockerEngine("local", new DockerHostConfig { Endpoint = unix.Endpoint });
            Assert.True(client.IsUnixSocket);
            Assert.Equal(unix.Endpoint, client.Display);
            var version = await client.JsonAsync("GET", "/version");
            Assert.NotNull(version!["Version"]);
            using var cts = new CancellationTokenSource();
            await using var events = await client.StreamAsync("GET", "/events", new EngineRequestOptions { Query = new Dictionary<string, object?> { ["since"] = 0 } }, cts.Token);
            var reader = DockerStreams.ReadJsonLinesAsync(events, cts.Token).GetAsyncEnumerator(cts.Token);
            Assert.True(await reader.MoveNextAsync());
            unix.PushEvent(new { Type = "container", Action = "die", time = 9999999999 });
            while (await reader.MoveNextAsync()) if (reader.Current["Action"]?.ToString() == "die") break;
            cts.Cancel();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Endpoints_AreParsedAsNode()
    {
        static DockerEndpoint P(string e, string? ca = null) => DockerEndpoint.Parse(new DockerHostConfig { Endpoint = e, TlsCa = ca });
        Assert.Equal("unix:///var/run/docker.sock", P("/var/run/docker.sock").Display);
        Assert.Equal("tcp://10.0.0.5:2375", P("tcp://10.0.0.5").Display);
        Assert.True(P("tcp://10.0.0.5:2376").Tls);
        Assert.True(P("https://h").Tls && P("https://h").Port == 2376);
        Assert.Equal("tcp://[::1]:2375", P("tcp://[::1]:2375").Display);
        Assert.Equal("tcp://h:2375", P("tcp://user:secret@h:2375").Display);
        Assert.Equal("the endpoint is empty", Assert.Throws<InvalidOperationException>(() => P(" ")).Message);
        Assert.Equal("unsupported endpoint scheme: ftp", Assert.Throws<InvalidOperationException>(() => P("ftp://h")).Message);
        Assert.Equal("invalid unix endpoint: unix://x", Assert.Throws<InvalidOperationException>(() => P("unix://x")).Message);
    }

    [Fact]
    public void TLSFilesThatCannotBeRead_AreNamedWithoutTheirPaths()
    {
        using var client = new DockerEngine("secure", new DockerHostConfig { Endpoint = "https://127.0.0.1:1", TlsCa = "/nope/ca.pem" });
        var ex = Assert.Throws<AggregateException>(() => client.JsonAsync("GET", "/version").Wait());
        var inner = Assert.IsType<DockerEngineException>(ex.InnerException);
        Assert.Equal("cannot read the TLS files of secure", inner.Message);
        Assert.DoesNotContain("/nope", inner.Message);
    }
}
