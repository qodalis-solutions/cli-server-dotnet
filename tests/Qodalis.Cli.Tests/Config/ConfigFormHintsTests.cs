using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Config;

namespace Qodalis.Cli.Tests.Config;

/// <summary>Form hints on setting definitions: visibleWhen and required, rows (items), the connection type's syntax, and entries without hints
/// (the counterpart of cli-server-node <c>config-form-hints.test.ts</c>).</summary>
public class ConfigFormHintsTests
{
    private static readonly CliConfigContext Ctx = CliConfigContext.For(null, "api");

    private static List<CliConfigSettingDefinition> Hosts() =>
    [
        new() { Key = "name", Type = "string", Required = true, Validation = new() { Min = 2, Pattern = "^[a-z]+$" } },
        new() { Key = "endpoint", Type = "url" },
        new() { Key = "tlsVerify", Type = "boolean", Default = JsonValue.Create(true) },
    ];

    private sealed class Rig
    {
        public required CliStoredConfigProvider Provider { get; init; }
        public required CliConfigService Service { get; init; }

        public Task<CliConfigUpdateResponse> Update(string json) =>
            Service.UpdateAsync("hints", "main", new CliConfigUpdateRequest { Changes = ConfigStoreContractTests.C(json) }, Ctx);

        public async Task<Dictionary<string, CliConfigEntryView>> Entries() =>
            (await Service.GetAsync("hints", Ctx)).Sections[0].Entries.ToDictionary(e => e.Key);
    }

    private static async Task<Rig> MakeAsync(params CliConfigSettingDefinition[] settings)
    {
        var registry = new CliConfigRegistry(new InMemoryConfigStore());
        var provider = new CliStoredConfigProvider(new CliStoredConfigProviderOptions { Id = "hints", Title = "Hints", Sections = [new() { Id = "main", Settings = [.. settings] }] });
        registry.Add(provider);
        registry.Start();
        await registry.ReadyAsync();
        return new Rig { Provider = provider, Service = new CliConfigService(registry) };
    }

    public static IEnumerable<object[]> Conditions() =>
    [
        ["equals", new CliConfigVisibleWhen { Key = "mode", EqualsValue = JsonValue.Create("remote") }, "\"remote\"", "\"local\""],
        ["in", new CliConfigVisibleWhen { Key = "mode", In = [JsonValue.Create("remote"), JsonValue.Create("proxy")] }, "\"proxy\"", "\"local\""],
        ["notEmpty", new CliConfigVisibleWhen { Key = "mode", NotEmpty = true }, "\"x\"", "\"\""],
        ["startsWith", new CliConfigVisibleWhen { Key = "mode", StartsWith = ["tcp://", "https://"] }, "\"https://a\"", "\"ftp://a\""],
        ["anyOf", new CliConfigVisibleWhen { Key = "mode", AnyOf = [new() { Key = "mode", EqualsValue = JsonValue.Create("a") }, new() { Key = "mode", EqualsValue = JsonValue.Create("b") }] }, "\"b\"", "\"c\""],
    ];

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task ARequiredSettingHiddenByACondition_IsNotInMissing(string name, CliConfigVisibleWhen when, string shown, string hidden)
    {
        _ = name;
        var r = await MakeAsync(
            new() { Key = "mode", Type = "string", Default = JsonNode.Parse(hidden) },
            new() { Key = "token", Type = "string", Required = true, VisibleWhen = when });
        Assert.Empty(r.Provider.Missing());
        await r.Update($$"""{"mode":{{shown}}}""");
        Assert.Equal(["main.token"], r.Provider.Missing());
        await r.Update(hidden == "\"\"" ? """{"mode":null}""" : $$"""{"mode":{{hidden}}}""");
        Assert.Empty(r.Provider.Missing());
    }

    [Fact]
    public async Task AHiddenSetting_KeepsItsStoredValueOnAnUpdateOfAnotherKey()
    {
        var r = await MakeAsync(
            new() { Key = "mode", Type = "string", Default = JsonValue.Create("remote") },
            new() { Key = "token", Type = "string", VisibleWhen = new() { Key = "mode", EqualsValue = JsonValue.Create("remote") } });
        await r.Update("""{"token":"abc"}""");
        await r.Update("""{"mode":"local"}""");
        Assert.Equal("abc", r.Provider.GetValue("main", "token")!.GetValue<string>());
        Assert.Equal("""{"key":"mode","equals":"remote"}""", JsonSerializer.SerializeToNode((await r.Entries())["token"].VisibleWhen)!.ToJsonString());
    }

    private static CliConfigSettingDefinition List() => new() { Key = "hosts", Type = "json", Items = new() { Fields = Hosts() } };
    private static CliConfigSettingDefinition Keyed() => new() { Key = "byName", Type = "json", Items = new() { Fields = Hosts(), KeyField = "name" } };

    private static async Task<CliConfigException> Refused(Rig r, string json) => await Assert.ThrowsAsync<CliConfigException>(() => r.Update(json));

    [Fact]
    public async Task ItemsArray_WhoseRowBreaksAField_IsRefusedWithTheRowIndexAndKey_AValidOneIsStoredUnchanged()
    {
        var r = await MakeAsync(List());
        var err = await Refused(r, """{"hosts":[{"name":"main","endpoint":"https://a.example"},{"name":"B"}]}""");
        Assert.Equal(400, err.Status);
        Assert.StartsWith("[1].name: ", err.Errors!["hosts"]);
        Assert.Equal("[0].name: is required", (await Refused(r, """{"hosts":[{"endpoint":"https://a.example"}]}""")).Errors!["hosts"]);
        Assert.Equal("[0].nope: unknown field", (await Refused(r, """{"hosts":[{"name":"ab","nope":1}]}""")).Errors!["hosts"]);
        Assert.Equal("must be a list of rows", (await Refused(r, """{"hosts":"x"}""")).Errors!["hosts"]);
        const string rows = """[{"name":"main","endpoint":"https://a.example","tlsVerify":false},{"name":"other"}]""";
        await r.Update($$"""{"hosts":{{rows}}}""");
        Assert.Equal(JsonNode.Parse(rows)!.ToJsonString(), r.Provider.GetValue("main", "hosts")!.ToJsonString());
    }

    [Fact]
    public async Task WithKeyField_AnObjectKeyedByThatFieldIsAccepted_AndARowWhoseKeyDiffersIsRefused()
    {
        var r = await MakeAsync(Keyed());
        const string ok = """{"main":{"endpoint":"https://a.example"},"other":{"name":"other","tlsVerify":false}}""";
        await r.Update($$"""{"byName":{{ok}}}""");
        Assert.Equal(JsonNode.Parse(ok)!.ToJsonString(), r.Provider.GetValue("main", "byName")!.ToJsonString());
        Assert.Equal("[main].name: must equal the key 'main'", (await Refused(r, """{"byName":{"main":{"name":"other"}}}""")).Errors!["byName"]);
        Assert.StartsWith("[X!].name: ", (await Refused(r, """{"byName":{"X!":{}}}""")).Errors!["byName"]);
        Assert.Equal("must be an object keyed by name", (await Refused(r, """{"byName":[]}""")).Errors!["byName"]);
    }

    [Fact]
    public async Task TheEntryCarriesTheFieldsAsData()
    {
        var r = await MakeAsync(new CliConfigSettingDefinition
        {
            Key = "hosts", Type = "json",
            Items = new() { Fields = [new() { Key = "name", Type = "string", Required = true, Validate = _ => null, Apply = _ => { } }] },
        });
        var entry = (await r.Entries())["hosts"];
        var json = JsonSerializer.SerializeToNode(entry)!.AsObject();
        var field = json["items"]!["fields"]![0]!.AsObject();
        Assert.Equal("name", field["key"]!.GetValue<string>());
        Assert.True(field["required"]!.GetValue<bool>());
        Assert.DoesNotContain("validate", field.Select(p => p.Key.ToLowerInvariant()));
        Assert.DoesNotContain("apply", field.Select(p => p.Key.ToLowerInvariant()));
    }

    [Fact]
    public async Task PlaceholderUnitGroupAndAdvanced_ReachTheApi_ASettingWithoutThemHasNoneOfThoseKeys()
    {
        var r = await MakeAsync(
            new() { Key = "a", Type = "number", Placeholder = "30", Unit = "days", Group = "Limits", Advanced = true },
            new() { Key = "b", Type = "number" });
        var e = await r.Entries();
        var a = JsonSerializer.SerializeToNode(e["a"])!.AsObject();
        Assert.Equal(["30", "days", "Limits"], [a["placeholder"]!.GetValue<string>(), a["unit"]!.GetValue<string>(), a["group"]!.GetValue<string>()]);
        Assert.True(a["advanced"]!.GetValue<bool>());
        var b = JsonSerializer.SerializeToNode(e["b"])!.AsObject();
        foreach (var key in new[] { "placeholder", "unit", "group", "advanced", "visibleWhen", "items", "choices", "connection", "resolved", "secretRef" })
            Assert.False(b.ContainsKey(key), key);
    }

    [Fact]
    public void TypeConnection_AcceptsEmptyAndANameAndNone_OptionalOrNot()
    {
        static string? Check(CliConfigConnectionDeclaration declaration, JsonNode? value) =>
            CliConfigValues.Validate(CliConfigEntryTypes.Connection, null, null, value, declaration);
        var required = new CliConfigConnectionDeclaration { Kind = "sql" };
        var optional = new CliConfigConnectionDeclaration { Optional = true };
        foreach (var value in new[] { "", "main", "db-1.prod_a" }) Assert.Null(Check(required, JsonValue.Create(value)));
        Assert.Null(Check(optional, JsonValue.Create("none")));
        // none is a value of every connection setting (spec 2x), optional or not
        Assert.Null(Check(required, JsonValue.Create("none")));
        Assert.Contains("connection name", Check(required, JsonValue.Create("default")));
        foreach (var bad in new[] { "-x", "has space", new string('x', 65), "a/b" }) Assert.Contains("connection name", Check(required, JsonValue.Create(bad)));
        Assert.Equal("must be a connection name", Check(required, JsonValue.Create(5)));
    }

    private sealed class FakeHook : ICliConfigConnectionHook
    {
        public Task<string?> CheckAsync(CliConfigConnectionDeclaration declaration, string value) =>
            Task.FromResult<string?>(value is "main" or "" ? null : $"no connection {value}");

        public CliConfigResolvedConnection? Resolve(CliConfigConnectionDeclaration declaration, string value) =>
            value == "main" ? new CliConfigResolvedConnection("main", "postgres", false) : null;
    }

    [Fact]
    public async Task TheTypeIsCheckedByTheConnectionsHookWhenOneIsSet_AndGetsResolvedInTheEntry()
    {
        var registry = new CliConfigRegistry(new InMemoryConfigStore());
        registry.Add(new CliStoredConfigProvider(new CliStoredConfigProviderOptions
        {
            Id = "conn", Title = "Conn", Sections = [new() { Id = "main", Settings = [new() { Key = "db", Type = "connection", Connection = new() { Kind = "sql" } }] }],
        }));
        registry.Start();
        await registry.ReadyAsync();
        var service = new CliConfigService(registry) { Connections = () => new FakeHook() };
        var err = await Assert.ThrowsAsync<CliConfigException>(() => service.UpdateAsync("conn", "main", new CliConfigUpdateRequest { Changes = ConfigStoreContractTests.C("""{"db":"ghost"}""") }, Ctx));
        Assert.Equal("no connection ghost", err.Errors!["db"]);
        await service.UpdateAsync("conn", "main", new CliConfigUpdateRequest { Changes = ConfigStoreContractTests.C("""{"db":"main"}""") }, Ctx);
        var entry = (await service.GetAsync("conn", Ctx)).Sections[0].Entries[0];
        Assert.Equal("""{"name":"main","type":"postgres","isDefault":false}""", JsonSerializer.SerializeToNode(entry)!["resolved"]!.ToJsonString());
        // an empty value resolves to nothing known: "resolved": null is present
        await service.UpdateAsync("conn", "main", new CliConfigUpdateRequest { Changes = ConfigStoreContractTests.C("""{"db":""}""") }, Ctx);
        var empty = JsonSerializer.SerializeToNode((await service.GetAsync("conn", Ctx)).Sections[0].Entries[0])!.AsObject();
        Assert.True(empty.ContainsKey("resolved"));
        Assert.Null(empty["resolved"]);
    }
}
