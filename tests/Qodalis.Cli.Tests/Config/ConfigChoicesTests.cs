using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Secrets;

namespace Qodalis.Cli.Tests.Config;

/// <summary>Choice providers: the route, the 50 cap, validation of a setting against its provider, the core providers and the hints in the entry
/// (the counterpart of cli-server-node <c>config-choices.test.ts</c>).</summary>
public sealed class ConfigChoicesTests : IAsyncLifetime
{
    private const string V1 = "/api/v1/qcli";
    private static readonly CliConfigChoice[] Colors =
    [
        new() { Value = "red", Label = "Red", Badge = "warm" },
        new() { Value = "green", Label = "Green" },
        new() { Value = "blue", Label = "Blue sky" },
    ];

    private readonly List<(string? Q, Dictionary<string, string> Params)> _seen = [];
    private ConfigTestHost _host = null!;
    private CliBuilder _cli = null!;
    private SecretsTempDir _dir = null!;

    private static List<CliConfigSettingDefinition> Definitions() =>
    [
        new() { Key = "color", Type = "string", Choices = new() { Provider = "colors" }, Placeholder = "red", Unit = "x", Group = "Look", Advanced = true },
        new() { Key = "palette", Type = "string[]", Choices = new() { Provider = "colors" } },
        new() { Key = "free", Type = "string[]", Choices = new() { Provider = "colors", AllowCustom = true } },
        new() { Key = "plain", Type = "string" },
        new() { Key = "db", Type = "connection", Connection = new() { Kind = "sql", Optional = true } },
    ];

    public async Task InitializeAsync()
    {
        _dir = new SecretsTempDir();
        _host = await ConfigTestHost.StartAsync(cli =>
        {
            _cli = cli;
            cli.ConfigureServerPlugins(o => o.DataDir = _dir.Path);
            cli.AddChoiceProvider("colors", request =>
            {
                lock (_seen) _seen.Add((request.Q, new Dictionary<string, string>(request.Params)));
                return Colors;
            });
            cli.AddChoiceProvider("many", _ => Enumerable.Range(0, 450).Select(i => new CliConfigChoice { Value = $"item-{i}" }).ToList());
            cli.AddChoiceProvider("secret-colors", _ => Colors, new CliChoiceProviderOptions { Permission = ["paint:see"] });
            cli.AddChoiceProvider("wide", _ => Enumerable.Range(0, 450).Select(i => new CliConfigChoice { Value = $"item-{i}" }).ToList());
            cli.AddConfigProvider(new CliStoredConfigProvider(new CliStoredConfigProviderOptions
            {
                Id = "wide", Title = "Wide", Sections = [new() { Id = "main", Settings = [new() { Key = "pick", Type = "string", Choices = new() { Provider = "wide" } }] }],
            }));
            cli.AddConfigProvider(new CliStoredConfigProvider(new CliStoredConfigProviderOptions
            {
                Id = "paint", Title = "Paint", Sections = [new() { Id = "main", Settings = Definitions() }],
            }));
        }, admin: true);
        await _host.SignInAdminAsync();
    }

    public async Task DisposeAsync()
    {
        _host.Service<CliSecrets>().Stop();
        await _host.DisposeAsync();
        _dir.Dispose();
    }

    private static CliConfigContext Caller(params string[] permissions) => CliConfigContext.For(new CliConfigCaller(null, "u", permissions), "api");

    private Task<CliConfigUpdateResponse> Update(string json) =>
        _host.Config.UpdateAsync("paint", "main", new CliConfigUpdateRequest { Changes = ConfigStoreContractTests.C(json) }, ConfigTestHost.All);

    private async Task<JsonNode> Get(string path)
    {
        var res = await _host.Client.GetAsync($"{V1}{path}");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
    }

    [Fact]
    public async Task TheRoute_ListsARegisteredProvider_FiltersByQOnValueAndLabel_AndOtherQueryParametersReachTheProvider()
    {
        var all = await _host.Client.GetAsync($"{V1}/config/choices/colors");
        Assert.Equal("no-store", all.Headers.CacheControl?.ToString());
        var body = JsonNode.Parse(await all.Content.ReadAsStringAsync())!;
        Assert.Equal("""{"items":[{"value":"red","label":"Red","badge":"warm"},{"value":"green","label":"Green"},{"value":"blue","label":"Blue sky"}],"total":3}""", body.ToJsonString());
        Assert.Equal("""{"items":[{"value":"blue","label":"Blue sky"}],"total":1}""", (await Get("/config/choices/colors?q=SKY")).ToJsonString());
        Assert.Equal(["green"], (await Get("/config/choices/colors?q=gr"))["items"]!.AsArray().Select(i => i!["value"]!.GetValue<string>()));
        await Get("/config/choices/colors?kind=sql&limit=3");
        lock (_seen) Assert.Equal(new Dictionary<string, string> { ["kind"] = "sql", ["limit"] = "3" }, _seen[^1].Params);
    }

    [Fact]
    public async Task MoreThan50AreCutTo50_TotalSaysHowManyMatched()
    {
        var res = await Get("/config/choices/many");
        Assert.Equal(50, res["items"]!.AsArray().Count);
        Assert.Equal(450, res["total"]!.GetValue<int>());
        Assert.Equal(11, (await Get("/config/choices/many?q=item-44"))["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task TheCapIs50OnBothRoutes_AsInNode()
    {
        // Node's CLI_CONFIG_CHOICES_MAX is 50 for the registry behind /choices and /config/choices (its admin route comment says 200, the code does not)
        foreach (var path in new[] { "/choices/many", "/config/choices/many" })
        {
            var res = await Get(path);
            Assert.Equal((50, 450), (res["items"]!.AsArray().Count, res["total"]!.GetValue<int>()));
            Assert.Equal("item-0", res["items"]![0]!["value"]!.GetValue<string>());
            Assert.Equal(11, (await Get($"{path}?q=item-44"))["total"]!.GetValue<int>());
        }
    }

    [Fact]
    public async Task AnUnknownProvider_Is404UnknownChoiceProvider_AndWithoutTheAdminSession401()
    {
        var res = await _host.Client.GetAsync($"{V1}/config/choices/nope");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("unknown_choice_provider", JsonNode.Parse(await res.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
        _host.Client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.Client.GetAsync($"{V1}/config/choices/colors")).StatusCode);
    }

    [Fact]
    public void ADuplicateOrInvalidProviderId_IsRefused()
    {
        var choices = _cli.Choices;
        Assert.Contains("already registered", Assert.Throws<InvalidOperationException>(() => choices.Add("colors", _ => [])).Message);
        Assert.Contains("invalid choice provider id", Assert.Throws<ArgumentException>(() => choices.Add("Bad Id", _ => [])).Message);
        choices.Add("colors", _ => [], new CliChoiceProviderOptions { Replace = true });
        choices.Add("colors", _ => Colors, new CliChoiceProviderOptions { Replace = true });
    }

    [Fact]
    public async Task AStringSettingWithChoices_RefusesAValueOutsideTheList_On400OnTheKey_AndAcceptsOneInside()
    {
        var err = await Assert.ThrowsAsync<CliConfigException>(() => Update("""{"color":"purple"}"""));
        Assert.Equal(400, err.Status);
        Assert.Equal(["color"], err.Errors!.Keys);
        Assert.Equal(["color"], (await Update("""{"color":"green"}""")).Applied);
        Assert.Equal(["color"], (await Update("""{"color":""}""")).Applied);
        Assert.Equal(["color"], (await Update("""{"color":null}""")).Applied);
    }

    [Fact]
    public async Task StringList_ChecksEveryItem_AndAllowCustomAcceptsAnything()
    {
        var err = await Assert.ThrowsAsync<CliConfigException>(() => Update("""{"palette":["red","teal"]}"""));
        Assert.Equal(400, err.Status);
        Assert.Contains("teal", err.Errors!["palette"]);
        Assert.Equal(["palette"], (await Update("""{"palette":["red","blue"]}""")).Applied);
        Assert.Equal(["free"], (await Update("""{"free":["anything","goes-*"]}""")).Applied);
    }

    [Fact]
    public async Task AValueFurtherAwayInTheListThanTheCap_IsStillAccepted()
    {
        Assert.Equal(["pick"], (await Wide("item-4")).Applied);
        Assert.Equal(["pick"], (await Wide("item-449")).Applied);
        Assert.Equal(400, (await Assert.ThrowsAsync<CliConfigException>(() => Wide("item-450"))).Status);
    }

    private Task<CliConfigUpdateResponse> Wide(string value) =>
        _host.Config.UpdateAsync("wide", "main", new CliConfigUpdateRequest { Changes = ConfigStoreContractTests.C("{\"pick\":\"" + value + "\"}") }, ConfigTestHost.All);

    [Fact]
    public async Task TheConfigApiEntry_CarriesChoicesConnectionAndTheHintsAsDeclared_AASettingThatDeclaresNoneGetsNoneOfThoseKeys()
    {
        var view = await _host.Config.GetAsync("paint", ConfigTestHost.All);
        var entries = view.Sections[0].Entries.ToDictionary(e => e.Key, e => JsonSerializer.SerializeToNode(e)!.AsObject());
        Assert.Equal("colors", entries["color"]["choices"]!["provider"]!.GetValue<string>());
        Assert.Equal("red", entries["color"]["placeholder"]!.GetValue<string>());
        Assert.Equal("x", entries["color"]["unit"]!.GetValue<string>());
        Assert.Equal("Look", entries["color"]["group"]!.GetValue<string>());
        Assert.True(entries["color"]["advanced"]!.GetValue<bool>());
        Assert.Equal("""{"provider":"colors","allowCustom":true}""", entries["free"]["choices"]!.ToJsonString());
        Assert.Equal("connection", entries["db"]["type"]!.GetValue<string>());
        Assert.Equal("""{"kind":"sql","optional":true}""", entries["db"]["connection"]!.ToJsonString());
        foreach (var key in new[] { "placeholder", "unit", "group", "advanced", "visibleWhen", "items", "choices", "connection", "resolved", "secretRef" })
            Assert.False(entries["plain"].ContainsKey(key), key);
    }

    [Fact]
    public async Task ThePermissionsProvider_ListsOnlyWhatTheCallerHolds()
    {
        var caller = Caller("config:read", "cache:read");
        var perms = (await _host.Config.ChoicesAsync("permissions", new CliConfigChoiceRequest(), caller)).Items.Select(c => c.Value).ToList();
        Assert.Contains("config:read", perms);
        Assert.Contains("cache:read", perms);
        Assert.DoesNotContain("secrets:read", perms);
        var everything = (await _host.Config.ChoicesAsync("permissions", new CliConfigChoiceRequest(), CliConfigContext.For(null))).Items.Select(c => c.Value).ToList();
        Assert.Contains("secrets:read", everything);
    }

    [Fact]
    public async Task TheCoreProviders_TimeZonesCacheNamespacesMcpToolsAndSecrets()
    {
        var caller = Caller("config:read", "cache:read");
        Assert.Equal(["Europe/Chisinau"], (await _host.Config.ChoicesAsync("time-zones", new CliConfigChoiceRequest { Q = "Chisinau" }, caller)).Items.Select(c => c.Value));
        await _host.Service<Qodalis.Cli.Cache.CliCache>().Namespace("probe").SetAsync("k", "1");
        Assert.Contains("probe", (await _host.Config.ChoicesAsync("cache-namespaces", new CliConfigChoiceRequest(), caller)).Items.Select(c => c.Value));
        Assert.True((await _host.Config.ChoicesAsync("mcp-tools", new CliConfigChoiceRequest(), caller)).Total >= 0);
        // secrets: the list needs secrets:read, and shows shared secrets only
        var vault = _host.Service<CliSecrets>();
        await vault.SetAsync("shared-one", "a-shared-value");
        await vault.SetAsync("config:x:y:z", "managed-value", new Qodalis.Cli.Abstractions.Secrets.CliSecretSetOptions { Managed = true });
        await vault.SetAsync("owned", "owned-value-1", Qodalis.Cli.Abstractions.Secrets.CliSecretSetOptions.OwnedBy("a-plugin"));
        Assert.Empty((await _host.Config.ChoicesAsync("secrets", new CliConfigChoiceRequest(), caller)).Items);
        var reader = Caller("config:read", "secrets:read");
        Assert.Equal(["shared-one"], (await _host.Config.ChoicesAsync("secrets", new CliConfigChoiceRequest(), reader)).Items.Select(c => c.Value));
    }

    [Fact]
    public async Task AProviderWithAPermission_AnswersAnEmptyListToACallerWithoutIt()
    {
        Assert.Empty((await _host.Config.ChoicesAsync("secret-colors", new CliConfigChoiceRequest(), Caller("config:read"))).Items);
        Assert.Equal(3, (await _host.Config.ChoicesAsync("secret-colors", new CliConfigChoiceRequest(), Caller("config:read", "paint:see"))).Total);
    }

    [Fact]
    public async Task AChoiceRequestWithoutConfigRead_Is403()
    {
        var err = await Assert.ThrowsAsync<CliConfigException>(() => _host.Config.ChoicesAsync("colors", new CliConfigChoiceRequest(), Caller("cache:read")));
        Assert.Equal(403, err.Status);
    }
}
