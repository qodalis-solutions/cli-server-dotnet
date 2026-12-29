using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Config;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Plugin.Identity;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Plugins;
using Qodalis.Server.Tests.Config;
using Xunit;

namespace Qodalis.Server.Tests.Settings;

/// <summary>
/// Clearer settings forms (spec 3b), the counterpart of server-node <c>settings-forms.test.ts</c>: the hints and choices each plugin declares on its settings, checked through the config service.
/// Nothing here changes a key, a stored value or its meaning (<see cref="SettingsPinTests"/> pins that).
/// </summary>
public sealed class SettingsFormsTests
{
    private static readonly QdConfigContext Ctx = QdConfigContext.For(null, "api");

    private static Dictionary<string, QdConfigSettingDefinition> By(IEnumerable<QdConfigSettingDefinition> defs) => defs.ToDictionary(d => d.Key);

    private sealed class Rig
    {
        public required QdStoredConfigProvider Provider { get; init; }
        public required QdConfigService Service { get; init; }

        public Task<QdConfigUpdateResponse> Update(string json) =>
            Service.UpdateAsync("forms", "main", new QdConfigUpdateRequest { Changes = ConfigStoreContractTests.C(json) }, Ctx);

        public async Task<IReadOnlyDictionary<string, string>> Errors(string json)
        {
            var e = await Assert.ThrowsAsync<QdConfigException>(() => Update(json));
            return e.Errors!;
        }

        public async Task<QdConfigEntryView> Entry(string key) => (await Service.GetAsync("forms", Ctx)).Sections[0].Entries.Single(e => e.Key == key);
    }

    private static async Task<Rig> MakeAsync(IEnumerable<QdConfigSettingDefinition> settings, Dictionary<string, string[]>? lists = null, string? stored = null)
    {
        var store = new InMemoryConfigStore();
        if (stored != null)
            await store.WriteAsync("forms", "main", JsonNode.Parse(stored)!.AsObject().ToDictionary(kv => kv.Key, kv => (JsonNode?)kv.Value?.DeepClone()), null);
        var registry = new QdConfigRegistry(store);
        var provider = new QdStoredConfigProvider(new QdStoredConfigProviderOptions { Id = "forms", Title = "Forms", Sections = [new() { Id = "main", Settings = [.. settings] }] });
        registry.Add(provider);
        registry.Start();
        await registry.ReadyAsync();
        var choices = new QdConfigChoices();
        foreach (var (id, list) in lists ?? [])
            choices.Add(id, _ => list.Select(v => new QdConfigChoice { Value = v }).ToList());
        return new Rig { Provider = provider, Service = new QdConfigService(registry) { ChoiceProviders = () => choices } };
    }

    private static string Json(object o) => System.Text.Json.JsonSerializer.Serialize(o);

    // ── docker ────────────────────────────────────────────────────────────

    [Fact]
    public void Docker_IsInGroups_EngineTlsComposeSafety_StatsAdvanced()
    {
        var d = By(DockerSettingsReader.Definitions);
        string?[] GroupOf(params string[] keys) => [.. keys.Select(k => d[k].Group)];
        Assert.Equal(["Engine", "Engine"], GroupOf("endpoint", "timeoutSeconds"));
        Assert.Equal(["TLS", "TLS", "TLS", "TLS"], GroupOf("tlsCa", "tlsCert", "tlsKey", "tlsVerify"));
        Assert.Equal("Engine", d["hosts"].Group);
        Assert.Equal(Enumerable.Repeat("Compose", 5), GroupOf("composeRoots", "composeCommand", "composeHosts", "composeEnv", "composeTimeoutSeconds"));
        Assert.Equal(Enumerable.Repeat("Safety", 6), GroupOf("readOnly", "hide", "protect", "allowUnprotected", "bindMounts", "allowPrivileged"));
        Assert.True(d["statsIntervalSeconds"].Advanced && d["statsHistoryHours"].Advanced);
    }

    [Fact]
    public void Docker_TlsSettings_AreHiddenForTheSocket_AndVisibleForTcpAndHttps()
    {
        var d = By(DockerSettingsReader.Definitions);
        foreach (var key in new[] { "tlsCa", "tlsCert", "tlsKey", "tlsVerify" })
        {
            var when = d[key].VisibleWhen!;
            Assert.Equal("endpoint", when.Key);
            bool At(string endpoint) => when.Holds(_ => JsonValue.Create(endpoint));
            Assert.False(At("unix:///var/run/docker.sock"));
            Assert.False(At(""));
            Assert.True(At("tcp://host:2376"));
            Assert.True(At("https://host:2376"));
        }
    }

    [Fact]
    public async Task Docker_Hosts_HasRows_AndTheStoredJsonOfAnExistingInstallStillValidates()
    {
        var d = By(DockerSettingsReader.Definitions);
        Assert.Equal(QdConfigEntryTypes.Json, d["hosts"].Type);
        Assert.Equal("name", d["hosts"].Items!.KeyField);
        Assert.Equal(["name", "endpoint", "tlsCa", "tlsCert", "tlsKey", "tlsVerify"], d["hosts"].Items!.Fields.Select(f => f.Key));
        var r = await MakeAsync(DockerSettingsReader.Definitions, new() { ["docker.hosts"] = ["local"] });
        var old = new JsonObject
        {
            ["west"] = new JsonObject { ["endpoint"] = "tcp://10.0.0.5:2376", ["tlsCa"] = "/certs/ca.pem", ["tlsCert"] = "/certs/cert.pem", ["tlsKey"] = "/certs/key.pem", ["tlsVerify"] = true },
            ["lab"] = new JsonObject { ["endpoint"] = "tcp://10.0.0.6:2375" },
        };
        await r.Update(new JsonObject { ["hosts"] = old.DeepClone() }.ToJsonString());
        Assert.True(JsonNode.DeepEquals(old, r.Provider.GetValue("main", "hosts")));
        Assert.Matches("name", (await r.Errors("""{"hosts":{"Bad Name":{"endpoint":"tcp://a:1"}}}"""))["hosts"]);
        Assert.Matches("endpoint", (await r.Errors("""{"hosts":{"ok":{}}}"""))["hosts"]);
    }

    [Fact]
    public async Task Docker_ComposeHostsPickFromDockerHosts_HideAndProtectSuggestContainersAndAcceptPatterns()
    {
        var d = By(DockerSettingsReader.Definitions);
        Assert.Equal("docker.hosts", d["composeHosts"].Choices!.Provider);
        Assert.NotEqual(true, d["composeHosts"].Choices!.AllowCustom);
        foreach (var key in new[] { "hide", "protect" })
        {
            Assert.Equal("docker.containers", d[key].Choices!.Provider);
            Assert.True(d[key].Choices!.AllowCustom);
        }
        var r = await MakeAsync(DockerSettingsReader.Definitions, new() { ["docker.hosts"] = ["local", "west"], ["docker.containers"] = ["web"] });
        Assert.Matches("not one of the options", (await r.Errors("""{"composeHosts":["local","mars"]}"""))["composeHosts"]);
        await r.Update("""{"composeHosts":["local","west"],"hide":["postgres*","label:secret"],"protect":["web"]}""");
        Assert.Equal("""["postgres*","label:secret"]""", r.Provider.GetValue("main", "hide")!.ToJsonString());
    }

    [Fact]
    public void Docker_PathListsCarryPlaceholders()
    {
        var d = By(DockerSettingsReader.Definitions);
        Assert.Equal(("/srv/stacks", "/srv/data", "unix:///var/run/docker.sock"), (d["composeRoots"].Placeholder, d["bindMounts"].Placeholder, d["endpoint"].Placeholder));
    }

    // ── tasks ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Tasks_DefaultStatusesAreRows_AndTheExistingRulesHold_OneTodoOneDoneAtMost20()
    {
        var d = By(TasksPluginEntry.Settings);
        Assert.Equal(["name", "category", "color"], d["defaultStatuses"].Items!.Fields.Select(f => f.Key));
        var category = d["defaultStatuses"].Items!.Fields[1];
        Assert.Equal("enum", category.Type);
        Assert.Equal(["todo", "active", "done"], category.Validation!.Options!);
        var r = await MakeAsync(TasksPluginEntry.Settings);
        var ok = """[{"name":"Open","category":"todo"},{"name":"Closed","category":"done","color":"#00aa00"}]""";
        await r.Update($$"""{"defaultStatuses":{{ok}}}""");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ok), r.Provider.GetValue("main", "defaultStatuses")));
        Assert.Matches(@"^\[0\]\.category", (await r.Errors("""{"defaultStatuses":[{"name":"Open","category":"later"},{"name":"X","category":"done"}]}"""))["defaultStatuses"]);
        Assert.Matches("done", (await r.Errors("""{"defaultStatuses":[{"name":"Open","category":"todo"}]}"""))["defaultStatuses"]);
        Assert.Matches("todo", (await r.Errors("""{"defaultStatuses":[{"name":"Open","category":"active"},{"name":"X","category":"done"}]}"""))["defaultStatuses"]);
        var many = Json(Enumerable.Range(0, 21).Select(i => new { name = $"S{i}", category = i == 0 ? "todo" : i == 1 ? "done" : "active" }));
        Assert.Matches("20", (await r.Errors($$"""{"defaultStatuses":{{many}}}"""))["defaultStatuses"]);
        // a value stored by the version before (the same shape) is read as it was
        var stored = await MakeAsync(TasksPluginEntry.Settings, null, $$"""{"defaultStatuses":{{ok}}}""");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ok), stored.Provider.GetValue("main", "defaultStatuses")));
    }

    [Fact]
    public async Task Tasks_TimeZoneIsAChoiceOfTimeZones_RefusesMarsPhobos_AcceptsAZoneAndAnAlias_AndIsOptional()
    {
        var d = By(TasksPluginEntry.Settings);
        Assert.Equal("time-zones", d["timeZone"].Choices!.Provider);
        Assert.Equal("Europe/Chisinau", d["timeZone"].Placeholder);
        var r = await MakeAsync(TasksPluginEntry.Settings, new() { ["time-zones"] = ["Europe/Chisinau", "UTC"] });
        Assert.NotEmpty((await r.Errors("""{"timeZone":"Mars/Phobos"}""")) ["timeZone"]);
        await r.Update("""{"timeZone":"Europe/Chisinau"}""");
        // an alias, where the system's zone data has the old names (some Linux images ship them in a separate package)
        if (TimeZoneInfo.TryFindSystemTimeZoneById("Asia/Calcutta", out _)) await r.Update("""{"timeZone":"Asia/Calcutta"}""");
        await r.Update("""{"timeZone":null}""");
    }

    [Fact]
    public void Tasks_TheNotifySwitchesAreInTheGroupNotifications_TheLimitsHaveUnits()
    {
        var notify = TasksPluginEntry.Settings.Where(s => s.Type == QdConfigEntryTypes.Boolean).ToList();
        Assert.Equal(6, notify.Count);
        Assert.All(notify, s => Assert.Equal("Notifications", s.Group));
        Assert.Equal("days", By(TasksPluginEntry.Settings)["deletedTaskDays"].Unit);
    }

    // ── identity, messaging ───────────────────────────────────────────────

    [Fact]
    public async Task Identity_SignUpGroupsPicksFromGroups_AndRefusesAGroupThatDoesNotExist()
    {
        var defs = IdentitySettings.Definitions(new IdentityOptions());
        var r = await MakeAsync(defs, new() { ["groups"] = ["admin", "users", "editors"] });
        Assert.Equal("groups", By(defs)["signUpGroups"].Choices!.Provider);
        Assert.Matches("ghosts", (await r.Errors("""{"signUpGroups":["users","ghosts"]}"""))["signUpGroups"]);
        await r.Update("""{"signUpGroups":["users","editors"]}""");
        Assert.Equal("example.com", By(defs)["allowedEmailDomains"].Placeholder);
    }

    [Fact]
    public async Task Messaging_SecretIsTypeSecret_DevProviderAnEnum_TheLimitsHaveUnits()
    {
        var d = By(MessagingPluginEntry.Settings);
        Assert.Equal(QdConfigEntryTypes.Secret, d["secret"].Type);
        Assert.Equal(QdConfigEntryTypes.Enum, d["devProvider"].Type);
        Assert.Equal(["", "console", "capture"], d["devProvider"].Validation!.Options!);
        Assert.Equal(("days", "bytes", "https://api.example.com"), (d["retentionDays"].Unit, d["maxAttachmentBytes"].Unit, d["publicUrl"].Placeholder));
        var r = await MakeAsync(MessagingPluginEntry.Settings);
        await r.Update("""{"secret":"a-very-secret-value-0000"}""");
        var entry = await r.Entry("secret");
        Assert.Null(entry.Value);
        Assert.DoesNotContain("a-very-secret-value-0000", System.Text.Json.JsonSerializer.Serialize(entry));
        Assert.NotEmpty((await r.Errors("""{"devProvider":"mars"}"""))["devProvider"]);
        await r.Update("""{"devProvider":"capture"}""");
        // a value stored before keeps working: an empty or a known development provider
        Assert.Equal("console", (await MakeAsync(MessagingPluginEntry.Settings, null, """{"devProvider":"console"}""")).Provider.GetValue("main", "devProvider")!.GetValue<string>());
    }

    // ── flows, jobs, reports, data explorer, the rest ─────────────────────

    [Fact]
    public void Flows_HaveGroupsAndUnits_DefinitionModeWithADefinitionSource_CacheNamespacesAChoice()
    {
        var d = By(Qodalis.Server.Plugin.Flows.FlowsPluginEntry.Settings);
        Assert.Equal(["Definitions", "Definitions", "Limits", "Limits"], new[] { d["definitionFiles"].Group, d["definitionMode"].Group, d["maxRunSeconds"].Group, d["workerIntervalMs"].Group });
        Assert.Equal(["seconds", "days", "days", "ms"], new[] { d["maxRunSeconds"].Unit, d["maxRunDays"].Unit, d["runRetentionDays"].Unit, d["workerIntervalMs"].Unit });
        bool Holds(JsonNode? files, JsonNode? dir) => d["definitionMode"].VisibleWhen!.Holds(k => k == "definitionFiles" ? files : dir);
        Assert.False(Holds(new JsonArray(), JsonValue.Create("")));
        Assert.True(Holds(new JsonArray("a.flow.yaml"), JsonValue.Create("")));
        Assert.True(Holds(new JsonArray(), JsonValue.Create("flows")));
        Assert.Equal(("cache-namespaces", true), (d["cacheNamespaces"].Choices!.Provider, d["cacheNamespaces"].Choices!.AllowCustom == true));
    }

    [Fact]
    public void Jobs_HaveGroups_AndPlaceholders_AndNoDefinitionMode()
    {
        var d = By(JobsPluginEntry.Settings);
        Assert.Equal(["Definitions", "Definitions"], new[] { d["definitionFiles"].Group, d["definitionDirectory"].Group });
        Assert.Equal("jobs/*.job.yaml", d["definitionFiles"].Placeholder);
        Assert.False(d.ContainsKey("definitionMode"));
    }

    [Fact]
    public void Reports_HaveGroups_TheTokenWithTheUrls_TheModeWithAnySource_PlaceholdersAndUnits()
    {
        var d = By(ReportsPluginEntry.Settings);
        Assert.Equal(["Storage", "Storage", "Definitions", "Definitions", "Definitions", "Links"],
            new[] { d["maxRows"].Group, d["filesDir"].Group, d["definitionFiles"].Group, d["definitionUrls"].Group, d["definitionUrlToken"].Group, d["linkSecret"].Group });
        Assert.Equal(("definitionUrls", true), (d["definitionUrlToken"].VisibleWhen!.Key, d["definitionUrlToken"].VisibleWhen!.NotEmpty == true));
        bool Holds(JsonNode? files, JsonNode? dir, JsonNode? urls) => d["definitionMode"].VisibleWhen!.Holds(k => k switch { "definitionFiles" => files, "definitionDirectory" => dir, _ => urls });
        Assert.Equal([false, true, true, true], new[]
        {
            Holds(new JsonArray(), JsonValue.Create(""), new JsonArray()), Holds(new JsonArray("a.json"), JsonValue.Create(""), new JsonArray()),
            Holds(new JsonArray(), JsonValue.Create("reports"), new JsonArray()), Holds(new JsonArray(), JsonValue.Create(""), new JsonArray("https://x.example/r.json")),
        });
        Assert.Equal("/var/data/reports", d["filesDir"].Placeholder);
        Assert.Equal(["seconds", "rows", "days"], new[] { d["timeoutSeconds"].Unit, d["maxRows"].Unit, d["runRetentionDays"].Unit });
    }

    [Fact]
    public void DataExplorer_RateLimitAndRowsHaveUnits()
    {
        var d = By(DataExplorerPluginEntry.Settings);
        Assert.Equal(["seconds", "rows"], new[] { d["rateLimitWindowSeconds"].Unit, d["maxRows"].Unit });
    }

    [Fact]
    public void Content_HasPlaceholdersAndUnits()
    {
        var d = By(Qodalis.Server.Plugin.Content.ContentPluginEntry.Settings);
        Assert.Equal("https://example.com/blog", d["publicBaseUrl"].Placeholder);
        Assert.Equal("seconds", d["cacheSeconds"].Unit);
    }
}
