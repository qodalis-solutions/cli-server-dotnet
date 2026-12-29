using System.Text.Json;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>Import (spec 1b.7): .env and JSON files, a preview that never holds a value, the chosen rows written together, the rules of the vault respected.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsImportApiTests : IAsyncLifetime
{
    private const string Env = "DB_HOST=db.example.com\nDB_PASSWORD=\"s3cr3t-pass word\"\nexport API_KEY=key-1234567890\nBROKEN LINE\n";
    private SecretsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await SecretsApiHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static Task<JsonElement> Json(HttpResponseMessage r) => UsersTestHost.ReadJsonAsync(r);

    private static int Status(HttpResponseMessage r) => (int)r.StatusCode;

    private Task<HttpResponseMessage> Import(string path, object body, string? token = null) => _h.Post(path, body, token ?? _h.Writer);

    private static List<string> Rows(JsonElement body) => [.. body.GetProperty("items").EnumerateArray().Select(r => $"{r.GetProperty("name").GetString()}|{r.GetProperty("action").GetString()}")];

    [Fact]
    public async Task ThePreviewHasOneRowPerEntryWithItsActionAndNoValue_InvalidLinesAreRowsToo()
    {
        Assert.Equal(201, Status(await _h.Put("prod/db-host", new { value = "old.example.com" }, _h.Admin)));
        Assert.Equal(201, Status(await _h.Put("prod/api-key", new { value = "key-1234567890" }, _h.Admin)));
        var res = await Import("/import/preview", new { format = "env", content = Env, folder = "prod" });
        Assert.Equal(200, Status(res));
        var raw = await res.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(raw).RootElement;
        Assert.Equal(
            ["""{"name":"prod/db-host","originalName":"DB_HOST","action":"update","type":"text","fields":[]}""", """{"name":"prod/db-password","originalName":"DB_PASSWORD","action":"create","type":"text","fields":[]}""", """{"name":"prod/api-key","originalName":"API_KEY","action":"same","type":"text","fields":[]}""", """{"name":"(line 4)","action":"invalid","reason":"not KEY=value","type":"text","fields":[]}"""],
            body.GetProperty("items").EnumerateArray().Select(r => r.GetRawText()));
        Assert.Equal("""{"create":1,"update":1,"same":1,"invalid":1}""", body.GetProperty("counts").GetRawText());
        foreach (var v in new[] { "db.example.com", "s3cr3t-pass word", "key-1234567890", "old.example.com", "BROKEN" }) Assert.DoesNotContain(v, raw);
        Assert.Equal("old.example.com", _h.Vault.Get("prod/db-host"));
        Assert.Null(_h.Vault.DescribeSync("prod/db-password"));
    }

    [Fact]
    public async Task KeepNamesEnvAJsonFileANameThatIsNotValidTwoKeysWithOneName()
    {
        var kept = await Json(await Import("/import/preview", new { format = "env", content = "DB_PASSWORD=aaaaaaaaaa1", keepNames = true }));
        Assert.Equal("DB_PASSWORD|create", Rows(kept)[0]);
        var json = await Json(await Import("/import/preview", new { format = "json", content = "{\"A_B\":\"x1\",\"a-b\":\"x2\",\"bad name\":\"x3\",\"N\":5}" }));
        Assert.Equal(
            ["a-b|create|", "a-b|invalid|the same name as another row", "bad name|invalid|not a valid secret name", "n|create|"],
            json.GetProperty("items").EnumerateArray().Select(r => $"{r.GetProperty("name").GetString()}|{r.GetProperty("action").GetString()}|{(r.TryGetProperty("reason", out var reason) ? reason.GetString() : "")}"));
        Assert.Equal(400, Status(await Import("/import/preview", new { format = "env", content = "A=1", env = "Nope" })));
        var unknown = await Json(await Import("/import/preview", new { format = "env", content = "A=1", env = "nope" }));
        Assert.Equal("invalid", unknown.GetProperty("items")[0].GetProperty("action").GetString());
        Assert.Contains("unknown environment", unknown.GetProperty("items")[0].GetProperty("reason").GetString());
        var noBase = (await Json(await Import("/import/preview", new { format = "env", content = "A=1", env = "prod" }))).GetProperty("items")[0];
        Assert.Equal("a", noBase.GetProperty("name").GetString());
        Assert.Equal("invalid", noBase.GetProperty("action").GetString());
        Assert.Matches("no secret a", noBase.GetProperty("reason").GetString());
        Assert.Equal(400, Status(await Import("/import/preview", new { format = "yaml", content = "A=1" })));
        Assert.Equal(400, Status(await Import("/import/preview", new { format = "env" })));
        Assert.Equal(403, Status(await Import("/import/preview", new { format = "env", content = "A=1" }, _h.Reader)));
    }

    [Fact]
    public async Task TypeKeyvalueMakesTheWholeFileOneSecret_NamedByNameInsideTheFolder()
    {
        object Body(string? name) => new { format = "env", content = "HOST=h.example.com\nPASS=pw-123456789", type = "keyvalue", name, folder = "prod" };
        var preview = await Json(await Import("/import/preview", Body("app-config")));
        Assert.Equal(["""{"name":"prod/app-config","action":"create","type":"keyvalue","fields":["HOST","PASS"]}"""], preview.GetProperty("items").EnumerateArray().Select(r => r.GetRawText()));
        Assert.Equal("invalid", (await Json(await Import("/import/preview", Body(null)))).GetProperty("items")[0].GetProperty("action").GetString());
        var done = await Json(await Import("/import", new { format = "env", content = "HOST=h.example.com\nPASS=pw-123456789", type = "keyvalue", name = "app-config", folder = "prod", names = new[] { "prod/app-config" } }));
        Assert.Equal(1, done.GetProperty("created").GetInt32());
        Assert.Equal(0, done.GetProperty("updated").GetInt32());
        Assert.Equal("pw-123456789", _h.Vault.Get("prod/app-config", "PASS"));
    }

    [Fact]
    public async Task ImportWritesTheChosenRowsOnly_UpdateMakesANewVersion_SameWritesNothing_TheAnswerAndTheAuditHoldNoValue()
    {
        await _h.Put("prod/db-host", new { value = "old.example.com" }, _h.Admin);
        await _h.Put("prod/api-key", new { value = "key-1234567890" }, _h.Admin);
        var res = await Import("/import", new { format = "env", content = Env, folder = "prod", names = new[] { "prod/db-host", "prod/db-password", "prod/api-key" }, comment = "from the old server" });
        Assert.Equal(200, Status(res));
        var raw = await res.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(raw).RootElement;
        Assert.Equal(1, body.GetProperty("created").GetInt32());
        Assert.Equal(1, body.GetProperty("updated").GetInt32());
        Assert.Equal(1, body.GetProperty("same").GetInt32());
        Assert.Equal(
            ["""{"name":"prod/db-host","originalName":"DB_HOST","action":"update"}""", """{"name":"prod/db-password","originalName":"DB_PASSWORD","action":"create"}""", """{"name":"prod/api-key","originalName":"API_KEY","action":"same"}"""],
            body.GetProperty("items").EnumerateArray().Select(r => r.GetRawText()));
        Assert.Equal("db.example.com", _h.Vault.Get("prod/db-host"));
        Assert.Equal("s3cr3t-pass word", _h.Vault.Get("prod/db-password"));
        Assert.Equal(1, (await _h.Vault.DescribeAsync("prod/api-key"))!.Version);
        Assert.Equal(2, (await _h.Vault.DescribeAsync("prod/db-host"))!.Version);
        var first = (await _h.Vault.VersionsAsync("prod/db-host")).Items[0];
        Assert.Equal((2L, "from the old server"), (first.Version, first.Comment));
        Assert.DoesNotContain("s3cr3t", raw);
        var audit = await _h.AuditAsync(4);
        Assert.Contains(audit, e => e.Event == "secrets.import" && e.Actor == "writer");
        var all = System.Text.Json.JsonSerializer.Serialize(audit);
        Assert.DoesNotContain("s3cr3t", all);
        Assert.DoesNotContain("db.example.com", all);
        // names left out: every create and update row
        Assert.Equal(2, (await Json(await Import("/import", new { format = "json", content = "{\"ONE\":\"one-value-1\",\"TWO\":\"two-value-2\"}", folder = "more" }))).GetProperty("created").GetInt32());
        // a chosen row that is invalid, or unknown, stops everything
        Assert.Equal(400, Status(await Import("/import", new { format = "env", content = "OK=ok-value-123\nBAD LINE", names = new[] { "ok", "(line 2)" } })));
        Assert.Equal(400, Status(await Import("/import", new { format = "env", content = "OK=ok-value-123", names = new[] { "nope" } })));
        Assert.Null(_h.Vault.DescribeSync("ok"));
    }

    [Fact]
    public async Task WithEnvTheValuesGoToThatEnvironmentOfExistingSecrets()
    {
        await _h.Put("db", new { value = "base-value-123" }, _h.Admin);
        var res = await Json(await Import("/import", new { format = "env", content = "DB=prod-value-123", env = "prod", names = new[] { "db" } }));
        Assert.Equal(1, res.GetProperty("created").GetInt32());
        Assert.Equal("prod-value-123", _h.Vault.Get("db@prod", null, true));
        Assert.Equal("base-value-123", _h.Vault.Get("db"));
    }

    [Fact]
    public async Task TheRulesApply_WhereTheCallerMayNotWriteOrMayNotEvenReadTheRowIsInvalidAndNothingIsWritten()
    {
        await _h.Put("prod/db", new { value = "prod-db-value-1" }, _h.Admin);
        Assert.Equal(200, Status(await _h.Host.PutAsync("secrets/-/folders/prod", _h.Admin, new { rules = new[] { new { subject = new { kind = "user", id = "secretsadmin" }, actions = new[] { "admin" } } } })));
        var rawPreview = await (await Import("/import/preview", new { format = "env", content = "DB=new-value-12345\nOTHER=x-value-123456", folder = "prod" })).Content.ReadAsStringAsync();
        Assert.Equal(["prod/db|invalid", "prod/other|invalid"], Rows(JsonDocument.Parse(rawPreview).RootElement));
        Assert.DoesNotMatch("exists|already", rawPreview);
        Assert.Equal(400, Status(await Import("/import", new { format = "env", content = "DB=new-value-12345", folder = "prod", names = new[] { "prod/db" } })));
        Assert.Equal("prod-db-value-1", _h.Vault.Get("prod/db"));
        Assert.Equal(1, (await Json(await Import("/import", new { format = "env", content = "DB=new-value-12345", folder = "prod", names = new[] { "prod/db" } }, _h.Admin))).GetProperty("updated").GetInt32());
    }

    [Fact]
    public async Task ContentThatIsTooLargeIsRefused()
    {
        var res = await Import("/import/preview", new { format = "env", content = "A=" + new string('x', 5 * 1024 * 1024) });
        Assert.Contains(Status(res), new[] { 400, 413 });
    }
}
