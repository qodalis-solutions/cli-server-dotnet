using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Plugin.Docker;

namespace Qodalis.Cli.Tests.Docker;

/// <summary>Every Docker host is in the health list as <c>docker:&lt;host&gt;</c> (contract 37): unknown until the engine was asked, ok once it answered, failing when it cannot be reached.</summary>
public sealed class DockerHealthTests
{
    private static CliServiceStatus? Entry(DockerHarness h, string host) =>
        h.Services.GetRequiredService<ICliServiceHealth>().GetAll().FirstOrDefault(s => s.Id == $"docker:{host}");

    private static DockerHarnessOptions NoStartProbe() => new();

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
        var health = h.Services.GetRequiredService<ICliServiceHealth>();
        Assert.Contains(health.GetAll(), s => s.Id == "docker:local");
        await h.Users.Host.StopAsync();
        Assert.DoesNotContain(health.GetAll(), s => s.Id.StartsWith("docker:", StringComparison.Ordinal));
        await h.DisposeAsync();
    }
}
