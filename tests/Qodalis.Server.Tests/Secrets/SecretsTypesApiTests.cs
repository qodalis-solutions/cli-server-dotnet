using System.Net;
using System.Text.Json;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>
/// The second-round routes of the secrets API (spec 1b.9a; port of Node's <c>secrets-types-api.test.ts</c>): names with slashes and the <c>/-/</c> action prefix, typed secrets,
/// versions, the list filters, the answers of the errors, reveals that are audited and rate limited, and the first-round routes unchanged.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsTypesApiTests : IAsyncLifetime
{
    private const string Pw = "zx9-very-secret-password-zx9";
    private SecretsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await SecretsApiHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static Task<JsonElement> Json(HttpResponseMessage res) => UsersTestHost.ReadJsonAsync(res);

    private static async Task<string> Code(HttpResponseMessage res) => (await Json(res)).GetProperty("code").GetString()!;

    private static int S(HttpResponseMessage res) => (int)res.StatusCode;

    private async Task<HttpResponseMessage> Expect(Task<HttpResponseMessage> call, int status)
    {
        var res = await call;
        Assert.Equal(status, S(res));
        return res;
    }

    private static string[] Names(JsonElement body) => [.. body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!)];

    // ---- secrets with paths

    [Fact]
    public async Task Put_CreatesATypedSecretUnderAPath_GetAnswersMetadataWithItsFieldsAndNoValue()
    {
        var put = await _h.Put("prod/db/password", new { type = "login", fields = new { username = "ann", password = Pw }, description = "main db" });
        Assert.Equal(201, S(put));
        var body = await Json(put);
        Assert.Equal("prod/db/password", body.GetProperty("name").GetString());
        Assert.Equal("login", body.GetProperty("type").GetString());
        Assert.Equal(["username", "password"], body.GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(1, body.GetProperty("version").GetInt32());
        Assert.True(body.GetProperty("readable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("owner").ValueKind);
        Assert.False(body.GetProperty("managed").GetBoolean());
        Assert.Equal("warn", body.GetProperty("onExpiry").GetString());
        Assert.Equal("ok", body.GetProperty("status").GetString());
        Assert.DoesNotContain(Pw, body.GetRawText());
        var one = await Json(await _h.Get("/prod/db/password", _h.Reader));
        Assert.Equal("prod/db/password", one.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Array, one.GetProperty("usedBy").ValueKind);
        Assert.Equal(0, one.GetProperty("usedBy").GetArrayLength());
        Assert.DoesNotContain(Pw, one.GetRawText());
        Assert.Equal(200, S(await _h.Put("prod/db/password", new { fields = new { password = Pw + "2" } })));
        Assert.Equal("not_found", await Code(await _h.Get("/prod/nothing", _h.Reader)));
        Assert.Equal("invalid_name", await Code(await _h.Put("bad%20name", new { value = "x" })));
        // `-` is the marker of an action, never a segment of a name: a PUT behind it is no route
        Assert.Equal(404, S(await _h.Put("a/-/b", new { value = "x" })));
    }

    [Fact]
    public async Task Errors_InvalidWithTheFields_TypeChange_VersionConflict_TooLarge_Managed()
    {
        await Expect(_h.Put("l", new { type = "login", fields = new { password = Pw } }), 201);
        var bad = await _h.Put("m", new { type = "login", fields = new { token = "x", password = 5 } });
        Assert.Equal(400, S(bad));
        var badBody = await Json(bad);
        Assert.Equal("invalid", badBody.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.String, badBody.GetProperty("fields").GetProperty("token").ValueKind);
        Assert.Equal(JsonValueKind.String, badBody.GetProperty("fields").GetProperty("password").ValueKind);
        var typeChange = await _h.Put("l", new { type = "text", value = "x" });
        Assert.Equal(409, S(typeChange));
        Assert.Equal("type_change", await Code(typeChange));
        var conflict = await _h.Put("l", new { fields = new { password = "abc-abc-abc" }, expectedVersion = 5 });
        Assert.Equal(409, S(conflict));
        Assert.Equal("version_conflict", await Code(conflict));
        var big = await _h.Put("big", new { value = new string('a', 65537) });
        Assert.Equal(413, S(big));
        Assert.Equal("too_large", await Code(big));
        await _h.Vault.SetAsync("config:p:s:k", "managed-value-1", new Qodalis.Server.Abstractions.Secrets.QdSecretSetOptions { Managed = true });
        Assert.Equal("managed", await Code(await _h.Put("config:p:s:k", new { value = "x" })));
        Assert.Equal("managed", await Code(await _h.Delete("config:p:s:k")));
        Assert.Equal(400, S(await _h.Put("status", new { value = "x" })));
    }

    [Fact]
    public async Task Put_ABodyWithoutContentChangesOnlyTheMetadataAndMakesNoVersion_AClearedDescriptionIsEmpty()
    {
        await Expect(_h.Put("k", new { value = Pw, description = "one" }), 201);
        var meta = await Json(await Expect(_h.Put("k", new { description = "" }), 200));
        Assert.Equal(1, meta.GetProperty("version").GetInt32());
        Assert.Equal("", meta.TryGetProperty("description", out var d) ? d.GetString() : "");
        Assert.Equal(Pw, ValueOf(await Json(await _h.Post("/k/reveal", new { reason = "checking" }, _h.Revealer))));
    }

    // ---- the list

    private async Task Seeded()
    {
        async Task Put(string n, object body) => await Expect(_h.Put(n, body), 201);
        await Put("prod/db", new { type = "login", fields = new { password = Pw } });
        await Put("prod/api/key", new { value = "k-1234567890" });
        await Put("prod/api/token", new { value = "t-1234567890" });
        await Put("dev/db", new { type = "keyvalue", fields = new { A = "1" } });
        await Put("root-one", new { value = "r-1234567890" });
        await Put("db:legacy", new { value = "l-1234567890" });
        await _h.Vault.SetAsync("config:p:s:k", "managed-value-1", new Qodalis.Server.Abstractions.Secrets.QdSecretSetOptions { Managed = true });
        await _h.Vault.SetAsync("connection:c:password", "managed-value-2", new Qodalis.Server.Abstractions.Secrets.QdSecretSetOptions { Managed = true });
    }

    private async Task<JsonElement> List(string query) => await Json(await _h.Get($"?{query}", _h.Reader));

    [Fact]
    public async Task TheListItemHasTheSecondRoundShapeAndNoValue()
    {
        await Seeded();
        var res = await List("q=prod/db");
        var item = res.GetProperty("items")[0];
        Assert.Equal("prod/db", item.GetProperty("name").GetString());
        Assert.Equal("login", item.GetProperty("type").GetString());
        Assert.Equal(["password"], item.GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(1, item.GetProperty("version").GetInt32());
        Assert.Equal(0, item.GetProperty("usedBy").GetProperty("settings").GetInt32());
        Assert.Equal(0, item.GetProperty("usedBy").GetProperty("connections").GetInt32());
        Assert.Equal(JsonValueKind.String, item.GetProperty("createdAt").ValueKind);
        Assert.Equal(JsonValueKind.String, item.GetProperty("rotatedAt").ValueKind);
        Assert.DoesNotContain(Pw, res.GetRawText());
        Assert.False(item.TryGetProperty("value", out _));
    }

    [Fact]
    public async Task Folder_TakesTheFolderAndEverythingBelow_DirectOnlyItsOwn_TheRootIsEmptyFolderWithDirect()
    {
        await Seeded();
        Task<JsonElement> Get(string q) => List($"{q}&managed=false");
        Assert.Equal(["prod/api/key", "prod/api/token", "prod/db"], Names(await Get("folder=prod")));
        Assert.Equal(["prod/db"], Names(await Get("folder=prod&direct=true")));
        Assert.Equal(["prod/api/key", "prod/api/token"], Names(await Get("folder=prod/api")));
        Assert.Equal(["db:legacy", "root-one"], Names(await Get("folder=&direct=true")));
        Assert.Equal(6, (await Get("folder=")).GetProperty("total").GetInt32());
        Assert.Empty(Names(await Get("folder=nothing")));
        // a name that merely starts with the text is not in the folder
        Assert.Empty(Names(await Get("folder=pro")));
    }

    [Fact]
    public async Task TypeManagedOwnerSortAndDir()
    {
        await Seeded();
        Assert.Equal(["prod/db"], Names(await List("type=login&managed=false")));
        Assert.Equal(["dev/db"], Names(await List("type=keyvalue")));
        Assert.Equal(["config:p:s:k", "connection:c:password"], Names(await List("managed=true")));
        Assert.Equal(6, (await List("managed=false")).GetProperty("total").GetInt32());
        Assert.Equal(["config:p:s:k"], Names(await List("folder=%24settings&managed=true")));
        Assert.Equal(["connection:c:password"], Names(await List("folder=%24connections&managed=true")));
        Assert.Equal(["root-one", "prod/db"], Names(await List("managed=false&sort=name&dir=desc")).Take(2));
        Assert.Equal(2, Names(await List("managed=false&sort=updatedAt&dir=asc&size=2")).Length);
        Assert.Equal(400, S(await _h.Get("?sort=bogus", _h.Reader)));
        Assert.Equal(400, S(await _h.Get("?dir=sideways", _h.Reader)));
        Assert.Equal(400, S(await _h.Get("?type=bogus", _h.Reader)));
    }

    [Fact]
    public async Task ReadableFalseListsOnlyTheUnreadableOnes()
    {
        await Seeded();
        Assert.Equal(0, (await List("readable=false")).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Folders_TheUserFoldersWithTheCountBelowThemAndTheTwoBuiltInOnes()
    {
        await Seeded();
        var res = await _h.Get("/folders", _h.Reader);
        Assert.Equal(200, S(res));
        Assert.Equal(
            """[{"path":"dev","count":1},{"path":"prod","count":3},{"path":"prod/api","count":2},{"path":"$settings","count":1,"builtin":"settings"},{"path":"$connections","count":1,"builtin":"connections"}]""",
            (await Json(res)).GetRawText().Replace(" ", "").Replace("\n", ""));
    }

    // ---- versions

    private async Task WithHistory()
    {
        await Expect(_h.Put("prod/db", new { type = "login", fields = new { username = "ann", password = "old-old-old-1" }, comment = "created" }), 201);
        await Expect(_h.Put("prod/db", new { fields = new { password = "new-new-new-2" }, comment = "changed the password" }), 200);
    }

    [Fact]
    public async Task Versions_PageTheHistoryNewestFirst_WithTheFieldsAndWhatChanged_NeverAValue()
    {
        await WithHistory();
        var res = await _h.Get("/prod/db/-/versions", _h.Reader);
        Assert.Equal(200, S(res));
        var body = await Json(res);
        Assert.Equal(2, body.GetProperty("total").GetInt32());
        var items = body.GetProperty("items");
        Assert.Equal(2, items[0].GetProperty("version").GetInt32());
        Assert.True(items[0].GetProperty("current").GetBoolean());
        Assert.Equal("changed the password", items[0].GetProperty("comment").GetString());
        Assert.Equal(["username", "password"], items[0].GetProperty("fields").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(["password"], items[0].GetProperty("changedFields").EnumerateArray().Select(f => f.GetString()));
        Assert.True(items[0].GetProperty("readable").GetBoolean());
        Assert.Equal(1, items[1].GetProperty("version").GetInt32());
        Assert.False(items[1].GetProperty("current").GetBoolean());
        Assert.Equal("created", items[1].GetProperty("comment").GetString());
        Assert.Equal(["username", "password"], items[1].GetProperty("changedFields").EnumerateArray().Select(f => f.GetString()));
        Assert.False(string.IsNullOrEmpty(items[0].GetProperty("createdBy").GetString()));
        Assert.DoesNotMatch("old-old|new-new", body.GetRawText());
        Assert.Equal([1], (await Json(await _h.Get("/prod/db/-/versions?page=2&size=1", _h.Reader))).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("version").GetInt32()));
        Assert.Equal(404, S(await _h.Get("/missing/-/versions", _h.Reader)));
    }

    private static string ValueOf(JsonElement body) => body.GetProperty("value").GetString()!;

    [Fact]
    public async Task Reveal_OfAFieldAndOfAVersion_NeedRevealPermission_AnswerNoStore_AndAreAuditedWithoutTheValue()
    {
        await WithHistory();
        Assert.Equal(403, S(await _h.Post("/prod/db/-/reveal", new { }, _h.Writer)));
        var field = await _h.Post("/prod/db/-/reveal", new { field = "username" }, _h.Revealer);
        Assert.Equal(200, S(field));
        Assert.Equal("""{"value":"ann"}""", (await Json(field)).GetRawText());
        Assert.Equal("no-store", field.Headers.CacheControl?.ToString());
        Assert.Equal("new-new-new-2", ValueOf(await Json(await _h.Post("/prod/db/-/reveal", new { }, _h.Revealer))));
        Assert.Equal(404, S(await _h.Post("/prod/db/-/reveal", new { field = "nope" }, _h.Revealer)));
        Assert.Equal("old-old-old-1", ValueOf(await Json(await _h.Post("/prod/db/-/versions/1/reveal", new { }, _h.Revealer))));
        Assert.Equal("ann", ValueOf(await Json(await _h.Post("/prod/db/-/versions/1/reveal", new { field = "username" }, _h.Revealer))));
        Assert.Equal(404, S(await _h.Post("/prod/db/-/versions/9/reveal", new { }, _h.Revealer)));
        var audit = await _h.AuditAsync(5);
        var lines = audit.Select(e => $"{e.Event} {e.Details}").ToList();
        Assert.Contains(lines, l => System.Text.RegularExpressions.Regex.IsMatch(l, "^secrets\\.reveal prod/db"));
        Assert.Contains(lines, l => System.Text.RegularExpressions.Regex.IsMatch(l, "^secrets\\.reveal prod/db.*v1"));
        Assert.DoesNotMatch("old-old|new-new|ann\"", JsonSerializer.Serialize(audit));
        // the first-round form still works for a one-segment name and still wants a reason
        await _h.Put("k", new { value = Pw });
        Assert.Equal(400, S(await _h.Post("/k/reveal", new { }, _h.Revealer)));
        Assert.Equal(Pw, ValueOf(await Json(await _h.Post("/k/reveal", new { reason = "checking" }, _h.Revealer))));
    }

    [Fact]
    public async Task AReveal_IsRefusedAndTheValueWithheld_WhenItCannotBeAudited()
    {
        await WithHistory();
        _h.Audit.Fail = true;
        var res = await _h.Post("/prod/db/-/reveal", new { }, _h.Revealer);
        Assert.Equal(500, S(res));
        Assert.DoesNotContain("new-new", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Restore_MakesANewVersionWithTheOldValueAndAComment_NeedsWrite_AndIsAudited()
    {
        await WithHistory();
        Assert.Equal(403, S(await _h.Post("/prod/db/-/versions/1/restore", new { }, _h.Reader)));
        var res = await _h.Post("/prod/db/-/versions/1/restore", new { }, _h.Writer);
        Assert.Equal(200, S(res));
        var body = await Json(res);
        Assert.Equal("prod/db", body.GetProperty("name").GetString());
        Assert.Equal(3, body.GetProperty("version").GetInt32());
        Assert.DoesNotContain("old-old", body.GetRawText());
        Assert.Equal("old-old-old-1", ValueOf(await Json(await _h.Post("/prod/db/-/reveal", new { field = "password" }, _h.Revealer))));
        var first = (await Json(await _h.Get("/prod/db/-/versions", _h.Reader))).GetProperty("items")[0];
        Assert.Equal(3, first.GetProperty("version").GetInt32());
        Assert.Equal("restored from v1", first.GetProperty("comment").GetString());
        var audit = await _h.AuditAsync(3);
        Assert.Contains(audit, e => e.Event == "secrets.restore" && e.Details!.StartsWith("prod/db"));
        Assert.Equal(404, S(await _h.Post("/prod/db/-/versions/42/restore", new { }, _h.Writer)));
    }

    [Fact]
    public async Task DeleteVersion_NeedsAdmin_AndRefusesTheCurrentOne()
    {
        await WithHistory();
        Assert.Equal(403, S(await _h.Delete("prod/db/-/versions/1", "", _h.Revealer)));
        Assert.Equal(400, S(await _h.Delete("prod/db/-/versions/2", "", _h.Admin)));
        Assert.Equal("""{"deleted":true}""", (await Json(await _h.Delete("prod/db/-/versions/1", "", _h.Admin))).GetRawText());
        Assert.Equal(1, (await Json(await _h.Get("/prod/db/-/versions", _h.Reader))).GetProperty("total").GetInt32());
        Assert.Equal(404, S(await _h.Delete("prod/db/-/versions/1", "", _h.Admin)));
    }

    [Fact]
    public async Task ARevealOfAVersionNumberThatIsNotAnInteger_Is400()
    {
        await WithHistory();
        Assert.Equal(400, S(await _h.Post("/prod/db/-/versions/0/reveal", new { }, _h.Revealer)));
        Assert.Equal(400, S(await _h.Post("/prod/db/-/versions/x/reveal", new { }, _h.Revealer)));
    }
}

/// <summary>Reveals are rate limited per person (Node: <c>revealRateLimit</c>): 429 with <c>retryAfterSeconds</c>, and the limit counts the version reveals too.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsRevealRateLimitTests : IAsyncLifetime
{
    private SecretsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await SecretsApiHost.StartAsync(qd => qd.SecretsOptions.RevealRateLimitMax = 3);

    public async Task DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task RevealsAreRateLimitedPerPerson_429WithRetryAfterSeconds_AndTheLimitCountsTheVersionRevealsToo()
    {
        const string Pw = "zx9-very-secret-password-zx9";
        Assert.Equal(201, (int)(await _h.Put("k", new { value = Pw })).StatusCode);
        Assert.Equal(200, (int)(await _h.Put("k", new { value = Pw + "2" })).StatusCode);
        Assert.Equal(200, (int)(await _h.Post("/k/-/reveal", new { }, _h.Revealer)).StatusCode);
        Assert.Equal(200, (int)(await _h.Post("/k/-/versions/1/reveal", new { }, _h.Revealer)).StatusCode);
        Assert.Equal(200, (int)(await _h.Post("/k/reveal", new { reason = "checking" }, _h.Revealer)).StatusCode);
        var limited = await _h.Post("/k/-/reveal", new { }, _h.Revealer);
        Assert.Equal(429, (int)limited.StatusCode);
        var body = await UsersTestHost.ReadJsonAsync(limited);
        Assert.Equal("rate_limited", body.GetProperty("code").GetString());
        Assert.True(body.GetProperty("retryAfterSeconds").GetInt32() > 0);
        Assert.True(limited.Headers.Contains("Retry-After"));
        Assert.DoesNotContain(Pw, body.GetRawText());
    }
}
