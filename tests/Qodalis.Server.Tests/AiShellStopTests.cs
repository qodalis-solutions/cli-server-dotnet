using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Tests;

/// <summary>The commands a conversation started stop when its identity ends (and only those).</summary>
public class AiShellStopTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qd-ai-shell-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _sleeps = [];

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        foreach (var s in _sleeps) Leftovers.Sweep(s);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private string Sleep()
    {
        var text = $"sleep 6{Random.Shared.Next(10000, 99999)}";
        _sleeps.Add(text);
        return text;
    }

    [Fact]
    public async Task Stop_started_by_ends_the_commands_of_one_origin_and_leaves_the_others()
    {
        await using var h = await McpPlainHost.StartAsync(qd =>
        {
            qd.EnableShell(o => { o.AllowAnonymous = true; o.WorkingDirectory = _dir; });
            qd.AddMcp();
        });
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        var runner = h.Host.Services.GetRequiredService<QdShellRunner>();
        string a = Sleep(), b = Sleep(), c = Sleep();
        await tools.CallAsync(null, "shell_start", new JsonObject { ["command"] = a }, new QdToolCallOptions { Origin = new QdToolOrigin("ai", "chat-1") });
        var second = await tools.CallAsync(null, "shell_start", new JsonObject { ["command"] = b }, new QdToolCallOptions { Origin = new QdToolOrigin("ai", "chat-1") });
        Assert.False(second.IsError, second.Text);
        await tools.CallAsync(null, "shell_start", new JsonObject { ["command"] = c }, new QdToolCallOptions { Origin = new QdToolOrigin("ai", "chat-2") });
        await Task.Delay(300);
        Assert.True(Leftovers.Running(a));
        Assert.Equal(2, await runner.StopStartedByAsync(new QdToolOrigin("ai", "chat-1")));
        Assert.False(Leftovers.Running(a));
        Assert.False(Leftovers.Running(b));
        Assert.True(Leftovers.Running(c));
        Assert.Equal(0, await runner.StopStartedByAsync(new QdToolOrigin("ai", "chat-1")));
        Assert.Equal(0, await runner.StopStartedByAsync(new QdToolOrigin("ai", "nobody")));
        Assert.Equal(1, runner.RunningCount);
    }
}
