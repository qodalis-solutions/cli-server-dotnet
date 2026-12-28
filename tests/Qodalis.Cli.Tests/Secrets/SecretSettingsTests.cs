using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Config;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>Secret settings kept in the vault as references: writes, reads, shared references, clearing, a lost secret, the plain-text scan and the migration.</summary>
public sealed class SecretSettingsTests : IDisposable
{
    private const string Literal = "literal-api-key-123";
    private static readonly CliConfigContext Ctx = CliConfigContext.For(null, "api");
    private readonly SecretsTempDir _dir = new();
    private readonly List<CliSecrets> _vaults = [];

    public void Dispose()
    {
        foreach (var v in _vaults) v.Stop();
        _dir.Dispose();
    }

    private sealed class Rig
    {
        public required InMemoryConfigStore ConfigStore { get; init; }
        public required CliConfigRegistry Registry { get; init; }
        public required CliStoredConfigProvider Provider { get; init; }
        public required List<JsonNode?> Applied { get; init; }
        public required CliSecrets Secrets { get; init; }
        public required CliConfigService Service { get; init; }

        public async Task<CliConfigEntryView> Entry(string key = "apiKey") =>
            (await Service.GetAsync("billing", Ctx)).Sections[0].Entries.Single(e => e.Key == key);

        public Task<CliConfigUpdateResponse> Set(Dictionary<string, JsonNode?> changes, string? version = null) =>
            Service.UpdateAsync("billing", "invoices", new CliConfigUpdateRequest { Changes = changes, Version = version }, Ctx);

        public Task<CliConfigUpdateResponse> Set(string key, JsonNode? value) => Set(new Dictionary<string, JsonNode?> { [key] = value });
    }

    private static JsonObject Ref(string name) => new() { ["secretRef"] = name };

    private async Task<Rig> MakeRig(ICliSecretStore? secretStore = null, CliSecretKeys? keys = null, Func<InMemoryConfigStore, Task>? before = null)
    {
        var configStore = new InMemoryConfigStore();
        if (before != null) await before(configStore);
        var registry = new CliConfigRegistry();
        registry.SetStore(configStore);
        var applied = new List<JsonNode?>();
        var provider = new CliStoredConfigProvider(new CliStoredConfigProviderOptions
        {
            Id = "billing",
            Title = "Billing",
            Sections =
            [
                new()
                {
                    Id = "invoices",
                    Settings =
                    [
                        new() { Key = "apiKey", Type = CliConfigEntryTypes.Secret, Required = true, Apply = v => applied.Add(v?.DeepClone()) },
                        new() { Key = "other", Type = CliConfigEntryTypes.Secret },
                        new() { Key = "dueDays", Type = CliConfigEntryTypes.Number, Default = JsonValue.Create(30) },
                    ],
                },
            ],
        });
        registry.Add(provider);
        registry.Start();
        await registry.ReadyAsync();
        var secrets = new CliSecrets(new CliSecretsOptions
        {
            Store = secretStore ?? new JsonFileSecretStore(_dir.File("secrets.json")), Keys = keys ?? SecretsFixtures.KeysOf(1), Logger = new SecretsTestLogger(),
        });
        _vaults.Add(secrets);
        await secrets.StartAsync();
        registry.SetSecretResolver(new CliConfigSecretResolver(secrets));
        secrets.AddUsageProvider(name => CliSecretSettings.SettingsUsing(registry, name));
        return new Rig { ConfigStore = configStore, Registry = registry, Provider = provider, Applied = applied, Secrets = secrets, Service = new CliConfigService(registry) };
    }

    private static async Task<IReadOnlyDictionary<string, JsonNode?>> Stored(Rig r) => (await r.ConfigStore.ReadAsync("billing", "invoices")).Values;

    [Fact]
    public async Task ALiteralIsStoredAsAReference_TheValueSitsInTheVaultAsAManagedSecret_AndGetValueReturnsTheLiteral()
    {
        var r = await MakeRig();
        await r.Set("apiKey", Literal);
        Assert.Equal("secret://config:billing:invoices:apiKey", (await Stored(r))["apiKey"]!.GetValue<string>());
        var info = (await r.Secrets.DescribeAsync("config:billing:invoices:apiKey"))!;
        Assert.Null(info.Owner);
        Assert.True(info.Managed);
        Assert.True(info.Readable);
        Assert.Equal("Setting billing.invoices.apiKey", info.Description);
        Assert.Equal(Literal, r.Secrets.Get("config:billing:invoices:apiKey"));
        Assert.Equal(Literal, r.Provider.GetValue("invoices", "apiKey")!.GetValue<string>());
        Assert.Equal(Literal, r.Applied.Last()!.GetValue<string>());
        var raw = (await r.ConfigStore.ReadAsync("billing", "invoices")).Values.Select(kv => kv.Value?.ToJsonString() ?? "");
        Assert.DoesNotContain(Literal, string.Join("", raw));
    }

    [Fact]
    public async Task TheApiEntryHasValueNullAndIsSetTrue_AndNoSecretRefForAManagedSecret()
    {
        var r = await MakeRig();
        await r.Set("apiKey", Literal);
        var entry = await r.Entry();
        Assert.Null(entry.Value);
        Assert.True(entry.IsSet);
        Assert.True(entry.Sensitive);
        Assert.Null(entry.SecretRef);
        Assert.DoesNotContain(Literal, System.Text.Json.JsonSerializer.Serialize(entry));
        Assert.DoesNotContain("secretRef", System.Text.Json.JsonSerializer.Serialize(entry));
        var untouched = await r.Entry("other");
        Assert.Null(untouched.Value);
        Assert.False(untouched.IsSet);
        Assert.Null(untouched.SecretRef);
    }

    [Fact]
    public async Task ASecretRefStoresSecretUrl_GetValueResolvesIt_AndTheEntryShowsSecretRef()
    {
        var r = await MakeRig();
        await r.Secrets.SetAsync("shared-x", "the-shared-value");
        await r.Set("apiKey", Ref("shared-x"));
        Assert.Equal("secret://shared-x", (await Stored(r))["apiKey"]!.GetValue<string>());
        Assert.Equal("the-shared-value", r.Provider.GetValue("invoices", "apiKey")!.GetValue<string>());
        var entry = await r.Entry();
        Assert.Null(entry.Value);
        Assert.True(entry.IsSet);
        Assert.Equal("shared-x", entry.SecretRef);
        Assert.Equal([new CliSecretUse("setting", "billing", "invoices", "apiKey")], CliSecretSettings.SettingsUsing(r.Registry, "shared-x"));
        Assert.Single(r.Secrets.Usages("shared-x"));
    }

    [Fact]
    public async Task ASecretRefToAMissingManagedOrPluginOwnedSecretIsA400OnThatKey()
    {
        var r = await MakeRig();
        await r.Set("other", Literal);
        await r.Secrets.SetAsync("mine", "plugin-owned-value", CliSecretSetOptions.OwnedBy("some-plugin"));
        foreach (var name in new[] { "nope", "config:billing:invoices:other", "mine" })
        {
            var e = await Assert.ThrowsAsync<CliConfigException>(() => r.Set("apiKey", Ref(name)));
            Assert.Equal(400, e.Status);
            Assert.Equal(["apiKey"], e.Errors!.Keys);
        }
        var bad = await Assert.ThrowsAsync<CliConfigException>(() => r.Set("apiKey", Ref("no spaces allowed")));
        Assert.Equal(400, bad.Status);
        var notAReference = await Assert.ThrowsAsync<CliConfigException>(() => r.Set("apiKey", new JsonObject { ["other"] = "x" }));
        Assert.Equal(400, notAReference.Status);
        Assert.Contains("secretRef", notAReference.Errors!["apiKey"]);
        var notASecret = await Assert.ThrowsAsync<CliConfigException>(() => r.Set("dueDays", Ref("nope")));
        Assert.Equal(400, notASecret.Status);
    }

    [Fact]
    public async Task ClearingDeletesTheManagedSecretAndLeavesASharedOne()
    {
        var r = await MakeRig();
        await r.Set("apiKey", Literal);
        await r.Set("apiKey", null);
        Assert.Null(await r.Secrets.DescribeAsync("config:billing:invoices:apiKey"));
        Assert.False((await Stored(r)).ContainsKey("apiKey") && (await Stored(r))["apiKey"] != null);
        await r.Secrets.SetAsync("shared-x", "the-shared-value");
        await r.Set("apiKey", Ref("shared-x"));
        await r.Set("apiKey", null);
        Assert.Equal("the-shared-value", r.Secrets.Get("shared-x"));
        // from a literal to a shared secret drops the managed one
        await r.Set("apiKey", Literal);
        await r.Set("apiKey", Ref("shared-x"));
        Assert.Null(await r.Secrets.DescribeAsync("config:billing:invoices:apiKey"));
    }

    [Fact]
    public async Task AReferenceToADeletedOrUnreadableSecretReadsAsEmpty_NotSet_AndMissingListsTheKey()
    {
        var r = await MakeRig();
        await r.Secrets.SetAsync("shared-x", "the-shared-value");
        await r.Set("apiKey", Ref("shared-x"));
        Assert.Empty(r.Provider.Missing());
        await r.Secrets.DeleteAsync("shared-x");
        Assert.Null(r.Provider.GetValue("invoices", "apiKey"));
        Assert.Equal(["invoices.apiKey"], r.Provider.Missing());
        var entry = await r.Entry();
        Assert.False(entry.IsSet);
        Assert.Equal("shared-x", entry.SecretRef);

        // a record sealed under a key this server does not have
        var file = _dir.File("lost.json");
        var lost = new CliSecrets(new CliSecretsOptions { Store = new JsonFileSecretStore(file), Keys = SecretsFixtures.KeysOf(7), Logger = new SecretsTestLogger() });
        await lost.StartAsync();
        await lost.SetAsync("shared-y", "sealed-under-seven");
        lost.Stop();
        var r2 = await MakeRig(new JsonFileSecretStore(file), SecretsFixtures.KeysOf(8),
            s => s.WriteAsync("billing", "invoices", new Dictionary<string, JsonNode?> { ["apiKey"] = "secret://shared-y" }, null));
        Assert.False((await r2.Secrets.ListAsync()).Items[0].Readable);
        Assert.Null(r2.Provider.GetValue("invoices", "apiKey"));
        Assert.Equal(["invoices.apiKey"], r2.Provider.Missing());
    }

    [Fact]
    public async Task APlainLiteralAlreadyInTheStoreKeepsWorkingAndIsCounted_MigrateMovesIt_ASecondMigrateMoves0()
    {
        var r = await MakeRig(before: s => s.WriteAsync("billing", "invoices",
            new Dictionary<string, JsonNode?> { ["apiKey"] = Literal, ["other"] = "another-literal-1" }, null));
        Assert.Equal(Literal, r.Provider.GetValue("invoices", "apiKey")!.GetValue<string>());
        Assert.Equal([new CliPlainTextSetting("billing", "invoices", "apiKey"), new CliPlainTextSetting("billing", "invoices", "other")],
            await CliSecretSettings.FindPlainTextSettingsAsync(r.Registry));
        Assert.Equal((2, 0), await CliSecretSettings.MigratePlainTextSettingsAsync(r.Registry, r.Secrets));
        Assert.Equal("secret://config:billing:invoices:apiKey", (await Stored(r))["apiKey"]!.GetValue<string>());
        Assert.Equal(Literal, r.Provider.GetValue("invoices", "apiKey")!.GetValue<string>());
        Assert.Empty(await CliSecretSettings.FindPlainTextSettingsAsync(r.Registry));
        Assert.Equal((0, 0), await CliSecretSettings.MigratePlainTextSettingsAsync(r.Registry, r.Secrets));
    }

    [Fact]
    public async Task WithoutAUsableVault_LiteralsAreStoredAsToday_AndMigrateFailsThem()
    {
        var vaultStore = new ConfigStoreSecretStore(new InMemoryConfigStore());
        var keys = CliSecretKeyLoader.Load(new Dictionary<string, string?>(), _dir.Path, null, allowGenerated: false);
        var r = await MakeRig(vaultStore, keys);
        Assert.False(r.Secrets.Status().Writable);
        await r.Set("apiKey", Literal);
        Assert.Equal(Literal, (await Stored(r))["apiKey"]!.GetValue<string>());
        Assert.Equal(Literal, r.Provider.GetValue("invoices", "apiKey")!.GetValue<string>());
        Assert.True((await r.Entry()).IsSet);
        Assert.Equal((0, 1), await CliSecretSettings.MigratePlainTextSettingsAsync(r.Registry, r.Secrets));
    }

    [Fact]
    public async Task AStaleVersionIsRefusedBeforeTheVaultIsTouched()
    {
        var r = await MakeRig();
        await r.Set("dueDays", JsonValue.Create(10));
        var e = await Assert.ThrowsAsync<CliConfigException>(() => r.Set(new Dictionary<string, JsonNode?> { ["apiKey"] = Literal }, "0"));
        Assert.Equal(409, e.Status);
        Assert.Null(await r.Secrets.DescribeAsync("config:billing:invoices:apiKey"));
        // the same through the provider, with no service in between
        var writer = (ICliConfigWriter)r.Provider;
        await Assert.ThrowsAsync<CliConfigConflictException>(() => writer.UpdateAsync("invoices", new Dictionary<string, JsonNode?> { ["apiKey"] = Literal }, "0", Ctx));
        Assert.Null(await r.Secrets.DescribeAsync("config:billing:invoices:apiKey"));
    }

    [Fact]
    public async Task AProviderRegisteredAfterTheResolverGetsItToo()
    {
        var r = await MakeRig();
        var later = new CliStoredConfigProvider(new CliStoredConfigProviderOptions
        {
            Id = "later", Title = "Later", Sections = [new() { Id = "s", Settings = [new() { Key = "token", Type = CliConfigEntryTypes.Secret }] }],
        });
        r.Registry.Add(later);
        await r.Registry.ReadyAsync();
        await r.Service.UpdateAsync("later", "s", new CliConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { ["token"] = Literal } }, Ctx);
        Assert.Equal("secret://config:later:s:token", (await r.Registry.StoreOf("later")!.ReadAsync("later", "s")).Values["token"]!.GetValue<string>());
        Assert.Equal(Literal, later.GetValue("s", "token")!.GetValue<string>());
    }

    [Fact]
    public async Task AReferenceStoredBeforeTheResolverExistedIsAppliedWhenItArrives()
    {
        var configStore = new InMemoryConfigStore();
        await configStore.WriteAsync("billing", "invoices", new Dictionary<string, JsonNode?> { ["apiKey"] = "secret://shared-x" }, null);
        var registry = new CliConfigRegistry();
        registry.SetStore(configStore);
        var applied = new List<JsonNode?>();
        var provider = new CliStoredConfigProvider(new CliStoredConfigProviderOptions
        {
            Id = "billing", Title = "Billing",
            Sections = [new() { Id = "invoices", Settings = [new() { Key = "apiKey", Type = CliConfigEntryTypes.Secret, Apply = v => applied.Add(v?.DeepClone()) }] }],
        });
        registry.Add(provider);
        registry.Start();
        await registry.ReadyAsync();
        Assert.Null(provider.GetValue("invoices", "apiKey"));
        var secrets = new CliSecrets(new CliSecretsOptions { Store = new JsonFileSecretStore(_dir.File("s.json")), Keys = SecretsFixtures.KeysOf(1), Logger = new SecretsTestLogger() });
        _vaults.Add(secrets);
        await secrets.StartAsync();
        await secrets.SetAsync("shared-x", "the-shared-value");
        registry.SetSecretResolver(new CliConfigSecretResolver(secrets));
        for (var i = 0; i < 100 && !applied.Any(a => a?.GetValue<string>() == "the-shared-value"); i++) await Task.Delay(20);
        Assert.Equal("the-shared-value", applied.Last()!.GetValue<string>());
        Assert.Equal("the-shared-value", provider.GetValue("invoices", "apiKey")!.GetValue<string>());
    }
}
