using System.Net.Http.Json;
using System.Text.Json;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;
using Qodalis.Cli.Tests.Secrets;

namespace Qodalis.Cli.Tests.Connections;

/// <summary>The connections API (<c>/api/v1/qcli/connections</c>): permissions, status codes, shapes, the picker route, tests with their rate limit, audit, no secret in any body.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class ConnectionsApiTests : IAsyncLifetime
{
    private const string Password = ConnectionsApiHost.Password;
    private ConnectionsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await ConnectionsApiHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static Task<JsonElement> Json(HttpResponseMessage res) => ConnectionsApiHost.Json(res);

    private static int Status(HttpResponseMessage res) => (int)res.StatusCode;

    private static object Sqlite(string file) => new { file };

    private static object Pg(object? _ = null) => ConnectionsApiHost.Pg();

    private static async Task<string> Code(HttpResponseMessage res) => (await Json(res)).GetProperty("code").GetString()!;

    [Fact]
    public async Task Permissions_ReadsNeedConnectionsRead_WritesConnectionsWrite_AnonymousIs401()
    {
        Assert.Equal(401, Status(await _h.Host.GetAsync("connections")));
        foreach (var url in new[] { "", "/types", "/x" }) Assert.Equal(403, Status(await _h.Get(url, _h.Nobody)));
        Assert.Equal(200, Status(await _h.Get("", _h.Reader)));
        Assert.Equal(200, Status(await _h.Get("/types", _h.Reader)));
        Assert.Equal(403, Status(await _h.Post("", _h.Reader, new { name = "a", type = "sqlite", settings = Sqlite("a.db") })));
        Assert.Equal(403, Status(await _h.Post("/test", _h.Reader, new { type = "sqlite", settings = Sqlite("a.db") })));
        Assert.Equal(403, Status(await _h.Put("/a/default", _h.Reader)));
        Assert.Equal(403, Status(await _h.Delete("/a", _h.Reader)));
        Assert.Equal(201, Status(await _h.Post("", _h.Writer, new { name = "a", type = "sqlite", settings = Sqlite("a.db") })));
    }

    [Fact]
    public async Task GetTypes_IsAPlainArray_IdTitleKindDialectFieldsAsDataTestable()
    {
        _h.Builder.AddConnectionTester("redis", _ => Task.FromResult(new CliConnectionTestOutcome(true)));
        var res = await _h.Get("/types", _h.Reader);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        var types = await Json(res);
        Assert.Equal(JsonValueKind.Array, types.ValueKind);
        var postgres = types.EnumerateArray().First(t => t.GetProperty("id").GetString() == "postgres");
        Assert.Equal(["id", "title", "kind", "dialect", "fields", "testable"], postgres.EnumerateObject().Select(p => p.Name));
        Assert.Equal("PostgreSQL", postgres.GetProperty("title").GetString());
        Assert.Equal("sql", postgres.GetProperty("kind").GetString());
        Assert.Equal("postgres", postgres.GetProperty("dialect").GetString());
        Assert.False(postgres.GetProperty("testable").GetBoolean());
        var host = postgres.GetProperty("fields")[0];
        Assert.Equal(["key", "label", "description", "type", "default", "validation", "placeholder", "endpoint"], host.EnumerateObject().Select(p => p.Name));
        Assert.Equal("""{"required":true}""", host.GetProperty("validation").GetRawText());
        Assert.Equal("db.example.com", host.GetProperty("placeholder").GetString());
        Assert.Equal("secret", postgres.GetProperty("fields").EnumerateArray().First(f => f.GetProperty("key").GetString() == "password").GetProperty("type").GetString());
        Assert.True(types.EnumerateArray().First(t => t.GetProperty("id").GetString() == "redis").GetProperty("testable").GetBoolean());
        Assert.False(types.EnumerateArray().First(t => t.GetProperty("id").GetString() == "mongodb").TryGetProperty("dialect", out _));
    }

    [Fact]
    public async Task ImplicitUsesAreListedInGetByName_LeftOutOfTheListCounts_AndDoNotBlockDeleteWithoutForce()
    {
        await _h.Post("", _h.Writer, new { name = "main", type = "sqlite", settings = Sqlite("a.db") });
        await _h.Post("", _h.Writer, new { name = "next", type = "sqlite", settings = Sqlite("b.db") });
        _h.Connections.AddUsageProvider(n => n == "main" ? [new CliConnectionUse("setting", Provider: "data-explorer", Section: "settings", Key: "database", Implicit: true)] : []);
        var list = await Json(await _h.Get("?q=main", _h.Reader));
        Assert.Equal("""{"total":0,"settings":0,"sources":0}""", list.GetProperty("items")[0].GetProperty("usedBy").GetRawText());
        Assert.Equal("""[{"kind":"setting","provider":"data-explorer","section":"settings","key":"database","implicit":true}]""", (await Json(await _h.Get("/main", _h.Reader))).GetProperty("usedBy").GetRawText());
        Assert.Equal(200, Status(await _h.Delete("/main", _h.Writer)));
        Assert.True((await Json(await _h.Get("/next", _h.Reader))).GetProperty("isDefault").GetBoolean());
    }

    [Fact]
    public async Task Post_Creates201WithTheRecordAndNoSecret_ListIsPagedWithUsedByCounts_GetByNameHasUsedByAsAnArray()
    {
        var created = await _h.Post("", _h.Writer, new { name = "main", type = "postgres", description = "orders", settings = Pg() });
        Assert.Equal(201, Status(created));
        var body = await Json(created);
        Assert.Equal(["name", "type", "kind", "description", "settings", "secrets", "isDefault", "origin", "version", "createdAt", "updatedAt"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal("""{"port":5432,"ssl":"off","host":"db.example.com","database":"app","username":"app"}""", body.GetProperty("settings").GetRawText());
        Assert.Equal("""{"password":{"isSet":true},"connectionString":{"isSet":false}}""", body.GetProperty("secrets").GetRawText());
        Assert.True(body.GetProperty("isDefault").GetBoolean());
        Assert.Equal("stored", body.GetProperty("origin").GetString());
        Assert.Equal(1, body.GetProperty("version").GetInt64());
        _h.Connections.AddUsageProvider(n => n == "main"
            ? [new CliConnectionUse("setting", Provider: "p", Section: "s", Key: "k", RequiresRestart: true), new CliConnectionUse("source", Source: "orders")]
            : []);
        await _h.Post("", _h.Writer, new { name = "other", type = "sqlite", settings = Sqlite("o.db") });
        var list = await Json(await _h.Get("?size=1&page=1", _h.Reader));
        Assert.Equal(2, list.GetProperty("total").GetInt32());
        Assert.Equal(["items", "total"], list.EnumerateObject().Select(p => p.Name));
        var first = list.GetProperty("items")[0];
        Assert.Equal("main", first.GetProperty("name").GetString());
        Assert.Equal("""{"total":2,"settings":1,"sources":1}""", first.GetProperty("usedBy").GetRawText());
        Assert.False(first.TryGetProperty("defaultInCode", out _));
        Assert.Equal(400, Status(await _h.Get("?size=0", _h.Reader)));
        Assert.Equal(0, (await Json(await _h.Get("?kind=redis", _h.Reader))).GetProperty("total").GetInt32());
        var one = await Json(await _h.Get("/main", _h.Reader));
        Assert.Equal("""[{"kind":"setting","provider":"p","section":"s","key":"k","requiresRestart":true},{"kind":"source","source":"orders"}]""", one.GetProperty("usedBy").GetRawText());
        var ghost = await _h.Get("/ghost", _h.Reader);
        Assert.Equal(404, Status(ghost));
        Assert.Equal("not_found", await Code(ghost));
        Assert.Equal(400, Status(await _h.Get("/bad%20name", _h.Reader)));
    }

    [Fact]
    public async Task Errors_CarryErrorCodeAndFields_Invalid400_Exists409_VersionConflict409()
    {
        var invalid = await _h.Post("", _h.Writer, new { name = "a", type = "postgres", settings = new { port = "abc" } });
        Assert.Equal(400, Status(invalid));
        var body = await Json(invalid);
        Assert.Equal("invalid", body.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.String, body.GetProperty("error").ValueKind);
        var fields = body.GetProperty("fields");
        Assert.Equal("is required", fields.GetProperty("host").GetString());
        Assert.Equal("is required", fields.GetProperty("database").GetString());
        Assert.True(fields.TryGetProperty("port", out _));
        Assert.True((await Json(await _h.Post("", _h.Writer, new { name = "none", type = "sqlite", settings = Sqlite("a.db") }))).GetProperty("fields").TryGetProperty("name", out _));
        Assert.True((await Json(await _h.Post("", _h.Writer, new { name = "a", type = "nonsense", settings = new { } }))).GetProperty("fields").TryGetProperty("type", out _));
        Assert.Equal(400, Status(await _h.Post("", _h.Writer, new { settings = new { } })));
        Assert.Equal(201, Status(await _h.Post("", _h.Writer, new { name = "a", type = "sqlite", settings = Sqlite("a.db") })));
        var dup = await _h.Post("", _h.Writer, new { name = "a", type = "sqlite", settings = Sqlite("a.db") });
        Assert.Equal(409, Status(dup));
        Assert.Equal("exists", await Code(dup));
        var stale = await _h.Put("/a", _h.Writer, new { settings = Sqlite("b.db"), expectedVersion = 9 });
        Assert.Equal(409, Status(stale));
        Assert.Equal("version_conflict", await Code(stale));
    }

    [Fact]
    public async Task BodiesOfTheWrongShapeAre400WithTheirField()
    {
        var notObject = await _h.Post("", _h.Writer, new { name = "a", type = "sqlite", settings = "x" });
        Assert.Equal(400, Status(notObject));
        Assert.Equal("must be an object", (await Json(notObject)).GetProperty("fields").GetProperty("settings").GetString());
        var desc = await _h.Post("", _h.Writer, new { name = "a", type = "sqlite", description = 5 });
        Assert.Equal("must be text", (await Json(desc)).GetProperty("fields").GetProperty("description").GetString());
        await _h.Post("", _h.Writer, new { name = "a", type = "sqlite", settings = Sqlite("a.db") });
        var version = await _h.Put("/a", _h.Writer, new { expectedVersion = "x" });
        Assert.Equal("must be a number", (await Json(version)).GetProperty("fields").GetProperty("expectedVersion").GetString());
        Assert.Equal(400, Status(await _h.Post("/test", _h.Writer, new { settings = new { } })));
    }

    [Fact]
    public async Task Put_ReturnsTheRecordAndRestartNeeded_AKeyLeftOutIsKept_NullClears_SecretRefPoints()
    {
        await _h.Post("", _h.Writer, new { name = "main", type = "postgres", settings = Pg() });
        _h.Connections.AddUsageProvider(_ => [new CliConnectionUse("setting", Provider: "p", Section: "s", Key: "k", RequiresRestart: true)]);
        var put = await _h.Put("/main", _h.Writer, new { settings = new { host = "other.example.com", password = Password }, expectedVersion = 1 });
        Assert.Equal(200, Status(put));
        var body = await Json(put);
        Assert.Equal(2, body.GetProperty("version").GetInt64());
        Assert.Equal("other.example.com", body.GetProperty("settings").GetProperty("host").GetString());
        Assert.True(body.GetProperty("secrets").GetProperty("password").GetProperty("isSet").GetBoolean());
        Assert.Equal("""[{"kind":"setting","provider":"p","section":"s","key":"k","requiresRestart":true}]""", body.GetProperty("restartNeeded").GetRawText());
        Assert.Equal(Password, _h.Secrets.Get("connection:main:password"));
        await _h.Secrets.SetAsync("shared:pw", "shared-password-1");
        var reference = await Json(await _h.Put("/main", _h.Writer, new { settings = new { password = new { secretRef = "shared:pw" } }, expectedVersion = 2 }));
        Assert.Equal("""{"isSet":true,"secretRef":"shared:pw"}""", reference.GetProperty("secrets").GetProperty("password").GetRawText());
        var bad = await _h.Put("/main", _h.Writer, new { settings = new { password = new { secretRef = "missing" } }, expectedVersion = 3 });
        var badBody = await Json(bad);
        Assert.Equal("invalid", badBody.GetProperty("code").GetString());
        // a writer who is not an administrator hears the one message of every refusal
        Assert.Equal("that secret does not exist or you may not use it", badBody.GetProperty("fields").GetProperty("password").GetString());
        var cleared = await Json(await _h.Put("/main", _h.Writer, new { settings = new { password = (string?)null }, expectedVersion = 3 }));
        Assert.Equal("""{"isSet":false}""", cleared.GetProperty("secrets").GetProperty("password").GetRawText());
        Assert.Equal(404, Status(await _h.Put("/ghost", _h.Writer, new { settings = new { } })));
    }

    [Fact]
    public async Task Delete_409InUseWithTheUsersUnlessForce_404WhenMissing()
    {
        await _h.Post("", _h.Writer, new { name = "main", type = "sqlite", settings = Sqlite("a.db") });
        _h.Connections.AddUsageProvider(_ => [new CliConnectionUse("source", Source: "orders")]);
        var blocked = await _h.Delete("/main", _h.Writer);
        Assert.Equal(409, Status(blocked));
        var body = await Json(blocked);
        Assert.Equal("in_use", body.GetProperty("code").GetString());
        Assert.Equal("""[{"kind":"source","source":"orders"}]""", body.GetProperty("usedBy").GetRawText());
        Assert.Equal("""{"deleted":true}""", (await Json(await _h.Delete("/main?force=true", _h.Writer))).GetRawText());
        Assert.Equal(404, Status(await _h.Delete("/main", _h.Writer)));
    }

    [Fact]
    public async Task Default_PutMovesIt_OnAKindFixedInCodeItIs409DefaultInCode_CodeRecordsAreReadOnlyOrigin()
    {
        _h.Builder.AddConnection("host", "redis", settings: ConnectionsTestRig.Json("""{"host":"cache","password":"plain-literal-1"}"""), isDefault: true);
        await _h.Post("", _h.Writer, new { name = "a", type = "sqlite", settings = Sqlite("a.db") });
        await _h.Post("", _h.Writer, new { name = "b", type = "sqlite", settings = Sqlite("b.db") });
        var moved = await Json(await _h.Put("/b/default", _h.Writer));
        Assert.Equal("b", moved.GetProperty("name").GetString());
        Assert.True(moved.GetProperty("isDefault").GetBoolean());
        Assert.Equal(404, Status(await _h.Put("/ghost/default", _h.Writer)));
        await _h.Post("", _h.Writer, new { name = "r2", type = "redis", settings = new { host = "r2" } });
        var fixedInCode = await _h.Put("/r2/default", _h.Writer);
        Assert.Equal(409, Status(fixedInCode));
        Assert.Equal("default_in_code", await Code(fixedInCode));
        var list = await Json(await _h.Get("?kind=redis", _h.Reader));
        var host = list.GetProperty("items").EnumerateArray().First(i => i.GetProperty("name").GetString() == "host");
        Assert.Equal("code", host.GetProperty("origin").GetString());
        Assert.True(host.GetProperty("isDefault").GetBoolean());
        Assert.True(host.GetProperty("defaultInCode").GetBoolean());
        Assert.False(list.GetProperty("items").EnumerateArray().First(i => i.GetProperty("name").GetString() == "r2").TryGetProperty("defaultInCode", out _));
        var ro = await _h.Put("/host", _h.Writer, new { settings = new { }, expectedVersion = 1 });
        Assert.Equal(409, Status(ro));
        Assert.Equal("read_only_origin", await Code(ro));
        Assert.Equal("read_only_origin", await Code(await _h.Delete("/host", _h.Writer)));
    }

    [Fact]
    public async Task Choices_WorkWithConnectionsReadConfigReadOrDataAdminAlone_403WithNone_KindAndTypesFilter_PlainArray()
    {
        await _h.Post("", _h.Writer, new { name = "a", type = "postgres", description = "orders", settings = new { host = "h", database = "d" } });
        await _h.Post("", _h.Writer, new { name = "b", type = "mysql", settings = new { host = "h", database = "d" } });
        await _h.Post("", _h.Writer, new { name = "r", type = "redis", settings = new { host = "r" } });
        foreach (var token in new[] { _h.Reader, _h.Cfg, _h.DataAdmin })
        {
            var res = await _h.Get("/choices", token);
            Assert.Equal(200, Status(res));
            var body = await Json(res);
            Assert.Equal(JsonValueKind.Array, body.ValueKind);
            Assert.Equal(3, body.GetArrayLength());
        }
        Assert.Equal(403, Status(await _h.Get("/choices", _h.Nobody)));
        Assert.Equal(401, Status(await _h.Host.GetAsync("connections/choices")));
        var sql = await Json(await _h.Get("/choices?kind=sql", _h.Cfg));
        Assert.Equal(["a", "b"], sql.EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.Equal("""{"name":"a","type":"postgres","kind":"sql","description":"orders","isDefault":true}""", sql[0].GetRawText());
        Assert.Equal(["b", "r"], (await Json(await _h.Get("/choices?types=mysql,redis", _h.Cfg))).EnumerateArray().Select(c => c.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Tests_AnswerWithOkTrueOrFalse_ANameTakesTheStoredSecrets_AnInvalidBodyUsesNoSlot_Per_Caller()
    {
        var seen = "";
        _h.Builder.AddConnectionTester("postgres", c =>
        {
            seen = c.ConnectionString ?? "";
            return Task.FromResult(c.Text("host") == "down.example.com" ? new CliConnectionTestOutcome(false, $"no route to {c.ConnectionString}") : new CliConnectionTestOutcome(true, ServerVersion: "16.1"));
        });
        await _h.Post("", _h.Writer, new { name = "main", type = "postgres", settings = Pg() });
        var stored = await Json(await _h.Post("/main/test", _h.Writer));
        Assert.True(stored.GetProperty("ok").GetBoolean());
        Assert.Equal("16.1", stored.GetProperty("serverVersion").GetString());
        Assert.Equal(JsonValueKind.Number, stored.GetProperty("latencyMs").ValueKind);
        var unsaved = await _h.Post("/test", _h.Writer, new { type = "postgres", name = "main", settings = new { host = "down.example.com", database = "app", username = "app", password = Password } });
        Assert.Equal(200, Status(unsaved));
        var unsavedBody = await Json(unsaved);
        Assert.False(unsavedBody.GetProperty("ok").GetBoolean());
        // .NET hands the drivers their own (ADO.NET) form, so the password is in it as written, not percent-encoded as in a URL
        Assert.Contains(Password, seen);
        Assert.DoesNotContain(Password, unsavedBody.GetProperty("message").GetString());
        Assert.DoesNotContain(Uri.EscapeDataString(Password), unsavedBody.GetProperty("message").GetString());
        Assert.Equal(404, Status(await _h.Post("/ghost/test", _h.Writer)));
        var invalid = await _h.Post("/test", _h.Writer, new { type = "postgres", settings = new { host = "h" } });
        Assert.Equal(400, Status(invalid));
        Assert.True((await Json(invalid)).GetProperty("fields").TryGetProperty("database", out _));
        // 2 tests passed the limit so far (the 404 and the 400 do not count); 8 more reach 10
        var last = 0;
        for (var i = 0; i < 12; i++)
        {
            var r = await _h.Post("/main/test", _h.Writer);
            last = Status(r);
            if (last == 429)
            {
                Assert.Equal("rate_limited", await Code(r));
                break;
            }
        }
        Assert.Equal(429, last);
        // the limit is per caller
        Assert.Equal(200, Status(await _h.Post("/main/test", _h.Root)));
    }

    [Fact]
    public async Task TheLimitIsExactly10PerMinute_The11thIsRefused()
    {
        _h.Builder.AddConnectionTester("sqlite", _ => Task.FromResult(new CliConnectionTestOutcome(true)));
        await _h.Post("", _h.Writer, new { name = "a", type = "sqlite", settings = Sqlite("a.db") });
        var statuses = new List<int>();
        for (var i = 0; i < 11; i++) statuses.Add(Status(await _h.Post("/a/test", _h.Writer)));
        Assert.Equal([.. Enumerable.Repeat(200, 10), 429], statuses);
    }

    [Fact]
    public async Task Audit_CreateUpdateDeleteDefaultAndTestAreRecordedWithTheNameAndTheActor_NeverAValue()
    {
        _h.Builder.AddConnectionTester("postgres", _ => Task.FromResult(new CliConnectionTestOutcome(true)));
        await _h.Post("", _h.Writer, new { name = "main", type = "postgres", settings = Pg() });
        await _h.Post("", _h.Writer, new { name = "two", type = "postgres", settings = Pg() });
        await _h.Put("/main", _h.Writer, new { settings = new { host = "x.example.com", password = Password }, expectedVersion = 1 });
        await _h.Put("/two/default", _h.Writer);
        await _h.Post("/main/test", _h.Writer);
        await _h.Delete("/main", _h.Writer);
        var entries = await _h.AuditAsync(6);
        Assert.Equal(
            ["connections.create:main:writer", "connections.create:two:writer", "connections.update:main:writer", "connections.default:two:writer", "connections.test:main:writer", "connections.delete:main:writer"],
            entries.Select(e => $"{e.Event}:{e.Details}:{e.Actor}"));
        Assert.DoesNotContain(Password, JsonSerializer.Serialize(entries));
    }

    [Fact]
    public async Task NoResponseBodyOfAnyRouteContainsThePassword()
    {
        _h.Builder.AddConnectionTester("postgres", c => Task.FromResult(new CliConnectionTestOutcome(false, $"failed {c.ConnectionString} password={Password}")));
        await _h.Post("", _h.Writer, new { name = "main", type = "postgres", settings = new { host = "h", database = "d", password = Password, connectionString = $"Host=x;Password={Password}" } });
        await _h.Get("", _h.Writer);
        await _h.Get("/main", _h.Writer);
        await _h.Get("/choices", _h.Writer);
        await _h.Post("/main/test", _h.Writer);
        await _h.Put("/main", _h.Writer, new { settings = new { host = "y", password = Password }, expectedVersion = 1 });
        await _h.Post("/test", _h.Writer, new { type = "postgres", settings = Pg() });
        Assert.NotEmpty(_h.Bodies);
        foreach (var body in _h.Bodies)
        {
            Assert.DoesNotContain(Password, body);
            Assert.DoesNotContain(Uri.EscapeDataString(Password), body);
        }
    }

    [Fact]
    public async Task AServerWithoutSignIn_ReadsAreOpen_WritesAreRefusedUnlessAllowAnonymousAdmin()
    {
        using var dir = new SecretsTempDir();
        await using (var closed = await ConfigTestHost.StartAsync(cli => { cli.AllowAnonymousAdmin(false); cli.ConfigureServerPlugins(o => o.DataDir = dir.Path); }))
        {
            Assert.Equal(200, Status(await closed.Client.GetAsync("/api/v1/qcli/connections/types")));
            var post = await closed.Client.PostAsJsonAsync("/api/v1/qcli/connections", new { name = "a", type = "sqlite", settings = Sqlite("a.db") });
            Assert.Equal(403, Status(post));
        }
    }

    [Fact]
    public async Task AServerWithoutSignIn_AllowAnonymousAdminLetsWritesIn()
    {
        using var dir = new SecretsTempDir();
        await using var open = await ConfigTestHost.StartAsync(cli => { cli.AllowAnonymousAdmin(true); cli.ConfigureServerPlugins(o => o.DataDir = dir.Path); });
        var post = await open.Client.PostAsJsonAsync("/api/v1/qcli/connections", new { name = "a", type = "sqlite", settings = Sqlite("a.db") });
        Assert.Equal(201, Status(post));
    }

    [Fact]
    public async Task TheRoutePolicyRequiresConnectionsReadForReadsAndWriteForTheRest_ChoicesOnlyASignedInCaller()
    {
        var get = Qodalis.Cli.Security.CliRoutePolicy.Resolve("GET", "/api/v1/qcli/connections/main");
        Assert.True(get.IsCliRoute);
        Assert.Equal("connections:read", get.Permission);
        Assert.Equal("connections:write", Qodalis.Cli.Security.CliRoutePolicy.Resolve("POST", "/api/v1/qcli/connections").Permission);
        Assert.Equal("connections:write", Qodalis.Cli.Security.CliRoutePolicy.Resolve("DELETE", "/api/v1/qcli/connections/main").Permission);
        Assert.Null(Qodalis.Cli.Security.CliRoutePolicy.Resolve("GET", "/api/v1/qcli/connections/choices").Permission);
        Assert.True(Qodalis.Cli.Security.CliRoutePolicy.Resolve("GET", "/api/v1/qcli/connections/choices").IsCliRoute);
    }
}
