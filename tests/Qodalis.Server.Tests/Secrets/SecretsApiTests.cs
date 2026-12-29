using System.Text.Json;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>The secrets API (<c>/api/v1/qd/secrets</c>): permissions, status codes, values never in a body, reveal with a reason, audit, status, a wrong master key.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsApiTests : IAsyncLifetime
{
    private const string Secret = "correct-horse-battery-staple";
    private SecretsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await SecretsApiHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static Task<JsonElement> Json(HttpResponseMessage res) => UsersTestHost.ReadJsonAsync(res);

    private static async Task<string> Code(HttpResponseMessage res) => (await Json(res)).GetProperty("code").GetString()!;

    [Fact]
    public async Task RefusesCallersWithoutSecretsRead_AndAnswers401WithoutAToken()
    {
        Assert.Equal(403, (int)(await _h.Get("", _h.Nobody)).StatusCode);
        Assert.Equal(401, (int)(await _h.Host.GetAsync("secrets")).StatusCode);
        Assert.Equal(200, (int)(await _h.Get("")).StatusCode);
    }

    [Fact]
    public async Task Put_Creates201AndReplaces200_ListsWithoutAValue_AndGetShowsMetadataAndUsedBy()
    {
        var put = await _h.Put("db:password", new { value = Secret, description = "the db" });
        Assert.Equal(201, (int)put.StatusCode);
        var created = await Json(put);
        Assert.Equal(["name", "owner", "managed", "createdAt", "updatedAt", "type", "description", "version", "rotatedAt", "kid", "fields", "readable", "environments", "onExpiry", "status", "usedBy"], created.EnumerateObject().Select(p => p.Name));
        Assert.Equal("db:password", created.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("owner").ValueKind);
        Assert.False(created.GetProperty("managed").GetBoolean());
        Assert.Equal(1, created.GetProperty("version").GetInt32());
        Assert.True(created.GetProperty("readable").GetBoolean());
        Assert.DoesNotContain(Secret, created.GetRawText());
        Assert.Equal(200, (int)(await _h.Put("db:password", new { value = Secret + "2" })).StatusCode);
        var listRes = await _h.Get("");
        Assert.Equal("no-store", listRes.Headers.CacheControl?.ToString());
        var list = await Json(listRes);
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        var item = list.GetProperty("items")[0];
        Assert.Equal(2, item.GetProperty("version").GetInt32());
        Assert.Equal(0, item.GetProperty("usedBy").GetProperty("settings").GetInt32());
        Assert.Equal(0, item.GetProperty("usedBy").GetProperty("connections").GetInt32());
        Assert.DoesNotContain(Secret, list.GetRawText());
        Assert.False(item.TryGetProperty("value", out _));
        var one = await Json(await _h.Get("/db:password"));
        Assert.Equal(0, one.GetProperty("usedBy").GetArrayLength());
        Assert.DoesNotContain(Secret, one.GetRawText());
        var missing = await _h.Get("/missing");
        Assert.Equal(404, (int)missing.StatusCode);
        Assert.Equal("not_found", await Code(missing));
        Assert.Equal(400, (int)(await _h.Get("/bad%20name")).StatusCode);
        Assert.Equal("invalid_name", await Code(await _h.Get("/bad%20name")));
    }

    [Fact]
    public async Task List_IsPaged_FiltersByTextOwnerAndManaged_AndABadPageIs400()
    {
        foreach (var n in new[] { "a:one", "a:two", "b:three" }) Assert.Equal(201, (int)(await _h.Put(n, new { value = "v" })).StatusCode);
        Assert.Equal(200, (int)(await _h.Put("a:one", new { owner = "plug" })).StatusCode);
        var paged = await Json(await _h.Get("?size=2&page=2"));
        Assert.Equal(3, paged.GetProperty("total").GetInt32());
        Assert.Equal(["b:three"], paged.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(["a:two"], (await Json(await _h.Get("?q=TWO"))).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(["a:one"], (await Json(await _h.Get("?owner=plug"))).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(2, (await Json(await _h.Get("?owner=none"))).GetProperty("total").GetInt32());
        Assert.Equal(2, (await Json(await _h.Get("?owner="))).GetProperty("total").GetInt32());
        Assert.Equal(0, (await Json(await _h.Get("?managed=true"))).GetProperty("total").GetInt32());
        Assert.Equal(400, (int)(await _h.Get("?size=101")).StatusCode);
        Assert.Equal(400, (int)(await _h.Get("?page=0")).StatusCode);
    }

    [Fact]
    public async Task Put_WithoutAValueChangesOnlyTheMetadata_ErrorsAre400_ReservedNamesAreRefused()
    {
        await _h.Put("k", new { value = Secret });
        var before = await Json(await _h.Get("/k"));
        var meta = await _h.Put("k", new { description = "now described" });
        Assert.Equal(200, (int)meta.StatusCode);
        var info = await Json(meta);
        Assert.Equal("now described", info.GetProperty("description").GetString());
        // A change of the metadata makes no version (second round: only a change of the value does)
        Assert.Equal(1, info.GetProperty("version").GetInt32());
        Assert.Equal(before.GetProperty("rotatedAt").GetString(), info.GetProperty("rotatedAt").GetString());
        Assert.Equal(400, (int)(await _h.Put("new", new { description = "x" })).StatusCode);
        Assert.Equal(400, (int)(await _h.Put("k", new { value = 5 })).StatusCode);
        Assert.Equal(400, (int)(await _h.Put("k", new { description = 5 })).StatusCode);
        Assert.Equal(400, (int)(await _h.Put("k", "{\"value\":\"v\",\"owner\":\"\"}")).StatusCode);
        var reserved = await _h.Put("config:x:y:z", new { value = "v" });
        Assert.Equal(400, (int)reserved.StatusCode);
        Assert.Equal("invalid", await Code(reserved));
        Assert.Equal(400, (int)(await _h.Put("connection:c", new { value = "v" })).StatusCode);
        Assert.Equal(403, (int)(await _h.Put("k", new { value = "v" }, _h.Nobody)).StatusCode);
        Assert.Equal(403, (int)(await _h.Put("k", new { value = "v" }, _h.Reader)).StatusCode);
        // the value still opens
        var reveal = await _h.Post("/k/reveal", new { reason = "checking" }, _h.Revealer);
        Assert.Equal(Secret, (await Json(reveal)).GetProperty("value").GetString());
    }

    [Fact]
    public async Task Delete_Is404_409Managed_409InUseUnlessForced_AndNeedsSecretsWrite()
    {
        await _h.Put("gone", new { value = "v" });
        await _h.Vault.SetAsync("config:p:s:k", "managed-value", new QdSecretSetOptions { Managed = true });
        Assert.Equal(404, (int)(await _h.Delete("missing")).StatusCode);
        var managed = await _h.Delete("config:p:s:k");
        Assert.Equal(409, (int)managed.StatusCode);
        Assert.Equal("managed", await Code(managed));
        Assert.Equal(409, (int)(await _h.Put("config:p:s:k", new { value = "x" })).StatusCode);
        Assert.Equal(403, (int)(await _h.Delete("gone", "", _h.Nobody)).StatusCode);
        Assert.Equal(403, (int)(await _h.Delete("gone", "", _h.Reader)).StatusCode);
        var deleted = await _h.Delete("gone");
        Assert.Equal(200, (int)deleted.StatusCode);
        Assert.True((await Json(deleted)).GetProperty("deleted").GetBoolean());
        Assert.Null(_h.Vault.Get("gone"));
    }

    [Fact]
    public async Task Reveal_NeedsThePermissionAndAReasonOf3To200Characters_AnswersNoStore_AndIsAuditedWithTheReason()
    {
        await _h.Put("token", new { value = Secret });
        Assert.Equal(403, (int)(await _h.Post("/token/reveal", new { reason = "support case 1" }, _h.Writer)).StatusCode);
        Assert.Equal(400, (int)(await _h.Post("/token/reveal", new { }, _h.Revealer)).StatusCode);
        Assert.Equal(400, (int)(await _h.Post("/token/reveal", new { reason = "ab" }, _h.Revealer)).StatusCode);
        Assert.Equal(400, (int)(await _h.Post("/token/reveal", new { reason = new string('x', 201) }, _h.Revealer)).StatusCode);
        Assert.Equal(404, (int)(await _h.Post("/nope/reveal", new { reason = "support case 1" }, _h.Revealer)).StatusCode);
        var ok = await _h.Post("/token/reveal", new { reason = "  support case 1  " }, _h.Revealer);
        Assert.Equal(200, (int)ok.StatusCode);
        Assert.Equal("no-store", ok.Headers.CacheControl?.ToString());
        var body = await Json(ok);
        Assert.Equal(["value"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(Secret, body.GetProperty("value").GetString());
        var entry = (await _h.AuditAsync(2)).Single(e => e.Event == "secrets.reveal");
        Assert.Equal("revealer", entry.Actor);
        Assert.Equal("revealer", entry.Username);
        Assert.Equal("token: support case 1", entry.Details);
    }

    [Fact]
    public async Task AReveal_WhoseAuditWriteFails_Answers500WithoutTheValue()
    {
        await _h.Put("token", new { value = Secret });
        _h.Audit.Fail = true;
        var res = await _h.Post("/token/reveal", new { reason = "support case 2" }, _h.Revealer);
        Assert.Equal(500, (int)res.StatusCode);
        var text = await res.Content.ReadAsStringAsync();
        Assert.Equal("audit_failed", JsonDocument.Parse(text).RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain(Secret, text);
        _h.Audit.Fail = false;
        Assert.Equal(200, (int)(await _h.Post("/token/reveal", new { reason = "support case 2" }, _h.Revealer)).StatusCode);
    }

    [Fact]
    public async Task EveryChangeAndTheRevealProduceAnAuditEntryWithTheNameAndTheActor_NeverTheValue()
    {
        // each entry is written without waiting: wait for it before the next call, so their order is the order of the calls
        await _h.Put("a", new { value = Secret });
        await _h.AuditAsync(1);
        await _h.Put("a", new { value = Secret + "!" });
        await _h.AuditAsync(2);
        await _h.Put("a", new { description = "d" });
        await _h.AuditAsync(3);
        await _h.Post("/a/reveal", new { reason = "because" }, _h.Revealer);
        await _h.AuditAsync(4);
        await _h.Delete("a");
        var ours = await _h.AuditAsync(5);
        Assert.Equal(["secrets.create", "secrets.set", "secrets.update", "secrets.reveal", "secrets.delete"], ours.Select(e => e.Event));
        foreach (var e in ours)
        {
            Assert.Contains("a", e.Details);
            Assert.False(string.IsNullOrEmpty(e.Actor));
            Assert.DoesNotContain(Secret, JsonSerializer.Serialize(e));
        }
        Assert.Equal(["writer", "writer", "writer"], ours.Take(3).Select(e => e.Actor));
    }

    [Fact]
    public async Task NoValueAppearsInAnyAnswerButReveal()
    {
        var answers = new List<string>();
        async Task Keep(Task<HttpResponseMessage> call) => answers.Add(await (await call).Content.ReadAsStringAsync());
        await Keep(_h.Put("x", new { value = Secret }));
        await Keep(_h.Put("x", new { value = Secret + "2" }));
        await Keep(_h.Put("x", new { description = "d" }));
        await Keep(_h.Get(""));
        await Keep(_h.Get("/x"));
        await Keep(_h.Get("/status"));
        await Keep(_h.Post("/migrate", null, _h.Root));
        await Keep(_h.Post("/rekey", null, _h.Root));
        await Keep(_h.Put("x", new { value = 5 }));
        await Keep(_h.Delete("x"));
        Assert.Equal(10, answers.Count);
        Assert.All(answers, a => Assert.DoesNotContain(Secret, a));
    }

    [Fact]
    public async Task Status_IsNoneBeforeTheFirstWrite_ThenGeneratedWithAKidAndFilesOfMode0600()
    {
        var before = await Json(await _h.Get("/status"));
        Assert.Equal("file", before.GetProperty("backend").GetString());
        Assert.Equal("none", before.GetProperty("keySource").GetString());
        Assert.True(before.GetProperty("writable").GetBoolean());
        Assert.Equal(0, before.GetProperty("unreadable").GetInt32());
        Assert.Equal(0, before.GetProperty("needsRekey").GetInt32());
        Assert.Equal(JsonValueKind.Array, before.GetProperty("plainTextSettings").ValueKind);
        Assert.Equal(0, before.GetProperty("plainTextSettings").GetArrayLength());
        Assert.Equal(0, before.GetProperty("previousKids").GetArrayLength());
        Assert.False(before.TryGetProperty("kid", out _));
        Assert.False(File.Exists(_h.Dir.File("secrets.key")));
        Assert.False(File.Exists(_h.Dir.File("secrets.json")));
        Assert.Equal(201, (int)(await _h.Put("x", new { value = "v" })).StatusCode);
        var after = await Json(await _h.Get("/status"));
        Assert.Equal(["backend", "environment", "keySource", "kid", "previousKids", "unreadable", "needsRekey", "writable", "plainTextSettings"], after.EnumerateObject().Select(p => p.Name));
        Assert.Equal("generated", after.GetProperty("keySource").GetString());
        Assert.Matches("^[0-9a-f]{16}$", after.GetProperty("kid").GetString()!);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_h.Dir.File("secrets.key")));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_h.Dir.File("secrets.json")));
        }
    }

    [Fact]
    public async Task AdminRoutes_NeedSecretsAdmin_AnswerTheirCounts_AndAreAudited()
    {
        Assert.Equal(403, (int)(await _h.Post("/migrate", null, _h.Revealer)).StatusCode);
        Assert.Equal(403, (int)(await _h.Post("/rekey", null, _h.Revealer)).StatusCode);
        var migrate = await _h.Post("/migrate", null, _h.Root);
        Assert.Equal(200, (int)migrate.StatusCode);
        Assert.Equal("{\"moved\":0,\"failed\":0}", (await migrate.Content.ReadAsStringAsync()).Replace(" ", ""));
        await _h.Put("x", new { value = "v" }, _h.Root);
        var rekey = await _h.Post("/rekey", null, _h.Root);
        Assert.Equal("{\"rewrapped\":0,\"unreadable\":0}", (await rekey.Content.ReadAsStringAsync()).Replace(" ", ""));
        var events = (await _h.AuditAsync(3)).Select(e => e.Event).ToList();
        Assert.Contains("secrets.migrate", events);
        Assert.Contains("secrets.rekey", events);
        Assert.Equal("0 moved, 0 failed", (await _h.AuditAsync(3)).Single(e => e.Event == "secrets.migrate").Details);
    }

    [Fact]
    public async Task AWrongMasterKeyListsTheSecretsAsUnreadable_RevealIs409WithTheKid_AndTheServerRuns()
    {
        string Key(byte b) => Convert.ToHexString(Enumerable.Repeat(b, 32).ToArray());
        var one = await SecretsApiHost.StartAsync(qd => qd.ConfigureSecrets(o => o.Key = Key(1)), _h.Dir, accounts: false);
        var w1 = await one.Host.UserWithPermissionsAsync(one.Root, "w", "secrets:read", "secrets:write", "secrets:reveal");
        Assert.Equal(201, (int)(await one.Put("db", new { value = Secret }, w1)).StatusCode);
        var kid = (await Json(await one.Get("/db", w1))).GetProperty("kid").GetString()!;
        one.Vault.Stop();
        await one.Host.DisposeAsync();
        var two = await SecretsApiHost.StartAsync(qd => qd.ConfigureSecrets(o => o.Key = Key(2)), _h.Dir, accounts: false);
        try
        {
            var w2 = await two.Host.UserWithPermissionsAsync(two.Root, "w", "secrets:read", "secrets:write", "secrets:reveal");
            var item = (await Json(await two.Get("", w2))).GetProperty("items")[0];
            Assert.Equal("db", item.GetProperty("name").GetString());
            Assert.False(item.GetProperty("readable").GetBoolean());
            Assert.Equal(kid, item.GetProperty("kid").GetString());
            var res = await two.Post("/db/reveal", new { reason = "trying" }, w2);
            Assert.Equal(409, (int)res.StatusCode);
            var body = await Json(res);
            Assert.Contains(kid, body.GetProperty("error").GetString());
            Assert.Equal("unreadable", body.GetProperty("code").GetString());
            Assert.Equal(1, (await Json(await two.Get("/status", w2))).GetProperty("unreadable").GetInt32());
        }
        finally
        {
            two.Vault.Stop();
            await two.Host.DisposeAsync();
        }
    }

    [Fact]
    public async Task AValueOver64KiBIs413TooLarge()
    {
        await _h.Put("x", new { value = "v" });
        var res = await _h.Put("x", "{\"value\":\"" + new string('y', 70000) + "\"}");
        Assert.Equal(413, (int)res.StatusCode);
        Assert.Equal("too_large", await Code(res));
    }
}
