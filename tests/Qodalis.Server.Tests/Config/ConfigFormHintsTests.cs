using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Config;

namespace Qodalis.Server.Tests.Config;

/// <summary>Form hints on setting definitions: visibleWhen and required, rows (items), the connection type's syntax, and entries without hints
/// (the counterpart of server-node <c>config-form-hints.test.ts</c>).</summary>
public class ConfigFormHintsTests
{
    private static readonly QdConfigContext Ctx = QdConfigContext.For(null, "api");

    private static List<QdConfigSettingDefinition> Hosts() =>
    [
        new() { Key = "name", Type = "string", Required = true, Validation = new() { Min = 2, Pattern = "^[a-z]+$" } },
        new() { Key = "endpoint", Type = "url" },
        new() { Key = "tlsVerify", Type = "boolean", Default = JsonValue.Create(true) },
    ];

    private sealed class Rig
    {
        public required QdStoredConfigProvider Provider { get; init; }
        public required QdConfigService Service { get; init; }

        public Task<QdConfigUpdateResponse> Update(string json) =>
            Service.UpdateAsync("hints", "main", new QdConfigUpdateRequest { Changes = ConfigStoreContractTests.C(json) }, Ctx);

        public async Task<Dictionary<string, QdConfigEntryView>> Entries() =>
            (await Service.GetAsync("hints", Ctx)).Sections[0].Entries.ToDictionary(e => e.Key);
    }

    private static async Task<Rig> MakeAsync(params QdConfigSettingDefinition[] settings)
    {
        var registry = new QdConfigRegistry(new InMemoryConfigStore());
        var provider = new QdStoredConfigProvider(new QdStoredConfigProviderOptions { Id = "hints", Title = "Hints", Sections = [new() { Id = "main", Settings = [.. settings] }] });
        registry.Add(provider);
        registry.Start();
        await registry.ReadyAsync();
        return new Rig { Provider = provider, Service = new QdConfigService(registry) };
    }

    public static IEnumerable<object[]> Conditions() =>
    [
        ["equals", new QdConfigVisibleWhen { Key = "mode", EqualsValue = JsonValue.Create("remote") }, "\"remote\"", "\"local\""],
        ["in", new QdConfigVisibleWhen { Key = "mode", In = [JsonValue.Create("remote"), JsonValue.Create("proxy")] }, "\"proxy\"", "\"local\""],
        ["notEmpty", new QdConfigVisibleWhen { Key = "mode", NotEmpty = true }, "\"x\"", "\"\""],
        ["startsWith", new QdConfigVisibleWhen { Key = "mode", StartsWith = ["tcp://", "https://"] }, "\"https://a\"", "\"ftp://a\""],
        ["anyOf", new QdConfigVisibleWhen { Key = "mode", AnyOf = [new() { Key = "mode", EqualsValue = JsonValue.Create("a") }, new() { Key = "mode", EqualsValue = JsonValue.Create("b") }] }, "\"b\"", "\"c\""],
    ];

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task ARequiredSettingHiddenByACondition_IsNotInMissing(string name, QdConfigVisibleWhen when, string shown, string hidden)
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

    private static QdConfigSettingDefinition List() => new() { Key = "hosts", Type = "json", Items = new() { Fields = Hosts() } };
    private static QdConfigSettingDefinition Keyed() => new() { Key = "byName", Type = "json", Items = new() { Fields = Hosts(), KeyField = "name" } };

    private static async Task<QdConfigException> Refused(Rig r, string json) => await Assert.ThrowsAsync<QdConfigException>(() => r.Update(json));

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
        var r = await MakeAsync(new QdConfigSettingDefinition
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
        static string? Check(QdConfigConnectionDeclaration declaration, JsonNode? value) =>
            QdConfigValues.Validate(QdConfigEntryTypes.Connection, null, null, value, declaration);
        var required = new QdConfigConnectionDeclaration { Kind = "sql" };
        var optional = new QdConfigConnectionDeclaration { Optional = true };
        foreach (var value in new[] { "", "main", "db-1.prod_a" }) Assert.Null(Check(required, JsonValue.Create(value)));
        Assert.Null(Check(optional, JsonValue.Create("none")));
        // none is a value of every connection setting (spec 2x), optional or not
        Assert.Null(Check(required, JsonValue.Create("none")));
        Assert.Contains("connection name", Check(required, JsonValue.Create("default")));
        foreach (var bad in new[] { "-x", "has space", new string('x', 65), "a/b" }) Assert.Contains("connection name", Check(required, JsonValue.Create(bad)));
        Assert.Equal("must be a connection name", Check(required, JsonValue.Create(5)));
    }

    private sealed class FakeHook : IQdConfigConnectionHook
    {
        public Task<string?> CheckAsync(QdConfigConnectionDeclaration declaration, string value) =>
            Task.FromResult<string?>(value is "main" or "" ? null : $"no connection {value}");

        public QdConfigResolvedConnection? Resolve(QdConfigConnectionDeclaration declaration, string value) =>
            value == "main" ? new QdConfigResolvedConnection("main", "postgres", false) : null;
    }

    [Fact]
    public async Task TheTypeIsCheckedByTheConnectionsHookWhenOneIsSet_AndGetsResolvedInTheEntry()
    {
        var registry = new QdConfigRegistry(new InMemoryConfigStore());
        registry.Add(new QdStoredConfigProvider(new QdStoredConfigProviderOptions
        {
            Id = "conn", Title = "Conn", Sections = [new() { Id = "main", Settings = [new() { Key = "db", Type = "connection", Connection = new() { Kind = "sql" } }] }],
        }));
        registry.Start();
        await registry.ReadyAsync();
        var service = new QdConfigService(registry) { Connections = () => new FakeHook() };
        var err = await Assert.ThrowsAsync<QdConfigException>(() => service.UpdateAsync("conn", "main", new QdConfigUpdateRequest { Changes = ConfigStoreContractTests.C("""{"db":"ghost"}""") }, Ctx));
        Assert.Equal("no connection ghost", err.Errors!["db"]);
        await service.UpdateAsync("conn", "main", new QdConfigUpdateRequest { Changes = ConfigStoreContractTests.C("""{"db":"main"}""") }, Ctx);
        var entry = (await service.GetAsync("conn", Ctx)).Sections[0].Entries[0];
        Assert.Equal("""{"name":"main","type":"postgres","isDefault":false}""", JsonSerializer.SerializeToNode(entry)!["resolved"]!.ToJsonString());
        // an empty value resolves to nothing known: "resolved": null is present
        await service.UpdateAsync("conn", "main", new QdConfigUpdateRequest { Changes = ConfigStoreContractTests.C("""{"db":""}""") }, Ctx);
        var empty = JsonSerializer.SerializeToNode((await service.GetAsync("conn", Ctx)).Sections[0].Entries[0])!.AsObject();
        Assert.True(empty.ContainsKey("resolved"));
        Assert.Null(empty["resolved"]);
    }
}
