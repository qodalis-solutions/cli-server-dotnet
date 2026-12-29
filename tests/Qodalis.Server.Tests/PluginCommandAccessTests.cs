using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Actions;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Http;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>A processor for tests: its members are set with an initializer.</summary>
internal sealed class PluginTestProcessor : CliCommandProcessor
{
    private readonly Func<CliProcessCommand, CancellationToken, Task<string>> _handler;

    public PluginTestProcessor(string command, Func<CliProcessCommand, CancellationToken, Task<string>>? handler = null)
    {
        Command = command;
        Description = command;
        _handler = handler ?? ((_, _) => Task.FromResult($"{command} ok"));
    }

    public override string Command { get; set; }
    public override string Description { get; set; }

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) => _handler(command, cancellationToken);
}

/// <summary><see cref="ICliPluginCommandExecutor"/>: commands run as a caller, refused without their permissions, never run unchecked.</summary>
public sealed class PluginCommandAccessTests
{
    private static QdPrincipal Caller(string[] permissions, string? sessionId = null) => new("u1", "ann", permissions, sessionId);

    private sealed class Setup : IAsyncDisposable
    {
        public required ConfigTestHost Host { get; init; }
        public required List<string> Ran { get; init; }
        public ICliPluginCommandExecutor Executor => Host.Service<ICliPluginCommandExecutor>();
        public ICliCommandRegistry Registry => Host.Service<ICliCommandRegistry>();

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    private static async Task<Setup> StartAsync(Action<QdBuilder>? extra = null)
    {
        var ran = new List<string>();
        var host = await ConfigTestHost.StartAsync(qd =>
        {
            qd.AddProcessor(new PluginTestProcessor("who", (_, _) => { ran.Add("who"); return Task.FromResult(QdCallerScope.Current?.UserId ?? "nobody"); }));
            qd.AddProcessor(new PluginTestProcessor("secret", (_, _) => { ran.Add("secret"); return Task.FromResult("the secret"); }) { RequiredPermissions = ["secret:read"] });
            qd.AddProcessor(new PluginTestProcessor("flags")
            {
                AcceptsRawInput = true,
                Parameters =
                [
                    new CliCommandParameterDescriptor { Name = "yes", Description = "confirm", Type = CommandParameterType.Boolean, Aliases = ["-y"] },
                    new CliCommandParameterDescriptor { Name = "n", Description = "count", Type = CommandParameterType.Number },
                    new CliCommandParameterDescriptor { Name = "name", Description = "name", Type = CommandParameterType.String },
                ],
                Processors =
                [
                    new PluginTestProcessor("sub") { Parameters = [new CliCommandParameterDescriptor { Name = "force", Description = "force", Type = CommandParameterType.Boolean }] },
                ],
            });
            qd.AddProcessor(new PluginTestProcessor("tree")
            {
                Processors =
                [
                    new PluginTestProcessor("leaf", (c, _) => Task.FromResult($"leaf {c.Value} {JsonSerializer.Serialize(c.Args)}")) { RequiredPermissions = ["tree:leaf"], AcceptsRawInput = true },
                ],
            });
            qd.Services.AddSingleton<ICliProcessorFilter>(new BlockFilter());
            extra?.Invoke(qd);
        });
        return new Setup { Host = host, Ran = ran };
    }

    private sealed class BlockFilter : ICliProcessorFilter
    {
        public bool IsAllowed(ICliCommandProcessor processor) => processor.Command != "blocked-by-filter";
    }

    // ----- commands.executor

    [Fact]
    public async Task TheExecutor_IsAServiceBeforeAnyPluginRegisters()
    {
        await using var s = await StartAsync();
        Assert.IsType<CliPluginCommandExecutor>(s.Executor);
        Assert.Same(s.Executor, s.Host.Service<ICliPluginCommandExecutor>());
    }

    [Fact]
    public async Task RunsACommandAsTheGivenCaller()
    {
        await using var s = await StartAsync();
        var res = await s.Executor.ExecuteAsync("who", Caller(["commands:execute"]));
        Assert.Equal(0, res.ExitCode);
        Assert.Equal("u1", s.Executor.Text(res));
    }

    [Fact]
    public async Task TheCommandSeesTheCallerThroughGetQdPrincipal()
    {
        var seen = new List<QdPrincipal?>();
        await using var s = await StartAsync(qd =>
            qd.AddProcessor(new PluginTestProcessor("peek", (_, _) => { seen.Add(new HttpContextAccessor().GetQdPrincipal()); return Task.FromResult("ok"); })));
        var caller = Caller(["commands:execute"], "s1");
        await s.Executor.ExecuteAsync("peek", caller);
        Assert.Equal([caller], seen);
        Assert.Null(QdCallerScope.Current);
    }

    [Fact]
    public async Task RefusesACommandWhosePermissionTheCallerLacks_AndDoesNotRunIt()
    {
        await using var s = await StartAsync();
        var res = await s.Executor.ExecuteAsync("secret", Caller(["commands:execute"]));
        Assert.Equal(1, res.ExitCode);
        Assert.Equal("permission_denied: secret:read", s.Executor.Text(res));
        Assert.Empty(s.Ran);
        var none = await s.Executor.ExecuteAsync("who", Caller([]));
        Assert.Equal("permission_denied: commands:execute", s.Executor.Text(none));
        Assert.Empty(s.Ran);
    }

    [Fact]
    public async Task NamesEveryMissingPermissionOfTheChain_CommaSeparated()
    {
        await using var s = await StartAsync();
        var res = await s.Executor.ExecuteAsync("tree leaf x", Caller([]));
        Assert.Equal("permission_denied: commands:execute, tree:leaf", s.Executor.Text(res));
        Assert.Equal(["commands:execute", "tree:leaf"], s.Executor.RequiredPermissions("tree leaf x"));
    }

    [Fact]
    public async Task ACallerWithAWildcardPermissionPasses()
    {
        await using var s = await StartAsync();
        Assert.Equal(0, (await s.Executor.ExecuteAsync("secret", Caller(["*"]))).ExitCode);
        Assert.Equal(0, (await s.Executor.ExecuteAsync("secret", Caller(["commands:execute", "secret:*"]))).ExitCode);
        Assert.Equal(["secret", "secret"], s.Ran);
        Assert.Equal(["c:d"], CliPluginCommandAccess.MissingPermissions(["a:b", "c:d"], ["a:*"]));
    }

    [Fact]
    public async Task ParsesSubCommandsValuesAndFlagsAsTheTerminalDoes()
    {
        await using var s = await StartAsync();
        var res = await s.Executor.ExecuteAsync("tree leaf \"hello world\" --n 3 --flag --k=v", Caller(["*"]));
        Assert.Equal("""leaf hello world {"n":"3","flag":true,"k":"v"}""", s.Executor.Text(res));
    }

    [Fact]
    public async Task AnUnknownCommandAnswersExitCode1()
    {
        await using var s = await StartAsync();
        var res = await s.Executor.ExecuteAsync("nope", Caller(["*"]));
        Assert.Equal(1, res.ExitCode);
        Assert.Contains("Unknown command", s.Executor.Text(res));
        Assert.Equal(1, (await s.Executor.ExecuteAsync("", Caller(["*"]))).ExitCode);
    }

    [Fact]
    public async Task ADisabledProcessorIsRefusedAsForARequest()
    {
        var ran = new List<string>();
        await using var s = await StartAsync(qd =>
            qd.AddProcessor(new PluginTestProcessor("blocked-by-filter", (_, _) => { ran.Add("x"); return Task.FromResult("ran"); })));
        var res = await s.Executor.ExecuteAsync("blocked-by-filter", Caller(["*"]));
        Assert.Equal(1, res.ExitCode);
        Assert.Contains("disabled", s.Executor.Text(res));
        Assert.Empty(ran);
    }

    [Fact]
    public async Task CommandExecuted_IsPublishedForRunsOfKnownCommandsOnly()
    {
        await using var s = await StartAsync();
        using var recorder = new EventRecorder(s.Host.Service<IQdEventBus>(), "command:executed");
        await s.Executor.ExecuteAsync("who", Caller(["*"]));
        await s.Executor.ExecuteAsync("secret", Caller(["commands:execute"]));
        await s.Executor.ExecuteAsync("nope", Caller(["*"]));
        var executed = Assert.Single(recorder.Events);
        Assert.Equal(("who", true, "u1", "ann"), (executed.Data["command"], executed.Data["success"], executed.Data["userId"], executed.Data["actor"]));
        Assert.Equal(QdEventAudience.WithPermission("audit:read"), executed.Audience);
    }

    [Fact]
    public async Task PassesTheCancellationTokenToTheCommand()
    {
        bool? cancelled = null;
        await using var s = await StartAsync(qd =>
            qd.AddProcessor(new PluginTestProcessor("wait", (_, ct) => { cancelled = ct.IsCancellationRequested; return Task.FromResult("done"); })));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await s.Executor.ExecuteAsync("wait", Caller(["*"]), cts.Token);
        Assert.True(cancelled);
    }

    // ----- guarded HTTP

    [Fact]
    public async Task TheMovedGuardStillBlocksAPrivateAddress_AndMessagingUsesIt()
    {
        Assert.Same(typeof(QdAddressGuard), typeof(Qodalis.Server.Security.QdAddressGuard));
        foreach (var host in new[] { "127.0.0.1", "169.254.169.254", "10.0.0.5", "::1" })
            await Assert.ThrowsAsync<QdHostBlockedException>(() => QdGuardedHttp.CheckHostAsync(host, null, CancellationToken.None));
        await QdGuardedHttp.CheckHostAsync("example.com", (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }), CancellationToken.None);
        await Assert.ThrowsAsync<QdHostBlockedException>(() =>
            QdGuardedHttp.CheckHostAsync("rebind.example.com", (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.1") }), CancellationToken.None));
        // the client connects only to a public address: a name that resolves to loopback never connects
        using var client = QdGuardedHttp.CreateClient(TimeSpan.FromSeconds(5), (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://anything.example.com:9/"));
        Assert.IsType<QdHostBlockedException>(error.InnerException);
        var action = await Assert.ThrowsAsync<QdActionException>(() => HttpAction.RunAsync(new HttpActionDeps(), new HttpActionInput { Url = "ftp://example.com/x" }));
        Assert.Equal("http_blocked", action.Code);
    }

    // ----- raw command flags

    private async Task<(string[] Chain, Dictionary<string, object> Args, string[] Positionals, string? Value)> Parse(string raw)
    {
        await using var s = await StartAsync();
        var c = CliPluginCommandExecutor.Parse(s.Registry, raw);
        var args = c.Args.ToDictionary(kv => kv.Key, kv => kv.Value is JsonElement e
            ? e.ValueKind switch { JsonValueKind.True => (object)true, JsonValueKind.False => false, _ => e.GetString()! }
            : kv.Value);
        return ([.. c.ChainCommands], args, [.. c.Positionals ?? []], c.Value);
    }

    [Fact]
    public async Task ABooleanFlag_DoesNotSwallowTheNextPositional()
    {
        var a = await Parse("flags --yes nightly");
        Assert.Equal(true, a.Args["yes"]);
        Assert.Equal(["nightly"], a.Positionals);
        Assert.Equal("nightly", a.Value);
        Assert.Equal(["nightly"], (await Parse("flags -y nightly")).Positionals);
        var sub = await Parse("flags sub --force nightly");
        Assert.Equal(["sub"], sub.Chain);
        Assert.Equal(true, sub.Args["force"]);
        Assert.Equal(["nightly"], sub.Positionals);
    }

    [Fact]
    public async Task FlagEqualsFalse_SetsABooleanExplicitly()
    {
        Assert.Equal(new() { ["yes"] = false }, (await Parse("flags --yes=false x")).Args);
        Assert.Equal(new() { ["yes"] = true }, (await Parse("flags --yes=true x")).Args);
    }

    [Fact]
    public async Task ATypedFlag_TakesItsValue()
    {
        var a = await Parse("flags --n 5 --name bob rest");
        Assert.Equal(new() { ["n"] = "5", ["name"] = "bob" }, a.Args);
        Assert.Equal(["rest"], a.Positionals);
        Assert.Equal(new() { ["name"] = "bob" }, (await Parse("flags --name=bob")).Args);
    }

    [Fact]
    public async Task ANegativeNumber_IsAValue()
    {
        Assert.Equal(new() { ["n"] = "-5" }, (await Parse("flags --n -5")).Args);
        var a = await Parse("flags --n -0.5 x");
        Assert.Equal(new() { ["n"] = "-0.5" }, a.Args);
        Assert.Equal(["x"], a.Positionals);
    }

    [Fact]
    public async Task AnUndeclaredFlag_TakesTheNextWordOrIsTrueAtTheEnd()
    {
        var a = await Parse("flags --other thing rest");
        Assert.Equal(new() { ["other"] = "thing" }, a.Args);
        Assert.Equal(["rest"], a.Positionals);
        Assert.Equal(new() { ["other"] = true }, (await Parse("flags --other")).Args);
        Assert.Equal(new() { ["other"] = true, ["name"] = "x" }, (await Parse("flags --other --name x")).Args);
    }

    [Fact]
    public async Task DoubleDash_EndsFlags()
    {
        var a = await Parse("flags --yes -- --name x -y");
        Assert.Equal(new() { ["yes"] = true }, a.Args);
        Assert.Equal(["--name", "x", "-y"], a.Positionals);
    }

    [Fact]
    public async Task QuotedWordsWithSpaces_StayOneWord()
    {
        var a = await Parse("flags --name \"big dog\" 'a b'");
        Assert.Equal(new() { ["name"] = "big dog" }, a.Args);
        Assert.Equal(["a b"], a.Positionals);
        Assert.Equal("a b", a.Value);
    }

    [Fact]
    public async Task SubCommandWordsAfterAFlag_ArePositionals()
    {
        var a = await Parse("flags --name x sub");
        Assert.Empty(a.Chain);
        Assert.Equal(new() { ["name"] = "x" }, a.Args);
        Assert.Equal(["sub"], a.Positionals);
        var b = await Parse("flags --yes sub");
        Assert.Empty(b.Chain);
        Assert.Equal(["sub"], b.Positionals);
        Assert.Equal(["sub"], (await Parse("flags sub --force")).Chain);
    }
}
