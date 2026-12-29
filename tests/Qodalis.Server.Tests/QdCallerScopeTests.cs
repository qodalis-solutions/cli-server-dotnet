using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Models;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The ambient caller of code that runs outside a request (<see cref="QdCallerScope"/>) and the fallback of <c>GetQdPrincipal()</c>.</summary>
public sealed class QdCallerScopeTests
{
    private static QdPrincipal Ann(params string[] permissions) => new("u1", "ann", permissions);

    private static QdPrincipal Bob(params string[] permissions) => new("u2", "bob", permissions);

    [Fact]
    public void Current_IsNullOutsideAScope_AndTheScopesPrincipalInside()
    {
        Assert.Null(QdCallerScope.Current);
        var ann = Ann();
        using (QdCallerScope.Begin(ann)) Assert.Same(ann, QdCallerScope.Current);
        Assert.Null(QdCallerScope.Current);
    }

    [Fact]
    public void ScopesNest_AndDisposingRestoresThePreviousCaller()
    {
        var (ann, bob) = (Ann(), Bob());
        using var outer = QdCallerScope.Begin(ann);
        var inner = QdCallerScope.Begin(bob);
        Assert.Same(bob, QdCallerScope.Current);
        inner.Dispose();
        Assert.Same(ann, QdCallerScope.Current);
        inner.Dispose(); // twice: nothing changes
        Assert.Same(ann, QdCallerScope.Current);
    }

    [Fact]
    public async Task TheCallerFlowsAcrossAwaitsAndIntoStartedTasks()
    {
        var ann = Ann();
        using var scope = QdCallerScope.Begin(ann);
        await Task.Delay(5);
        Assert.Same(ann, QdCallerScope.Current);
        Assert.Same(ann, await Task.Run(async () =>
        {
            await Task.Yield();
            return QdCallerScope.Current;
        }));
    }

    [Fact]
    public async Task TheCallerDoesNotLeakBetweenParallelTasks()
    {
        using var barrier = new Barrier(2);
        async Task<string?> RunAs(QdPrincipal principal)
        {
            using var scope = QdCallerScope.Begin(principal);
            barrier.SignalAndWait(TimeSpan.FromSeconds(5)); // both scopes are open at once
            await Task.Delay(10);
            return QdCallerScope.Current?.UserName;
        }
        var results = await Task.WhenAll(Task.Run(() => RunAs(Ann())), Task.Run(() => RunAs(Bob())));
        Assert.Equal(["ann", "bob"], results);
        Assert.Null(QdCallerScope.Current);
    }

    [Fact]
    public void GetQdPrincipal_WithoutARequest_IsTheScopesCaller()
    {
        Assert.Null(((HttpContext?)null).GetQdPrincipal());
        Assert.Null(new HttpContextAccessor().GetQdPrincipal());
        var ann = Ann();
        using var scope = QdCallerScope.Begin(ann);
        Assert.Same(ann, ((HttpContext?)null).GetQdPrincipal());
        Assert.Same(ann, new HttpContextAccessor().GetQdPrincipal());
        Assert.Same(ann, ((IHttpContextAccessor?)null).GetQdPrincipal());
    }

    [Fact]
    public void ARequestsPrincipalWinsOverAnOuterScope()
    {
        var (ann, bob) = (Ann(), Bob());
        var request = new DefaultHttpContext();
        request.SetQdPrincipal(bob);
        using var scope = QdCallerScope.Begin(ann);
        Assert.Same(bob, request.GetQdPrincipal());
        Assert.Same(bob, new HttpContextAccessor { HttpContext = request }.GetQdPrincipal());
        // an anonymous request stays anonymous: the scope is for code that has no request at all
        Assert.Null(new DefaultHttpContext().GetQdPrincipal());
    }

    [Fact]
    public async Task ACommandRunOutsideARequestSeesTheScopesPrincipal()
    {
        await using var host = await ConfigTestHost.StartAsync();
        var executor = host.Service<ICliCommandExecutorService>();
        using var recorder = new EventRecorder(host.Service<IQdEventBus>(), "command:executed");
        var catalog = new CliProcessCommand { Command = "events", ChainCommands = ["catalog"], RawCommand = "events catalog" };

        // the executor publishes command:executed with the caller of the scope
        using (QdCallerScope.Begin(Ann("commands:execute", "events:read")))
            Assert.Equal(0, (await executor.ExecuteAsync(catalog)).ExitCode);
        var executed = Assert.Single(recorder.Events);
        Assert.Equal(("u1", "ann"), (executed.Data["userId"], executed.Data["actor"]));

        // the events command's root checks events:read against the scope's caller, as it does for a request's
        var root = new CliProcessCommand { Command = "events", RawCommand = "events" };
        using (QdCallerScope.Begin(Bob("commands:execute")))
        {
            var denied = await executor.ExecuteAsync(root);
            Assert.Equal(1, denied.ExitCode);
            Assert.Contains("missing permission events:read", Assert.IsType<TextOutput>(denied.Outputs.Single()).Value);
        }
        using (QdCallerScope.Begin(Bob("commands:execute", "events:read")))
            Assert.Equal(0, (await executor.ExecuteAsync(root)).ExitCode);
    }

    [Fact]
    public async Task ARequestsPrincipalWinsOverAnOuterScopeInACommand()
    {
        await using var host = await UsersTestHost.StartAsync();
        var root = await host.RootTokenAsync();
        var reader = await host.UserWithPermissionsAsync(root, "reader", "commands:execute", "events:read");
        using var recorder = new EventRecorder(host.Service<IQdEventBus>(), "command:executed");

        // the in-process request runs on the caller's context only when it flows; the outer scope is another user, who is never used
        using var scope = QdCallerScope.Begin(Bob("*"));
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute")
        {
            Content = JsonContent.Create(new { command = "events", chainCommands = new[] { "catalog" }, rawCommand = "events catalog" }),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", reader);
        Assert.Equal(200, (int)(await host.Client.SendAsync(request)).StatusCode);

        var executed = Assert.Single(recorder.Events);
        Assert.Equal("reader", executed.Data["actor"]);
    }
}
