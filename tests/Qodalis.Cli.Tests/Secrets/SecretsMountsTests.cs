using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using static Qodalis.Cli.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>External backends through mounts (spec 1b.8): names, states, the cache, writes, the 409s, access rules, and what never reaches a file (Node <c>secrets-mounts.test.ts</c>).</summary>
public sealed class SecretsMountsTests : IDisposable
{
    private const string Token = "tok-super-secret-0001";
    private const string DbPassword = "db-password-from-the-backend";
    private const string Note = "a note that lives in the backend only";
    private static readonly long Start = DateTimeOffset.Parse("2026-12-29T12:00:00.000Z").ToUnixTimeMilliseconds();

    private readonly SecretsTempDir _dir = new();
    private readonly FakeBackend _backend = new();
    private long _clock = Start;
    private CliSecrets _secrets = null!;
    private CliSecretMounts _mounts = null!;
    private CliSecretUsageStore _usage = null!;
    private readonly List<IDisposable> _later = [];

    public SecretsMountsTests()
    {
        _backend.Set("db/password", value: DbPassword);
        _backend.Set("app/config", "keyvalue", fields: J("""{"host":"db.internal","port":"5432","note":"NOTE"}""".Replace("NOTE", Note)));
        _backend.Set("web/été", value: "accents");
    }

    public void Dispose()
    {
        _mounts?.Stop();
        _secrets?.Stop();
        _usage?.Stop();
        foreach (var d in _later) d.Dispose();
        _dir.Dispose();
    }

    private CliSecrets NewVault()
    {
        var s = new CliSecrets(new CliSecretsOptions { Store = new JsonFileSecretStore(_dir.File("secrets.json")), Keys = KeysOf(1), Logger = new SecretsTestLogger(), Usage = _usage, Clock = () => _clock });
        return s;
    }

    private CliSecretMounts NewMounts(ICliSecretMountStore store, Func<IReadOnlyList<ICliSecretBackend>>? backends = null, TimeSpan? timeout = null, Func<TimeSpan, Func<Task>, IDisposable>? timers = null) =>
        new(new CliSecretMountsOptions { Secrets = _secrets, Store = store, Backends = backends ?? (() => [_backend]), Logger = new SecretsTestLogger(), Clock = () => _clock, Timeout = timeout ?? TimeSpan.FromMilliseconds(500), Timers = timers });

    private async Task Boot(bool file = false)
    {
        _usage = new CliSecretUsageStore(_dir.File("secrets-usage.json"), () => _clock);
        _secrets = NewVault();
        await _secrets.StartAsync();
        _mounts = NewMounts(file ? new JsonFileSecretMountStore(_dir.File("secret-mounts.json")) : new MemorySecretMountStore());
        await _mounts.StartAsync();
    }

    private static JsonObject J(string json) => JsonNode.Parse(json)!.AsObject();

    private Task<CliSecretMountInfo> Create(string? extra = null, bool defer = false)
    {
        var input = J("""{"id":"prod","path":"vault/prod","backend":"fake","settings":{"address":"https://v.example","token":"TOKEN"}}""".Replace("TOKEN", Token));
        if (extra != null) foreach (var (k, v) in J(extra)) input[k] = v?.DeepClone();
        return _mounts.CreateAsync(input, defer);
    }

    private static async Task<T> Thrown<T>(Func<Task> act) where T : Exception
    {
        try { await act(); }
        catch (T e) { return e; }
        throw new Xunit.Sdk.XunitException($"expected {typeof(T).Name}");
    }

    private static async Task<string> CodeOf(Func<Task> act) => (await Thrown<CliSecretException>(act)).Code;

    private static readonly CliSecretPerson Admin = new() { UserId = "u-admin", UserName = "root", Admin = true };
    private static readonly CliSecretPerson Ann = new() { UserId = "u-1", UserName = "ann", Groups = ["dev"], Admin = false };

    // fixture mountNames

    public static IEnumerable<object[]> NameCases() => SecretsFixtures.Section("mountNames").GetProperty("cases").EnumerateArray().Select((_, i) => new object[] { i });

    [Theory]
    [MemberData(nameof(NameCases))]
    public void Fixture_MountNames(int index)
    {
        var c = SecretsFixtures.Section("mountNames").GetProperty("cases")[index];
        var (kept, skipped) = CliSecretMounts.MapMountedNames(c.GetProperty("mount").GetString()!, c.GetProperty("backend").EnumerateArray().Select(e => e.GetString()!));
        var expected = c.GetProperty("vault").EnumerateArray().Select(v => (v.GetProperty("name").GetString()!, v.GetProperty("from").GetString()!)).OrderBy(v => v.Item1, StringComparer.Ordinal).ToList();
        Assert.Equal(expected, kept.OrderBy(k => k.Name, StringComparer.Ordinal).Select(k => (k.Name, k.From)).ToList());
        Assert.Equal(c.GetProperty("skipped").EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal), skipped.Order(StringComparer.Ordinal));
    }

    // a mount in the vault

    [Fact]
    public async Task AMount_ShowsTheBackendSecretsInListsFoldersDescribeAndResolution_WithTypedFieldsAndFieldReferences()
    {
        await Boot();
        await Create();
        var list = await _secrets.ListAsync(new CliSecretFilter { Managed = false });
        Assert.Equal(["vault/prod/app/config", "vault/prod/db/password", "vault/prod/web/_t_"], list.Items.Select(i => i.Name));
        var first = list.Items[0];
        Assert.Equal("keyvalue", first.Type);
        Assert.Equal(["host", "port", "note"], first.Fields);
        Assert.True(first.Readable);
        Assert.False(first.Managed);
        Assert.Null(first.Owner);
        Assert.Equal("prod", first.Mount);
        Assert.Equal(DbPassword, _secrets.Get("vault/prod/db/password"));
        Assert.Equal("db.internal", _secrets.Resolve("secret://vault/prod/app/config#host"));
        Assert.Equal("5432", _secrets.Get("vault/prod/app/config", "port"));
        Assert.Equal(1, (await _secrets.ListAsync(new CliSecretFilter { Folder = "vault/prod/app" })).Total);
        var folder = _secrets.Folders().First(f => f.Path == "vault/prod");
        Assert.Equal(3, folder.Count);
        Assert.Equal("prod", folder.Mount);
        Assert.Equal(1, (await _secrets.ListAsync(new CliSecretFilter { Type = "keyvalue" })).Total);
        Assert.Equal(3, _secrets.Overview().Total);
    }

    [Fact]
    public async Task ListsTheMountWithItsState_AndAnEmptyMountStillHasItsFolder()
    {
        await Boot();
        _backend.Items.Clear();
        var info = await Create();
        Assert.Equal("prod", info.Id);
        Assert.Equal("vault/prod", info.Path);
        Assert.Equal("fake", info.Backend);
        Assert.Equal("ok", info.State);
        Assert.Equal(0, info.Count);
        Assert.True(info.Writable);
        Assert.Equal(300, info.RefreshSeconds);
        Assert.Contains(_secrets.Folders(), f => f.Path == "vault/prod" && f.Count == 0);
        Assert.Equal(["prod"], _mounts.List().Items.Select(m => m.Id));
    }

    [Fact]
    public async Task NeverWritesABackendValue_NorTheToken_ToAnyFileOfTheDataFolder()
    {
        await Boot(file: true);
        await Create();
        await _secrets.PutAsync("vault/prod/new/one", new CliSecretPut { Value = "written-through-value-1234", By = "ann" });
        _secrets.Use("plugin:weather").Get("vault/prod/db/password");
        _usage.Flush();
        await _secrets.RekeyAsync();
        await _mounts.RefreshAsync("prod");
        var text = string.Join("\n", Directory.EnumerateFiles(_dir.Path, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
        foreach (var secret in new[] { DbPassword, Note, "db.internal", "written-through-value-1234", "accents", Token })
            Assert.DoesNotContain(secret, text);
        Assert.Contains("vault/prod", text);
        Assert.True(File.Exists(_dir.File("secret-mounts.json")));
        Assert.Empty(_secrets.ExportItems().Items.Where(i => i.Name.StartsWith("vault/")));
    }

    [Fact]
    public async Task KeepsTheTokenAsAManagedSecret_AndReadsItFromThere()
    {
        await Boot();
        await Create();
        Assert.True(_secrets.DescribeSync("mount:prod:token")!.Managed);
        var last = _backend.Connects[^1];
        Assert.Equal(Token, last["token"]!.GetValue<string>());
        Assert.Equal("https://v.example", last["address"]!.GetValue<string>());
        Assert.DoesNotContain(Token, _mounts.Get("prod")!.Json.ToJsonString());
        Assert.Equal("""{"isSet":true}""", _mounts.Get("prod")!.Json["secrets"]!["token"]!.ToJsonString());
    }

    [Fact]
    public async Task RefreshesOnDemand_AChangeInTheBackendShowsUp_AndFiresTheChangeListener()
    {
        await Boot();
        await Create("""{"refreshSeconds":30}""");
        var seen = new List<string>();
        _secrets.OnChange((name, change) => seen.Add($"{(change == CliSecretChange.Set ? "set" : "deleted")}:{name}"));
        _backend.Set("db/password", value: "rotated-in-backend-99", version: 2);
        Assert.Equal(DbPassword, _secrets.Get("vault/prod/db/password"));
        await _mounts.RefreshAsync("prod");
        Assert.Equal("rotated-in-backend-99", _secrets.Get("vault/prod/db/password"));
        Assert.Equal(2, _secrets.DescribeSync("vault/prod/db/password")!.Version);
        Assert.Equal(["set:vault/prod/db/password"], seen);
        _backend.Items.TryRemove("web/été", out _);
        await _mounts.RefreshAsync("prod");
        Assert.Null(_secrets.DescribeSync("vault/prod/web/_t_"));
        Assert.Contains("deleted:vault/prod/web/_t_", seen);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(_clock).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), _mounts.Get("prod")!.LastRefreshAt);
    }

    [Fact]
    public async Task RefreshRunsOnATimer_AtTheIntervalOfTheMount_AtLeastEvery30Seconds()
    {
        var intervals = new List<TimeSpan>();
        _usage = new CliSecretUsageStore(_dir.File("secrets-usage.json"), () => _clock);
        _secrets = NewVault();
        await _secrets.StartAsync();
        _mounts = NewMounts(new MemorySecretMountStore(), timers: (every, _) =>
        {
            intervals.Add(every);
            return new NoopTimer();
        });
        await _mounts.StartAsync();
        Assert.Equal("invalid", await CodeOf(() => Create("""{"refreshSeconds":5}""")));
        await Create("""{"refreshSeconds":45}""");
        Assert.Contains(TimeSpan.FromSeconds(45), intervals);
    }

    private sealed class NoopTimer : IDisposable
    {
        public void Dispose() { }
    }

    // the states (fixture mountStates)

    public static IEnumerable<object[]> StateCases() => SecretsFixtures.Section("mountStates").GetProperty("cases").EnumerateArray().Select((_, i) => new object[] { i });

    [Theory]
    [MemberData(nameof(StateCases))]
    public async Task Fixture_MountStates(int index)
    {
        var fx = SecretsFixtures.Section("mountStates");
        var c = fx.GetProperty("cases")[index];
        await Boot();
        _clock = Start;
        _backend.Fail = "unreachable";
        var info = await Create("{\"refreshSeconds\":" + fx.GetProperty("refreshSeconds").GetInt32() + ",\"maxStaleSeconds\":" + fx.GetProperty("maxStaleSeconds").GetInt32() + "}", defer: true);
        Assert.Equal("pending", info.State);
        _mounts.Stop();
        foreach (var step in c.GetProperty("steps").EnumerateArray())
        {
            _clock = Start + step.GetProperty("at").GetInt64() * 1000;
            if (step.TryGetProperty("refresh", out var refresh))
            {
                _backend.Fail = refresh.GetString() == "fail" ? "unreachable" : null;
                await _mounts.RefreshAsync("prod");
            }
            var now = _mounts.Get("prod")!;
            var served = _secrets.Get("vault/prod/db/password") == DbPassword;
            var expect = step.GetProperty("expect");
            Assert.Equal(expect.GetProperty("state").GetString(), now.State);
            Assert.Equal(expect.GetProperty("stale").GetBoolean(), _secrets.DescribeSync("vault/prod/db/password")?.Stale == true);
            Assert.Equal(expect.GetProperty("served").GetBoolean(), served);
        }
    }

    [Fact]
    public async Task AStaleSecretIsMarkedAndStillResolves_PastTheHardMaximumItIsUnreadable_NotRemoved()
    {
        await Boot();
        await Create("""{"refreshSeconds":30,"maxStaleSeconds":120}""");
        _backend.Fail = "down";
        _clock += 100_000;
        await _mounts.RefreshAsync("prod");
        var stale = _secrets.DescribeSync("vault/prod/db/password")!;
        Assert.True(stale.Stale);
        Assert.True(stale.Readable);
        Assert.Equal(DbPassword, _secrets.Get("vault/prod/db/password"));
        _clock += 21_000;
        var gone = _secrets.DescribeSync("vault/prod/db/password")!;
        Assert.True(gone.Stale);
        Assert.False(gone.Readable);
        Assert.Null(_secrets.Get("vault/prod/db/password"));
        Assert.Null(_secrets.Resolve("secret://vault/prod/app/config#host"));
    }

    [Fact]
    public async Task AtAStartWithoutTheBackendTheSecretsAreUnresolved_AndTheMountIsInErrorWithAMessageThatHoldsNoToken()
    {
        await Boot(file: true);
        await Create();
        _mounts.Stop();
        _secrets.Stop();
        _backend.Fail = "connection refused";
        _secrets = NewVault();
        await _secrets.StartAsync();
        _mounts = NewMounts(new JsonFileSecretMountStore(_dir.File("secret-mounts.json")));
        await _mounts.StartAsync();
        var m = _mounts.Get("prod")!;
        Assert.Equal("error", m.State);
        Assert.Contains("connection refused", m.LastError);
        Assert.DoesNotContain(Token, m.LastError);
        Assert.Null(_secrets.Get("vault/prod/db/password"));
        _backend.Fail = null;
        await _mounts.RefreshAsync("prod");
        Assert.Equal(DbPassword, _secrets.Get("vault/prod/db/password"));
    }

    [Fact]
    public async Task ABackendThatIsNotInstalledPutsItsMountsInError_UntilItIs_ThenTheyRead()
    {
        await Boot(file: true);
        await Create();
        _mounts.Stop();
        var installed = false;
        _mounts = NewMounts(new JsonFileSecretMountStore(_dir.File("secret-mounts.json")), () => installed ? [_backend] : []);
        await _mounts.StartAsync();
        Assert.Equal("error", _mounts.Get("prod")!.State);
        Assert.Contains("not installed", _mounts.Get("prod")!.LastError);
        installed = true;
        await _mounts.BackendsChangedAsync();
        Assert.Equal("ok", _mounts.Get("prod")!.State);
    }

    [Fact]
    public async Task ACallThatHangsPastTheTimeoutFailsTheRefresh()
    {
        await Boot();
        _mounts.Stop();
        _mounts = NewMounts(new MemorySecretMountStore(), timeout: TimeSpan.FromMilliseconds(50));
        await _mounts.StartAsync();
        _backend.Hang = true;
        await _mounts.CreateAsync(J("""{"id":"slow","path":"slow","backend":"fake","settings":{"address":"x","token":"TOKEN"}}""".Replace("TOKEN", Token)));
        var slow = _mounts.Get("slow")!;
        Assert.Equal("error", slow.State);
        Assert.Contains("timed out", slow.LastError);
    }

    // the rules of the vault

    [Fact]
    public async Task FolderRulesHideDenyAndAllow_UseIsCounted_ExpiryAndBlockApply()
    {
        await Boot();
        await Create();
        static CliSecretRule Rule(string kind, string id, params string[] actions) => new() { Subject = new CliSecretRuleSubject { Kind = kind, Id = id }, Actions = [.. actions] };
        await _secrets.PutFolderAsync("vault/prod", new CliSecretFolderPut { Inherit = false, Rules = [Rule("group", "dev", "read")] });
        Assert.True(_secrets.Permit("vault/prod/db/password", Ann, "read").Allowed);
        Assert.False(_secrets.Permit("vault/prod/db/password", Ann, "reveal").Allowed);
        var stranger = new CliSecretPerson { UserId = "x", Admin = false };
        Assert.False(_secrets.Permit("vault/prod/db/password", stranger, "read").Allowed);
        Assert.True(_secrets.Permit("vault/prod/db/password", Admin, "reveal").Allowed);
        Assert.Equal(3, (await _secrets.ForCaller(Ann).ListAsync(new CliSecretFilter { Managed = false })).Total);
        Assert.Equal(0, (await _secrets.ForCaller(stranger).ListAsync(new CliSecretFilter { Managed = false })).Total);
        var denied = await Thrown<CliSecretException>(() => _secrets.ForCaller(Ann).PutAsync("vault/prod/db/password", new CliSecretPut { Value = "x" }));
        Assert.Contains("may not change", denied.Message);
        Assert.Null(_secrets.Use("plugin:weather").Get("vault/prod/db/password"));
        await _secrets.PutFolderAsync("vault/prod", new CliSecretFolderPut { Inherit = false, Rules = [Rule("group", "dev", "read"), Rule("plugin", "weather", "use")] });
        Assert.Equal(DbPassword, _secrets.Use("plugin:weather").Get("vault/prod/db/password"));
        var usage = _secrets.UsageOf("vault/prod/db/password");
        Assert.Equal("plugin:weather", Assert.Single(usage).Consumer);
        Assert.Equal(1, usage[0].Count);
        Assert.NotNull(_secrets.ListSync().First(s => s.Name == "vault/prod/db/password").LastUsedAt);
    }

    [Fact]
    public async Task TheExpiryOfABackendSecret_AndOfADateKeptLocally_DecidesItsStatus_BlockLeavesItUnresolved()
    {
        await Boot();
        _backend.Set("db/password", value: DbPassword, expiresAt: "2026-12-01T00:00:00.000Z");
        await Create();
        var d = _secrets.DescribeSync("vault/prod/db/password")!;
        Assert.Equal("expired", d.Status);
        Assert.Equal("2026-12-01T00:00:00.000Z", d.ExpiresAt);
        Assert.Equal(DbPassword, _secrets.Get("vault/prod/db/password"));
        await _secrets.PutAsync("vault/prod/db/password", new CliSecretPut { Dates = new CliSecretDates { OnExpiry = "block" } });
        Assert.Null(_secrets.Get("vault/prod/db/password"));
        await _secrets.PutAsync("vault/prod/app/config", new CliSecretPut { Description = "kept here", Dates = new CliSecretDates { ExpiresAt = "2027-01-02T00:00:00.000Z", ExpiresAtSet = true, RotateEveryDays = 30, RotateEveryDaysSet = true } });
        var c = _secrets.DescribeSync("vault/prod/app/config")!;
        Assert.Equal("due_soon", c.Status);
        Assert.Equal("kept here", c.Description);
        Assert.Equal(30, c.RotateEveryDays);
        await _mounts.RefreshAsync("prod");
        c = _secrets.DescribeSync("vault/prod/app/config")!;
        Assert.Equal("2027-01-02T00:00:00.000Z", c.ExpiresAt);
        Assert.Equal("kept here", c.Description);
        Assert.Null(_backend.Items["app/config"].ExpiresAt);
    }

    [Fact]
    public async Task ASecretThatDisappearsFromTheBackendIsListedAsMissing_UntilItsMetadataIsRemoved()
    {
        await Boot();
        await Create();
        await _secrets.PutAsync("vault/prod/db/password", new CliSecretPut { Description = "the db password", Dates = new CliSecretDates { ExpiresAt = "2027-06-01T00:00:00.000Z", ExpiresAtSet = true } });
        _backend.Items.TryRemove("db/password", out _);
        await _mounts.RefreshAsync("prod");
        var d = _secrets.DescribeSync("vault/prod/db/password")!;
        Assert.True(d.Missing);
        Assert.False(d.Readable);
        Assert.Equal("the db password", d.Description);
        Assert.Null(_secrets.Get("vault/prod/db/password"));
        Assert.True(await _secrets.DeleteAsync("vault/prod/db/password"));
        Assert.Null(_secrets.DescribeSync("vault/prod/db/password"));
    }

    // writes, read-only mounts and the 409s

    [Fact]
    public async Task WritesThroughToAWritableBackend_CreatesThere_DeletesThere_AndTheCacheFollows()
    {
        await Boot();
        await Create();
        var created = await _secrets.PutAsync("vault/prod/new/thing", new CliSecretPut { Type = "keyvalue", Fields = J("""{"a":"1","b":"2"}"""), By = "ann" });
        Assert.Equal("vault/prod/new/thing", created.Name);
        Assert.Equal("prod", created.Mount);
        Assert.Equal("keyvalue", created.Type);
        Assert.Equal("""{"a":"1","b":"2"}""", _backend.Items["new/thing"].Fields!.ToJsonString());
        await _secrets.PutAsync("vault/prod/new/thing", new CliSecretPut { Fields = J("""{"b":"3"}""") });
        Assert.Equal("""{"a":"1","b":"3"}""", _backend.Items["new/thing"].Fields!.ToJsonString());
        Assert.Equal("3", _secrets.Get("vault/prod/new/thing", "b"));
        Assert.Equal("vault/prod/db/password", (await _secrets.RotateAsync("vault/prod/db/password", new CliSecretRotate { Value = "rotated-by-the-server-1" })).Name);
        Assert.Equal("rotated-by-the-server-1", _backend.Items["db/password"].Value);
        Assert.True(await _secrets.DeleteAsync("vault/prod/new/thing"));
        Assert.False(_backend.Items.ContainsKey("new/thing"));
        Assert.Null(_secrets.DescribeSync("vault/prod/new/thing"));
    }

    [Fact]
    public async Task AReadOnlyMount_OrABackendThatCannotWrite_RefusesContentWritesAndDeletesWith409Mounted_ButKeepsMetadata()
    {
        await Boot();
        await Create("""{"readOnly":true}""");
        var err = await Thrown<CliSecretException>(() => _secrets.PutAsync("vault/prod/db/password", new CliSecretPut { Value = "nope" }));
        Assert.Equal("mounted", err.Code);
        Assert.Matches("read-only", err.Message);
        Assert.Equal("mounted", await CodeOf(() => _secrets.DeleteAsync("vault/prod/db/password")));
        Assert.Equal("mounted", await CodeOf(() => _secrets.RotateAsync("vault/prod/db/password", new CliSecretRotate { Value = "nope-nope" })));
        Assert.DoesNotContain(_backend.Calls, c => c.StartsWith("put") || c.StartsWith("delete"));
        var described = await _secrets.PutAsync("vault/prod/db/password", new CliSecretPut { Description = "ok to describe" });
        Assert.Equal("ok to describe", described.Description);
        Assert.True(described.MountReadOnly);
        _backend.Capabilities = new CliSecretBackendCapabilities(false, true, true);
        await _mounts.UpdateAsync("prod", J("""{"readOnly":false}"""), _mounts.Get("prod")!.Version);
        Assert.Equal("mounted", await CodeOf(() => _secrets.PutAsync("vault/prod/db/password", new CliSecretPut { Value = "nope" })));
    }

    [Fact]
    public async Task VersionsRestoreRenameImportAndRules_Answer409ForAMountedPath_UnlessTheBackendSupportsTheOperation()
    {
        await Boot();
        await Create();
        await _secrets.PutAsync("vault/prod/db/password", new CliSecretPut { Value = "second-version-123" });
        var versions = await _secrets.VersionsAsync("vault/prod/db/password");
        Assert.Equal([(2L, true), (1L, false)], versions.Items.Select(v => (v.Version, v.Current)));
        Assert.Empty(versions.Items[0].Fields);
        Assert.False(versions.Items[0].Readable);
        Assert.Equal("second-version-123", await _secrets.RevealVersionAsync("vault/prod/db/password", 1));
        Assert.True((await _secrets.RestoreAsync("vault/prod/db/password", 1, new CliSecretSetOptions { By = "ann" })).Version >= 2);
        Assert.Equal("mounted", await CodeOf(() => _secrets.DeleteVersionAsync("vault/prod/db/password", 1)));
        Assert.Equal("mounted", await CodeOf(() => _secrets.SetRulesAsync("vault/prod/db/password", [], true)));
        Assert.Equal("mounted", await CodeOf(() => _secrets.RenameFolderAsync("vault/prod/db", "vault/prod/data")));
        Assert.Equal("mounted", await CodeOf(() => _secrets.RenameFolderAsync("vault", "safe")));
        Assert.Equal("mounted", await CodeOf(() => _secrets.PutManyAsync([("vault/prod/imported", new CliSecretPut { Value = "abc12345" })])));
        Assert.Equal("mounted", await CodeOf(() => _secrets.PutAsync("vault/prod/db/password@dev", new CliSecretPut { Value = "abc12345" })));
        _mounts.Stop();
        var plain = new FakeBackend { Id = "plain", Capabilities = new CliSecretBackendCapabilities(true, false, true) };
        plain.Set("a", value: "plain-value-1");
        _mounts = NewMounts(new MemorySecretMountStore(), () => [plain]);
        await _mounts.StartAsync();
        await _mounts.CreateAsync(J("""{"id":"plainm","path":"plainm","backend":"plain","settings":{"address":"x","token":"TOKEN"}}""".Replace("TOKEN", Token)));
        Assert.Equal("mounted", await CodeOf(() => _secrets.VersionsAsync("plainm/a")));
        Assert.Equal("mounted", await CodeOf(() => _secrets.RestoreAsync("plainm/a", 1)));
    }

    // configuration

    [Fact]
    public async Task RefusesAMountInsideAMount_OverAMount_AroundOne_OverBuiltInSecrets_AndABadPathOrId()
    {
        await Boot();
        await Create();
        string Body(string id, string path, string backend = "fake", string? settings = null) =>
            "{\"id\":\"" + id + "\",\"path\":\"" + path + "\",\"backend\":\"" + backend + "\",\"settings\":" + (settings ?? "{\"address\":\"a\",\"token\":\"tttttttt\"}") + "}";
        foreach (var p in new[] { "vault/prod/inner", "vault/prod", "vault" })
            Assert.Equal("overlaps", await CodeOf(() => _mounts.CreateAsync(J(Body("x", p)))));
        await _secrets.PutAsync("team/db", new CliSecretPut { Value = "abc12345" });
        Assert.Equal("not_empty", await CodeOf(() => _mounts.CreateAsync(J(Body("y", "team")))));
        foreach (var p in new[] { "", "a b", "../x", "a/-/b", "/lead" })
            Assert.Equal("invalid", await CodeOf(() => _mounts.CreateAsync(J(Body("z", p)))));
        Assert.Equal("exists", await CodeOf(() => _mounts.CreateAsync(J(Body("prod", "other")))));
        Assert.Equal("invalid", await CodeOf(() => _mounts.CreateAsync(J(Body("q", "q", "nope", "{}")))));
        var missing = await Thrown<CliSecretMountException>(() => _mounts.CreateAsync(J(Body("q", "q", settings: """{"address":"a"}"""))));
        Assert.Equal("invalid", missing.Code);
        Assert.Equal(["token"], missing.Fields!.Keys);
    }

    [Fact]
    public async Task UpdateChangesSettings_ANewTokenIsANewManagedSecretValue_AndDeleteRemovesTheMountItsTokenAndItsSecrets()
    {
        await Boot(file: true);
        await Create();
        var v = _mounts.Get("prod")!.Version;
        var upd = await _mounts.UpdateAsync("prod", J("""{"settings":{"token":"tok-second-0002","address":"https://v2.example"},"description":"prod vault"}"""), v);
        Assert.Equal("prod vault", upd.Description);
        Assert.Equal(v + 1, upd.Version);
        var last = _backend.Connects[^1];
        Assert.Equal("tok-second-0002", last["token"]!.GetValue<string>());
        Assert.Equal("https://v2.example", last["address"]!.GetValue<string>());
        Assert.Equal("version_conflict", await CodeOf(() => _mounts.UpdateAsync("prod", J("""{"description":"x"}"""), v)));
        Assert.True(await _mounts.DeleteAsync("prod"));
        Assert.Null(_secrets.DescribeSync("mount:prod:token"));
        Assert.Null(_secrets.DescribeSync("vault/prod/db/password"));
        Assert.Null(_mounts.Get("prod"));
        Assert.Empty(JsonNode.Parse(File.ReadAllText(_dir.File("secret-mounts.json")))!["items"]!.AsArray());
    }

    [Fact]
    public async Task ASharedSecretCanHoldTheToken_ItIsThenInUse()
    {
        await Boot();
        await _secrets.SetAsync("shared/vault-token", "tok-shared-0003");
        await _mounts.CreateAsync(J("""{"id":"prod","path":"vault/prod","backend":"fake","settings":{"address":"a","token":{"secretRef":"shared/vault-token"}}}"""));
        Assert.Equal("tok-shared-0003", _backend.Connects[^1]["token"]!.GetValue<string>());
        var use = Assert.Single(_secrets.Usages("shared/vault-token"));
        Assert.Equal("mount", use.Kind);
        Assert.Equal("prod", use.Mount);
    }

    [Fact]
    public async Task MountsDeclaredInCodeAreListedReadOnly_InMemory_AndNotStored_TheyCannotBeChanged()
    {
        await Boot(file: true);
        _mounts.RegisterExternal("code", "codevault", "fake", "code", J("""{"address":"a","token":"TOKEN"}""".Replace("TOKEN", Token)));
        await _mounts.RefreshAsync("code");
        var info = _mounts.Get("code")!;
        Assert.Equal("code", info.Origin);
        Assert.Equal("ok", info.State);
        Assert.Equal(3, info.Count);
        Assert.Equal(DbPassword, _secrets.Get("codevault/db/password"));
        Assert.Equal("read_only_origin", await CodeOf(() => _mounts.UpdateAsync("code", J("""{"description":"x"}"""), 1)));
        Assert.Equal("read_only_origin", await CodeOf(() => _mounts.DeleteAsync("code")));
        Assert.False(File.Exists(_dir.File("secret-mounts.json")));
    }

    [Fact]
    public async Task TestsBeforeSavingAndAfter_KeepsNoCredentialInTheMessage_AndKeepsTheLastTest()
    {
        await Boot();
        var ok = await _mounts.TestAsync(J("""{"backend":"fake","settings":{"address":"https://v.example","token":"TOKEN"}}""".Replace("TOKEN", Token)));
        Assert.True(ok.Ok);
        Assert.Equal("1.2.3", ok.ServerVersion);
        Assert.True(ok.LatencyMs >= 0);
        _backend.Fail = "permission denied";
        var bad = await _mounts.TestAsync(J("""{"backend":"fake","settings":{"address":"a","token":"TOKEN"}}""".Replace("TOKEN", Token)));
        Assert.False(bad.Ok);
        Assert.Contains("permission denied", bad.Message);
        Assert.DoesNotContain(Token, bad.Message);
        _backend.Fail = null;
        await Create();
        _backend.Fail = "sealed";
        var after = await _mounts.TestAsync("prod");
        Assert.False(after.Ok);
        Assert.DoesNotContain(Token, after.Message);
        Assert.False(_mounts.Get("prod")!.LastTest!["ok"]!.GetValue<bool>());
        Assert.Equal("invalid", await CodeOf(() => _mounts.TestAsync(J("""{"backend":"fake","settings":{}}"""))));
    }
}
