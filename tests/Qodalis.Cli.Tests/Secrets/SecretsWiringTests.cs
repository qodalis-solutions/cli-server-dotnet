using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>How the vault reaches the plugins and the rest of the server: scoped views, the builder, the plugin services, the files it creates, its event.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsWiringTests
{
    private sealed class Entry(string id, Action<CliPluginContext> seen) : ICliPluginEntry
    {
        public string Id { get; } = id;

        public void Register(CliPluginContext context) => seen(context);
    }

    private static async Task<ConfigTestHost> Start(SecretsTempDir dir, Action<CliBuilder>? configure = null) =>
        await ConfigTestHost.StartAsync(cli =>
        {
            cli.ConfigureServerPlugins(o => o.DataDir = dir.Path);
            configure?.Invoke(cli);
        });

    [Fact]
    public async Task APluginGetsAViewScopedToItAndTheBuilderHoldsTheUnscopedService()
    {
        using var dir = new SecretsTempDir();
        ICliSecrets? a = null, b = null;
        CliBuilder? builder = null;
        await using var h = await Start(dir, cli =>
        {
            builder = cli;
            Assert.Null(cli.Secrets);
            cli.AddPlugin(new Entry("late-a", c => a = c.Secrets), id: "late-a");
            cli.AddPlugin(new Entry("late-b", c => b = c.Secrets), id: "late-b");
        });
        var vault = h.Service<CliSecrets>();
        Assert.Same(vault, builder!.Secrets);
        Assert.Same(vault, builder.PluginServices.Get<CliSecrets>("secrets"));
        Assert.NotNull(a);
        Assert.NotNull(b);
        await a!.SetAsync("a:key", "only-for-a-1234");
        Assert.Equal("late-a", (await vault.DescribeAsync("a:key"))!.Owner);
        Assert.Equal("only-for-a-1234", a.Get("a:key"));
        Assert.Null(b!.Get("a:key"));
        Assert.True(File.Exists(dir.File("secrets.json")));
    }

    [Fact]
    public async Task TheFlowsEngineReadsTheVaultThroughTheDefaultFlowSecretService()
    {
        using var dir = new SecretsTempDir();
        await using var h = await Start(dir);
        await h.Service<CliSecrets>().SetAsync("flow:key", "flow-value-123");
        var service = h.Service<IFlowSecretService>();
        Assert.Equal("flow-value-123", service.Get("flow:key"));
        Assert.Null(service.Get("missing"));
    }

    [Fact]
    public async Task AHostThatSetTheFlowSecretServiceKeepsIt()
    {
        using var dir = new SecretsTempDir();
        var host = new HostFlowSecrets();
        await using var h = await Start(dir, cli => cli.Services.AddSingleton<IFlowSecretService>(host));
        Assert.Same(host, h.Service<IFlowSecretService>());
    }

    private sealed class HostFlowSecrets : IFlowSecretService
    {
        public string? Get(string name, FlowSecretReader? flow = null) => "host";
    }

    [Fact]
    public async Task AServerThatNeverStoresASecretCreatesNeitherSecretsJsonNorSecretsKey()
    {
        using var dir = new SecretsTempDir();
        await using var h = await Start(dir);
        var vault = h.Service<CliSecrets>();
        Assert.False(File.Exists(dir.File("secrets.json")));
        Assert.False(File.Exists(dir.File("secrets.key")));
        var status = vault.Status();
        Assert.Equal("none", status.KeySource);
        Assert.True(status.Writable);
        vault.Stop();
    }

    [Fact]
    public async Task QcliSecretsFileMovesTheRecords()
    {
        using var dir = new SecretsTempDir();
        var file = dir.File("elsewhere.json");
        var saved = Environment.GetEnvironmentVariable("QCLI_SECRETS_FILE");
        Environment.SetEnvironmentVariable("QCLI_SECRETS_FILE", file);
        try
        {
            await using var h = await Start(dir);
            await h.Service<CliSecrets>().SetAsync("x", "value-123456");
            Assert.True(File.Exists(file));
            Assert.False(File.Exists(dir.File("secrets.json")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("QCLI_SECRETS_FILE", saved);
        }
    }

    [Fact]
    public async Task TheHostCanSetTheFileTheKeyAndTheStoreInCode()
    {
        using var dir = new SecretsTempDir();
        var key = Convert.ToHexString(Enumerable.Repeat((byte)3, 32).ToArray());
        await using var h = await Start(dir, cli => cli.ConfigureSecrets(o =>
        {
            o.File = dir.File("mine.json");
            o.Key = key;
        }));
        var vault = h.Service<CliSecrets>();
        await vault.SetAsync("x", "value-123456");
        Assert.True(File.Exists(dir.File("mine.json")));
        Assert.False(File.Exists(dir.File("secrets.key")));
        Assert.Equal("code", vault.Status().KeySource);

        using var dir2 = new SecretsTempDir();
        var store = new JsonFileSecretStore(dir2.File("custom.json"));
        await using var h2 = await Start(dir2, cli => cli.ConfigureSecrets(o => o.Store = store));
        await h2.Service<CliSecrets>().SetAsync("y", "value-123456");
        Assert.True(File.Exists(dir2.File("custom.json")));
    }

    [Fact]
    public async Task AMalformedKeyStopsTheServerWithTheVariableNamed()
    {
        using var dir = new SecretsTempDir();
        var saved = Environment.GetEnvironmentVariable("QCLI_SECRETS_KEY");
        Environment.SetEnvironmentVariable("QCLI_SECRETS_KEY", "not a key");
        try
        {
            var e = await Assert.ThrowsAnyAsync<Exception>(() => Start(dir));
            Assert.Contains("QCLI_SECRETS_KEY", e.ToString());
            Assert.False(File.Exists(dir.File("secrets.key")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("QCLI_SECRETS_KEY", saved);
        }
    }

    [Fact]
    public async Task AKeyFromTheEnvironmentIsUsedAndNoKeyFileIsCreated()
    {
        using var dir = new SecretsTempDir();
        var saved = Environment.GetEnvironmentVariable("QCLI_SECRETS_KEY");
        Environment.SetEnvironmentVariable("QCLI_SECRETS_KEY", Convert.ToBase64String(Enumerable.Repeat((byte)5, 32).ToArray()));
        try
        {
            await using var h = await Start(dir);
            var vault = h.Service<CliSecrets>();
            await vault.SetAsync("x", "value-123456");
            Assert.Equal("env", vault.Status().KeySource);
            Assert.False(File.Exists(dir.File("secrets.key")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("QCLI_SECRETS_KEY", saved);
        }
    }

    [Fact]
    public async Task AWritePublishesSecretsChangedWithTheNameNeverTheValue()
    {
        using var dir = new SecretsTempDir();
        await using var h = await Start(dir);
        var vault = h.Service<CliSecrets>();
        var events = new List<CliEvent>();
        h.Service<ICliEventBus>().Subscribe("secrets:changed", (e, _) =>
        {
            lock (events) events.Add(e);
            return Task.CompletedTask;
        });
        await vault.SetAsync("p:q", "a-long-value-1");
        await vault.DeleteAsync("p:q");
        for (var i = 0; i < 100 && events.Count < 2; i++) await Task.Delay(20);
        Assert.Equal(2, events.Count);
        var datas = events.Select(e => System.Text.Json.JsonSerializer.Serialize(e.Data)).ToList();
        Assert.Contains("\"name\":\"p:q\"", datas[0]);
        Assert.Contains("\"change\":\"set\"", datas[0]);
        Assert.Contains("\"change\":\"deleted\"", datas[1]);
        Assert.All(datas, d => Assert.DoesNotContain("a-long-value-1", d));
        Assert.All(datas, d => Assert.Contains("\"origin\"", d));
        Assert.Single(h.Service<ICliEventCatalog>().All(), e => e.Type == "secrets:changed");
        vault.Stop();
    }

    [Fact]
    public async Task TheEventIsDeclaredInternalNeverATriggerNeverKept()
    {
        using var dir = new SecretsTempDir();
        await using var h = await Start(dir);
        var entry = h.Service<ICliEventCatalog>().All().Where(e => e.Type == "secrets:changed").Single(e => e.Type == "secrets:changed");
        Assert.Equal("Secrets", entry.Group);
        Assert.Equal(CliEventAudienceKind.Internal, entry.Audience.Kind);
        Assert.False(entry.Triggers);
        Assert.False(entry.History);
    }
}
