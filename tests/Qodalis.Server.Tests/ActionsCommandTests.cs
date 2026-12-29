using Qodalis.Server.Abstractions.Actions;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>The shared command action: ordered commands, stop at the first failure, refusals as exit code 1.</summary>
public sealed class ActionsCommandTests
{
    private static readonly QdPrincipal Caller = new("u1", "ann", ["commands:execute"]);

    /// <summary>An executor answering from a table: <c>ok:text</c> exits 0, <c>fail:n:text</c> exits n.</summary>
    private sealed class FakeExecutor : ICliPluginCommandExecutor
    {
        public List<string> Ran { get; } = [];

        public IReadOnlyList<string> RequiredPermissions(string rawCommand) => [];

        public string Text(CliServerResponse response) => string.Concat(response.Outputs.OfType<TextOutput>().Select(o => o.Value));

        public Task<CliServerResponse> ExecuteAsync(string rawCommand, QdPrincipal caller, CancellationToken cancellationToken = default)
        {
            Ran.Add(rawCommand);
            var parts = rawCommand.Split(':');
            var fail = parts[0] == "fail";
            return Task.FromResult(new CliServerResponse { ExitCode = fail ? int.Parse(parts[1]) : 0, Outputs = [new TextOutput { Value = fail ? parts[2] : parts[1] }] });
        }
    }

    [Fact]
    public async Task RunsTheCommandsInOrder_AndJoinsTheTextsWithANewline()
    {
        var executor = new FakeExecutor();
        var res = await CommandAction.RunAsync(executor, new CommandActionInput { Commands = ["ok:one", "ok:two"] }, Caller);
        Assert.Equal(["ok:one", "ok:two"], executor.Ran);
        Assert.Equal(0, res.ExitCode);
        Assert.Equal("one\ntwo", res.Text);
        Assert.Equal(["one", "two"], res.Outputs.Cast<TextOutput>().Select(o => o.Value));
    }

    [Fact]
    public async Task CommandAction_StopsAtTheFirstFailingCommandUnlessContinueOnError()
    {
        var executor = new FakeExecutor();
        var res = await CommandAction.RunAsync(executor, new CommandActionInput { Commands = ["ok:a", "fail:3:bad", "ok:c"] }, Caller);
        Assert.Equal(["ok:a", "fail:3:bad"], executor.Ran);
        Assert.Equal(3, res.ExitCode);
        Assert.Equal("a\nbad", res.Text);
    }

    [Fact]
    public async Task ContinueOnError_RunsAllAndReportsTheFirstNonZeroExitCode()
    {
        var executor = new FakeExecutor();
        var res = await CommandAction.RunAsync(executor, new CommandActionInput { Commands = ["fail:2:x", "ok:b", "fail:5:y"], ContinueOnError = true }, Caller);
        Assert.Equal(3, executor.Ran.Count);
        Assert.Equal(2, res.ExitCode);
        Assert.Equal("x\nb\ny", res.Text);
    }

    [Fact]
    public async Task StopsWhenTheTokenIsCancelled()
    {
        var executor = new FakeExecutor();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var res = await CommandAction.RunAsync(executor, new CommandActionInput { Commands = ["ok:a"] }, Caller, cts.Token);
        Assert.Empty(executor.Ran);
        Assert.Equal((0, ""), (res.ExitCode, res.Text));
        Assert.Empty(res.Outputs);
    }

    [Fact]
    public async Task APermissionRefusalSurfacesAsExitCode1_WithThePermissionDeniedText()
    {
        await using var host = await ConfigTestHost.StartAsync(qd =>
            qd.AddProcessor(new PluginTestProcessor("secret") { RequiredPermissions = ["secret:read"] }));
        var executor = host.Service<ICliPluginCommandExecutor>();
        var res = await CommandAction.RunAsync(executor, new CommandActionInput { Commands = ["secret", "secret"] }, Caller);
        Assert.Equal(1, res.ExitCode);
        Assert.Equal("permission_denied: secret:read", res.Text);
    }
}
