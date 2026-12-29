using System.Text.Json;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>The folder routes (both address families), the root, rename with the references it rewrites, labels and the shapes the Console reads.</summary>
public sealed class SecretsFoldersApiTests : IAsyncLifetime
{
    private SecretsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await SecretsApiHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static Task<JsonElement> Json(HttpResponseMessage res) => UsersTestHost.ReadJsonAsync(res);

    private static int Status(HttpResponseMessage res) => (int)res.StatusCode;

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, string token, object? body = null) => _h.Host.SendAsync(method, $"secrets{url}", token, body);

    private static readonly object Rule = new { subject = new { kind = "group", id = "ops" }, actions = new[] { "read" } };

    [Fact]
    public async Task PutGetDeleteAtDashFolders_AndTheList_DescriptionRulesCount_DeletingNeedsAnEmptyFolder409NotEmpty()
    {
        Assert.Equal(201, Status(await _h.Put("prod/db", new { value = "prod-db-value-1" }, _h.Admin)));
        // `prod` is known (a secret lives in it), `ops/tools` is new
        Assert.Equal(200, Status(await Send(HttpMethod.Put, "/-/folders/prod", _h.Writer, new { description = "Production" })));
        Assert.Equal(201, Status(await Send(HttpMethod.Put, "/-/folders/ops/tools", _h.Writer, new { description = "Tools" })));
        var one = await Json(await _h.Get("/-/folders/prod", _h.Writer));
        Assert.Equal("prod", one.GetProperty("path").GetString());
        Assert.Equal("Production", one.GetProperty("description").GetString());
        Assert.Equal(0, one.GetProperty("rules").GetArrayLength());
        Assert.True(one.GetProperty("inherit").GetBoolean());
        Assert.Equal(1, one.GetProperty("count").GetInt32());
        Assert.True(one.GetProperty("explicit").GetBoolean());
        var list = (await Json(await _h.Get("/folders", _h.Writer))).EnumerateArray().Select(f => (f.GetProperty("path").GetString(), f.GetProperty("count").GetInt32(), f.TryGetProperty("description", out var d) ? d.GetString() : null)).ToList();
        foreach (var expected in new (string, int, string?)[] { ("ops", 0, null), ("ops/tools", 0, "Tools"), ("prod", 1, "Production"), ("$settings", 0, null), ("$connections", 0, null) })
            Assert.Contains(expected, list);
        Assert.Equal("not_empty", (await Json(await Send(HttpMethod.Delete, "/-/folders/prod", _h.Writer))).GetProperty("code").GetString());
        Assert.Equal("""{"deleted":true}""", (await Json(await Send(HttpMethod.Delete, "/-/folders/ops/tools", _h.Writer))).GetRawText());
        Assert.Equal(404, Status(await Send(HttpMethod.Delete, "/-/folders/ops/tools", _h.Writer)));
        Assert.Equal(400, Status(await Send(HttpMethod.Put, "/-/folders/$settings", _h.Admin, new { })));
        Assert.Equal(400, Status(await Send(HttpMethod.Put, "/-/folders/bad%20path", _h.Admin, new { })));
    }

    [Fact]
    public async Task Rename_NeedsSecretsAdmin_MovesTheSecretsAndAnswersWhatItRewrote()
    {
        Assert.Equal(201, Status(await _h.Put("prod/redis-pass", new { value = "redis-pass-value1" }, _h.Admin)));
        Assert.Equal(403, Status(await Send(HttpMethod.Post, "/-/folders/prod/rename", _h.Writer, new { to = "live" })));
        var renamed = await Send(HttpMethod.Post, "/-/folders/prod/rename", _h.Admin, new { to = "live" });
        Assert.Equal(200, Status(renamed));
        var text = await renamed.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(1, body.GetProperty("renamed").GetInt32());
        Assert.Equal("prod", body.GetProperty("from").GetString());
        Assert.Equal("live", body.GetProperty("to").GetString());
        Assert.Equal(0, body.GetProperty("unrewritten").GetArrayLength());
        Assert.Equal(200, Status(await _h.Get("/live/redis-pass", _h.Admin)));
        Assert.Equal(404, Status(await _h.Get("/prod/redis-pass", _h.Admin)));
        Assert.Equal(400, Status(await Send(HttpMethod.Post, "/-/folders/live/rename", _h.Admin, new { to = "" })));
        Assert.Equal(400, Status(await Send(HttpMethod.Post, "/-/folders/live/rename", _h.Admin, new { })));
        Assert.DoesNotContain("redis-pass-value1", text);
    }

    [Fact]
    public async Task Folders_PostCreates_GetPutDeleteAtFoldersPath_RenameAfterDash_InheritedRulesWithTheirOrigin_TheRootAtFoldersDashRoot()
    {
        var rule = """{"subject":{"kind":"group","id":"ops"},"actions":["read"]}""";
        Assert.Equal(201, Status(await Send(HttpMethod.Post, "/folders", _h.Admin, new { path = "prod", description = "Production" })));
        Assert.Equal(201, Status(await Send(HttpMethod.Put, "/folders/prod/db", _h.Admin, new { rules = new[] { Rule } })));
        var one = await Json(await _h.Get("/folders/prod/db", _h.Admin));
        Assert.Equal("prod/db", one.GetProperty("path").GetString());
        Assert.Equal([rule], one.GetProperty("rules").EnumerateArray().Select(r => r.GetRawText()));
        Assert.True(one.GetProperty("inherit").GetBoolean());
        Assert.Equal(0, one.GetProperty("inherited").GetArrayLength());
        await Send(HttpMethod.Put, "/folders/prod", _h.Admin, new { rules = new[] { new { subject = new { kind = "user", id = "ann" }, actions = new[] { "write" } } } });
        var child = await Json(await _h.Get("/folders/prod/db", _h.Admin));
        Assert.Equal(["""{"subject":{"kind":"user","id":"ann"},"actions":["write"],"origin":{"kind":"folder","path":"prod"}}"""], child.GetProperty("inherited").EnumerateArray().Select(r => r.GetRawText()));

        var root = await Send(HttpMethod.Get, "/folders/-/root", _h.Admin);
        Assert.Equal(200, Status(root));
        var rootBody = await Json(root);
        Assert.Equal("", rootBody.GetProperty("path").GetString());
        Assert.Equal(0, rootBody.GetProperty("rules").GetArrayLength());
        Assert.True(rootBody.GetProperty("inherit").GetBoolean());
        Assert.True(Status(await Send(HttpMethod.Put, "/folders/-/root", _h.Admin, new { description = "Everything", rules = new[] { new { subject = new { kind = "group", id = "all" }, actions = new[] { "use" } } } })) < 300);
        Assert.Equal(["""{"subject":{"kind":"group","id":"all"},"actions":["use"],"origin":{"kind":"folder","path":""}}"""], (await Json(await _h.Get("/folders/prod", _h.Admin))).GetProperty("inherited").EnumerateArray().Select(r => r.GetRawText()));
        // The root takes part in the decision and is not a folder of the list
        Assert.DoesNotContain("$root", (await Json(await _h.Get("/folders", _h.Admin))).EnumerateArray().Select(f => f.GetProperty("path").GetString()));
        await _h.Put("prod/db/key", new { value = "a-secret-value-1" }, _h.Admin);
        Assert.Equal(["prod/db", "prod", ""], (await Json(await _h.Get("/prod/db/key/-/access", _h.Admin))).GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("origin").GetProperty("path").GetString()));

        Assert.Equal(409, Status(await Send(HttpMethod.Delete, "/folders/prod/db", _h.Admin)));
        var renamed = await Json(await Send(HttpMethod.Post, "/folders/prod/-/rename", _h.Admin, new { to = "live" }));
        Assert.Equal(1, renamed.GetProperty("renamed").GetInt32());
        Assert.Equal("live", renamed.GetProperty("to").GetString());
        Assert.Equal(200, Status(await _h.Get("/live/db/key", _h.Admin)));
        Assert.Equal(404, Status(await Send(HttpMethod.Post, "/folders/live/-/unknown", _h.Admin, new { })));
    }
}

[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsRenameReferencesTests
{
    [Fact]
    public async Task RenamingAFolder_PointsTheSettingsAndTheConnectionsThatReferToItsSecretsAtTheNewNames_AndReportsNothingLeftBehind()
    {
        var provider = new Qodalis.Server.Abstractions.Config.QdStoredConfigProvider(new Qodalis.Server.Abstractions.Config.QdStoredConfigProviderOptions
        {
            Id = "billing",
            Title = "Billing",
            Sections = [new() { Id = "invoices", Settings = [new() { Key = "other", Type = Qodalis.Server.Abstractions.Config.QdConfigEntryTypes.Secret }] }],
        });
        await using var h = await SecretsApiHost.StartAsync(qd => qd.AddConfigProvider(provider));
        var service = h.Host.Service<Qodalis.Server.Abstractions.Config.IQdConfigService>();
        var connections = h.Host.Service<Qodalis.Server.Connections.QdConnections>();
        Assert.Equal(201, (int)(await h.Put("prod/redis", new { value = "redis-secret-value" }, h.Root)).StatusCode);
        Assert.Equal(201, (int)(await h.Put("prod/pw", new { value = "pw-secret-value-1" }, h.Root)).StatusCode);
        await service.UpdateAsync("billing", "invoices", new Qodalis.Server.Abstractions.Config.QdConfigUpdateRequest { Changes = new Dictionary<string, System.Text.Json.Nodes.JsonNode?> { ["other"] = new System.Text.Json.Nodes.JsonObject { ["secretRef"] = "prod/redis" } } }, Qodalis.Server.Abstractions.Config.QdConfigContext.For(null, "api"));
        await connections.CreateAsync(new Qodalis.Server.Abstractions.Connections.QdConnectionInput { Name = "main", Type = "postgres", Settings = Qodalis.Server.Tests.Connections.ConnectionsTestRig.Json("""{"host":"h","database":"d","password":{"secretRef":"prod/pw"}}""") });

        var res = await h.Host.SendAsync(HttpMethod.Post, "secrets/-/folders/prod/rename", h.Root, new { to = "live" });
        Assert.Equal(200, (int)res.StatusCode);
        var body = await UsersTestHost.ReadJsonAsync(res);
        Assert.Equal(2, body.GetProperty("renamed").GetInt32());
        Assert.Equal(1, body.GetProperty("references").GetProperty("settings").GetInt32());
        Assert.Equal(1, body.GetProperty("references").GetProperty("connections").GetInt32());
        Assert.Equal(2, body.GetProperty("references").GetProperty("updated").GetInt32());
        var view = await service.GetAsync("billing", Qodalis.Server.Abstractions.Config.QdConfigContext.For(null, "api"));
        Assert.Equal("live/redis", view.Sections[0].Entries.Single(e => e.Key == "other").SecretRef);
        Assert.Equal(["main"], connections.SecretUsage("live/pw").Select(u => u.Connection!));
        Assert.Empty(connections.SecretUsage("prod/pw"));
    }
}
