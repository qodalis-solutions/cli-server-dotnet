using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Helpers;
using Qodalis.Cli.Tests.Secrets;

namespace Qodalis.Cli.Tests.Connections;

/// <summary>The upgrade step on a server: a plugin that declares an old form to convert is converted once its provider attached, and a second start changes nothing.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class ConnectionUpgradeHostTests
{
    private sealed class ProbeEntry(Action<CliStoredConfigProvider> seen) : ICliPluginEntry
    {
        public static List<CliConfigSectionDefinition> Sections() =>
        [
            new()
            {
                Id = "settings",
                Settings =
                [
                    new()
                    {
                        Key = "connection", Type = CliConfigEntryTypes.Connection,
                        Connection = new CliConfigConnectionDeclaration
                        {
                            Kind = "sql", Legacy = new CliConnectionLegacy { From = "connectionString", TypeFrom = "dialect", NameFrom = "name", NameDefault = "main", TypeDefault = "postgres" },
                        },
                    },
                ],
            },
        ];

        public void Register(CliPluginContext context) => seen(context.BootSettings(new CliPluginSettingsOptions { Id = "upgrade-probe", Title = "Probe", Sections = Sections() }));
    }

    private static void Seed(string dir, JsonObject values) =>
        File.WriteAllText(Path.Combine(dir, "plugin-settings.json"), new JsonObject { ["upgrade-probe"] = new JsonObject { ["settings"] = new JsonObject { ["version"] = 1, ["values"] = values } } }.ToJsonString());

    private static JsonNode? StoredValues(string dir) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "plugin-settings.json")))!["upgrade-probe"]!["settings"]!["values"];

    private static async Task<(UsersTestHost Host, CliBuilder Builder)> StartAsync(string dir, JsonObject? options = null, Action<CliStoredConfigProvider>? seen = null)
    {
        CliBuilder builder = null!;
        var host = await UsersTestHost.StartAsync(configureCli: cli =>
        {
            builder = cli;
            cli.ConfigureServerPlugins(o => o.DataDir = dir);
            cli.AddPlugin(new ProbeEntry(seen ?? (_ => { })), options, "upgrade-probe");
        });
        return (host, builder);
    }

    [Fact]
    public async Task APluginWithOldSettings_IsConvertedOnce_AndASecondStartChangesNothing()
    {
        using var dir = new SecretsTempDir();
        Seed(dir.Path, new JsonObject { ["name"] = "main", ["dialect"] = "sqlite", ["connectionString"] = "app.db" });
        CliStoredConfigProvider? provider = null;
        var (host, builder) = await StartAsync(dir.Path, seen: p => provider = p);
        try
        {
            Assert.Null(provider!.LegacyValue("dialect"));
            var connections = builder.Connections!;
            Assert.Equal("sqlite", connections.Get("main")!.Type);
            Assert.Equal(["upgrade-probe"], connections.Upgraded());
            Assert.Equal("main", provider.GetValue("settings", "connection")!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(new JsonObject { ["connection"] = "main" }, StoredValues(dir.Path)));
        }
        finally
        {
            builder.Connections?.Stop();
            host.Service<CliSecrets>().Stop();
            await host.DisposeAsync();
        }

        var (again, builder2) = await StartAsync(dir.Path);
        try
        {
            Assert.Equal(1, builder2.Connections!.List().Total);
            Assert.Equal(["upgrade-probe"], builder2.Connections.Upgraded());
            Assert.True(JsonNode.DeepEquals(new JsonObject { ["connection"] = "main" }, StoredValues(dir.Path)));
        }
        finally
        {
            builder2.Connections?.Stop();
            again.Service<CliSecrets>().Stop();
            await again.DisposeAsync();
        }
    }

    [Fact]
    public async Task OldCodeOptions_BecomeACodeConnection_ThePluginIsPointedAtItForTheRun_AndIsNotRecorded()
    {
        using var dir = new SecretsTempDir();
        CliStoredConfigProvider? provider = null;
        var (host, builder) = await StartAsync(dir.Path, new JsonObject { ["connectionString"] = "Host=code;Database=db", ["dialect"] = "postgres" }, p => provider = p);
        try
        {
            Assert.Equal(CliConnectionOrigins.Code, builder.Connections!.Get("main")!.Origin);
            Assert.Equal("main", provider!.GetValue("settings", "connection")!.GetValue<string>());
            Assert.Empty(builder.Connections.Upgraded());
        }
        finally
        {
            builder.Connections?.Stop();
            host.Service<CliSecrets>().Stop();
            await host.DisposeAsync();
        }
    }
}

/// <summary>A plugin reads its connection while it registers, before the connections service started (the boot read of the records file and the vault).</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class ConnectionsBootReadTests
{
    private sealed class Reader(Action<CliPluginContext, CliStoredConfigProvider> read) : ICliPluginEntry
    {
        public void Register(CliPluginContext context) =>
            read(context, context.BootSettings(new CliPluginSettingsOptions { Id = "boot-reader", Title = "Reader", Sections = ProbeSections() }));

        private static List<CliConfigSectionDefinition> ProbeSections() =>
        [
            new() { Id = "settings", Settings = [new() { Key = "connection", Type = CliConfigEntryTypes.Connection, Connection = new CliConfigConnectionDeclaration { Kind = "sql" } }] },
        ];
    }

    private static async Task StartAndStop(string dir, Action<CliBuilder> configure, Func<CliBuilder, Task>? after = null)
    {
        CliBuilder builder = null!;
        var host = await UsersTestHost.StartAsync(configureCli: cli =>
        {
            builder = cli;
            cli.ConfigureServerPlugins(o => o.DataDir = dir);
            configure(cli);
        });
        try { if (after != null) await after(builder); }
        finally
        {
            builder.Connections?.Stop();
            host.Service<CliSecrets>().Stop();
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task AStoredConnection_WithASecretField_ResolvesWhileThePluginRegisters_AndTheDefaultOfItsKindToo()
    {
        using var dir = new SecretsTempDir();
        await StartAndStop(dir.Path, _ => { }, async b =>
        {
            await b.Connections!.CreateAsync(new CliConnectionInput
            {
                Name = "main", Type = "postgres", Settings = new JsonObject { ["host"] = "db.example.com", ["database"] = "app", ["username"] = "u", ["password"] = "p@ss,w;rd\"1" },
            });
        });
        CliResolvedConnection? named = null, byDefault = null;
        string? setting = null, failure = null;
        await StartAndStop(dir.Path, cli => cli.AddPlugin(new Reader((context, provider) =>
        {
            byDefault = context.Connections.ForSetting("connection");
            try { provider.UpdateAsync("settings", new Dictionary<string, JsonNode?> { ["connection"] = "main" }, null, CliConfigContext.For(null, "test")).GetAwaiter().GetResult(); }
            catch (Exception e) { failure = e.ToString(); }
            named = context.Connections.ForSetting("connection");
            setting = provider.GetValue("settings", "connection")?.GetValue<string>();
        }), null, "boot-reader"));
        Assert.True(failure == null, failure);
        Assert.True(File.Exists(Path.Combine(dir.Path, "connections.json")), "connections.json: " + string.Join(",", Directory.GetFileSystemEntries(dir.Path).Select(Path.GetFileName)));
        Assert.Equal("main", setting);
        Assert.True(byDefault?.Name == "main", $"default: {byDefault?.Name}; named: {named?.Name}; files: {string.Join(",", Directory.GetFileSystemEntries(dir.Path).Select(Path.GetFileName))}; connections.json: {File.ReadAllText(Path.Combine(dir.Path, "connections.json"))}");
        Assert.Equal("main", named?.Name);
        Assert.Equal("Host=db.example.com;Port=5432;Database=app;Username=u;Password=\"p@ss,w;rd\"\"1\";SSL Mode=Disable", named?.ConnectionString);
    }

    [Fact]
    public async Task ACodeConnection_DeclaredBeforeThePluginRegisters_ResolvesWhileItRegisters()
    {
        using var dir = new SecretsTempDir();
        CliResolvedConnection? resolved = null;
        await StartAndStop(dir.Path, cli =>
        {
            cli.AddConnection("code-db", "postgres", settings: new JsonObject { ["host"] = "h", ["database"] = "d" });
            cli.AddPlugin(new Reader((context, _) => resolved = context.Connections.Resolve("code-db")), null, "boot-reader");
        });
        Assert.Equal("Host=h;Port=5432;Database=d;SSL Mode=Disable", resolved?.ConnectionString);
    }
}
