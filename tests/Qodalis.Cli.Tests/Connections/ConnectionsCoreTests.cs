using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Secrets;
using static Qodalis.Cli.Tests.Connections.ConnectionsTestRig;

namespace Qodalis.Cli.Tests.Connections;

/// <summary>The counterpart of cli-server-node <c>connections-core.test.ts</c> (the shared vectors run against the .NET descriptors).</summary>
public sealed class ConnectionsCoreTests
{
    private static CliConnectionTypeDescriptor Descriptor(string id) => CliConnectionTypes.Builtin.First(t => t.Id == id);

    // The .NET forms of the connectionStrings vectors: the fixture holds Node's (see its _comment); a type whose form is the same on both platforms is compared with Node's entry
    private static readonly Dictionary<string, string> DotnetForms = new()
    {
        ["postgres: plain"] = "Host=db.example.com;Port=5432;Database=app;Username=app;Password=secret;SSL Mode=Disable",
        ["postgres: special characters in user, password and database, ssl require"] = "Host=db.example.com;Port=6432;Database=my db;Username=us er;Password=p@ss:w/rd?#% é;SSL Mode=Require",
        ["postgres: IPv6 host, verify-full"] = "Host=::1;Port=5432;Database=app;Username=u;Password=p;SSL Mode=VerifyFull",
        ["postgres: no credentials"] = "Host=localhost;Port=5432;Database=app;SSL Mode=Disable",
        ["postgres: the override wins and no other field is needed"] = "postgres://u:p@h/db?application_name=x",
        ["mysql: special characters, ssl require"] = "Server=h;Port=3306;Database=d;User ID=root;Password=p@ss:w/rd?#% é;SSL Mode=Required",
        ["redis: host only"] = "cache:6379,defaultDatabase=0",
        ["redis: tls, user, special password, database 2"] = "cache:6380,user=u,password=p@ss:w/rd?#% é,ssl=true,defaultDatabase=2",
        ["redis: password only, IPv6 host"] = "[::1]:6379,password=pw,defaultDatabase=0",
        ["sqlite: an absolute file as given"] = "Data Source=/var/db/app.db",
        ["sqlite: a relative file under <dataDir>/connections/"] = "Data Source=/srv/qcli/connections/app.db",
    };

    public static IEnumerable<object[]> StringCases() =>
        SecretsFixtures.Section("connectionStrings").GetProperty("cases").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(StringCases))]
    public void VectorsConnectionStrings(string name)
    {
        var c = SecretsFixtures.Section("connectionStrings").GetProperty("cases").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        var d = Descriptor(c.GetProperty("type").GetString()!);
        var settings = CliConnectionTypes.WithFieldDefaults(d.Fields, Json(c.GetProperty("settings")));
        var dataDir = c.TryGetProperty("dataDir", out var dir) ? dir.GetString() : null;
        var expected = DotnetForms.TryGetValue(name, out var form) ? form : c.GetProperty("expected").GetProperty("node").GetString();
        Assert.Equal(expected, CliConnectionTypes.Compose(d, settings, dataDir));
    }

    [Fact]
    public void ADotnetFormIsPinnedForEveryCaseThatDiffersFromNodes_AndTheOtherCasesAreNodesBytes()
    {
        var names = SecretsFixtures.Section("connectionStrings").GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToList();
        Assert.All(DotnetForms.Keys, key => Assert.Contains(key, names));
        // the types written as URLs on both platforms and the SqlClient form of mssql are not pinned: they must be Node's
        Assert.DoesNotContain(DotnetForms.Keys, key => key.StartsWith("mssql", StringComparison.Ordinal) || key.StartsWith("rabbitmq", StringComparison.Ordinal)
            || key.StartsWith("mongodb", StringComparison.Ordinal) || key.StartsWith("elasticsearch", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("p,w", "")]
    [InlineData(",", "")]
    [InlineData("secret", "us,er")]
    [InlineData("a,b", "c,d")]
    public void ARedisUsernameOrPasswordWithAComma_ComposesNoStringForStackExchange_TheFieldsStayTheSource(string password, string username)
    {
        var d = Descriptor("redis");
        var settings = CliConnectionTypes.WithFieldDefaults(d.Fields, new JsonObject { ["host"] = "cache", ["password"] = password, ["username"] = username });
        // StackExchange splits its string on commas: the tail of the password would be read as options, so no string is better than a wrong one
        Assert.Null(CliConnectionTypes.Compose(d, settings));
        Assert.Equal(password, settings["password"]!.GetValue<string>());
    }

    [Fact]
    public void ARedisWithACommaPassword_ButAnOverrideString_StillHandsTheOverrideOverAsWritten()
    {
        var d = Descriptor("redis");
        var settings = CliConnectionTypes.WithFieldDefaults(d.Fields, new JsonObject { ["host"] = "cache", ["password"] = "p,w", ["connectionString"] = "redis://:p%2Cw@cache:6379/0" });
        Assert.Equal("redis://:p%2Cw@cache:6379/0", CliConnectionTypes.Compose(d, settings));
    }

    [Theory]
    [InlineData("p;w\"d", "cache:6379,password=p;w\"d,defaultDatabase=0")]
    [InlineData("p@ss:w/rd?#%", "cache:6379,password=p@ss:w/rd?#%,defaultDatabase=0")]
    public void ARedisPasswordWithoutAComma_StaysComposedAsBefore(string password, string expected)
    {
        var d = Descriptor("redis");
        Assert.Equal(expected, CliConnectionTypes.Compose(d, CliConnectionTypes.WithFieldDefaults(d.Fields, new JsonObject { ["host"] = "cache", ["password"] = password })));
    }

    [Fact]
    public async Task ARedisConnectionWithACommaPassword_IsStored_ResolvesItsFieldsAndNoConnectionString_AndATestOfItDoesNotFail()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "r", Type = "redis", Settings = Json("""{"host":"127.0.0.1","port":1,"password":"p,w;d"}""") });
        var resolved = rig.Connections.Resolve("r")!;
        Assert.Null(resolved.ConnectionString);
        Assert.Equal("p,w;d", resolved.Text("password"));
        Assert.Equal("127.0.0.1", resolved.Text("host"));
        // no installed plugin tests redis here: the core only checks that the host answers, and says so without a word about the password
        var result = await rig.Connections.TestAsync("r");
        Assert.DoesNotContain("p,w;d", result.Message ?? "");
    }

    public static IEnumerable<object[]> ValidationTypes() =>
        SecretsFixtures.Section("connectionValidation").GetProperty("types").EnumerateObject().Select(p => new object[] { p.Name });

    [Theory]
    [MemberData(nameof(ValidationTypes))]
    public async Task VectorsConnectionValidation_TheValidInputIsAccepted_EachMissingRequiredFieldIsNamed_TheOverrideNeedsNothingElse(string type)
    {
        var spec = SecretsFixtures.Section("connectionValidation").GetProperty("types").GetProperty(type);
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "ok", Type = type, Settings = Json(spec.GetProperty("valid")) });
        foreach (var key in spec.GetProperty("required").EnumerateArray().Select(k => k.GetString()!))
        {
            var settings = Json(spec.GetProperty("valid"));
            settings.Remove(key);
            var error = await ErrorOf(() => rig.Connections.CreateAsync(new CliConnectionInput { Name = $"missing-{key}", Type = type, Settings = settings }));
            Assert.Equal("invalid", error.Code);
            Assert.Contains(key, error.Fields!.Keys);
        }
        if (spec.TryGetProperty("overrideKey", out var overrideKey))
            await rig.Connections.CreateAsync(new CliConnectionInput
            {
                Name = "override", Type = type, Settings = new JsonObject { [overrideKey.GetString()!] = spec.GetProperty("overrideValue").GetString() },
            });
    }

    public static IEnumerable<object[]> InvalidValues() =>
        SecretsFixtures.Section("connectionValidation").GetProperty("invalidValues").EnumerateArray().Select((_, i) => new object[] { i });

    [Theory]
    [MemberData(nameof(InvalidValues))]
    public async Task VectorsConnectionValidation_AnInvalidValueIsRefusedOnItsField(int index)
    {
        var c = SecretsFixtures.Section("connectionValidation").GetProperty("invalidValues")[index];
        using var rig = await StartAsync();
        var error = await ErrorOf(() => rig.Connections.CreateAsync(new CliConnectionInput { Name = "bad", Type = c.GetProperty("type").GetString()!, Settings = Json(c.GetProperty("settings")) }));
        Assert.Equal("invalid", error.Code);
        Assert.Contains(c.GetProperty("field").GetString()!, error.Fields!.Keys);
    }

    [Fact]
    public async Task Names_ValidOnesAreAccepted_InvalidOnesRefused_NoneAndDefaultInAnyCase_65Characters()
    {
        var v = SecretsFixtures.Section("connectionValidation");
        var names = v.GetProperty("names");
        using var rig = await StartAsync();
        var settings = Json(v.GetProperty("types").GetProperty("sqlite").GetProperty("valid"));
        var valid = names.GetProperty("valid").EnumerateArray().Select(n => n.GetString()!)
            .Concat(names.GetProperty("validRepeated").EnumerateArray().Select(r => new string(r.GetProperty("char").GetString()![0], r.GetProperty("count").GetInt32())));
        foreach (var name in valid) await rig.Connections.CreateAsync(new CliConnectionInput { Name = name, Type = "sqlite", Settings = (JsonObject)settings.DeepClone() });
        var bad = names.GetProperty("invalid").EnumerateArray().Select(n => n.GetString()!)
            .Concat(names.GetProperty("invalidRepeated").EnumerateArray().Select(r => new string(r.GetProperty("char").GetString()![0], r.GetProperty("count").GetInt32())));
        foreach (var name in bad)
        {
            var error = await ErrorOf(() => rig.Connections.CreateAsync(new CliConnectionInput { Name = name, Type = "sqlite", Settings = (JsonObject)settings.DeepClone() }));
            Assert.True(error.Code == "invalid", $"name {name}");
            Assert.Contains("name", error.Fields!.Keys);
        }
    }

    public static IEnumerable<object[]> DefaultCases() =>
        SecretsFixtures.Section("defaults").GetProperty("cases").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    [Theory]
    [MemberData(nameof(DefaultCases))]
    public async Task VectorsDefaults(string name)
    {
        var v = SecretsFixtures.Section("defaults");
        var c = v.GetProperty("cases").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        using var rig = await StartAsync();
        foreach (var step in c.GetProperty("steps").EnumerateArray())
        {
            string S(string key) => step.GetProperty(key).GetString()!;
            var withDefault = step.TryGetProperty("default", out var d) && d.GetBoolean();
            Task Run() => S("op") switch
            {
                "create" => rig.Connections.CreateAsync(new CliConnectionInput
                {
                    Name = S("name"), Type = S("type"), Settings = Json(v.GetProperty("minimalSettings").GetProperty(S("type"))), Default = withDefault ? true : null,
                }),
                "delete" => rig.Connections.DeleteAsync(S("name")),
                "setDefault" => rig.Connections.SetDefaultAsync(S("name")),
                "register" => Task.Run(() => rig.Connections.RegisterExternal(S("name"), S("type"), S("kind"), CliConnectionOrigins.Code, true, null, withDefault)),
                var op => throw new InvalidOperationException($"unknown step {op}"),
            };
            if (step.TryGetProperty("error", out var error)) Assert.Equal(error.GetString(), (await ErrorOf(Run)).Code);
            else await Run();
        }
        var expect = c.GetProperty("expect");
        foreach (var kind in expect.EnumerateObject())
            Assert.Equal(kind.Value.ValueKind == JsonValueKind.Null ? null : kind.Value.GetString(), rig.Connections.DefaultOf(kind.Name)?.Name);
        foreach (var kind in new[] { "sql", "redis" })
            if (!expect.TryGetProperty(kind, out _)) Assert.Null(rig.Connections.DefaultOf(kind));
    }

    // Secrets

    [Fact]
    public async Task SecretFieldsLandInTheVaultAsConnectionNameKey_AndTheRecordCarriesOnlyIsSet()
    {
        using var rig = await StartAsync();
        var record = await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "postgres", Settings = Json("""{"host":"h","database":"d","username":"u","password":"hunter2-hunter2"}""") });
        var info = await rig.Secrets.DescribeAsync("connection:main:password");
        Assert.True(info!.Managed);
        Assert.Null(info.Owner);
        Assert.Equal("hunter2-hunter2", rig.Secrets.Get("connection:main:password"));
        Assert.Equal(["password", "connectionString"], record.Secrets.Keys);
        Assert.Equal((true, (string?)null), record.Secrets["password"]);
        Assert.Equal((false, (string?)null), record.Secrets["connectionString"]);
        Assert.False(record.Settings.ContainsKey("password"));
        Assert.DoesNotContain("hunter2", record.ToJson().ToJsonString());
        Assert.Equal("Host=h;Port=5432;Database=d;Username=u;Password=hunter2-hunter2;SSL Mode=Disable", rig.Connections.Resolve("main")!.ConnectionString);
    }

    [Fact]
    public async Task GetAndListNeverIncludeASecretValue_AndTheFileHoldsNoPlainSecret_Mode0600()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "postgres", Settings = Json("""{"host":"h","database":"d","password":"hunter2-hunter2"}""") });
        Assert.DoesNotContain("hunter2", rig.Connections.Get("main")!.ToJson().ToJsonString());
        Assert.DoesNotContain("hunter2", string.Join("", rig.Connections.List().Items.Select(i => i.ToJson().ToJsonString())));
        var file = rig.Dir.File("connections.json");
        Assert.DoesNotContain("hunter2", File.ReadAllText(file));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    [Fact]
    public async Task TheFileIsTheOneNodeWrites_FormatItemsDefaultsUpgraded_InNodesKeyOrder()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "postgres", Description = "Orders", Settings = Json("""{"host":"h","database":"d","password":"hunter2-hunter2"}""") });
        var root = JsonNode.Parse(File.ReadAllText(rig.Dir.File("connections.json")))!.AsObject();
        Assert.Equal(["format", "items", "defaults", "upgraded"], root.Select(p => p.Key));
        Assert.Equal(1, root["format"]!.GetValue<int>());
        var item = root["items"]![0]!.AsObject();
        Assert.Equal(["name", "type", "kind", "description", "settings", "secrets", "version", "createdAt", "updatedAt"], item.Select(p => p.Key));
        Assert.Equal("""{"password":{}}""", item["secrets"]!.ToJsonString());
        Assert.Equal("""{"sql":"main"}""", root["defaults"]!.ToJsonString());
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$", item["createdAt"]!.GetValue<string>());
        Assert.EndsWith("\n", File.ReadAllText(rig.Dir.File("connections.json")));
    }

    [Fact]
    public async Task AFileNodeWroteIsReadBack_AndACorruptOneIsMovedAside()
    {
        using var rig = await StartAsync();
        var file = rig.Dir.File("other.json");
        File.WriteAllText(file, """{"format":1,"items":[{"name":"n","type":"redis","kind":"redis","settings":{"host":"r"},"secrets":{"password":{"secretRef":"shared:pw"}},"version":3,"createdAt":"2026-12-28T10:00:00.000Z","updatedAt":"2026-12-28T11:00:00.000Z","lastTest":{"ok":true,"at":"2026-12-28T11:30:00.000Z"}}],"defaults":{"redis":"n"},"upgraded":["databases"]}""");
        var doc = await new JsonFileConnectionStore(file).LoadAsync();
        Assert.Equal("n", doc.Items.Single().Name);
        Assert.Equal(3, doc.Items[0].Version);
        Assert.Equal("shared:pw", doc.Items[0].Secrets["password"]);
        Assert.True(doc.Items[0].LastTest!.Ok);
        Assert.Equal("n", doc.Defaults["redis"]);
        Assert.Equal(["databases"], doc.Upgraded);
        var bad = rig.Dir.File("bad.json");
        File.WriteAllText(bad, "{ not json");
        Assert.Empty((await new JsonFileConnectionStore(bad).LoadAsync()).Items);
        Assert.Single(Directory.GetFiles(rig.Dir.Path, "bad.json.corrupt-*"));
    }

    [Fact]
    public async Task Update_ASecretKeyLeftOutKeepsIt_NullClearsIt_SecretRefPointsAtASharedSecret()
    {
        using var rig = await StartAsync();
        await rig.Secrets.SetAsync("shared:pw", "shared-password-1");
        var created = await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "postgres", Settings = Json("""{"host":"h","database":"d","password":"first-password-1"}""") });
        var r = (await rig.Connections.UpdateAsync("main", null, Json("""{"host":"h2","password":"first-password-1"}"""), created.Version)).Record;
        Assert.Equal("h2", r.Settings["host"]!.GetValue<string>());
        Assert.Equal("first-password-1", rig.Secrets.Get("connection:main:password"));
        r = (await rig.Connections.UpdateAsync("main", null, Json("""{"password":{"secretRef":"shared:pw"}}"""), r.Version)).Record;
        Assert.Equal((true, "shared:pw"), r.Secrets["password"]);
        Assert.Null(await rig.Secrets.DescribeAsync("connection:main:password"));
        Assert.Contains("Password=shared-password-1", rig.Connections.Resolve("main")!.ConnectionString);
        r = (await rig.Connections.UpdateAsync("main", null, Json("""{"password":"second-password-2"}"""), r.Version)).Record;
        Assert.Equal((true, (string?)null), r.Secrets["password"]);
        Assert.Equal("second-password-2", rig.Secrets.Get("connection:main:password"));
        r = (await rig.Connections.UpdateAsync("main", null, Json("""{"password":null}"""), r.Version)).Record;
        Assert.Equal((false, (string?)null), r.Secrets["password"]);
        Assert.Null(await rig.Secrets.DescribeAsync("connection:main:password"));
    }

    [Fact]
    public async Task ASecretRefToAMissingSecretIsRefusedOnTheField()
    {
        using var rig = await StartAsync();
        var error = await ErrorOf(() => rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "postgres", Settings = Json("""{"host":"h","database":"d","password":{"secretRef":"nope"}}""") }));
        Assert.Equal("invalid", error.Code);
        Assert.Equal(["password"], error.Fields!.Keys);
        await rig.Secrets.SetAsync("managed-one", "value-value-1", CliSecretSetOptions.OwnedBy(null, null, managed: true));
        await rig.Secrets.SetAsync("owned-one", "value-value-2", CliSecretSetOptions.OwnedBy("weather"));
        foreach (var name in new[] { "managed-one", "owned-one" })
            Assert.Equal(["password"], (await ErrorOf(() => rig.Connections.CreateAsync(new CliConnectionInput
            {
                Name = "x" + name, Type = "postgres", Settings = Json("{\"host\":\"h\",\"database\":\"d\",\"password\":{\"secretRef\":\"" + name + "\"}}"),
            }))).Fields!.Keys);
    }

    [Fact]
    public async Task Delete_RemovesTheManagedSecrets()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput
        {
            Name = "main", Type = "postgres", Settings = Json("""{"host":"h","database":"d","password":"first-password-1","connectionString":"postgres://x:y@h/d"}"""),
        });
        Assert.Equal(2, (await rig.Secrets.ListAsync(new CliSecretFilter { Managed = true })).Total);
        Assert.True(await rig.Connections.DeleteAsync("main"));
        Assert.Equal(0, (await rig.Secrets.ListAsync(new CliSecretFilter { Managed = true })).Total);
        Assert.False(await rig.Connections.DeleteAsync("main"));
    }

    [Fact]
    public async Task AConnectionWhoseSecretIsUnreadableResolvesWithThatFieldEmpty()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "postgres", Settings = Json("""{"host":"h","database":"d","username":"u","password":"first-password-1"}""") });
        rig.Connections.Stop();
        rig.Secrets.Stop();
        // the same files, another master key
        var second = new CliSecrets(new CliSecretsOptions { Store = new JsonFileSecretStore(rig.Dir.File("secrets.json")), Keys = SecretsFixtures.KeysOf(2), Logger = new SecretsTestLogger() });
        await second.StartAsync();
        var b = new CliConnections(new CliConnectionsOptions { Store = new JsonFileConnectionStore(rig.Dir.File("connections.json")), Secrets = second, Logger = new SecretsTestLogger(), DataDir = rig.Dir.Path });
        await b.StartAsync();
        var resolved = b.Resolve("main")!;
        Assert.Equal("", resolved.Text("password"));
        Assert.Equal("Host=h;Port=5432;Database=d;Username=u;SSL Mode=Disable", resolved.ConnectionString);
        Assert.True(b.Get("main")!.Secrets["password"].IsSet);
        b.Stop();
        second.Stop();
    }

    // Records

    [Fact]
    public async Task ExpectedVersionMismatchIsVersionConflict_AMatchBumpsTheVersion()
    {
        using var rig = await StartAsync();
        var created = await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "sqlite", Settings = Json("""{"file":"a.db"}""") });
        Assert.Equal(1, created.Version);
        Assert.Equal("version_conflict", (await ErrorOf(() => rig.Connections.UpdateAsync("main", "x", [], 7))).Code);
        var (record, _) = await rig.Connections.UpdateAsync("main", "x", [], 1);
        Assert.Equal(2, record.Version);
        Assert.Equal("x", record.Description);
    }

    [Fact]
    public async Task DuplicateNamesAreExists_UnknownOnesNotFound_AnUnknownTypeInvalid()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "sqlite", Settings = Json("""{"file":"a.db"}""") });
        Assert.Equal("exists", (await ErrorOf(() => rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "sqlite", Settings = Json("""{"file":"a.db"}""") }))).Code);
        Assert.Equal("not_found", (await ErrorOf(() => rig.Connections.UpdateAsync("ghost", null, [], 1))).Code);
        var error = await ErrorOf(() => rig.Connections.CreateAsync(new CliConnectionInput { Name = "x", Type = "nonsense" }));
        Assert.Equal("invalid", error.Code);
        Assert.Contains("type", error.Fields!.Keys);
    }

    [Fact]
    public async Task DeleteInUseThrowsInUseWithTheUsers_ForceDeletes()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "sqlite", Settings = Json("""{"file":"a.db"}""") });
        rig.Connections.AddUsageProvider(name => name == "main" ? [new CliConnectionUse("source", Source: "orders")] : []);
        var error = await ErrorOf(() => rig.Connections.DeleteAsync("main"));
        Assert.Equal("in_use", error.Code);
        Assert.Equal("""[{"kind":"source","source":"orders"}]""", new JsonArray(error.UsedBy!.Select(u => (JsonNode?)u.ToJson()).ToArray()).ToJsonString());
        Assert.True(await rig.Connections.DeleteAsync("main", force: true));
    }

    [Fact]
    public async Task AnImplicitUse_AnEmptySettingFallingBackToTheDefault_DoesNotBlockDeleting()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "sqlite", Settings = Json("""{"file":"a.db"}""") });
        rig.Connections.AddUsageProvider(_ => [new CliConnectionUse("setting", Provider: "p", Section: "s", Key: "k", Implicit: true)]);
        Assert.True(await rig.Connections.DeleteAsync("main"));
    }

    [Fact]
    public async Task UpdateReportsTheUsersThatNeedARestart()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "sqlite", Settings = Json("""{"file":"a.db"}""") });
        rig.Connections.AddUsageProvider(_ => [new CliConnectionUse("setting", Provider: "a", Section: "s", Key: "k", RequiresRestart: true), new CliConnectionUse("source", Source: "x")]);
        var (_, restart) = await rig.Connections.UpdateAsync("main", null, Json("""{"file":"b.db"}"""), 1);
        Assert.Equal("""[{"kind":"setting","provider":"a","section":"s","key":"k","requiresRestart":true}]""", new JsonArray(restart.Select(u => (JsonNode?)u.ToJson()).ToArray()).ToJsonString());
    }

    [Fact]
    public async Task CodeAndPluginRecordsAreReadOnly_InMemoryOnly_AndListedWithTheirOrigin()
    {
        using var rig = await StartAsync();
        rig.Connections.RegisterExternal("legacy", "postgres", "sql", CliConnectionOrigins.Plugin, opaque: true);
        rig.Connections.RegisterExternal("host", "redis", "redis", CliConnectionOrigins.Code, settings: Json("""{"host":"cache","password":"plain-literal-1"}"""));
        Assert.Equal("plugin", rig.Connections.Get("legacy")!.Origin);
        Assert.True(rig.Connections.Get("legacy")!.Opaque);
        Assert.Empty(rig.Connections.Get("legacy")!.Settings);
        Assert.Equal("code", rig.Connections.Get("host")!.Origin);
        Assert.True(rig.Connections.Get("host")!.Secrets["password"].IsSet);
        Assert.DoesNotContain("plain-literal-1", rig.Connections.Get("host")!.ToJson().ToJsonString());
        Assert.Equal("read_only_origin", (await ErrorOf(() => rig.Connections.UpdateAsync("legacy", null, [], 1))).Code);
        Assert.Equal("read_only_origin", (await ErrorOf(() => rig.Connections.DeleteAsync("host"))).Code);
        Assert.Equal("exists", (await ErrorOf(() => rig.Connections.CreateAsync(new CliConnectionInput { Name = "legacy", Type = "sqlite", Settings = Json("""{"file":"a.db"}""") }))).Code);
        Assert.Equal("cache:6379,password=plain-literal-1,defaultDatabase=0", rig.Connections.Resolve("host")!.ConnectionString);
        Assert.False(File.Exists(rig.Dir.File("connections.json")));
    }

    [Fact]
    public async Task ResolveOfAnOpaqueRecordHasNoConnectionString()
    {
        using var rig = await StartAsync();
        rig.Connections.RegisterExternal("legacy", "postgres", "sql", CliConnectionOrigins.Plugin, opaque: true);
        var resolved = rig.Connections.Resolve("legacy")!;
        Assert.True(resolved.Opaque);
        Assert.Equal(("legacy", "postgres", "sql"), (resolved.Name, resolved.Type, resolved.Kind));
        Assert.Null(resolved.ConnectionString);
    }

    [Fact]
    public async Task Resolve_NoneIsNothing_AnEmptyNameTheDefaultOfTheKind_KindAndTypesFilter()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "postgres", Settings = Json("""{"host":"h","database":"d"}""") });
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "cache", Type = "redis", Settings = Json("""{"host":"r"}""") });
        Assert.Null(rig.Connections.Resolve("none"));
        Assert.Equal("main", rig.Connections.Resolve("", "sql")!.Name);
        Assert.Equal("cache", rig.Connections.Resolve(null, "redis")!.Name);
        Assert.Null(rig.Connections.Resolve("", "mongodb"));
        Assert.Null(rig.Connections.Resolve("main", "redis"));
        Assert.Null(rig.Connections.Resolve("main", types: ["mysql"]));
        Assert.Equal("cache", rig.Connections.Resolve("", types: ["redis"])!.Name);
        Assert.Null(rig.Connections.Resolve("ghost"));
    }

    [Fact]
    public async Task TheSqliteFileResolvesUnderDataDirConnections_TheCoreMakesTheFolderButNeverTheFile()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "local", Type = "sqlite", Settings = Json("""{"file":"app.db"}""") });
        Assert.Equal($"Data Source={Path.Combine(rig.Dir.Path, "connections", "app.db")}", rig.Connections.Resolve("local")!.ConnectionString);
        Assert.True(Directory.Exists(Path.Combine(rig.Dir.Path, "connections")));
        Assert.False(File.Exists(Path.Combine(rig.Dir.Path, "connections", "app.db")));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(rig.Dir.Path, "connections")));
    }

    [Fact]
    public async Task ListFiltersByKindTypeAndTextAndPages()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "a-main", Type = "postgres", Description = "Orders", Settings = Json("""{"host":"h","database":"d"}""") });
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "b-cache", Type = "redis", Settings = Json("""{"host":"r"}""") });
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "c-more", Type = "postgres", Settings = Json("""{"host":"h","database":"d"}""") });
        Assert.Equal(2, rig.Connections.List(kind: "sql").Total);
        Assert.Equal(["b-cache"], rig.Connections.List(type: "redis").Items.Select(i => i.Name));
        Assert.Equal(["a-main"], rig.Connections.List(q: "orders").Items.Select(i => i.Name));
        var page = rig.Connections.List(page: 2, size: 2);
        Assert.Equal(3, page.Total);
        Assert.Equal(["c-more"], page.Items.Select(i => i.Name));
        Assert.True(rig.Connections.List().Items[0].IsDefault);
    }

    [Fact]
    public async Task ChangesAreAnnouncedToListeners_AndPublishedForTheOtherCopies()
    {
        using var rig = await StartAsync();
        var seen = new List<string>();
        var off = rig.Connections.OnChange((name, change) => seen.Add($"{name}:{change}"));
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "a", Type = "sqlite", Settings = Json("""{"file":"a.db"}""") });
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "b", Type = "sqlite", Settings = Json("""{"file":"b.db"}""") });
        await rig.Connections.UpdateAsync("a", "x", [], 1);
        await rig.Connections.SetDefaultAsync("b");
        await rig.Connections.DeleteAsync("a");
        off.Dispose();
        await rig.Connections.DeleteAsync("b");
        Assert.Equal(["a:created", "a:default", "b:created", "a:updated", "b:default", "a:deleted"], seen);
        Assert.Equal(["a:created", "a:default", "b:created", "a:updated", "b:default", "a:deleted", "b:deleted"], rig.Published.Select(p => $"{p.Name}:{p.Change}"));
    }

    [Fact]
    public async Task TheStoreKeepsUpgradedIds()
    {
        using var rig = await StartAsync();
        Assert.Empty(rig.Connections.Upgraded());
        await rig.Connections.MarkUpgradedAsync("databases");
        await rig.Connections.MarkUpgradedAsync("databases");
        Assert.Equal(["databases"], rig.Connections.Upgraded());
        var again = new CliConnections(new CliConnectionsOptions { Store = new JsonFileConnectionStore(rig.Dir.File("connections.json")), Secrets = rig.Secrets, Logger = new SecretsTestLogger(), DataDir = rig.Dir.Path });
        await again.StartAsync();
        Assert.Equal(["databases"], again.Upgraded());
    }

    [Fact]
    public async Task AnElasticsearchNodeWithCredentials_MovesThemToTheFields_TheNodeKeepsNoSecret()
    {
        using var rig = await StartAsync();
        var record = await rig.Connections.CreateAsync(new CliConnectionInput { Name = "es", Type = "elasticsearch", Settings = Json("""{"node":"https://elastic:old-password@es.example.com:9200"}""") });
        Assert.Equal("https://es.example.com:9200", record.Settings["node"]!.GetValue<string>());
        Assert.Equal("elastic", record.Settings["username"]!.GetValue<string>());
        Assert.True(record.Secrets["password"].IsSet);
        Assert.Equal("old-password", rig.Secrets.Get("connection:es:password"));
        Assert.Equal("https://es.example.com:9200", rig.Connections.Resolve("es")!.ConnectionString);
        Assert.DoesNotContain("old-password", File.ReadAllText(rig.Dir.File("connections.json")));
    }

    // Testing

    [Fact]
    public async Task Testing_UsesTheRegisteredTester_AddsLatencyAndKeepsLastTest()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "postgres", Settings = Json("""{"host":"h","database":"d","password":"first-password-1"}""") });
        CliResolvedConnection? seen = null;
        rig.Connections.AddTester("postgres", c =>
        {
            seen = c;
            return Task.FromResult(new CliConnectionTestOutcome(true, ServerVersion: "16.1"));
        });
        var result = await rig.Connections.TestAsync("main");
        Assert.True(result.Ok);
        Assert.Equal("16.1", result.ServerVersion);
        Assert.True(result.LatencyMs >= 0);
        Assert.Equal("main", seen!.Name);
        Assert.Equal("Host=h;Port=5432;Database=d;Password=first-password-1;SSL Mode=Disable", seen.ConnectionString);
        Assert.True(rig.Connections.Get("main")!.LastTest!.Ok);
        Assert.True(rig.Connections.Testable("postgres"));
        Assert.False(rig.Connections.Testable("mysql"));
        Assert.Throws<InvalidOperationException>(() => rig.Connections.AddTester("postgres", _ => Task.FromResult(new CliConnectionTestOutcome(true))));
    }

    [Fact]
    public async Task Testing_FallsBackToTcpReachabilityWithLevelReachable()
    {
        using var rig = await StartAsync();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var result = await rig.Connections.TestAsync("redis", Json($$"""{"host":"127.0.0.1","port":{{port}}}"""));
            Assert.True(result.Ok);
            Assert.Equal("reachable", result.Level);
            Assert.Contains("sign-in was not checked", result.Message);
            var closed = await rig.Connections.TestAsync("redis", Json("""{"host":"127.0.0.1","port":1}"""));
            Assert.False(closed.Ok);
            Assert.Null(closed.Level);
            Assert.Contains("connection refused (127.0.0.1:1)", closed.Message);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Testing_AFailureMessageIsScrubbed_NoPassword_RawOrPercentEncoded()
    {
        using var rig = await StartAsync();
        const string password = "p@ss:w/rd?#%";
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "postgres", Settings = Json($$"""{"host":"h","database":"d","username":"u","password":"{{password}}"}""") });
        rig.Connections.AddTester("postgres", c => throw new InvalidOperationException($"connect failed for {c.ConnectionString} with password={password} and {Uri.EscapeDataString(password)} and {password}"));
        var result = await rig.Connections.TestAsync("main");
        Assert.False(result.Ok);
        Assert.DoesNotContain(password, result.Message);
        Assert.DoesNotContain(Uri.EscapeDataString(password), result.Message);
        Assert.Contains("connect failed", result.Message);
        Assert.DoesNotContain(password, rig.Connections.Get("main")!.LastTest!.Message);
    }

    [Fact]
    public async Task Testing_StopsAtTheTimeLimit()
    {
        using var rig = await StartAsync(testTimeout: TimeSpan.FromMilliseconds(200));
        rig.Connections.AddTester("redis", _ => new TaskCompletionSource<CliConnectionTestOutcome>().Task);
        var started = DateTime.UtcNow;
        var result = await rig.Connections.TestAsync("redis", Json("""{"host":"h"}"""));
        Assert.False(result.Ok);
        Assert.Contains("time", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Testing_AnUnsavedBodyWithANameTakesTheSecretsItLeavesOutFromTheStoredRecord()
    {
        using var rig = await StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "postgres", Settings = Json("""{"host":"h","database":"d","username":"u","password":"first-password-1"}""") });
        var seen = "";
        rig.Connections.AddTester("postgres", c =>
        {
            seen = c.ConnectionString ?? "";
            return Task.FromResult(new CliConnectionTestOutcome(true));
        });
        await rig.Connections.TestAsync("postgres", Json("""{"host":"other","database":"d","username":"u","password":"first-password-1"}"""), "main");
        Assert.Equal("Host=other;Port=5432;Database=d;Username=u;Password=first-password-1;SSL Mode=Disable", seen);
        Assert.Equal("h", rig.Connections.Get("main")!.Settings["host"]!.GetValue<string>());
        Assert.Equal("invalid", (await ErrorOf(() => rig.Connections.TestAsync("postgres", Json("""{"host":"h"}"""), null))).Code);
    }

    [Fact]
    public async Task Testing_AnOpaqueConnectionWithNoTesterSaysSoInsteadOfGuessing()
    {
        using var rig = await StartAsync();
        rig.Connections.RegisterExternal("legacy", "postgres", "sql", CliConnectionOrigins.Plugin, opaque: true);
        var result = await rig.Connections.TestAsync("legacy");
        Assert.False(result.Ok);
        Assert.Matches("(?i)cannot be tested|no tester", result.Message);
    }

    [Fact]
    public async Task ConnectionErrorsAreDescribedInASentence_NeverWithTheConnectionString()
    {
        var target = new CliConnectionTarget("db.example.com", 5432, "app");
        Assert.Equal("connection refused (db.example.com:5432)", CliConnectionTesting.DescribeConnectionError(new SocketException((int)SocketError.ConnectionRefused), target));
        Assert.Equal("host not found (db.example.com)", CliConnectionTesting.DescribeConnectionError(new SocketException((int)SocketError.HostNotFound), target));
        Assert.Equal("host unreachable (db.example.com:5432)", CliConnectionTesting.DescribeConnectionError(new SocketException((int)SocketError.HostUnreachable), target));
        Assert.Equal("timed out after 5 s", CliConnectionTesting.DescribeConnectionError(new TimeoutException(), target, 5));
        Assert.Equal("authentication failed for user app", CliConnectionTesting.DescribeConnectionError(new Exception("password authentication failed for user \"app\""), target));
        Assert.Equal("authentication failed", CliConnectionTesting.DescribeConnectionError(new Exception("Login failed"), null));
        Assert.Equal("the connection could not be opened", CliConnectionTesting.DescribeConnectionError(new Exception(""), target));
        var aggregate = new AggregateException(new SocketException((int)SocketError.ConnectionRefused));
        Assert.Equal("connection refused (db.example.com:5432)", CliConnectionTesting.DescribeConnectionError(aggregate, target));
        await Task.CompletedTask;
    }

    // Two copies over one shared settings store

    [Fact]
    public async Task TwoCopiesOverOneSharedSettingsStore_AConnectionAndItsSecretWrittenOnOneAreUsableOnTheOtherAfterRefresh()
    {
        var shared = new InMemoryConfigStore();
        var dir = new SecretsTempDir();
        try
        {
            async Task<(CliSecrets Secrets, CliConnections Connections)> Copy()
            {
                var secrets = new CliSecrets(new CliSecretsOptions { Store = new ConfigStoreSecretStore(shared), Keys = SecretsFixtures.KeysOf(1), Logger = new SecretsTestLogger() });
                await secrets.StartAsync();
                var connections = new CliConnections(new CliConnectionsOptions { Store = new ConfigStoreConnectionStore(shared), Secrets = secrets, Logger = new SecretsTestLogger(), DataDir = dir.Path });
                await connections.StartAsync();
                return (secrets, connections);
            }
            var a = await Copy();
            var b = await Copy();
            var changes = new List<string>();
            b.Connections.OnChange((name, change) => changes.Add($"{name}:{change}"));
            await a.Connections.CreateAsync(new CliConnectionInput { Name = "main", Type = "postgres", Settings = Json("""{"host":"h","database":"d","username":"u","password":"first-password-1"}""") });
            Assert.Null(b.Connections.Get("main"));
            await b.Secrets.RefreshAsync();
            await b.Connections.RefreshAsync();
            Assert.True(b.Connections.Get("main")!.IsDefault);
            Assert.Equal("Host=h;Port=5432;Database=d;Username=u;Password=first-password-1;SSL Mode=Disable", b.Connections.Resolve("main")!.ConnectionString);
            Assert.Equal(["main:created", "main:default"], changes);
            await a.Connections.UpdateAsync("main", null, Json("""{"host":"h2","password":"first-password-1"}"""), 1);
            await a.Connections.DeleteAsync("main");
            await b.Connections.RefreshAsync();
            Assert.Null(b.Connections.Get("main"));
            Assert.Equal(["main:created", "main:default", "main:deleted"], changes);
            Assert.Null(b.Connections.DefaultOf("sql"));
            a.Connections.Stop(); b.Connections.Stop(); a.Secrets.Stop(); b.Secrets.Stop();
        }
        finally { dir.Dispose(); }
    }
}
