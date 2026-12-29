using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Connections;
using Qodalis.Server.Tests.DataSources;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>
/// Re-review (port of unknown-body-keys, data-explorer-sources-partial-update and secrets-restore-malformed): a key a request does not take is a 400 that names it, never a silent
/// success; a partial source update keeps what it does not name (<c>null</c> clears); a restore with a file that is not an export is a 400 for every shape, never a 500.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsRereviewBodiesTests
{
    private static int S(HttpResponseMessage r) => (int)r.StatusCode;

    private static async Task Refused(HttpResponseMessage res, string key, string what)
    {
        var body = await UsersTestHost.ReadJsonAsync(res);
        Assert.True(S(res) == 400, $"{what}: status {S(res)}");
        Assert.Equal("invalid", body.GetProperty("code").GetString());
        Assert.True(body.GetProperty("fields").TryGetProperty(key, out _), $"{what}: fields.{key}");
        Assert.Contains(key, body.GetProperty("error").GetString());
    }

    // ---- unknown keys

    [Fact]
    public async Task Connections_APostPutOrTestWithAKeyTheRouteDoesNotTake_Answers400AndCreatesNothing()
    {
        await using var h = await ConnectionsApiHost.StartAsync();
        var cw = await h.Host.UserWithPermissionsAsync(h.Root, "cw", "connections:read", "connections:write", "secrets:read", "commands:execute");
        await Refused(await h.Post("", cw, new { name = "main", type = "postgres", settings = new { host = "db.example.com", database = "app", username = "app" }, secrets = new { password = new { value = "pw-12345678" } } }), "secrets", "post");
        Assert.Null(h.Connections.Get("main"));
        Assert.Equal(201, S(await h.Post("", cw, new { name = "main", type = "postgres", description = "d", settings = new { host = "db.example.com", database = "app", username = "app", password = "pw-12345678" }, @default = false })));
        var version = (await ConnectionsApiHost.Json(await h.Get("/main", cw))).GetProperty("version").GetInt32();
        await Refused(await h.Put("/main", cw, new { settings = new { host = "db.example.com" }, secrets = new { } }), "secrets", "put");
        await Refused(await h.Post("/test", cw, new { type = "postgres", settings = new { host = "db.example.com" }, bogus = 1 }), "bogus", "test");
        Assert.Equal(200, S(await h.Put("/main", cw, new { description = "e", settings = new { host = "db.example.com" }, expectedVersion = version })));
    }

    [Fact]
    public async Task Mounts_CreateUpdateAndTestRefuseAnUnknownKey()
    {
        await using var h = await SecretsApiHost.StartAsync();
        await Refused(await h.Post("/-/mounts", new { path = "ext", backend = "hashicorp-vault", settings = new { }, secrets = new { } }, h.Admin), "secrets", "create");
        await Refused(await h.Host.PutAsync("secrets/-/mounts/nope", h.Admin, new { description = "x", bogus = true }), "bogus", "update");
        await Refused(await h.Post("/-/mounts/test", new { backend = "hashicorp-vault", settings = new { }, bogus = true }, h.Admin), "bogus", "test");
    }

    [Fact]
    public async Task DataSources_CreateAndUpdateRefuseAnUnknownKey()
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("app");
        await Refused(await h.Post("/admin/sources", h.Admin, new { name = "s", connection = "app", type = "fake", maskingg = "strict" }), "maskingg", "create");
        await Refused(await h.Put("/admin/sources/s", h.Admin, new { expectedVersion = 1, maskingg = "strict" }), "maskingg", "update");
        await Refused(await h.Post("/admin/sources/test", h.Admin, new { connection = "app", bogus = 1 }), "bogus", "test");
    }

    [Fact]
    public async Task Secrets_TheWriteRoutesRefuseAnUnknownKey()
    {
        await using var h = await SecretsApiHost.StartAsync();
        await Refused(await h.Put("a/b", new { value = "some-value-123", bogus = 1 }, h.Admin), "bogus", "put");
        Assert.Null(h.Vault.DescribeSync("a/b"));
        Assert.Equal(201, S(await h.Put("a/b", new { value = "some-value-123" }, h.Admin)));
        await Refused(await h.Post("/a/b/-/rotate", new { value = "other-value-12", bogus = 1 }, h.Admin), "bogus", "rotate");
        await Refused(await h.Host.PutAsync("secrets/a/b/-/rules", h.Admin, new { rules = Array.Empty<object>(), bogus = 1 }), "bogus", "rules");
        await Refused(await h.Host.PutAsync("secrets/-/folders/a", h.Admin, new { description = "x", bogus = 1 }), "bogus", "folder");
        await Refused(await h.Post("/-/folders/a/rename", new { to = "z", bogus = 1 }, h.Admin), "bogus", "rename");
        await Refused(await h.Post("/import", new { format = "env", content = "A=1", bogus = 1 }, h.Admin), "bogus", "import");
        await Refused(await h.Post("/import/preview", new { format = "env", content = "A=1", bogus = 1 }, h.Admin), "bogus", "import preview");
        await Refused(await h.Post("/export", new { passphrase = "a-long-passphrase-123", bogus = 1 }, h.Admin), "bogus", "export");
        await Refused(await h.Post("/restore", new { file = "x", passphrase = "y", bogus = 1 }, h.Admin), "bogus", "restore");
        await Refused(await h.Post("/restore/preview", new { file = "x", passphrase = "y", bogus = 1 }, h.Admin), "bogus", "restore preview");
        Assert.Equal(1, h.Vault.DescribeSync("a/b")!.Version);
    }

    // ---- a partial source update

    private static readonly JsonObject Full = new()
    {
        ["name"] = "main", ["connection"] = "app", ["type"] = "fake", ["description"] = "the main one", ["readOnly"] = false, ["timeoutMs"] = 5000, ["maxRows"] = 50,
        ["masking"] = "strict", ["maskColumns"] = new JsonArray("email"), ["dropColumns"] = new JsonArray("ssn"), ["allowedObjects"] = new JsonArray("t"),
        ["requiredPermissions"] = new JsonArray("data:query"), ["exportPermissions"] = new JsonArray("data:export"), ["audit"] = true,
    };

    public static IEnumerable<object[]> SourceKeys() => new[] { "masking", "maskColumns", "dropColumns", "allowedObjects", "requiredPermissions", "exportPermissions", "audit", "description", "readOnly", "timeoutMs", "maxRows" }.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(SourceKeys))]
    public async Task APutWithoutAKey_LeavesItAsItWas(string key)
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("app");
        var created = await h.Post("/admin/sources", h.Admin, Full);
        Assert.Equal(201, S(created));
        var version = (await UsersTestHost.ReadJsonAsync(created)).GetProperty("version").GetInt32();
        object other = key == "description" ? new { maxRows = 60, expectedVersion = version } : new { description = "changed", expectedVersion = version };
        Assert.Equal(200, S(await h.Put("/admin/sources/main", h.Admin, other)));
        var got = await UsersTestHost.ReadJsonAsync(await h.Get("/admin/sources/main", h.Admin));
        Assert.Equal(Full[key]!.ToJsonString(), JsonNode.Parse(got.GetProperty(key).GetRawText())!.ToJsonString());
    }

    [Fact]
    public async Task Null_ClearsTheOptionalBlocksOneByOne_AndLeavesTheOthers()
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("app");
        var created = await h.Post("/admin/sources", h.Admin, Full);
        var version = (await UsersTestHost.ReadJsonAsync(created)).GetProperty("version").GetInt32();
        Assert.Equal(200, S(await h.Put("/admin/sources/main", h.Admin, new { expectedVersion = version, masking = (string?)null, audit = (bool?)null, maskColumns = (string[]?)null })));
        var got = await UsersTestHost.ReadJsonAsync(await h.Get("/admin/sources/main", h.Admin));
        Assert.False(got.TryGetProperty("masking", out var m) && m.ValueKind != JsonValueKind.Null);
        Assert.False(got.TryGetProperty("audit", out var a) && a.ValueKind != JsonValueKind.Null);
        Assert.False(got.TryGetProperty("maskColumns", out var c) && c.ValueKind != JsonValueKind.Null);
        Assert.Equal("""["ssn"]""", got.GetProperty("dropColumns").GetRawText());
        Assert.Equal("""["t"]""", got.GetProperty("allowedObjects").GetRawText());
        Assert.Equal("""["data:query"]""", got.GetProperty("requiredPermissions").GetRawText());
        Assert.Equal("""["data:export"]""", got.GetProperty("exportPermissions").GetRawText());
    }

    // ---- a restore with a file that is not an export

    private const string Pass = "a-long-passphrase-123";

    public static IEnumerable<object[]> Shapes() =>
    [
        ["plain text", "this is not a file"],
        ["empty text", " "],
        ["truncated json", """{"format":1,"kdf":{"name":"pbkdf2-sha256","iterations":600000,"salt":"AAAA"},"iv":"AAAA","da"""],
        ["wrong magic", """{"format":9,"kdf":{"name":"pbkdf2-sha256","iterations":600000,"salt":"AAAA"},"iv":"AAAA","data":"AAAA"}"""],
        ["array", "[1,2,3]"], ["null", "null"], ["number", "42"], ["object", """{"hello":"world"}"""],
        ["without parts", """{"format":1}"""],
        ["wrong types", """{"format":1,"kdf":"x","iv":5,"data":{}}"""],
        ["kdf of another kind", """{"format":1,"kdf":{"name":"scrypt","iterations":1,"salt":"AAAA"},"iv":"AAAA","data":"AAAA"}"""],
        ["absurd iterations", """{"format":1,"kdf":{"name":"pbkdf2-sha256","iterations":1e12,"salt":"AAAA"},"iv":"AAAA","data":"AAAA"}"""],
        ["not base64", """{"format":1,"kdf":{"name":"pbkdf2-sha256","iterations":1000,"salt":"***"},"iv":"%%%","data":"!!!"}"""],
        ["zero iterations", """{"format":1,"kdf":{"name":"pbkdf2-sha256","iterations":0,"salt":"AAAAAAAAAAAAAAAAAAAAAA=="},"iv":"AAAAAAAAAAAAAAAA","data":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}"""],
        ["negative iterations", """{"format":1,"kdf":{"name":"pbkdf2-sha256","iterations":-5,"salt":"AAAAAAAAAAAAAAAAAAAAAA=="},"iv":"AAAAAAAAAAAAAAAA","data":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}"""],
        ["fractional iterations", """{"format":1,"kdf":{"name":"pbkdf2-sha256","iterations":1.5,"salt":"AAAAAAAAAAAAAAAAAAAAAA=="},"iv":"AAAAAAAAAAAAAAAA","data":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}"""],
        ["text iterations", """{"format":1,"kdf":{"name":"pbkdf2-sha256","iterations":"many","salt":"AAAAAAAAAAAAAAAAAAAAAA=="},"iv":"AAAAAAAAAAAAAAAA","data":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}"""],
        ["empty parts", """{"format":1,"kdf":{"name":"pbkdf2-sha256","iterations":1000,"salt":""},"iv":"","data":""}"""],
        ["data shorter than the tag", """{"format":1,"kdf":{"name":"pbkdf2-sha256","iterations":1000,"salt":"AAAAAAAAAAAAAAAAAAAAAA=="},"iv":"AAAAAAAAAAAAAAAA","data":"AAAA"}"""],
        ["short iv", """{"format":1,"kdf":{"name":"pbkdf2-sha256","iterations":1000,"salt":"AAAAAAAAAAAAAAAAAAAAAA=="},"iv":"AA","data":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}"""],
        ["true", "true"],
        ["truncated seal text", """{"format":1,"kdf":{"name":"pbkdf2-sha256","iterations":600000,"salt":"AAAAAAAAAAAAAAAAAAAAAA=="},"iv":"AAAAAAAAAAAAAAAA","data":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}"""[..60]],
    ];

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task AFileThatIsNotAnExport_Answers400WithAPlainMessage_OnThePreviewAndOnTheRestore(string what, string file)
    {
        // the tries at opening a file are limited per person: one server for each shape
        await using var h = await SecretsApiHost.StartAsync();
        foreach (var url in new[] { "/restore/preview", "/restore" })
        {
            var res = await h.Post(url, new { file, passphrase = Pass }, h.Admin);
            var text = await res.Content.ReadAsStringAsync();
            Assert.True(S(res) == 400, $"{what} {url}: {S(res)} {text}");
            var body = JsonDocument.Parse(text).RootElement;
            Assert.Matches("^(invalid|invalid_export_file)$", body.GetProperty("code").GetString());
            var error = body.GetProperty("error").GetString()!;
            Assert.DoesNotMatch("undefined|TypeError|SyntaxError|Exception| at ", error);
        }
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"format":2,"items":[]}""")]
    [InlineData("""{"format":1}""")]
    [InlineData("""{"format":1,"items":"x"}""")]
    public async Task AWellSealedFileWhosePlainTextIsNotAnExport_IsA400Too(string plain)
    {
        var file = await QdSecretTransfer.SealExportFileAsync(plain, Pass);
        await using var h = await SecretsApiHost.StartAsync();
        foreach (var url in new[] { "/restore/preview", "/restore"})
            Assert.True(S(await h.Post(url, new { file, passphrase = Pass }, h.Admin)) == 400, $"{plain} {url}");
    }

    public static IEnumerable<object[]> Records() =>
    [
        ["""{"name":"ok","fields":5}"""], ["""{"name":"ok","fields":[1]}"""], ["""{"name":"ok","fields":{"value":5}}"""], ["""{"name":"ok","fields":null}"""],
        ["""{"name":"ok","type":"nonsense","fields":{"value":"some-value-123"}}"""], ["""{"name":"ok","type":5,"fields":{"value":"some-value-123"}}"""],
        ["""{"name":"ok","environment":5,"fields":{"value":"some-value-123"}}"""], ["""{"name":"ok","environment":{},"fields":{"value":"some-value-123"}}"""],
        ["""{"name":"ok","environment":"Not Valid","fields":{"value":"some-value-123"}}"""], ["""{"name":"../x","fields":{"value":"some-value-123"}}"""],
        ["""{"name":"a@b","fields":{"value":"some-value-123"}}"""], ["""{"name":"ok","description":5,"fields":{"value":"some-value-123"}}"""],
        ["""{"name":"ok","owner":[],"fields":{"value":"some-value-123"}}"""], ["""{"name":"ok","expiresAt":"tomorrow-ish","fields":{"value":"some-value-123"}}"""],
        ["""{"name":"ok","expiresAt":5,"fields":{"value":"some-value-123"}}"""], ["""{"name":"ok","rotateEveryDays":"weekly","fields":{"value":"some-value-123"}}"""],
        ["""{"name":"ok","onExpiry":"explode","fields":{"value":"some-value-123"}}"""], ["""{"name":"ok","type":"login","fields":{"username":5,"password":{}}}"""],
        ["""{"name":"ok","type":"keyvalue","fields":{"":"x"}}"""],
    ];

    [Theory]
    [MemberData(nameof(Records))]
    public async Task RecordsOfAWellSealedFileThatAreNotSecrets_AreRowsThatCannotBeWritten_Or400_NeverA500(string item)
    {
        var file = await QdSecretTransfer.SealExportFileAsync($$"""{"format":1,"items":[{{item}}]}""", Pass);
        await using var h = await SecretsApiHost.StartAsync();
        foreach (var url in new[] { "/restore/preview", "/restore" })
        {
            var res = await h.Post(url, new { file, passphrase = Pass }, h.Admin);
            Assert.True(S(res) < 500, $"{item} {url}: {S(res)} {await res.Content.ReadAsStringAsync()}");
        }
    }
}
