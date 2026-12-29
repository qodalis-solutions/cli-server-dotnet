using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Secrets;
using static Qodalis.Cli.Tests.Connections.ConnectionsTestRig;

namespace Qodalis.Cli.Tests.Connections;

/// <summary>The counterpart of cli-server-node <c>connection-settings.test.ts</c>: the <c>connection</c> setting type with the service.</summary>
public sealed class ConnectionSettingsTests : IAsyncLifetime
{
    private readonly SecretsTempDir _dir = new();
    private ConfigTestHost _host = null!;
    private CliStoredConfigProvider _probe = null!;
    private CliPluginConnections _plugin = null!;
    private Qodalis.Cli.Extensions.CliBuilder? _builder;

    public async Task InitializeAsync()
    {
        _probe = new CliStoredConfigProvider(new CliStoredConfigProviderOptions
        {
            Id = "probe",
            Title = "Probe",
            Sections =
            [
                new CliConfigSectionDefinition
                {
                    Id = "main",
                    Title = "Main",
                    Settings =
                    [
                        new CliConfigSettingDefinition { Key = "db", Type = CliConfigEntryTypes.Connection, Connection = new CliConfigConnectionDeclaration { Kind = "sql" }, RequiresRestart = true },
                        new CliConfigSettingDefinition { Key = "cache", Type = CliConfigEntryTypes.Connection, Connection = new CliConfigConnectionDeclaration { Types = ["redis"], Optional = true } },
                        new CliConfigSettingDefinition { Key = "plain", Type = CliConfigEntryTypes.String },
                    ],
                },
            ],
        });
        _host = await ConfigTestHost.StartAsync(cli =>
        {
            _builder = cli;
            cli.ConfigureServerPlugins(o => o.DataDir = _dir.Path);
            cli.AddConfigProvider(_probe);
        });
        _plugin = new CliPluginConnections(() => Connections, () => [_probe]);
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        _dir.Dispose();
    }

    private CliConnections Connections => _builder!.Connections!;
    private Task<CliConfigUpdateResponse> Set(object changes) => _host.Config.UpdateAsync("probe", "main", new CliConfigUpdateRequest { Changes = ((JsonObject)JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(changes))!).ToDictionary(p => p.Key, p => p.Value?.DeepClone()) }, ConfigTestHost.All);

    private async Task<CliConfigEntryView> Entry(string key) =>
        (await _host.Config.GetAsync("probe", ConfigTestHost.All)).Sections[0].Entries.First(e => e.Key == key);

    private Task Create(string name, string type, string settings) => Connections.CreateAsync(new CliConnectionInput { Name = name, Type = type, Settings = Json(settings) });

    [Fact]
    public async Task EmptyResolvesToTheDefaultOfTheDeclaredKind_AndToNothingWhenTheKindHasNone_NoneToNothing()
    {
        Assert.Null(_plugin.ForSetting("db"));
        await Create("main", "postgres", """{"host":"h","database":"d"}""");
        Assert.Equal(("main", "sql"), (_plugin.ForSetting("db")!.Name, _plugin.ForSetting("db")!.Kind));
        Assert.Null(_plugin.ForSetting("cache"));
        await Set(new { cache = "none" });
        Assert.Null(_plugin.ForSetting("cache"));
        Assert.Equal("main", _plugin.ForSetting("db", "main")!.Name);
    }

    [Fact]
    public async Task NoneIsAValueOfEveryConnectionSetting_OptionalOrNot_AndNeverResolvesToTheDefault()
    {
        await Create("main", "postgres", """{"host":"h","database":"d"}""");
        // db is not declared optional: none is still accepted (spec 2x rule 1)
        Assert.Equal(["db"], (await Set(new { db = "none" })).Applied);
        Assert.Null(_plugin.ForSetting("db"));
        Assert.Equal("none", (await Entry("db")).Value!.GetValue<string>());
        Assert.Null(CliConfigValues.Validate(CliConfigEntryTypes.Connection, null, null, JsonValue.Create("none"), new CliConfigConnectionDeclaration { Kind = "sql" }));
        Assert.Equal("must be a connection name, or empty for the default one", CliConfigValues.Validate(CliConfigEntryTypes.Connection, null, null, JsonValue.Create("default"), new CliConfigConnectionDeclaration { Kind = "sql" }));
    }

    [Fact]
    public async Task TheChoiceProviderOffersNoneFirst_WithTheLabelOfTheSetting_WhenAsked()
    {
        await Create("a", "postgres", """{"host":"h","database":"d"}""");
        async Task<CliConfigChoicePage> Page(params (string, string)[] p) =>
            await _host.Config.ChoicesAsync("connections", new CliConfigChoiceRequest { Params = p.ToDictionary(x => x.Item1, x => x.Item2) }, ConfigTestHost.All);
        Assert.Equal(["a"], (await Page(("kind", "sql"))).Items.Select(c => c.Value));
        var labelled = (await Page(("kind", "sql"), ("none", "None (in memory)"))).Items;
        Assert.Equal(["none", "a"], labelled.Select(c => c.Value));
        Assert.Equal("None (in memory)", labelled[0].Label);
        Assert.Equal("None", (await Page(("none", "true"))).Items[0].Label);
    }

    [Fact]
    public async Task ForSettingReturnsTheNamedConnection_AndNothingForAnUnknownSetting()
    {
        await Create("one", "postgres", """{"host":"h","database":"d"}""");
        await Create("two", "mysql", """{"host":"h","database":"d"}""");
        await Set(new { db = "two" });
        var resolved = _plugin.ForSetting("db")!;
        Assert.Equal(("two", "mysql"), (resolved.Name, resolved.Type));
        Assert.Equal("Server=h;Port=3306;Database=d;SSL Mode=None", resolved.ConnectionString);
        Assert.Null(_plugin.ForSetting("plain"));
        Assert.Null(_plugin.ForSetting("ghost"));
        Assert.Null(_plugin.ForSetting("db", "nosuchsection"));
    }

    [Fact]
    public async Task TheConfigApiRefusesAnUnknownNameAndAConnectionOfAnotherKind_400()
    {
        await Create("cache", "redis", """{"host":"r"}""");
        await Create("main", "postgres", """{"host":"h","database":"d"}""");
        var unknown = await Assert.ThrowsAsync<CliConfigException>(() => Set(new { db = "ghost" }));
        Assert.Contains("ghost", unknown.Errors!["db"]);
        var wrongKind = await Assert.ThrowsAsync<CliConfigException>(() => Set(new { db = "cache" }));
        Assert.Matches("redis|sql", wrongKind.Errors!["db"]);
        var wrongType = await Assert.ThrowsAsync<CliConfigException>(() => Set(new { cache = "main" }));
        Assert.Matches("redis", wrongType.Errors!["cache"]);
        Assert.Equal(["db"], (await Set(new { db = "main" })).Applied);
        Assert.Equal(["db"], (await Set(new { db = "" })).Applied);
    }

    [Fact]
    public async Task TheEntryCarriesResolvedNameTypeIsDefault_NullWhenNothingResolves()
    {
        Assert.Same(CliConfigResolvedView.Nothing, (await Entry("db")).Resolved);
        await Create("a", "postgres", """{"host":"h","database":"d"}""");
        await Create("b", "mysql", """{"host":"h","database":"d"}""");
        Assert.Equal("""{"name":"a","type":"postgres","isDefault":true}""", System.Text.Json.JsonSerializer.Serialize((await Entry("db")).Resolved!.Connection));
        await Set(new { db = "b" });
        Assert.Equal("""{"name":"b","type":"mysql","isDefault":false}""", System.Text.Json.JsonSerializer.Serialize((await Entry("db")).Resolved!.Connection));
        Assert.Null((await Entry("plain")).Resolved);
    }

    [Fact]
    public async Task TheChoiceProviderConnectionsHonoursKindAndTypes_AndMarksTheDefault()
    {
        await Create("a", "postgres", """{"host":"h","database":"d"}""");
        await Create("b", "mysql", """{"host":"h","database":"d"}""");
        await Create("r", "redis", """{"host":"r"}""");
        async Task<CliConfigChoicePage> Page(params (string, string)[] p) =>
            await _host.Config.ChoicesAsync("connections", new CliConfigChoiceRequest { Params = p.ToDictionary(x => x.Item1, x => x.Item2) }, ConfigTestHost.All);
        Assert.Equal(["a", "b", "r"], (await Page()).Items.Select(c => c.Value).Order());
        var sql = await Page(("kind", "sql"));
        Assert.Equal(["a", "b"], sql.Items.Select(c => c.Value).Order());
        Assert.Equal("default", sql.Items.First(c => c.Value == "a").Badge);
        Assert.Null(sql.Items.First(c => c.Value == "b").Badge);
        Assert.Equal(["b", "r"], (await Page(("types", "mysql,redis"))).Items.Select(c => c.Value).Order());
        var described = sql.Items.First(c => c.Value == "a");
        Assert.Equal(("a", "sql", "PostgreSQL"), (described.Label, described.Group, described.Description));
    }

    [Fact]
    public async Task UsedByListsTheSettingWithItsRequiresRestart_ForANamedUseAndForTheDefault()
    {
        await Create("a", "postgres", """{"host":"h","database":"d"}""");
        await Create("b", "postgres", """{"host":"h","database":"d"}""");
        string Of(string name) => new JsonArray(Connections.UsedBy(name).Select(u => (JsonNode?)u.ToJson()).ToArray()).ToJsonString();
        // db is "" (the default, a)
        Assert.Equal("""[{"kind":"setting","provider":"probe","section":"main","key":"db","requiresRestart":true,"implicit":true}]""", Of("a"));
        Assert.Equal("[]", Of("b"));
        await Set(new { db = "b" });
        Assert.Equal("[]", Of("a"));
        Assert.Equal("""[{"kind":"setting","provider":"probe","section":"main","key":"db","requiresRestart":true}]""", Of("b"));
    }

    [Fact]
    public async Task TheUsageOfASecretIncludesTheConnectionsThatPointAtItOrHoldIt()
    {
        var secrets = _builder!.SecretsRuntime!.Vault;
        await secrets.SetAsync("shared:pw", "shared-password-1");
        await Create("a", "postgres", """{"host":"h","database":"d","password":{"secretRef":"shared:pw"}}""");
        await Create("b", "postgres", """{"host":"h","database":"d","password":"own-password-12"}""");
        Assert.Equal("connection:a", string.Join(",", secrets.Usages("shared:pw").Select(u => $"{u.Kind}:{u.Connection}")));
        Assert.Equal("connection:b", string.Join(",", secrets.Usages("connection:b:password").Select(u => $"{u.Kind}:{u.Connection}")));
    }

    [Fact]
    public async Task TheServiceIsSharedAsAPluginServiceAndTheEventIsDeclared()
    {
        var builder = _builder!;
        Assert.Same(Connections, builder.PluginServices.Get<object>(CliConnectionConstants.ServiceId));
        Assert.NotNull(builder.ConnectionHook);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task AnythingRegisteredBeforeTheServiceStartedIsAppliedWhenItDoes()
    {
        var descriptor = new CliConnectionTypeDescriptor
        {
            Id = "kafka", Title = "Kafka", Kind = "kafka", Fields = [new CliConfigSettingDefinition { Key = "brokers", Type = CliConfigEntryTypes.String, Validation = new CliConfigValidation { Required = true } }],
        };
        var dir2 = new SecretsTempDir();
        try
        {
            Qodalis.Cli.Extensions.CliBuilder? other = null;
            await using var host = await ConfigTestHost.StartAsync(cli =>
            {
                other = cli;
                cli.ConfigureServerPlugins(o => o.DataDir = dir2.Path);
                cli.AddConnectionType(descriptor).AddConnection("code-one", "redis", settings: Json("""{"host":"cache"}"""), isDefault: true);
            });
            var service = other!.Connections!;
            Assert.Contains(service.Types(), t => t.Id == "kafka");
            Assert.Equal("code", service.Get("code-one")!.Origin);
            Assert.Equal("code-one", service.DefaultOf("redis")!.Name);
        }
        finally { dir2.Dispose(); }
    }
}
