using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>Every Docker host is in the health list as <c>docker:&lt;host&gt;</c> (contract 37): unknown until the engine was asked, ok once it answered, failing when it cannot be reached.</summary>
public sealed class DockerHealthTests
{
    private static QdServiceStatus? Entry(DockerHarness h, string host) =>
        h.Services.GetRequiredService<IQdServiceHealth>().GetAll().FirstOrDefault(s => s.Id == $"docker:{host}");

    private static DockerHarnessOptions NoStartProbe() => new();

    private static async Task UntilAsync(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, "the engine did not get the request");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task TheLocalHostIsListedAtStartAsUnknown_AndOkOnceTheEngineAnswered()
    {
        await using var h = await DockerHarness.StartAsync(NoStartProbe());
        var entry = Entry(h, "local")!;
        Assert.Equal("Docker: local", entry.Name);
        Assert.Equal(h.Service.Hosts.Host("local").Client.Display, entry.Description);
        Assert.Equal("unknown", entry.State);
        var api = new DockerApi(h);
        Assert.Equal(200, (await api.Get("/containers")).Status);
        Assert.Equal("ok", Entry(h, "local")!.State);
    }

    [Fact]
    public async Task AnUnreachableHostFailsItsEntry_WithTheTextOfTheError()
    {
        await using var h = await DockerHarness.StartAsync();
        var api = new DockerApi(h);
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["remote"] = new() { Endpoint = "tcp://127.0.0.1:1" } } };
        Assert.Equal(502, (await api.Get("/containers?host=remote")).Status);
        var entry = Entry(h, "remote")!;
        Assert.Equal("failing", entry.State);
        Assert.Equal("cannot reach Docker at remote: connection refused", entry.LastError);
        Assert.Equal("Docker: remote", entry.Name);
        // the local engine is not touched by it
        Assert.NotEqual("failing", Entry(h, "local")!.State);
    }

    [Fact]
    public async Task AnAnswerOfAnyStatusIsAnAnswer_TheEngineRefusingARequestDoesNotFailTheEntry()
    {
        await using var h = await DockerHarness.StartAsync();
        var api = new DockerApi(h);
        Assert.Equal(404, (await api.Post("/containers/nope/start")).Status);
        Assert.Equal("ok", Entry(h, "local")!.State);
    }

    [Fact]
    public async Task AHostRemovedFromTheSettingsLeavesTheList()
    {
        await using var h = await DockerHarness.StartAsync();
        var api = new DockerApi(h);
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["remote"] = new() { Endpoint = "tcp://127.0.0.1:1" } } };
        await api.Get("/containers?host=remote");
        Assert.NotNull(Entry(h, "remote"));
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?>() };
        await api.Get("/containers");
        Assert.Null(Entry(h, "remote"));
        Assert.NotNull(Entry(h, "local"));
    }

    [Fact]
    public async Task TheEntriesLeaveTheListWhenTheHostStops()
    {
        var h = await DockerHarness.StartAsync();
        var health = h.Services.GetRequiredService<IQdServiceHealth>();
        Assert.Contains(health.GetAll(), s => s.Id == "docker:local");
        await h.Users.Host.StopAsync();
        Assert.DoesNotContain(health.GetAll(), s => s.Id.StartsWith("docker:", StringComparison.Ordinal));
        await h.DisposeAsync();
    }

    [Fact]
    public async Task ATimeoutOrACancellationOnAWorkingConnection_DoesNotFailTheEntry_AFailedConnectionDoes()
    {
        var health = new Qodalis.Server.Health.QdServiceHealth();
        var handle = QdPluginHealth.Register(health, "docker:slow", "Docker: slow");
        await using var slow = await new FakeEngine(new FakeEngine.Options { Hang = new System.Text.RegularExpressions.Regex("/version") }).ListenAsync();
        using var client = new DockerEngine("slow", new DockerHostConfig { Endpoint = slow.Endpoint }, TimeSpan.FromSeconds(5)) { Reach = handle };
        await client.JsonAsync("GET", "/containers/json");
        Assert.Equal("ok", health.GetAll().Single().State);
        // The engine took the connection and never answered: the request timed out, the host is there. The request goes out on the connection the first one left in the pool (nothing is
        // connected inside its 200 ms: on a loaded machine a connection made in that time is what a timeout there would be racing)
        var timedOut = await Assert.ThrowsAsync<DockerEngineException>(() => client.JsonAsync("GET", "/version", new EngineRequestOptions { Timeout = TimeSpan.FromMilliseconds(200) }));
        Assert.Equal("cannot reach Docker at slow: timed out", timedOut.Message);
        Assert.Equal("ok", health.GetAll().Single().State);
        // The caller gave up: not after a time, but once the engine has the request (a new connection was made for it; the hung one was dropped)
        await client.JsonAsync("GET", "/containers/json");
        using var cts = new CancellationTokenSource();
        var hungBefore = slow.Calls("GET", "/version").Count;
        var gaveUp = client.JsonAsync("GET", "/version", null, cts.Token);
        await UntilAsync(() => slow.Calls("GET", "/version").Count > hungBefore);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gaveUp);
        Assert.Equal("ok", health.GetAll().Single().State);

        // A first request that times out on a connection that was made does not fail it either: the entry stays unknown. The connection is made (and the engine answered) before the
        // entry is handed to the engine, so the timeout cannot fall inside the making of it
        var fresh = new Qodalis.Server.Health.QdServiceHealth();
        using var other = new DockerEngine("slow2", new DockerHostConfig { Endpoint = slow.Endpoint }, TimeSpan.FromSeconds(5));
        await other.JsonAsync("GET", "/containers/json");
        other.Reach = QdPluginHealth.Register(fresh, "docker:slow2", "Docker: slow2");
        await Assert.ThrowsAsync<DockerEngineException>(() => other.JsonAsync("GET", "/version", new EngineRequestOptions { Timeout = TimeSpan.FromMilliseconds(200) }));
        Assert.Equal("unknown", fresh.GetAll().Single().State);

        // A connection that cannot be made fails it
        using var gone = new DockerEngine("gone", new DockerHostConfig { Endpoint = "tcp://127.0.0.1:1" }, TimeSpan.FromSeconds(5)) { Reach = QdPluginHealth.Register(fresh, "docker:gone", "Docker: gone") };
        await Assert.ThrowsAsync<DockerEngineException>(() => gone.JsonAsync("GET", "/version"));
        Assert.Equal("failing", fresh.GetAll().Single(x => x.Id == "docker:gone").State);
    }

    [Fact]
    public async Task ATimeoutBeforeTheConnectionWasMade_FailsTheEntry_ASilentPeerDuringTheTlsHandshake_WhileATimeoutOnAWorkingConnectionDoesNot()
    {
        // A peer that accepts the TCP connection and never says a word: the TLS handshake (part of making the connection) hangs until the request's time runs out
        var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        var accepted = new List<System.Net.Sockets.TcpClient>();
        var accepting = Task.Run(async () =>
        {
            try
            {
                while (true) accepted.Add(await silent.AcceptTcpClientAsync());
            }
            catch (Exception)
            {
                // stopped
            }
        });
        try
        {
            var health = new Qodalis.Server.Health.QdServiceHealth();
            var handle = QdPluginHealth.Register(health, "docker:blackhole", "Docker: blackhole");
            using var client = new DockerEngine("blackhole", new DockerHostConfig { Endpoint = $"https://127.0.0.1:{((System.Net.IPEndPoint)silent.LocalEndpoint).Port}", TlsVerify = false }, TimeSpan.FromSeconds(5)) { Reach = handle };
            var error = await Assert.ThrowsAsync<DockerEngineException>(() => client.JsonAsync("GET", "/version", new EngineRequestOptions { Timeout = TimeSpan.FromMilliseconds(300) }));
            Assert.Equal("cannot reach Docker at blackhole: timed out", error.Message);
            // the connection was never made, so the host is not there: failing (the same words as a timeout on a connection that worked, which leaves the entry as it was)
            var entry = health.GetAll().Single();
            Assert.Equal("failing", entry.State);
            Assert.Equal("cannot reach Docker at blackhole: timed out", entry.LastError);
        }
        finally
        {
            silent.Stop();
            await accepting;
            foreach (var c in accepted) c.Dispose();
        }
    }

    [Fact]
    public async Task AHostRemovedFromTheSettingsLeavesTheList_AtTheNextReadOfTheSettings_WhateverReadsThem()
    {
        await using var h = await DockerHarness.StartAsync();
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["remote"] = new() { Endpoint = "tcp://127.0.0.1:1" } } };
        await new DockerApi(h).Get("/containers?host=remote");
        Assert.NotNull(Entry(h, "remote"));
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?>() };
        // A read of the host list that is not a request to a host (what the stats sampler does)
        _ = h.Service.Hosts.Configs();
        Assert.Null(Entry(h, "remote"));
        Assert.NotNull(Entry(h, "local"));
    }
}
