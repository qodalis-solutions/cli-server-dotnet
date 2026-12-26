using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Health;
using Qodalis.Cli.Plugins;

namespace Qodalis.Cli.Tests;

/// <summary>What a plugin gets to list what it depends on (contract 37): the plugin service <c>health</c> and <see cref="CliPluginHealth.Register"/>.</summary>
public sealed class PluginHealthTests
{
    [Fact]
    public void Register_ListsTheEntryAsUnknown_AndOkAndFailingReachTheRegistry()
    {
        var health = new CliServiceHealth();
        var handle = CliPluginHealth.Register(health, "databases:main", "Database: main", "PostgreSQL");
        var entry = Assert.Single(health.GetAll());
        Assert.Equal(("databases:main", "Database: main", "PostgreSQL", "unknown"), (entry.Id, entry.Name, entry.Description, entry.State));
        handle.Failing("connection refused");
        Assert.Equal("failing", health.GetAll().Single().State);
        Assert.Equal("connection refused", health.GetAll().Single().LastError);
        handle.Ok();
        Assert.Equal("ok", health.GetAll().Single().State);
    }

    [Fact]
    public void WithoutARegistry_EveryCallDoesNothing()
    {
        var handle = CliPluginHealth.Register(null, "x", "X");
        handle.Ok();
        handle.Failing("e");
        handle.Failing(new InvalidOperationException("e"));
        handle.Unregister();
    }

    [Fact]
    public void Unregister_TakesTheEntryOut_AndLateReportsAreIgnoredUntilItIsRegisteredAgain()
    {
        var health = new CliServiceHealth();
        var handle = CliPluginHealth.Register(health, "docker:remote", "Docker: remote");
        handle.Ok();
        handle.Unregister();
        Assert.Empty(health.GetAll());
        // a request that was in flight answers late: the handle and the registry both ignore it
        handle.Failing("connection refused");
        health.ReportFailure("docker:remote", "connection refused");
        health.ReportOk("docker:remote");
        Assert.Empty(health.GetAll());
        // registered again: reports count again
        var again = CliPluginHealth.Register(health, "docker:remote", "Docker: remote");
        health.ReportOk("docker:remote");
        Assert.Equal("ok", Assert.Single(health.GetAll()).State);
        again.Failing("down");
        Assert.Equal("failing", health.GetAll().Single().State);
    }

    [Fact]
    public void TheRegistryIsThePluginServiceHealth()
    {
        var services = new ServiceCollection();
        services.AddControllers().AddCli(_ => { });
        using var provider = services.BuildServiceProvider();
        var health = provider.GetRequiredService<ICliServiceHealth>();
        var shared = provider.GetRequiredService<CliPluginServices>().Get<ICliServiceHealth>(CliPluginHealth.Service);
        Assert.Same(health, shared);
    }
}
