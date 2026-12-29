using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using static Qodalis.Cli.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>Environments of secrets (spec 1b.6): the fixture (names, keys, envelopes with the AAD of an environment, resolution, the known list) and the service.</summary>
public sealed class SecretsEnvironmentsTests : IDisposable
{
    private static JsonElement Env => Section("secretEnvironments");
    private static readonly byte[] Master = Convert.FromHexString(Section("crypto").GetProperty("masterKey").GetString()!);
    private readonly SecretsTempDir _dir = new();
    private readonly List<CliSecrets> _started = [];

    public void Dispose()
    {
        foreach (var s in _started) s.Stop();
        _dir.Dispose();
    }

    [Fact]
    public void EnvironmentNames()
    {
        foreach (var n in Env.GetProperty("names").GetProperty("valid").EnumerateArray()) Assert.True(CliSecretRuleKinds.IsValidEnvironment(n.GetString()), n.GetString());
        foreach (var n in Env.GetProperty("names").GetProperty("invalid").EnumerateArray()) Assert.False(CliSecretRuleKinds.IsValidEnvironment(n.GetString()), n.GetString());
    }

    [Fact]
    public void Keys()
    {
        foreach (var k in Env.GetProperty("keys").EnumerateArray())
        {
            var environment = k.GetProperty("environment").ValueKind == JsonValueKind.String ? k.GetProperty("environment").GetString() : null;
            Assert.Equal(k.GetProperty("key").GetString(), CliSecretRuleKinds.KeyOf(k.GetProperty("name").GetString()!, environment));
            Assert.Equal((k.GetProperty("name").GetString()!, environment), CliSecretRuleKinds.SplitKey(k.GetProperty("key").GetString()!));
        }
    }

    private static CliSecretRecord RecordOf(JsonElement r, string? environment) => new()
    {
        Name = r.GetProperty("name").GetString()!, Environment = environment, Version = r.GetProperty("version").GetInt64(), Kid = r.GetProperty("kid").GetString()!,
        WrappedKey = r.GetProperty("wrappedKey").GetString()!, Value = r.GetProperty("value").GetString()!, CreatedAt = "", UpdatedAt = "", RotatedAt = "",
    };

    [Fact]
    public void Envelopes_ByteForByteFromTheInjectedRandomness_OpenedWithTheAadOfTheirKey_NeverAsTheBaseOrAnotherEnvironment()
    {
        var keys = new Dictionary<string, byte[]> { [CliSecretCrypto.Kid(Master)] = Master };
        foreach (var r in Env.GetProperty("records").EnumerateArray())
        {
            var environment = r.TryGetProperty("environment", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            var key = CliSecretRuleKinds.KeyOf(r.GetProperty("name").GetString()!, environment);
            var sealedSecret = CliSecretCrypto.Seal(key, r.GetProperty("version").GetInt64(), r.GetProperty("plain").GetString()!, Master,
                Fixed(r.GetProperty("dataKey").GetString()!, r.GetProperty("wrapIv").GetString()!, r.GetProperty("valueIv").GetString()!));
            Assert.Equal((r.GetProperty("kid").GetString(), r.GetProperty("wrappedKey").GetString(), r.GetProperty("value").GetString()), (sealedSecret.Kid, sealedSecret.WrappedKey, sealedSecret.Value));
            Assert.Equal(r.GetProperty("plain").GetString(), CliSecretCrypto.Open(RecordOf(r, environment), keys));
            if (environment == null) continue;
            Assert.Throws<CliSecretUnreadableException>(() => CliSecretCrypto.Open(RecordOf(r, null), keys));
            Assert.Throws<CliSecretUnreadableException>(() => CliSecretCrypto.Open(RecordOf(r, "other"), keys));
        }
    }

    [Fact]
    public void ARecordOfAStoreWrittenWithoutEnvironmentsOpensAsTheBase_WithUnchangedCiphertext()
    {
        var keys = new Dictionary<string, byte[]> { [CliSecretCrypto.Kid(Master)] = Master };
        var rec = Section("crypto").GetProperty("records")[0];
        var record = new CliSecretRecord
        {
            Name = rec.GetProperty("name").GetString()!, Version = rec.GetProperty("version").GetInt64(), Kid = rec.GetProperty("kid").GetString()!,
            WrappedKey = rec.GetProperty("wrappedKey").GetString()!, Value = rec.GetProperty("value").GetString()!, CreatedAt = "", UpdatedAt = "", RotatedAt = "",
        };
        Assert.Equal(rec.GetProperty("plain").GetString(), CliSecretCrypto.Open(record, keys));
    }

    [Fact]
    public void TheKnownList()
    {
        foreach (var c in Env.GetProperty("known").GetProperty("cases").EnumerateArray())
        {
            var setting = c.GetProperty("setting").ValueKind == JsonValueKind.String ? c.GetProperty("setting").GetString() : null;
            var current = c.TryGetProperty("environment", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            Assert.Equal(c.GetProperty("expect").EnumerateArray().Select(x => x.GetString()!), CliSecretEnvironments.ParseKnown(setting, current));
        }
    }

    [Fact]
    public void TheServersEnvironmentComesFromTheOptionOrTheVariable_TheOptionWins_AWrongNameIsAnError()
    {
        Assert.Null(CliSecretEnvironments.Resolve(null, new Dictionary<string, string?>()));
        Assert.Equal("dev", CliSecretEnvironments.Resolve(null, new Dictionary<string, string?> { ["QCLI_ENVIRONMENT"] = " dev " }));
        Assert.Equal("prod", CliSecretEnvironments.Resolve("prod", new Dictionary<string, string?> { ["QCLI_ENVIRONMENT"] = "dev" }));
        Assert.Contains("QCLI_ENVIRONMENT", Assert.Throws<ArgumentException>(() => CliSecretEnvironments.Resolve(null, new Dictionary<string, string?> { ["QCLI_ENVIRONMENT"] = "Not Valid" })).Message);
        Assert.Contains("environment", Assert.Throws<ArgumentException>(() => CliSecretEnvironments.Resolve("Bad Name", new Dictionary<string, string?>())).Message);
    }

    // Resolution

    public static IEnumerable<object[]> ResolutionCases() =>
        Env.GetProperty("resolution").GetProperty("cases").EnumerateArray().Select((c, i) => new object[] { i, c.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(ResolutionCases))]
    public async Task Resolution(int index, string name)
    {
        _ = name;
        var c = Env.GetProperty("resolution").GetProperty("cases")[index];
        var master = Enumerable.Repeat((byte)1, 32).ToArray();
        var stranger = Enumerable.Repeat((byte)9, 32).ToArray();
        var store = new MemoryStore();
        foreach (var row in c.GetProperty("stored").EnumerateArray())
        {
            var key = row.GetProperty("key").GetString()!;
            var (n, environment) = CliSecretRuleKinds.SplitKey(key);
            var sealedSecret = CliSecretCrypto.Seal(key, 1, row.GetProperty("plain").GetString()!, row.GetProperty("readable").GetBoolean() ? master : stranger);
            store.Items[key] = new CliSecretRecord
            {
                Name = n, Environment = environment, Version = 1, CreatedAt = "2026-12-28T00:00:00.000Z", UpdatedAt = "2026-12-28T00:00:00.000Z", RotatedAt = "2026-12-28T00:00:00.000Z",
                Kid = sealedSecret.Kid, WrappedKey = sealedSecret.WrappedKey, Value = sealedSecret.Value,
            };
        }
        var environmentOfServer = c.GetProperty("environment").ValueKind == JsonValueKind.String ? c.GetProperty("environment").GetString() : null;
        var s = Make(o => { o.Environment = environmentOfServer; }, store, KeysOf(1));
        await s.StartAsync();
        var expect = c.GetProperty("expect").ValueKind == JsonValueKind.String ? c.GetProperty("expect").GetString() : null;
        var secret = c.GetProperty("secret").GetString()!;
        Assert.Equal(expect, s.Get(secret));
        Assert.Equal(expect, s.Resolve($"secret://{secret}"));
    }

    /// <summary>A store that holds what it is given (records sealed by the test, some under a key the server does not know).</summary>
    private sealed class MemoryStore : ICliSecretStore
    {
        public bool Shared => false;
        public Dictionary<string, CliSecretRecord> Items { get; } = [];
        public Task<IReadOnlyList<CliSecretRecord>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<CliSecretRecord>>([.. Items.Values]);
        public Task<CliSecretRecord?> GetAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Items.GetValueOrDefault(key));
        public Task PutAsync(CliSecretRecord record, long? expectedVersion = null, CancellationToken cancellationToken = default)
        {
            Items[CliSecretRuleKinds.KeyOf(record.Name, record.Environment)] = record;
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Items.Remove(key));
    }

    private CliSecrets Make(Action<CliSecretsOptions>? configure = null, ICliSecretStore? store = null, CliSecretKeys? keys = null)
    {
        var options = new CliSecretsOptions { Store = store ?? new JsonFileSecretStore(_dir.File("secrets.json")), Keys = keys ?? KeysOf(1), Logger = new SecretsTestLogger() };
        configure?.Invoke(options);
        var s = new CliSecrets(options);
        _started.Add(s);
        return s;
    }

    private static JsonObject Fields(params (string, string)[] pairs) => new(pairs.Select(p => KeyValuePair.Create<string, JsonNode?>(p.Item1, p.Item2)));

    // The service

    [Fact]
    public async Task AnEnvironmentValueNeedsItsBase_SharesItsType_HasItsOwnVersionsAndExpiry_AndIsListedWithTheBaseOnce()
    {
        var s = Make(o => o.Environment = "prod");
        await s.StartAsync();
        Assert.Equal("no_base", (await Assert.ThrowsAsync<CliSecretException>(() => s.PutAsync("db@prod", new CliSecretPut { Value = "prod-value-1111" }))).Code);
        await s.PutAsync("db", new CliSecretPut { Type = "login", Fields = Fields(("username", "ann"), ("password", "base-password-1")), Description = "main db" });
        await Assert.ThrowsAsync<CliSecretTypeChangeException>(() => s.PutAsync("db@prod", new CliSecretPut { Type = "text", Value = "text-not-login" }));
        var created = await s.PutAsync("db@prod", new CliSecretPut { Fields = Fields(("username", "ann"), ("password", "prod-password-1")), Dates = new CliSecretDates { ExpiresAtSet = true, ExpiresAt = "2030-01-01T00:00:00Z" } });
        Assert.Equal(("db", "prod", "login", 1L, "main db", "2030-01-01T00:00:00.000Z"), (created.Name, created.Environment, created.Type, created.Version, created.Description, created.ExpiresAt));
        await s.PutAsync("db@prod", new CliSecretPut { Fields = Fields(("password", "prod-password-2")) });
        Assert.Equal(2, (await s.DescribeAsync("db@prod"))!.Version);
        Assert.Equal(1, (await s.DescribeAsync("db"))!.Version);
        Assert.Equal("prod-password-2", s.Get("db", "password"));
        var list = await s.ListAsync(new CliSecretFilter());
        Assert.Equal(1, list.Total);
        Assert.Equal("db", list.Items[0].Name);
        Assert.Equal(["prod"], list.Items[0].Environments);
        Assert.Equal([2L, 1L], (await s.VersionsAsync("db@prod")).Items.Select(v => v.Version));
        Assert.Equal("prod-password-1", await s.RevealVersionAsync("db@prod", 1, "password"));
        await s.RestoreAsync("db@prod", 1);
        Assert.Equal("prod-password-1", s.Get("db", "password"));
        Assert.Equal(1, s.Overview().Total);
        Assert.Empty(s.Folders());
    }

    [Fact]
    public async Task OnlyKnownEnvironments_TheSettingPlusTheCurrentOne()
    {
        var s = Make(o => { o.Environment = "qa"; o.Environments = () => ["dev", "prod"]; });
        await s.StartAsync();
        Assert.Equal(["dev", "prod", "qa"], s.KnownEnvironments());
        await s.SetAsync("a", "base-value-1111");
        Assert.Contains("env", (await Assert.ThrowsAsync<CliSecretFieldsException>(() => s.PutAsync("a@nope", new CliSecretPut { Value = "x-value-123456" }))).Fields.Keys);
        Assert.Contains("env", (await Assert.ThrowsAsync<CliSecretFieldsException>(() => s.PutAsync("a@Prod", new CliSecretPut { Value = "x-value-123456" }))).Fields.Keys);
        await s.PutAsync("a@dev", new CliSecretPut { Value = "dev-value-1111" });
    }

    [Fact]
    public async Task DeletingTheBaseDeletesItsEnvironmentValues_DeletingAnEnvironmentValueKeepsTheBase()
    {
        var s = Make();
        await s.StartAsync();
        await s.SetAsync("a", "base-value-1111");
        await s.PutAsync("a@dev", new CliSecretPut { Value = "dev-value-1111" });
        await s.PutAsync("a@prod", new CliSecretPut { Value = "prod-value-111" });
        Assert.True(await s.DeleteAsync("a@dev"));
        Assert.Equal(["prod"], (await s.DescribeAsync("a"))!.Environments);
        Assert.True(await s.DeleteAsync("a"));
        Assert.Null(await s.DescribeAsync("a@prod"));
        s.Stop();
        var again = Make();
        await again.StartAsync();
        var listed = await again.ListAsync(new CliSecretFilter());
        Assert.Equal(0, listed.Total);
        Assert.Empty(listed.Items);
    }

    [Fact]
    public async Task TwoServersSharingOneStoreResolveEachTheirOwnEnvironment_AndAWriteOnOneIsSeenByTheOther()
    {
        var shared = new InMemoryConfigStore();
        var prod = Make(o => o.Environment = "prod", new ConfigStoreSecretStore(shared));
        var dev = Make(o => o.Environment = "dev", new ConfigStoreSecretStore(shared));
        await prod.StartAsync();
        await dev.StartAsync();
        await prod.SetAsync("db", "base-value-1111");
        await prod.PutAsync("db@prod", new CliSecretPut { Value = "prod-value-1111" });
        await prod.PutAsync("db@dev", new CliSecretPut { Value = "dev-value-11111" });
        await dev.RefreshAsync();
        Assert.Equal("prod-value-1111", prod.Get("db"));
        Assert.Equal("dev-value-11111", dev.Get("db"));
    }

    [Fact]
    public async Task AStoreWrittenWithoutEnvironmentsIsReadAsTheBase_AndAChangeToAnotherSecretLeavesItsCiphertextAsItWas()
    {
        var store = new JsonFileSecretStore(_dir.File("secrets.json"));
        var first = Make(null, store);
        await first.StartAsync();
        await first.SetAsync("old", "old-value-11111");
        first.Stop();
        var before = (await store.GetAsync("old"))!;
        var s = Make(o => o.Environment = "prod", store);
        await s.StartAsync();
        Assert.Equal("old-value-11111", s.Get("old"));
        await s.SetAsync("new", "new-value-11111");
        var after = (await store.GetAsync("old"))!;
        Assert.Equal((before.Kid, before.WrappedKey, before.Value), (after.Kid, after.WrappedKey, after.Value));
        Assert.Null(after.Environment);
    }

    [Fact]
    public async Task RekeyReWrapsTheEnvironmentRecordsToo()
    {
        var first = Make(o => o.Keys = KeysOf(5));
        await first.StartAsync();
        await first.SetAsync("db", "base-value-1111");
        await first.PutAsync("db@prod", new CliSecretPut { Value = "prod-value-1111" });
        first.Stop();
        var keys = CliSecretKeyLoader.Load(Env(("QCLI_SECRETS_KEY", Convert.ToHexString(Enumerable.Repeat((byte)1, 32).ToArray())), ("QCLI_SECRETS_KEY_PREVIOUS", Convert.ToHexString(Enumerable.Repeat((byte)5, 32).ToArray()))), _dir.Path, null, false);
        var next = Make(o => { o.Keys = keys; o.Environment = "prod"; });
        await next.StartAsync();
        Assert.Equal(2, next.Status().NeedsRekey);
        Assert.Equal(2, (await next.RekeyAsync()).Rewrapped);
        Assert.Equal(0, next.Status().NeedsRekey);
        Assert.Equal("prod-value-1111", next.Get("db"));
    }

    [Fact]
    public async Task AListCanShowWhatAnEnvironmentResolves_TheBaseValueMarkedAsFallbackWhereItHasNoneOfItsOwn()
    {
        var s = Make();
        await s.StartAsync();
        await s.SetAsync("a", "base-a-value-11");
        await s.SetAsync("b", "base-b-value-11");
        await s.PutAsync("b@prod", new CliSecretPut { Value = "prod-b-value-11" });
        var own = await s.ListAsync(new CliSecretFilter { Environment = "prod" });
        Assert.Equal([("b", "prod", false)], own.Items.Select(i => (i.Name, i.Environment, i.Fallback)));
        var resolved = await s.ListAsync(new CliSecretFilter { Environment = "prod", Resolved = true });
        Assert.Equal([("a", (string?)null, true), ("b", "prod", false)], resolved.Items.Select(i => (i.Name, i.Environment, i.Fallback)));
    }
}
