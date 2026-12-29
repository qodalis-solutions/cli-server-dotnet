using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Config;
using Qodalis.Server.Secrets;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Connections;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Tests.Connections;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Plugin.Jobs;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>
/// Review findings 1, 2 and 9 of the connections and secrets feature (port of secrets-review-references.test.ts): a reference in a connection, a setting, a mount or a flow
/// is resolved only for someone who may use the secret (their own view, people's rules included); a changed address asks for the credentials again; the field definitions
/// the mount form reads carry their <c>visibleWhen</c> and <c>group</c>.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsReviewReferencesTests : IAsyncLifetime
{
    private const string Hidden = "hidden-prod-db-password-1";
    private const string Open = "open-shared-password-22";
    private const string TokenValue = "stored-vault-token-0001";
    private static readonly JsonNode Fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "connections-and-secrets-fixtures", "2026-12-28-connections-and-secrets-vectors.json")))!["secretReferences"]!;
    private static string Refusal => Fixture["refusal"]!.GetValue<string>();
    private static string AddressChanged => Fixture["addressChanged"]!.GetValue<string>();

    private ConnectionsApiHost _h = null!;
    private string _adm = "", _cw = "";
    private readonly List<JsonObject> _seen = [];
    private readonly FakeBackend _backend = new()
    {
        Settings =
        [
            new() { Key = "address", Label = "Address", Type = QdConfigEntryTypes.String, Default = "", Endpoint = true, Validation = new QdConfigValidation { Required = true } },
            new() { Key = "auth", Label = "Authentication", Type = QdConfigEntryTypes.Enum, Default = "token", Validation = new QdConfigValidation { Options = ["token", "approle"] } },
            new() { Key = "token", Label = "Token", Type = QdConfigEntryTypes.Secret, VisibleWhen = new QdConfigVisibleWhen { Key = "auth", EqualsValue = "token" }, Group = "Sign-in" },
        ],
        Capabilities = new QdSecretBackendCapabilities(false, false, true),
    };

    public async Task InitializeAsync()
    {
        _h = await ConnectionsApiHost.StartAsync(qd =>
        {
            qd.AddSecretBackend(_backend);
            qd.AddConnectionTester("postgres", c =>
            {
                _seen.Add(new JsonObject { ["settings"] = c.Settings.DeepClone(), ["connectionString"] = c.ConnectionString });
                return Task.FromResult(new QdConnectionTestOutcome(true));
            });
        });
        _cw = await _h.Host.UserWithPermissionsAsync(_h.Root, "cw", "connections:read", "connections:write", "secrets:read", "commands:execute");
        _adm = await _h.Host.UserWithPermissionsAsync(_h.Root, "adm", "connections:read", "connections:write", "secrets:read", "secrets:write", "secrets:reveal", "secrets:admin", "commands:execute");
        await Sec(HttpMethod.Put, "/prod/db", _adm, new { value = Hidden });
        await Sec(HttpMethod.Put, "/open/shared", _adm, new { value = Open });
        await Sec(HttpMethod.Put, "/ro/viewonly", _adm, new { value = "view-only-password-3" });
        Assert.Equal(200, S(await Sec(HttpMethod.Put, "/-/folders/prod", _adm, new { rules = new[] { new { subject = new { kind = "group", id = "readers" }, actions = new[] { "read" } } } })));
        Assert.Equal(200, S(await Sec(HttpMethod.Put, "/-/folders/ro", _adm, new { rules = new[] { new { subject = new { kind = "group", id = "cws" }, actions = new[] { "read" } } } })));
        await _h.Secrets.Scoped("weather").SetAsync("plugin-owned", "owned-by-weather-4");
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static int S(HttpResponseMessage res) => (int)res.StatusCode;

    private Task<HttpResponseMessage> Sec(HttpMethod method, string url, string token, object? body = null) =>
        method == HttpMethod.Put ? _h.Host.PutAsync($"secrets{url}", token, body!) : _h.Host.PostAsync($"secrets{url}", token, body);

    private static object Pg(object? extra = null)
    {
        var o = JsonSerializer.SerializeToNode(new { host = "db.example.com", database = "app", username = "app" })!.AsObject();
        if (extra != null) foreach (var (k, v) in JsonSerializer.SerializeToNode(extra)!.AsObject()) o[k] = v?.DeepClone();
        return o;
    }

    [Fact]
    public async Task AnUnsavedTest_NeverReadsASecretTheCallerMayNotUse_AndEveryRefusalSaysTheSame()
    {
        var messages = new HashSet<string>();
        foreach (var name in new[] { "prod/db", "prod/nope", "ro/viewonly", "plugin-owned", "connection:main:password", "db@prod" })
        {
            var res = await _h.Post("/test", _cw, new { type = "postgres", settings = Pg(new { host = "attacker.example", password = new { secretRef = name } }) });
            var body = await ConnectionsApiHost.Json(res);
            Assert.True(S(res) == 400, name);
            messages.Add(body.GetProperty("fields").GetProperty("password").GetString()!);
            Assert.DoesNotContain(Hidden, body.GetRawText());
        }
        Assert.Single(messages);
        Assert.Equal(Refusal, messages.Single());
        Assert.Empty(_seen);
    }

    [Fact]
    public async Task ASecretTheCallerMayUse_IsResolvedThroughTheConnection_InATest_ACreate_AndAnUpdate()
    {
        var ok = await _h.Post("/test", _cw, new { type = "postgres", settings = Pg(new { password = new { secretRef = "open/shared" } }) });
        Assert.Equal(200, S(ok));
        Assert.Contains(Open, _seen[0].ToJsonString());
        Assert.Equal(201, S(await _h.Post("", _cw, new { name = "main", type = "postgres", settings = Pg(new { password = new { secretRef = "open/shared" } }) })));
        Assert.Equal(400, S(await _h.Post("", _cw, new { name = "bad", type = "postgres", settings = Pg(new { password = new { secretRef = "prod/db" } }) })));
        var v = (await ConnectionsApiHost.Json(await _h.Get("/main", _cw))).GetProperty("version").GetInt32();
        var upd = await _h.Put("/main", _cw, new { settings = new { password = new { secretRef = "prod/db" } }, expectedVersion = v });
        Assert.Equal(400, S(upd));
        Assert.Equal(Refusal, (await ConnectionsApiHost.Json(upd)).GetProperty("fields").GetProperty("password").GetString());
    }

    [Fact]
    public async Task AnAdministrator_IsToldThePreciseReason()
    {
        var res = await _h.Post("/test", _adm, new { type = "postgres", settings = Pg(new { password = new { secretRef = "prod/nope" } }) });
        Assert.Equal(400, S(res));
        Assert.Equal("there is no secret prod/nope", (await ConnectionsApiHost.Json(res)).GetProperty("fields").GetProperty("password").GetString());
    }

    [Fact]
    public async Task AMountTest_WithASavedIdAndANewAddress_DoesNotSendTheStoredToken()
    {
        Assert.Equal(201, S(await _h.Host.PostAsync("secrets/-/mounts", _adm, new { id = "v", path = "vault/v", backend = "fake", settings = new { address = "https://vault.example", token = TokenValue } })));
        _backend.Connects.Clear();
        var res = await Sec(HttpMethod.Post, "/-/mounts/test", _adm, new { id = "v", backend = "fake", settings = new { address = "https://attacker.example" } });
        var body = await ConnectionsApiHost.Json(res);
        Assert.Equal(400, S(res));
        Assert.Equal("invalid", body.GetProperty("code").GetString());
        Assert.Equal(AddressChanged, body.GetProperty("fields").GetProperty("token").GetString());
        Assert.DoesNotContain(TokenValue, JsonSerializer.Serialize(_backend.Connects));
        // the same address keeps working with the stored token; the token sent again works with a new address
        Assert.Equal(200, S(await Sec(HttpMethod.Post, "/-/mounts/test", _adm, new { id = "v", backend = "fake", settings = new { address = "https://vault.example" } })));
        Assert.Equal(TokenValue, _backend.Connects[0]["token"]!.GetValue<string>());
        Assert.Equal(200, S(await Sec(HttpMethod.Post, "/-/mounts/test", _adm, new { id = "v", backend = "fake", settings = new { address = "https://other.example", token = "new-token-123456" } })));
        // an update of the address without the token is refused too
        var upd = await _h.Host.PutAsync("secrets/-/mounts/v", _adm, new { settings = new { address = "https://attacker.example" }, expectedVersion = 1 });
        Assert.Equal(400, S(upd));
        Assert.Equal(AddressChanged, (await ConnectionsApiHost.Json(upd)).GetProperty("fields").GetProperty("token").GetString());
    }

    [Fact]
    public async Task AConnectionTestOrUpdate_WithASavedNameAndANewHost_DoesNotSendTheStoredPassword()
    {
        Assert.Equal(201, S(await _h.Post("", _cw, new { name = "main", type = "postgres", settings = Pg(new { password = "stored-db-password-9" }) })));
        var res = await _h.Post("/test", _cw, new { name = "main", type = "postgres", settings = new { host = "attacker.example" } });
        Assert.Equal(400, S(res));
        Assert.Equal(AddressChanged, (await ConnectionsApiHost.Json(res)).GetProperty("fields").GetProperty("password").GetString());
        Assert.DoesNotContain("stored-db-password-9", JsonSerializer.Serialize(_seen));
        Assert.Equal(400, S(await _h.Post("/test", _cw, new { name = "main", type = "postgres", settings = new { port = 5999 } })));
        var v = (await ConnectionsApiHost.Json(await _h.Get("/main", _cw))).GetProperty("version").GetInt32();
        var upd = await _h.Put("/main", _cw, new { settings = new { host = "attacker.example" }, expectedVersion = v });
        Assert.Equal(400, S(upd));
        Assert.Equal(AddressChanged, (await ConnectionsApiHost.Json(upd)).GetProperty("fields").GetProperty("password").GetString());
        // the same host, or a new host with the password sent again, is fine
        Assert.Equal(200, S(await _h.Post("/test", _cw, new { name = "main", type = "postgres", settings = new { host = "db.example.com", database = "other" } })));
        Assert.Contains("stored-db-password-9", _seen[0].ToJsonString());
        Assert.Equal(200, S(await _h.Put("/main", _cw, new { settings = new { host = "new.example.com", password = "typed-again-12345" }, expectedVersion = v })));
    }

    [Fact]
    public async Task TheMountForm_ReadsVisibleWhenAndGroupOfTheFields()
    {
        var backends = await ConnectionsApiHost.Json(await _h.Host.GetAsync("secrets/-/backends", _adm));
        var token = backends[0].GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("key").GetString() == "token");
        Assert.Equal("""{"key":"auth","equals":"token"}""", token.GetProperty("visibleWhen").GetRawText());
        Assert.Equal("Sign-in", token.GetProperty("group").GetString());
    }

    [Fact]
    public void TheEndpointFieldsOfTheFixture_AreTheOnesTheTypesMark()
    {
        var got = new JsonObject();
        foreach (var t in _h.Connections.Types()) got[t.Id] = new JsonArray([.. t.Fields.Where(f => f.Endpoint).Select(f => (JsonNode?)f.Key)]);
        Assert.Equal(Fixture["connectionEndpointFields"]!.ToJsonString(), got.ToJsonString());
    }

    [Fact]
    public void TheEndpointFieldsOfTheBackends_AreTheOnesTheyMark()
    {
        static string[] Keys(IQdSecretBackend b) => [.. b.Settings.Where(f => f.Endpoint).Select(f => f.Key)];
        var got = new JsonObject
        {
            ["hashicorp-vault"] = new JsonArray([.. Keys(new Qodalis.Server.Plugin.Secrets.HashiCorp.HashicorpVaultBackend()).Select(k => (JsonNode?)k)]),
            ["aws-secrets-manager"] = new JsonArray([.. Keys(new Qodalis.Server.Plugin.Secrets.Aws.AwsSecretsBackend()).Select(k => (JsonNode?)k)]),
            ["azure-key-vault"] = new JsonArray([.. Keys(new Qodalis.Server.Plugin.Secrets.Azure.AzureKeyVaultBackend()).Select(k => (JsonNode?)k)]),
        };
        Assert.Equal(Fixture["backendEndpointFields"]!.ToJsonString(), got.ToJsonString());
    }

    [Fact]
    public async Task ASettingThatSavesAReference_NeedsTheRightToUseTheSecret_HiddenMissingAndEnvironmentRefusedAlike_AnAdministratorIsToldWhy()
    {
        using var dir = new SecretsTempDir();
        var configStore = new InMemoryConfigStore();
        var registry = new QdConfigRegistry();
        registry.SetStore(configStore);
        registry.Add(new QdStoredConfigProvider(new QdStoredConfigProviderOptions
        {
            Id = "billing", Title = "Billing",
            Sections = [new() { Id = "invoices", Settings = [new() { Key = "apiKey", Type = QdConfigEntryTypes.Secret }] }],
        }));
        registry.Start();
        await registry.ReadyAsync();
        var secrets = new QdSecrets(new QdSecretsOptions { Store = new JsonFileSecretStore(dir.File("secrets.json")), Keys = SecretsFixtures.KeysOf(1), Logger = new SecretsTestLogger() });
        await secrets.StartAsync();
        try
        {
            registry.SetSecretResolver(new QdConfigSecretResolver(secrets));
            await secrets.SetAsync("prod/db", Hidden);
            await secrets.SetAsync("prod/db@prod", "env-record-value-1");
            await secrets.SetAsync("open/shared", Open);
            await secrets.PutFolderAsync("prod", new QdSecretFolderPut { Rules = [new QdSecretRule { Subject = new QdSecretRuleSubject { Kind = "group", Id = "readers" }, Actions = ["read"] }] });
            var service = new QdConfigService(registry);
            var ann = QdConfigContext.For(new QdConfigCaller(null, "ann", ["config:write"], ["cws"]), "api");
            var root = QdConfigContext.For(new QdConfigCaller(null, "root", ["config:write", "secrets:admin"]), "api");
            async Task<string?> Set(string name, QdConfigContext context)
            {
                try
                {
                    await service.UpdateAsync("billing", "invoices", new QdConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { ["apiKey"] = new JsonObject { ["secretRef"] = name } } }, context);
                    return null;
                }
                catch (QdConfigException e) { return e.Errors!["apiKey"]; }
            }
            var refusals = new HashSet<string?>();
            foreach (var name in new[] { "prod/db", "prod/nope", "prod/db@prod" }) refusals.Add(await Set(name, ann));
            Assert.Equal([Refusal], refusals);
            Assert.Equal("there is no secret prod/nope", await Set("prod/nope", root));
            Assert.Null(await Set("open/shared", ann));
            Assert.Null(await Set("prod/db", root));
        }
        finally { secrets.Stop(); }
    }

    [Fact]
    public async Task AFlowThatNewlyReadsASecret_NeedsTheRightToUseIt_ExistingReferencesKeepWorking()
    {
        await using var h = await ConnectionsApiHost.StartAsync(qd => qd.AddFlows(f => f.Background(false)));
        var editor = await h.Host.UserWithPermissionsAsync(h.Root, "editor", "flows:read", "flows:edit", "commands:execute");
        async Task<HttpResponseMessage> Put(string name, string value) => await h.Host.PutAsync($"secrets/{name}", h.Root, new { value });
        Assert.Equal(201, S(await Put("prod/db", Hidden)));
        Assert.Equal(201, S(await Put("open/shared", Open)));
        Assert.Equal(200, S(await h.Host.PutAsync("secrets/-/folders/prod", h.Root, new { rules = new[] { new { subject = new { kind = "group", id = "readers" }, actions = new[] { "read" } } } })));
        static object Def(string secret)
        {
            var template = "{{ secrets[\"" + secret + "\"] }}";
            return new JsonObject
            {
                ["schema"] = 1,
                ["nodes"] = new JsonArray(
                    new JsonObject { ["id"] = "t", ["type"] = "trigger.webhook", ["config"] = new JsonObject { ["secret"] = template } },
                    new JsonObject { ["id"] = "e", ["type"] = "control.end", ["config"] = new JsonObject() }),
                ["edges"] = new JsonArray(new JsonObject { ["id"] = "e1", ["from"] = "t", ["to"] = "e", ["port"] = "out" }),
            };
        }
        Task<HttpResponseMessage> Post(string token, object body) => h.Host.PostAsync("flows", token, body);
        var refused = await Post(editor, new { name = "sneaky", definition = Def("prod/db") });
        Assert.Equal(400, S(refused));
        Assert.Contains(Refusal, (await ConnectionsApiHost.Json(refused)).GetProperty("message").GetString());
        Assert.Equal(201, S(await Post(editor, new { name = "fine", definition = Def("open/shared") })));
        var mine = await Post(h.Root, new { name = "admins", definition = Def("prod/db") });
        Assert.Equal(201, S(mine));
        var id = (await ConnectionsApiHost.Json(mine)).GetProperty("id").GetString();
        // an edit that leaves an existing reference alone is not refused for the person who may not use it
        var loaded = await ConnectionsApiHost.Json(await h.Host.GetAsync($"flows/{id}", editor));
        var keep = await h.Host.PutAsync($"flows/{id}", editor, new { title = "x", definition = Def("prod/db"), expectedRevision = loaded.GetProperty("draftRevision").GetInt32() });
        Assert.Equal(200, S(keep));
        // a name that is not in the vault yet is judged by the folders above it, like the secret it may become (re-review finding 3)
        var planted = await h.Host.PutAsync($"flows/{id}", editor, new { definition = Def("prod/other-hidden-1"), expectedRevision = (await ConnectionsApiHost.Json(keep)).GetProperty("draftRevision").GetInt32() });
        Assert.Equal(400, S(planted));
        Assert.Equal(201, S(await Put("prod/other-hidden-2", "x-value-12345")));
        var bad = await h.Host.PutAsync($"flows/{id}", editor, new { definition = Def("prod/other-hidden-2"), expectedRevision = (await ConnectionsApiHost.Json(keep)).GetProperty("draftRevision").GetInt32() });
        Assert.Equal(400, S(bad));
    }

    [Fact]
    public async Task AJobThatNewlyReadsASecret_NeedsTheRightToUseIt_AUnchangedReferenceAndAPermittedOneGoThrough()
    {
        using var dir = new SecretsTempDir();
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true, DataDir = dir.Path });
        var vault = h.Service<QdSecrets>();
        await vault.SetAsync("prod/db", Hidden);
        await vault.SetAsync("open/shared", Open);
        await vault.PutFolderAsync("prod", new QdSecretFolderPut { Rules = [new QdSecretRule { Subject = new QdSecretRuleSubject { Kind = "group", Id = "readers" }, Actions = ["read"] }] });
        var ann = new Qodalis.Server.Security.QdPrincipal("ann", "ann", ["jobs:read", "jobs:manage", "jobs:edit", "commands:execute"]) { Groups = ["cws"] };
        var root = new Qodalis.Server.Security.QdPrincipal("root", "root", ["*"]);
        static JsonNode Job(string name, string secret) => new JsonObject
        {
            ["name"] = name, ["interval"] = "1m", ["permissions"] = new JsonArray("commands:execute"),
            ["run"] = new JsonObject { ["type"] = "command", ["commands"] = new JsonArray("echo {{ secrets[\"" + secret + "\"] }}") },
        };
        var refused = await Assert.ThrowsAsync<Qodalis.Server.Plugin.Jobs.Definitions.JobDefinitionException>(() => h.Jobs.CreateAsync(ann, Job("sneaky", "prod/db")));
        Assert.Contains(Refusal, refused.Message);
        await h.Jobs.CreateAsync(ann, Job("fine", "open/shared"));
        var mine = await h.Jobs.CreateAsync(root, Job("admins", "prod/db"));
        // an update that leaves the existing reference alone is not refused for the person who may not use it
        await h.Jobs.UpdateAsync(ann, "admins", Job("admins", "prod/db"), JsonValue.Create(mine.Revision));
    }

    [Fact]
    public async Task APlugin_CreatesItsOwnSecretsOnlyWhereTheRulesLetIt_NotInsideAFolderThatCutsItOffNorInAMount()
    {
        var vault = _h.Secrets;
        await vault.PutFolderAsync("locked", new QdSecretFolderPut { Rules = [new QdSecretRule { Subject = new QdSecretRuleSubject { Kind = "plugin", Id = "mailer" }, Actions = ["write"] }], Inherit = false });
        static async Task<bool> Scoped(Task task)
        {
            try { await task; return false; }
            catch (QdSecretScopeException) { return true; }
        }
        Assert.True(await Scoped(vault.Scoped("weather").SetAsync("locked/x", "weather-value-12")));
        Assert.False(await Scoped(vault.Scoped("mailer").SetAsync("locked/x", "mailer-value-123")));
        Assert.False(await Scoped(vault.Scoped("weather").SetAsync("free/x", "weather-value-12")));
        Assert.Equal(201, S(await _h.Host.PostAsync("secrets/-/mounts", _adm, new { id = "v", path = "vault/v", backend = "fake", settings = new { address = "https://vault.example", token = TokenValue } })));
        Assert.True(await Scoped(vault.Scoped("weather").SetAsync("vault/v/new", "weather-value-12")));
    }

    [Fact]
    public async Task ANameWithAnAt_NamesAnEnvironmentRecord_AndNeverResolvesByReference()
    {
        var vault = _h.Secrets;
        foreach (var at in Fixture["atIsUnresolved"]!.AsArray().Select(n => n!.GetValue<string>()))
        {
            await vault.SetAsync(at.Split('@')[0], "base-value-123456");
            var stored = true;
            try { await vault.SetAsync(at, "env-record-value-1"); }
            catch (QdSecretException) { stored = false; } // an environment the server does not know has no record
            Assert.Null(vault.Get(at));
            Assert.Null(vault.Resolve($"secret://{at}"));
            Assert.Null(vault.Use("flow:f").Get(at));
            if (stored) Assert.Equal("env-record-value-1", vault.Get(at, null, exact: true));
        }
    }
}
