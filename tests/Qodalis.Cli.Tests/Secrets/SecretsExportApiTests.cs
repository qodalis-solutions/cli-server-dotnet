using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>Export as an encrypted file and restore (spec 1b.7): the route, the rate limit, the audit, all-or-nothing restore.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsExportApiTests : IAsyncLifetime
{
    private const string Pass = "a long passphrase 123";
    private SecretsApiHost _a = null!;
    private string _other = "", _admin2 = "";
    private readonly List<SecretsApiHost> _hosts = [];

    public async Task InitializeAsync()
    {
        _a = await Seeded();
        _other = await _a.Host.UserWithPermissionsAsync(_a.Root, "other", "secrets:read", "secrets:write", "secrets:reveal", "commands:execute");
        _admin2 = await _a.Host.UserWithPermissionsAsync(_a.Root, "admin2", "secrets:read", "secrets:write", "secrets:reveal", "secrets:admin", "commands:execute");
    }

    public async Task DisposeAsync()
    {
        foreach (var h in _hosts) await h.DisposeAsync();
    }

    private async Task<SecretsApiHost> Server(string? key = null)
    {
        var h = await SecretsApiHost.StartAsync(cli => { if (key != null) cli.ConfigureSecrets(o => o.Key = key); });
        _hosts.Add(h);
        return h;
    }

    private async Task<SecretsApiHost> Seeded()
    {
        var h = await Server();
        await h.Put("prod/db", new { type = "login", fields = new { username = "ann", password = "db-password-1" }, description = "Main database" }, h.Admin);
        await h.Put("prod/db", new { fields = new { password = "db-password-2" } }, h.Admin);
        await h.Host.PutAsync("secrets/prod/db/-/rules", h.Admin, new { rules = Array.Empty<object>() });
        await h.Put("api-key", new { value = "api-key-value-1" }, h.Admin);
        await h.Put("api-key?env=prod", new { value = "api-key-prod-1" }, h.Admin);
        await h.Put("docs/notes", new { value = "notes-value-123" }, h.Admin);
        return h;
    }

    private static int Status(HttpResponseMessage r) => (int)r.StatusCode;

    private static Task<JsonElement> Json(HttpResponseMessage r) => UsersTestHost.ReadJsonAsync(r);

    private static async Task<JsonElement> Plain(string file) => JsonDocument.Parse(await CliSecretTransfer.OpenExportFileAsync(file, Pass)).RootElement;

    private static Task<HttpResponseMessage> Export(SecretsApiHost h, string token, object body) => h.Post("/export", body, token);

    private static async Task<string> FileOf(SecretsApiHost h, object? body = null) => await (await Export(h, h.Admin, body ?? new { passphrase = Pass })).Content.ReadAsStringAsync();

    [Fact]
    public async Task ExportNeedsSecretsAdminAPassphraseOf12Characters_AndAnswersTheFileWithItsTypeAndName()
    {
        Assert.Equal(403, Status(await Export(_a, _other, new { passphrase = Pass })));
        Assert.Equal(400, Status(await Export(_a, _a.Admin, new { passphrase = "short" })));
        Assert.Equal(JsonValueKind.String, (await Json(await Export(_a, _a.Admin, new { }))).GetProperty("fields").GetProperty("passphrase").ValueKind);
        Assert.Equal(400, Status(await Export(_a, _a.Admin, new { passphrase = Pass, paths = "prod" })));
        var res = await Export(_a, _a.Admin, new { passphrase = Pass });
        Assert.Equal(200, Status(res));
        Assert.StartsWith("application/vnd.qcli.secrets", res.Content.Headers.ContentType!.ToString());
        Assert.Matches(@"^attachment; filename=""?secrets-\d{4}-\d{2}-\d{2}\.qcli""?$", res.Content.Headers.ContentDisposition!.ToString());
        Assert.Contains("no-store", res.Headers.CacheControl!.ToString());
        var text = await res.Content.ReadAsStringAsync();
        foreach (var v in new[] { "db-password-2", "api-key-value-1", "api-key-prod-1", "notes-value-123", "ann" }) Assert.DoesNotContain(v, text);
        var plain = await Plain(text);
        Assert.Equal(1, plain.GetProperty("format").GetInt32());
        Assert.Equal(
            ["api-key|", "api-key|prod", "docs/notes|", "prod/db|"],
            plain.GetProperty("items").EnumerateArray().Select(i => $"{i.GetProperty("name").GetString()}|{(i.TryGetProperty("environment", out var e) ? e.GetString() : "")}").Order(StringComparer.Ordinal));
        var db = plain.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("name").GetString() == "prod/db");
        Assert.Equal("login", db.GetProperty("type").GetString());
        Assert.Equal("""{"username":"ann","password":"db-password-2"}""", db.GetProperty("fields").GetRawText());
        Assert.Equal("Main database", db.GetProperty("description").GetString());
        Assert.Equal(2, db.GetProperty("version").GetInt32());
        Assert.False(db.TryGetProperty("history", out _));
        var entry = (await _a.AuditAsync(9)).Single(a => a.Event == "secrets.export");
        Assert.Equal("secretsadmin", entry.Actor);
        Assert.Matches("4 secret", entry.Details);
        var all = JsonSerializer.Serialize(await _a.AuditAsync(9));
        Assert.DoesNotContain(Pass, all);
        Assert.DoesNotContain("db-password", all);
    }

    [Fact]
    public async Task PathsNarrowTheExportToThoseSecretsAndTheirFolders_HistoryIsThereOnlyWhenAsked()
    {
        var plain = await Plain(await FileOf(_a, new { passphrase = Pass, paths = new[] { "prod", "api-key" }, history = true }));
        Assert.Equal(["api-key", "api-key", "prod/db"], plain.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).Order(StringComparer.Ordinal));
        var db = plain.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("name").GetString() == "prod/db");
        var history = db.GetProperty("history").EnumerateArray().ToList();
        Assert.Single(history);
        Assert.Equal(1, history[0].GetProperty("version").GetInt32());
        Assert.Equal("""{"username":"ann","password":"db-password-1"}""", history[0].GetProperty("fields").GetRawText());
    }

    [Fact]
    public async Task AtMost3ExportsAnHourPerPerson_AnotherPersonHasTheirOwn()
    {
        for (var i = 0; i < 3; i++) Assert.Equal(200, Status(await Export(_a, _a.Admin, new { passphrase = Pass, paths = new[] { "api-key" } })));
        var fourth = await Export(_a, _a.Admin, new { passphrase = Pass, paths = new[] { "api-key" } });
        Assert.Equal(429, Status(fourth));
        var body = await Json(fourth);
        Assert.Equal("rate_limited", body.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Number, body.GetProperty("retryAfterSeconds").ValueKind);
        Assert.Equal(200, Status(await Export(_a, _admin2, new { passphrase = Pass, paths = new[] { "api-key" } })));
    }

    [Fact]
    public async Task RestoreOnAnotherServer_PreviewRowsSayWhatWouldBeCreatedOrOverwritten_TheChosenOnesAreWrittenUnderThatServersKey()
    {
        var file = await FileOf(_a);
        var b = await Server(Convert.ToHexString(Enumerable.Repeat((byte)7, 32).ToArray()).ToLowerInvariant());
        await b.Put("api-key", new { value = "other-server-key" }, b.Admin);
        var preview = await b.Post("/restore/preview", new { file, passphrase = Pass }, b.Admin);
        Assert.Equal(200, Status(preview));
        var raw = await preview.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(raw).RootElement;
        Assert.Equal(
            ["api-key|prod|create", "api-key||update", "docs/notes||create", "prod/db||create"],
            body.GetProperty("items").EnumerateArray().Select(r => $"{r.GetProperty("name").GetString()}|{(r.TryGetProperty("environment", out var e) ? e.GetString() : "")}|{r.GetProperty("action").GetString()}").Order(StringComparer.Ordinal));
        Assert.Equal(1, body.GetProperty("overwrites").GetInt32());
        Assert.Equal("""{"create":3,"update":1,"same":0,"invalid":0}""", body.GetProperty("counts").GetRawText());
        foreach (var v in new[] { "db-password-2", "api-key-value-1", "notes-value-123" }) Assert.DoesNotContain(v, raw);
        Assert.Equal("other-server-key", b.Vault.Get("api-key"));
        var restored = await b.Post("/restore", new { file, passphrase = Pass, comment = "moved" }, b.Admin);
        Assert.Equal(200, Status(restored));
        var done = await Json(restored);
        Assert.Equal(3, done.GetProperty("created").GetInt32());
        Assert.Equal(1, done.GetProperty("updated").GetInt32());
        Assert.False(done.GetProperty("historyRestored").GetBoolean());
        var s = b.Vault;
        Assert.Equal("api-key-value-1", s.Get("api-key"));
        Assert.Equal("api-key-prod-1", s.Get("api-key@prod", null, true));
        Assert.Equal("db-password-2", s.Get("prod/db", "password"));
        var described = (await s.DescribeAsync("prod/db"))!;
        Assert.Equal(("login", "Main database"), (described.Type, described.Description));
        Assert.Equal(2, (await s.DescribeAsync("api-key"))!.Version);
        Assert.Equal("moved", (await s.VersionsAsync("api-key")).Items[0].Comment);
        // the records on disk are sealed with the key of this server
        Assert.DoesNotContain("api-key-value-1", File.ReadAllText(b.Dir.File("secrets.json")));
    }

    [Fact]
    public async Task AWrongPassphraseADamagedFileAndAFileThatIsNotOneAllAnswerTheSameError()
    {
        var file = await FileOf(_a, new { passphrase = Pass, paths = new[] { "api-key" } });
        var doc = JsonNode.Parse(file)!.AsObject();
        var bytes = Convert.FromBase64String(doc["data"]!.GetValue<string>());
        bytes[3] ^= 1;
        doc["data"] = Convert.ToBase64String(bytes);
        var damaged = doc.ToJsonString();
        var answers = new List<string>();
        foreach (var f in new[] { file, damaged, "garbage", "{}" })
            foreach (var url in new[] { "/restore/preview", "/restore" })
            {
                var res = await _a.Post(url, new { file = f, passphrase = f == file ? "the wrong passphrase" : Pass }, _a.Admin);
                Assert.Equal(400, Status(res));
                answers.Add((await res.Content.ReadAsStringAsync()).Trim());
            }
        Assert.Single(answers.Distinct());
        Assert.Equal("invalid_export_file", JsonDocument.Parse(answers[0]).RootElement.GetProperty("code").GetString());
        Assert.Equal(403, Status(await _a.Post("/restore/preview", new { file, passphrase = Pass }, _other)));
    }

    [Fact]
    public async Task RestoreIsAllOrNothing_OneChosenRowThatCannotBeWrittenStopsEverything()
    {
        var file = await FileOf(_a);
        var b = await Server();
        await b.Put("prod/db", new { value = "text-not-login" }, b.Admin);
        var preview = await Json(await b.Post("/restore/preview", new { file, passphrase = Pass }, b.Admin));
        Assert.Equal("invalid", preview.GetProperty("items").EnumerateArray().Single(r => r.GetProperty("name").GetString() == "prod/db").GetProperty("action").GetString());
        Assert.Equal(400, Status(await b.Post("/restore", new { file, passphrase = Pass }, b.Admin)));
        Assert.Null(b.Vault.DescribeSync("api-key"));
        Assert.Null(b.Vault.DescribeSync("docs/notes"));
        var some = await Json(await b.Post("/restore", new { file, passphrase = Pass, names = new[] { "api-key", "docs/notes" } }, b.Admin));
        Assert.Equal(3, some.GetProperty("created").GetInt32());
        Assert.Equal("api-key-prod-1", b.Vault.Get("api-key@prod", null, true));
    }

    [Fact]
    public async Task AllOrNothingAtTheStore_AWriteThatFailsHalfWayPutsEverythingBack()
    {
        var file = await FileOf(_a);
        var dir = new SecretsTempDir();
        var failing = new FailingStore(new JsonFileSecretStore(dir.File("secrets.json")));
        try
        {
            await using var b = await SecretsApiHost.StartAsync(cli => cli.ConfigureSecrets(o => o.Store = failing), dir);
            await b.Put("api-key", new { value = "before-restore-1" }, b.Admin);
            failing.FailOn = failing.Puts + 3;
            // the host lets the error out: the test server throws it, a real host answers 500
            await Assert.ThrowsAsync<IOException>(() => b.Post("/restore", new { file, passphrase = Pass }, b.Admin));
            failing.FailOn = -1;
            Assert.Equal("before-restore-1", b.Vault.Get("api-key"));
            Assert.Equal(1, (await b.Vault.DescribeAsync("api-key"))!.Version);
            Assert.Null(b.Vault.DescribeSync("prod/db"));
            Assert.Null(b.Vault.DescribeSync("docs/notes"));
            var stored = (await failing.ListAsync()).Select(r => r.Name).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(["api-key"], stored);
        }
        finally
        {
            dir.Dispose();
        }
    }

    /// <summary>A store that fails the put that is number <see cref="FailOn"/>.</summary>
    private sealed class FailingStore(ICliSecretStore inner) : ICliSecretStore
    {
        public int Puts { get; private set; }
        public int FailOn { get; set; } = -1;
        public bool Shared => inner.Shared;
        public bool SupportsFolders => inner.SupportsFolders;
        public Task<IReadOnlyList<CliSecretRecord>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);
        public Task<CliSecretRecord?> GetAsync(string name, CancellationToken cancellationToken = default) => inner.GetAsync(name, cancellationToken);
        public Task PutAsync(CliSecretRecord record, long? expectedVersion = null, CancellationToken cancellationToken = default)
        {
            if (++Puts == FailOn) throw new IOException("disk full");
            return inner.PutAsync(record, expectedVersion, cancellationToken);
        }
        public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default) => inner.DeleteAsync(name, cancellationToken);
        public Task<IReadOnlyList<CliSecretFolderRecord>> ListFoldersAsync(CancellationToken cancellationToken = default) => inner.ListFoldersAsync(cancellationToken);
        public Task PutFolderAsync(CliSecretFolderRecord folder, CancellationToken cancellationToken = default) => inner.PutFolderAsync(folder, cancellationToken);
        public Task<bool> DeleteFolderAsync(string path, CancellationToken cancellationToken = default) => inner.DeleteFolderAsync(path, cancellationToken);
    }
}
