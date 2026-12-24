using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Models;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The ambient caller of code that runs outside a request (<see cref="CliCallerScope"/>) and the fallback of <c>GetCliPrincipal()</c>.</summary>
public sealed class CliCallerScopeTests
{
    private static CliPrincipal Ann(params string[] permissions) => new("u1", "ann", permissions);

    private static CliPrincipal Bob(params string[] permissions) => new("u2", "bob", permissions);

    [Fact]
    public void Current_IsNullOutsideAScope_AndTheScopesPrincipalInside()
    {
        Assert.Null(CliCallerScope.Current);
        var ann = Ann();
        using (CliCallerScope.Begin(ann)) Assert.Same(ann, CliCallerScope.Current);
        Assert.Null(CliCallerScope.Current);
    }

    [Fact]
    public void ScopesNest_AndDisposingRestoresThePreviousCaller()
    {
        var (ann, bob) = (Ann(), Bob());
        using var outer = CliCallerScope.Begin(ann);
        var inner = CliCallerScope.Begin(bob);
        Assert.Same(bob, CliCallerScope.Current);
        inner.Dispose();
        Assert.Same(ann, CliCallerScope.Current);
        inner.Dispose(); // twice: nothing changes
        Assert.Same(ann, CliCallerScope.Current);
    }

    [Fact]
    public async Task TheCallerFlowsAcrossAwaitsAndIntoStartedTasks()
    {
        var ann = Ann();
        using var scope = CliCallerScope.Begin(ann);
        await Task.Delay(5);
        Assert.Same(ann, CliCallerScope.Current);
        Assert.Same(ann, await Task.Run(async () =>
        {
            await Task.Yield();
            return CliCallerScope.Current;
        }));
    }

    [Fact]
    public async Task TheCallerDoesNotLeakBetweenParallelTasks()
    {
        using var barrier = new Barrier(2);
        async Task<string?> RunAs(CliPrincipal principal)
        {
            using var scope = CliCallerScope.Begin(principal);
            barrier.SignalAndWait(TimeSpan.FromSeconds(5)); // both scopes are open at once
            await Task.Delay(10);
            return CliCallerScope.Current?.UserName;
        }
        var results = await Task.WhenAll(Task.Run(() => RunAs(Ann())), Task.Run(() => RunAs(Bob())));
        Assert.Equal(["ann", "bob"], results);
        Assert.Null(CliCallerScope.Current);
    }

    [Fact]
    public void GetCliPrincipal_WithoutARequest_IsTheScopesCaller()
    {
        Assert.Null(((HttpContext?)null).GetCliPrincipal());
        Assert.Null(new HttpContextAccessor().GetCliPrincipal());
        var ann = Ann();
        using var scope = CliCallerScope.Begin(ann);
        Assert.Same(ann, ((HttpContext?)null).GetCliPrincipal());
        Assert.Same(ann, new HttpContextAccessor().GetCliPrincipal());
        Assert.Same(ann, ((IHttpContextAccessor?)null).GetCliPrincipal());
    }

    [Fact]
    public void ARequestsPrincipalWinsOverAnOuterScope()
    {
        var (ann, bob) = (Ann(), Bob());
        var request = new DefaultHttpContext();
        request.SetCliPrincipal(bob);
        using var scope = CliCallerScope.Begin(ann);
        Assert.Same(bob, request.GetCliPrincipal());
        Assert.Same(bob, new HttpContextAccessor { HttpContext = request }.GetCliPrincipal());
        // an anonymous request stays anonymous: the scope is for code that has no request at all
        Assert.Null(new DefaultHttpContext().GetCliPrincipal());
    }

    [Fact]
    public async Task ACommandRunOutsideARequestSeesTheScopesPrincipal()
    {
        await using var host = await ConfigTestHost.StartAsync();
        var executor = host.Service<ICliCommandExecutorService>();
        using var recorder = new EventRecorder(host.Service<ICliEventBus>(), "command:executed");
        var catalog = new CliProcessCommand { Command = "events", ChainCommands = ["catalog"], RawCommand = "events catalog" };

        // the executor publishes command:executed with the caller of the scope
        using (CliCallerScope.Begin(Ann("commands:execute", "events:read")))
            Assert.Equal(0, (await executor.ExecuteAsync(catalog)).ExitCode);
        var executed = Assert.Single(recorder.Events);
        Assert.Equal(("u1", "ann"), (executed.Data["userId"], executed.Data["actor"]));

        // the events command's root checks events:read against the scope's caller, as it does for a request's
        var root = new CliProcessCommand { Command = "events", RawCommand = "events" };
        using (CliCallerScope.Begin(Bob("commands:execute")))
        {
            var denied = await executor.ExecuteAsync(root);
            Assert.Equal(1, denied.ExitCode);
            Assert.Contains("missing permission events:read", Assert.IsType<TextOutput>(denied.Outputs.Single()).Value);
        }
        using (CliCallerScope.Begin(Bob("commands:execute", "events:read")))
            Assert.Equal(0, (await executor.ExecuteAsync(root)).ExitCode);
    }

    [Fact]
    public async Task ARequestsPrincipalWinsOverAnOuterScopeInACommand()
    {
        await using var host = await UsersTestHost.StartAsync();
        var root = await host.RootTokenAsync();
        var reader = await host.UserWithPermissionsAsync(root, "reader", "commands:execute", "events:read");
        using var recorder = new EventRecorder(host.Service<ICliEventBus>(), "command:executed");

        // the in-process request runs on the caller's context only when it flows; the outer scope is another user, who is never used
        using var scope = CliCallerScope.Begin(Bob("*"));
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qcli/execute")
        {
            Content = JsonContent.Create(new { command = "events", chainCommands = new[] { "catalog" }, rawCommand = "events catalog" }),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", reader);
        Assert.Equal(200, (int)(await host.Client.SendAsync(request)).StatusCode);

        var executed = Assert.Single(recorder.Events);
        Assert.Equal("reader", executed.Data["actor"]);
    }
}
