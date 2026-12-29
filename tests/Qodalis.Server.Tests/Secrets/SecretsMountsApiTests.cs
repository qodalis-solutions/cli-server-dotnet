using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Extensions;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>The mount routes and commands (spec 1b.8/1b.9a): permissions, status codes, pages, tests with a rate limit, no value or credential in any answer or audit entry (port of secrets-mounts-api.test.ts).</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsMountsApiTests : IAsyncLifetime
{
    private const string Token = "tok-api-secret-0001";
    private const string Value = "db-password-in-the-backend-77";
    private SecretsApiHost _h = null!;
    private readonly FakeBackend _backend = new() { Capabilities = new QdSecretBackendCapabilities(true, false, true) };

    public async Task InitializeAsync()
    {
        _backend.Set("db/password", value: Value);
        _backend.Set("app/config", "keyvalue", fields: new JsonObject { ["host"] = "db.internal" });
        _h = await SecretsApiHost.StartAsync(qd =>
        {
            qd.ConfigureSecrets(o => { o.MountTestRateLimitMax = 3; o.MountTestRateLimitWindow = TimeSpan.FromMinutes(1); });
            qd.AddSecretBackend(_backend);
            qd.AddSecretMount("fromcode", "codevault", "fake", new JsonObject { ["address"] = "a", ["token"] = Token });
        });
        // the mount of the code reads at start
        for (var i = 0; i < 100 && _h.Vault.DescribeSync("codevault/db/password") == null; i++) await Task.Delay(20);
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static Task<JsonElement> Json(HttpResponseMessage res) => UsersTestHost.ReadJsonAsync(res);

    private static int S(HttpResponseMessage res) => (int)res.StatusCode;

    private static readonly object Body = new { id = "prod", path = "vault/prod", backend = "fake", settings = new { address = "https://v.example", token = Token }, description = "Production vault" };

    private static object With(object body, params (string Key, object? Value)[] changes)
    {
        var node = JsonSerializer.SerializeToNode(body)!.AsObject();
        foreach (var (k, v) in changes) node[k] = JsonSerializer.SerializeToNode(v);
        return node;
    }

    private static string Raw(string text) => text;

    [Fact]
    public async Task ListsTheBackendsWithTheirFieldsAndWhatTheyCanDo_ACodeMountIsListedReadOnly()
    {
        var backends = await Json(await _h.Get("/-/backends", _h.Reader));
        Assert.Equal(1, backends.GetArrayLength());
        Assert.Equal("fake", backends[0].GetProperty("id").GetString());
        Assert.Equal("Fake vault", backends[0].GetProperty("title").GetString());
        Assert.Equal("""{"write":true,"versions":false,"list":true}""", backends[0].GetProperty("capabilities").GetRawText());
        Assert.Equal([("address", "string"), ("token", "secret")], backends[0].GetProperty("fields").EnumerateArray().Select(f => (f.GetProperty("key").GetString()!, f.GetProperty("type").GetString()!)));
        var list = await Json(await _h.Get("/-/mounts", _h.Reader));
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        var item = list.GetProperty("items")[0];
        Assert.Equal(("fromcode", "code", "ok", 2, "codevault"), (item.GetProperty("id").GetString(), item.GetProperty("origin").GetString(), item.GetProperty("state").GetString(), item.GetProperty("count").GetInt32(), item.GetProperty("path").GetString()));
        Assert.DoesNotContain(Token, list.GetRawText());
    }

    [Fact]
    public async Task Creates201_Shows_ListsAPage_Updates_Refreshes_AndRemoves_ItsSecretsAppearInTheVaultAndLeaveWithIt()
    {
        var created = await _h.Post("/-/mounts", Body, _h.Admin);
        Assert.Equal(201, S(created));
        var c = await Json(created);
        Assert.Equal(("prod", "vault/prod", "fake", "stored", "ok", 2, true, 300, 1), (c.GetProperty("id").GetString(), c.GetProperty("path").GetString(), c.GetProperty("backend").GetString(), c.GetProperty("origin").GetString(), c.GetProperty("state").GetString(), c.GetProperty("count").GetInt32(), c.GetProperty("writable").GetBoolean(), c.GetProperty("refreshSeconds").GetInt32(), c.GetProperty("version").GetInt32()));
        Assert.True(c.GetProperty("secrets").GetProperty("token").GetProperty("isSet").GetBoolean());
        Assert.Equal("https://v.example", c.GetProperty("settings").GetProperty("address").GetString());
        Assert.DoesNotContain(Token, c.GetRawText());
        Assert.Equal("prod", (await Json(await _h.Get("/-/mounts/prod", _h.Reader))).GetProperty("id").GetString());
        var page = await Json(await _h.Get("/-/mounts?page=1&size=1", _h.Reader));
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal(1, page.GetProperty("items").GetArrayLength());
        var list = await Json(await _h.Get("?folder=vault/prod", _h.Reader));
        Assert.Equal(["vault/prod/app/config", "vault/prod/db/password"], list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.DoesNotContain(Value, list.GetRawText());
        var overview = await Json(await _h.Get("/overview", _h.Reader));
        var mount = overview.GetProperty("mounts").EnumerateArray().Single(m => m.GetProperty("id").GetString() == "prod");
        Assert.Equal(("vault/prod", "fake", "ok", 2), (mount.GetProperty("path").GetString(), mount.GetProperty("backend").GetString(), mount.GetProperty("state").GetString(), mount.GetProperty("count").GetInt32()));
        var folders = await Json(await _h.Get("/folders", _h.Reader));
        var folder = folders.EnumerateArray().Single(f => f.GetProperty("path").GetString() == "vault/prod");
        Assert.Equal((2, "prod"), (folder.GetProperty("count").GetInt32(), folder.GetProperty("mount").GetString()));
        var upd = await _h.Host.PutAsync("secrets/-/mounts/prod", _h.Admin, new { description = "Prod", refreshSeconds = 60, expectedVersion = 1 });
        Assert.Equal(200, S(upd));
        var u = await Json(upd);
        Assert.Equal(("Prod", 60, 2), (u.GetProperty("description").GetString(), u.GetProperty("refreshSeconds").GetInt32(), u.GetProperty("version").GetInt32()));
        Assert.Equal(409, S(await _h.Host.PutAsync("secrets/-/mounts/prod", _h.Admin, new { description = "x", expectedVersion = 1 })));
        var refreshed = await Json(await _h.Post("/-/mounts/prod/refresh", null, _h.Admin));
        Assert.Equal(("prod", "ok"), (refreshed.GetProperty("id").GetString(), refreshed.GetProperty("state").GetString()));
        Assert.Equal("""{"deleted":true}""", (await Json(await _h.Delete("-/mounts/prod", "", _h.Admin))).GetRawText());
        Assert.Equal(404, S(await _h.Get("/-/mounts/prod", _h.Reader)));
        Assert.Equal(404, S(await _h.Get("/vault/prod/db/password", _h.Reader)));
        var audit = string.Join("\n", (await _h.AuditAsync(4)).Select(e => $"{e.Event} {e.Details}"));
        Assert.Contains("secrets.mount.create prod (vault/prod)", audit);
        Assert.DoesNotContain(Token, audit);
        Assert.DoesNotContain(Value, audit);
    }

    [Fact]
    public async Task NeedsSecretsReadToLookAndSecretsAdminToChange_ACodeMountCannotBeChanged()
    {
        Assert.Equal(401, S(await _h.Host.GetAsync("secrets/-/mounts")));
        Assert.Equal(403, S(await _h.Post("/-/mounts", Body, _h.Writer)));
        Assert.Equal(403, S(await _h.Post("/-/mounts/test", new { backend = "fake", settings = new { } }, _h.Writer)));
        Assert.Equal(403, S(await _h.Post("/-/mounts/fromcode/refresh", null, _h.Writer)));
        Assert.Equal(403, S(await _h.Post("/-/mounts/fromcode/test", null, _h.Writer)));
        Assert.Equal(403, S(await _h.Delete("-/mounts/fromcode", "", _h.Writer)));
        var refused = await _h.Delete("-/mounts/fromcode", "", _h.Admin);
        Assert.Equal(409, S(refused));
        Assert.Equal("read_only_origin", (await Json(refused)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Validates_AFieldProblemIs400WithFields_APathOverAnotherMountOrOverBuiltInSecretsIs409_ABadIdIs400()
    {
        var missing = await _h.Post("/-/mounts", With(Body, ("settings", new { address = "x" })), _h.Admin);
        Assert.Equal(400, S(missing));
        var m = await Json(missing);
        Assert.Equal(("invalid", "is required"), (m.GetProperty("code").GetString(), m.GetProperty("fields").GetProperty("token").GetString()));
        Assert.Contains("unknown", (await Json(await _h.Post("/-/mounts", With(Body, ("backend", "nope")), _h.Admin))).GetProperty("fields").GetProperty("backend").GetString());
        Assert.Equal("overlaps", (await Json(await _h.Post("/-/mounts", With(Body, ("path", "codevault/inner")), _h.Admin))).GetProperty("code").GetString());
        Assert.Equal(201, S(await _h.Put("team/db", new { value = "abc12345" })));
        Assert.Equal("not_empty", (await Json(await _h.Post("/-/mounts", With(Body, ("path", "team")), _h.Admin))).GetProperty("code").GetString());
        Assert.Equal(400, S(await _h.Post("/-/mounts", With(Body, ("id", "bad id")), _h.Admin)));
        Assert.Equal(400, S(await _h.Get("/-/mounts/bad%20id", _h.Reader)));
        Assert.Equal(400, S(await _h.Get("/-/mounts?page=0", _h.Reader)));
    }

    [Fact]
    public async Task TestsBeforeSavingAndAfter_TheMessageHoldsNoCredential_TheTestsAreRateLimited_AFieldProblemGivesTheSlotBack()
    {
        Task<HttpResponseMessage> Post(object b) => _h.Post("/-/mounts/test", b, _h.Admin);
        // a body that fails validation ran nothing: its slot is given back (three tests are allowed here)
        for (var i = 0; i < 4; i++) Assert.Equal(400, S(await Post(new { backend = "fake", settings = new { } })));
        var ok = await Post(new { backend = "fake", settings = new { address = "a", token = Token } });
        Assert.Equal(200, S(ok));
        var okBody = await Json(ok);
        Assert.Equal((true, "1.2.3", 2), (okBody.GetProperty("ok").GetBoolean(), okBody.GetProperty("serverVersion").GetString(), okBody.GetProperty("secrets").GetInt32()));
        _backend.Fail = "permission denied";
        var bad = await Json(await Post(new { backend = "fake", settings = new { address = "a", token = Token } }));
        Assert.False(bad.GetProperty("ok").GetBoolean());
        Assert.Contains("permission denied", bad.GetProperty("message").GetString());
        Assert.DoesNotContain(Token, bad.GetProperty("message").GetString());
        var saved = await Json(await _h.Post("/-/mounts/fromcode/test", null, _h.Admin));
        Assert.False(saved.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain(Token, saved.GetProperty("message").GetString());
        var limited = await Post(new { backend = "fake", settings = new { address = "a", token = Token } });
        Assert.Equal(429, S(limited));
        var l = await Json(limited);
        Assert.Equal("rate_limited", l.GetProperty("code").GetString());
        Assert.True(l.GetProperty("retryAfterSeconds").GetInt32() >= 1);
    }

    [Fact]
    public async Task AMountedSecretCanBeRevealed_WrittenThroughWhenTheBackendWrites_AndRefusesWhatTheBackendCannotDoWith409()
    {
        Assert.Equal(201, S(await _h.Post("/-/mounts", Body, _h.Admin)));
        var reveal = await _h.Post("/vault/prod/db/password/-/reveal", new { reason = "checking it" }, _h.Admin);
        Assert.Equal(200, S(reveal));
        Assert.Equal($$"""{"value":"{{Value}}"}""", (await Json(reveal)).GetRawText());
        Assert.DoesNotContain(Value, string.Join("\n", (await _h.AuditAsync(2)).Select(e => e.Details)));
        var put = await _h.Put("vault/prod/new/one", new { value = "brand-new-value-1" });
        Assert.Equal(201, S(put));
        var p = await Json(put);
        Assert.Equal(("vault/prod/new/one", "prod", true), (p.GetProperty("name").GetString(), p.GetProperty("mount").GetString(), p.GetProperty("readable").GetBoolean()));
        Assert.Equal("brand-new-value-1", _backend.Items["new/one"].Value);
        var calls = _backend.Calls.Where(c => c.StartsWith("put ")).ToList();
        Assert.Equal(["put new/one"], calls);
        var checks = new Func<Task<HttpResponseMessage>>[]
        {
            () => _h.Get("/vault/prod/db/password/-/versions", _h.Reader),
            () => _h.Post("/vault/prod/db/password/-/versions/1/restore", null, _h.Writer),
            () => _h.Host.PutAsync("secrets/vault/prod/db/password/-/rules", _h.Admin, new { rules = Array.Empty<object>() }),
            () => _h.Post("/folders/vault/prod/db/-/rename", new { to = "vault/prod/data" }, _h.Admin),
        };
        foreach (var call in checks)
        {
            var r = await call();
            Assert.Equal(409, S(r));
            Assert.Equal("mounted", (await Json(r)).GetProperty("code").GetString());
        }
        Assert.Equal("""{"deleted":true}""", (await Json(await _h.Delete("vault/prod/new/one"))).GetRawText());
        Assert.False(_backend.Items.ContainsKey("new/one"));
        // a read-only mount answers 409 to a write
        Assert.Equal(200, S(await _h.Host.PutAsync("secrets/-/mounts/prod", _h.Admin, new { readOnly = true, expectedVersion = 1 })));
        Assert.Equal("mounted", (await Json(await _h.Put("vault/prod/db/password", new { value = "changed-12345" }))).GetProperty("code").GetString());
    }

    // ---- the commands

    private Task<(int Status, string Text, JsonElement Body)> Structured(string line, string? token) =>
        ConfigCommands.RunAsync(_h.Host.Client, _h.Host.Service<ICliCommandRegistry>(), line, token);

    private async Task<(int Status, int ExitCode, string Plain)> Run(string line, string? token)
    {
        var (status, _, body) = await Structured(line, token);
        if (status != 200) return (status, -1, body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var e) ? e.GetString()! : "");
        var blocks = body.GetProperty("outputs").Deserialize<List<Qodalis.Server.Models.CliServerOutput>>(OutputV2VectorTests.Json)!;
        return (status, body.GetProperty("exitCode").GetInt32(), Qodalis.Server.Abstractions.Output.CliOutputDowngrade.RenderText(blocks));
    }

    [Fact]
    public void TheMountCommandsDeclareThePermissionOfTheirRoutes()
    {
        var secrets = _h.Host.Service<ICliCommandRegistry>().FindProcessor("secrets")!;
        var perms = secrets.Processors!.ToDictionary(p => p.Command, p => string.Join(",", p.RequiredPermissions!));
        Assert.Equal(("secrets:read", "secrets:read", "secrets:admin", "secrets:admin", "secrets:admin", "secrets:admin"),
            (perms["mounts"], perms["mount-backends"], perms["mount-add"], perms["mount-test"], perms["mount-refresh"], perms["mount-rm"]));
    }

    [Fact]
    public async Task AddAFromAFileOfSecretsInput_NeverAnArgument_List_Test_Refresh_AndRemove_JsonAnswersWhatTheApiAnswers()
    {
        Directory.CreateDirectory(Path.Combine(_h.Dir.Path, "secrets-input"));
        await File.WriteAllTextAsync(Path.Combine(_h.Dir.Path, "secrets-input", "vault-token"), Token + "\n");
        Assert.Equal(403, (await Run("secrets mount-add vault/prod --backend fake --setting address=https://v.example --secret token=@vault-token", _h.Writer)).Status);
        var added = await Run("secrets mount-add vault/prod --backend fake --id prod --setting address=https://v.example --secret token=@vault-token --json", _h.Admin);
        using var addedJson = JsonDocument.Parse(added.Plain);
        Assert.Equal(("prod", "ok", 2), (addedJson.RootElement.GetProperty("id").GetString(), addedJson.RootElement.GetProperty("state").GetString(), addedJson.RootElement.GetProperty("count").GetInt32()));
        Assert.DoesNotContain(Token, added.Plain);
        Assert.Matches("never taken from an argument", (await Run("secrets mount-add vault/x --backend fake --secret token=plain-on-the-line --setting address=a", _h.Admin)).Plain);
        using var listed = JsonDocument.Parse((await Run("secrets mounts --json", _h.Reader)).Plain);
        Assert.Equal(["fromcode", "prod"], listed.RootElement.GetProperty("items").EnumerateArray().Select(m => m.GetProperty("id").GetString()!).Order());
        Assert.Equal(2, listed.RootElement.GetProperty("total").GetInt32());
        Assert.Contains("\"fake\"", (await Run("secrets mount-backends --json", _h.Reader)).Plain);
        using var tested = JsonDocument.Parse((await Run("secrets mount-test prod --json", _h.Admin)).Plain);
        Assert.True(tested.RootElement.GetProperty("ok").GetBoolean());
        using var refreshed = JsonDocument.Parse((await Run("secrets mount-refresh prod --json", _h.Admin)).Plain);
        Assert.Equal("ok", refreshed.RootElement.GetProperty("state").GetString());
        Assert.Matches("Removed", (await Run("secrets mount-rm prod", _h.Admin)).Plain);
        Assert.Matches("no mount", (await Run("secrets mount-rm prod", _h.Admin)).Plain);
        var audit = string.Join("\n", (await _h.AuditAsync(1)).Select(e => $"{e.Event} {e.Details}"));
        Assert.Contains("secrets.mount.create", audit);
        Assert.DoesNotContain(Token, audit);
    }
}
