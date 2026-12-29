using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>The plugin registers on a server pointed at the fake engine, with the contract's permissions and settings.</summary>
public sealed class DockerHarnessTests
{
    [Fact]
    public async Task TheHarness_StartsAServerWithThePluginOnTheFakeEngine()
    {
        await using var h = await DockerHarness.StartAsync();
        Assert.Equal(FakeEngine.FixtureNow, h.Service.Clock);
        var host = h.Service.Hosts.Host(null);
        Assert.Equal("local", host.Name);
        var version = await host.Client.JsonAsync("GET", "/version");
        Assert.NotNull(version);
        Assert.Throws<DockerEngineException>(() => h.Service.Hosts.Host("nope"));
        Assert.Equal(404, Assert.Throws<DockerEngineException>(() => h.Service.Hosts.Host("nope")).Status);
    }

    [Fact]
    public async Task TheComposeFile_IsReadFromTheFolderThatStandsForSrv()
    {
        await using var h = await DockerHarness.StartAsync();
        var path = Path.Combine(h.ComposeRoot, "shop", "docker-compose.yml");
        Assert.Contains("services:", DockerCompose.Read(path, h.Settings.ComposeRoots, 256 * 1024));
        Assert.Null(DockerCompose.Read("/etc/passwd", h.Settings.ComposeRoots, 256 * 1024));
    }

    [Fact]
    public void Settings_AreReadFromTheProvider_WithTheContractsDefaults_AndInvalidHostsAreDropped()
    {
        var read = DockerSettingsReader.Read(key => key switch
        {
            "endpoint" => System.Text.Json.Nodes.JsonValue.Create("  unix:///var/run/docker.sock "),
            "hosts" => System.Text.Json.Nodes.JsonNode.Parse("""{"a":{"endpoint":"tcp://h:2375"},"Bad Name":{"endpoint":"x"},"local":{"endpoint":"y"},"empty":{"endpoint":""},"nope":3}"""),
            "hide" => System.Text.Json.Nodes.JsonNode.Parse("""["internal-*"," ",5]"""),
            "timeoutSeconds" => System.Text.Json.Nodes.JsonValue.Create(500),
            "tlsVerify" => System.Text.Json.Nodes.JsonValue.Create(false),
            _ => null,
        });
        Assert.Equal("unix:///var/run/docker.sock", read.Endpoint);
        Assert.False(read.TlsVerify);
        Assert.Equal(["internal-*", "5"], read.Hide);
        Assert.Equal(120, read.TimeoutSeconds);
        Assert.False(read.ReadOnly);
        Assert.False(read.AllowUnprotected);
        Assert.Empty(read.ComposeRoots);
        var logs = new List<string>();
        var hosts = new DockerHosts(() => read, new ListLogger(logs));
        Assert.Equal(["local", "a"], hosts.Configs().Keys);
        hosts.Configs();
        Assert.Equal(4, logs.Count);
        Assert.Contains("docker: ignoring the host \"Bad Name\": invalid or reserved name", logs);
        Assert.Contains("docker: ignoring the host \"nope\": it needs an endpoint", logs);
    }

    private sealed class ListLogger(List<string> messages) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            messages.Add(formatter(state, exception));
    }
}
