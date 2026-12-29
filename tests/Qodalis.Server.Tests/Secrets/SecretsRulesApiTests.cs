using System.Text.Json;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>The HTTP routes with rules (spec 1b.4): 404 for a hidden secret, 403 for a missing right, who may edit rules, the access check, and a server with no rules.</summary>
public sealed class SecretsRulesApiTests : IAsyncLifetime
{
    private SecretsApiHost _h = null!;
    private string _other = "", _outsider = "", _ruler = "";

    public async Task InitializeAsync()
    {
        _h = await SecretsApiHost.StartAsync();
        var root = _h.Root;
        _other = await _h.Host.UserWithPermissionsAsync(root, "other", "secrets:read", "commands:execute");
        _outsider = await _h.Host.UserWithPermissionsAsync(root, "outsider", "secrets:read", "secrets:write", "secrets:reveal", "commands:execute");
        _ruler = await _h.Host.UserWithPermissionsAsync(root, "ruler", "secrets:read", "secrets:write", "commands:execute");
        Assert.Equal(201, (int)(await _h.Put("prod/db", new { value = "prod-db-value-1" }, _h.Admin)).StatusCode);
        Assert.Equal(201, (int)(await _h.Put("prod/api", new { value = "prod-api-value-1" }, _h.Admin)).StatusCode);
        Assert.Equal(201, (int)(await _h.Put("public/info", new { value = "public-info-val1" }, _h.Admin)).StatusCode);
        // The folder has rules for the group of the user reader, the user writer and the user ruler (admin)
        var folder = await _h.Host.PutAsync("secrets/-/folders/prod", _h.Admin, new
        {
            description = "Production",
            rules = new object[]
            {
                new { subject = new { kind = "group", id = "reader-group" }, actions = new[] { "read" } },
                new { subject = new { kind = "user", id = "writer" }, actions = new[] { "write" } },
                new { subject = new { kind = "user", id = "ruler" }, actions = new[] { "admin" } },
                new { subject = new { kind = "user", id = "revealer" }, actions = new[] { "reveal" } },
            },
        });
        Assert.Equal(200, (int)folder.StatusCode);
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static Task<JsonElement> Json(HttpResponseMessage res) => UsersTestHost.ReadJsonAsync(res);

    private static int Status(HttpResponseMessage res) => (int)res.StatusCode;

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, string token, object? body = null) => _h.Host.SendAsync(method, $"secrets{url}", token, body);

    [Fact]
    public async Task ListsCountsAndFoldersShowAPersonOnlyWhatTheRulesLetThemRead_TheHiddenSecretAnswers404OnEveryRoute()
    {
        var other = await Json(await _h.Get("", _other));
        Assert.Equal(["public/info"], other.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(1, other.GetProperty("total").GetInt32());
        Assert.Equal(1, (await Json(await _h.Get("/overview", _other))).GetProperty("total").GetInt32());
        Assert.Equal(["public"], (await Json(await _h.Get("/folders", _other))).EnumerateArray().Select(f => f.GetProperty("path").GetString()!).Where(p => !p.StartsWith('$')));
        foreach (var (method, url, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get, "/prod/db", null),
            (HttpMethod.Delete, "/prod/db", null),
            (HttpMethod.Post, "/prod/db/-/reveal", new { reason = "testing" }),
            (HttpMethod.Get, "/prod/db/-/versions", null),
            (HttpMethod.Get, "/prod/db/-/activity", null),
            (HttpMethod.Get, "/prod/db/-/access", null),
            (HttpMethod.Post, "/prod/db/-/rotate", new { generate = new { kind = "token" } }),
            (HttpMethod.Put, "/prod/db/-/rules", new { rules = Array.Empty<object>() }),
        })
            Assert.Equal(404, Status(await Send(method, url, _outsider, body)));
        // writing a name only the folders above can judge answers as a name that is not there does (re-review finding 2)
        var hiddenPut = await Send(HttpMethod.Put, "/prod/db", _outsider, new { value = "x-value-123456" });
        var missingPut = await Send(HttpMethod.Put, "/prod/not-there", _outsider, new { value = "x-value-123456" });
        Assert.Equal((Status(missingPut), (await Json(missingPut)).GetProperty("code").GetString()), (Status(hiddenPut), (await Json(hiddenPut)).GetProperty("code").GetString()));
        var reader = await Json(await _h.Get("", _h.Reader));
        Assert.Equal(["prod/api", "prod/db", "public/info"], reader.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(200, Status(await _h.Get("/prod/db", _h.Reader)));
        Assert.Equal(3, (await Json(await _h.Get("", _h.Admin))).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task AVisibleSecretWithoutTheRightAnswers403_Write_Reveal_Delete()
    {
        var res = await _h.Put("prod/db", new { value = "x-value-123456" }, _h.Reader);
        Assert.Equal(403, Status(res));
        Assert.Equal("forbidden", (await Json(res)).GetProperty("code").GetString());
        Assert.Equal(403, Status(await _h.Post("/prod/db/-/reveal", new { reason = "testing" }, _h.Reader)));
        // writer holds the global write permission and the write rule, not the admin action: no delete
        Assert.Equal(403, Status(await _h.Delete("prod/db", "", _h.Writer)));
        Assert.Equal(200, Status(await _h.Put("prod/db", new { value = "written-by-writer-1" }, _h.Writer)));
        Assert.Equal("written-by-writer-1", (await Json(await _h.Post("/prod/db/-/reveal", new { reason = "testing" }, _h.Revealer))).GetProperty("value").GetString());
        Assert.Equal(201, Status(await _h.Put("prod/new", new { value = "new-by-writer-1111" }, _h.Writer)));
        Assert.Equal(403, Status(await _h.Put("prod/new2", new { value = "new-by-reader-1111" }, _h.Reader)));
        Assert.Equal(200, Status(await _h.Delete("prod/db", "", _ruler)));
    }

    [Fact]
    public async Task WhoMayEditRules_SecretsAdminOrSecretsWriteWithTheAdminAction_TheAccessAnswerSaysWhereEachRuleComesFrom()
    {
        var body = new { rules = new[] { new { subject = new { kind = "user", id = "other" }, actions = new[] { "read" } } }, inherit = true };
        Assert.Equal(403, Status(await Send(HttpMethod.Put, "/prod/api/-/rules", _h.Writer, body)));
        Assert.Equal(403, Status(await Send(HttpMethod.Put, "/prod/api/-/rules", _h.Reader, body)));
        Assert.Equal(200, Status(await Send(HttpMethod.Put, "/prod/api/-/rules", _ruler, body)));
        var res = await _h.Get("/prod/api/-/access", _h.Reader);
        Assert.Equal(200, Status(res));
        var access = await Json(res);
        Assert.True(access.GetProperty("inherit").GetBoolean());
        var rules = access.GetProperty("rules").EnumerateArray().Select(r => r.GetRawText()).ToList();
        Assert.Contains("""{"subject":{"kind":"user","id":"other"},"actions":["read"],"origin":{"kind":"secret","path":"prod/api"}}""", rules);
        Assert.Contains("""{"subject":{"kind":"group","id":"reader-group","label":"reader-group"},"actions":["read"],"origin":{"kind":"folder","path":"prod"}}""", rules);
        Assert.Equal(400, Status(await Send(HttpMethod.Put, "/prod/api/-/rules", _h.Admin, new { rules = new[] { new { subject = new { kind = "robot", id = "x" }, actions = new[] { "read" } } } })));
        Assert.Equal(403, Status(await Send(HttpMethod.Put, "/-/folders/prod", _h.Writer, new { rules = Array.Empty<object>() })));
    }

    [Fact]
    public async Task AccessCheck_SaysYesOrNoWithTheReason_ForAUserAGroupAPluginAFlowAToken()
    {
        async Task<HttpResponseMessage> Q(string subject, string action = "read", string name = "prod/db", string? token = null) =>
            await Send(HttpMethod.Get, $"/-/access/check?name={Uri.EscapeDataString(name)}&subject={Uri.EscapeDataString(subject)}&action={action}", token ?? _h.Reader);
        var group = await Json(await Q("group:reader-group"));
        Assert.True(group.GetProperty("allowed").GetBoolean());
        Assert.Equal("rule", group.GetProperty("reason").GetString());
        var nobody = await Json(await Q("user:nobody"));
        Assert.False(nobody.GetProperty("allowed").GetBoolean());
        Assert.Equal("denied", nobody.GetProperty("reason").GetString());
        var plugin = await Json(await Q("plugin:weather", "use"));
        Assert.True(plugin.GetProperty("allowed").GetBoolean());
        Assert.Equal("baseline", plugin.GetProperty("reason").GetString());
        Assert.True((await Json(await Q("flow:f-1", "use", "public/info"))).GetProperty("allowed").GetBoolean());
        Assert.Equal(400, Status(await Q("bad")));
        Assert.Equal(400, Status(await Q("user:x", "fly")));
        Assert.Equal(404, Status(await Send(HttpMethod.Get, "/-/access/check?name=prod/db&subject=user:x", _other)));
    }

    [Fact]
    public async Task ServerWithNoRules_BehavesAsBefore_TheReaderOfTheFirstRoundSeesAndChangesWhatItsPermissionsAllow()
    {
        await using var plain = await SecretsApiHost.StartAsync();
        Assert.Equal(201, Status(await plain.Put("a/b", new { value = "plain-value-123" })));
        Assert.Equal(1, (await Json(await plain.Get("", plain.Reader))).GetProperty("total").GetInt32());
        Assert.Equal(403, Status(await plain.Put("a/b", new { value = "nope-value-1234" }, plain.Reader)));
        Assert.Equal(200, Status(await plain.Delete("a/b")));
    }
}
