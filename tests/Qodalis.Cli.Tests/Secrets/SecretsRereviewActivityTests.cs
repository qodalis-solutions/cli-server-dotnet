using System.Text.Json;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>
/// Re-review (port of secrets-activity-events, secrets-reserved-segments and secrets-import-original-names): the activity of a secret shows what happened to it (its own writes, an
/// import or restore that wrote it, an export that took it, the rule changes of the folders above it, marked inherited and only to who may read that folder); the words of the routes are
/// no first segment of a new name on every path that writes one; an import says what each key became.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsRereviewActivityTests : IAsyncLifetime
{
    private const string Pass = "a-long-passphrase-123";
    private static readonly string[] Words = ["folders", "environments", "overview", "import", "export", "restore", "generate", "-"];
    private SecretsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await SecretsApiHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static int S(HttpResponseMessage r) => (int)r.StatusCode;

    private static Task<JsonElement> Json(HttpResponseMessage r) => UsersTestHost.ReadJsonAsync(r);

    private async Task<List<JsonElement>> Activity(string name, string token)
    {
        await Task.Delay(60);
        var res = await _h.Get($"/{name}/-/activity?kind=audit", token);
        Assert.Equal(200, S(res));
        return [.. (await Json(res)).GetProperty("items").EnumerateArray().Select(i => i.Clone())];
    }

    private static List<string> Events(IEnumerable<JsonElement> items) => [.. items.Select(i => i.GetProperty("event").GetString()!)];

    // ---- the activity of a secret

    [Fact]
    public async Task AnImportThatWroteTheSecretIsAnEntryOfItsOwn_OneThatDidNotTouchItIsNot()
    {
        Assert.Equal(201, S(await _h.Put("imp/other", new { value = "other-value-123" }, _h.Admin)));
        Assert.Equal(200, S(await _h.Post("/import", new { format = "env", content = "DBPASS=abc-12345\n", folder = "imp" }, _h.Admin)));
        Assert.Equal(["secrets.import.item"], Events(await Activity("imp/dbpass", _h.Admin)));
        Assert.Equal(["secrets.create"], Events(await Activity("imp/other", _h.Admin)));
    }

    [Fact]
    public async Task AnExportShowsInTheActivityOfEverySecretItTook_AndInNoOther()
    {
        await _h.Put("ex/in", new { value = "in-value-12345" }, _h.Admin);
        await _h.Put("ex2/out", new { value = "out-value-1234" }, _h.Admin);
        Assert.Equal(200, S(await _h.Post("/export", new { passphrase = Pass, paths = new[] { "ex" } }, _h.Admin)));
        Assert.Equal(["secrets.create", "secrets.export.item"], Events(await Activity("ex/in", _h.Admin)).Order(StringComparer.Ordinal));
        Assert.Equal(["secrets.create"], Events(await Activity("ex2/out", _h.Admin)));
    }

    [Fact]
    public async Task ARestoreFromAFileThatWroteTheSecretShowsInItsActivity()
    {
        await _h.Put("rs/one", new { value = "one-value-12345" }, _h.Admin);
        var file = await (await _h.Post("/export", new { passphrase = Pass }, _h.Admin)).Content.ReadAsStringAsync();
        await _h.Delete("rs/one", "", _h.Admin);
        Assert.Equal(200, S(await _h.Post("/restore", new { file, passphrase = Pass }, _h.Admin)));
        Assert.Contains("secrets.restore.file.item", Events(await Activity("rs/one", _h.Admin)));
    }

    [Fact]
    public async Task RuleChangesOfTheFoldersAboveShowAsInherited_ToWhoMayReadThatFolderOnly()
    {
        await _h.Put("a/b/s", new { value = "secret-value-12" }, _h.Admin);
        await _h.Host.PutAsync("secrets/-/folders/a", _h.Admin, new { rules = new[] { new { subject = new { kind = "group", id = "ops" }, actions = new[] { "read" } } } });
        await _h.Host.PutAsync("secrets/-/folders/a/b", _h.Admin, new { inherit = false, rules = new[] { new { subject = new { kind = "group", id = "reader-group" }, actions = new[] { "read" } } } });
        // a change of the description is no change of rules
        await _h.Host.PutAsync("secrets/-/folders/a/b", _h.Admin, new { description = "only text" });
        Assert.Equal(200, S(await _h.Get("/a/b/s", _h.Reader)));
        var asAdmin = await Activity("a/b/s", _h.Admin);
        Assert.Equal([("secrets.folder.put", "a"), ("secrets.folder.put", "a/b")], asAdmin.Where(i => i.TryGetProperty("inherited", out _)).Select(i => (i.GetProperty("event").GetString()!, i.GetProperty("folder").GetString()!)).Order());
        var asReader = await Activity("a/b/s", _h.Reader);
        Assert.Equal(["a/b"], asReader.Where(i => i.TryGetProperty("inherited", out _)).Select(i => i.GetProperty("folder").GetString()!));
        Assert.DoesNotContain(asReader, i => i.GetProperty("details").GetString()!.StartsWith("a "));
    }

    // ---- reserved first segments

    [Fact]
    public async Task TheReservedFirstSegments_AreTheOnesOfTheFixture()
    {
        var fixture = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "connections-and-secrets-fixtures", "2026-12-28-connections-and-secrets-vectors.json")))!["reservedFirstSegments"]!;
        Assert.Equal(Words, CliSecretConstants.ReservedFirstSegments);
        Assert.Equal(Words, fixture["words"]!.AsArray().Select(w => w!.GetValue<string>()));
        foreach (var c in fixture["cases"]!.AsArray())
        {
            var name = c!["name"]!.GetValue<string>();
            if (name == "-/x") continue;
            // The fixture (shared with Node, which compares case-sensitively) says Folders/x is allowed; here it is refused, as routing ignores case
            // (PUT /secrets/Folders/x would create a secret GET /secrets/Folders/x can never reach): see SecretsReviewFixesTests
            if (name == "Folders/x") continue;
            var refused = await Record(() => _h.Vault.SetAsync(name, "some-value-123")) != null;
            Assert.True(c["refused"]!.GetValue<bool>() == refused, name);
        }
        await Task.CompletedTask;
    }

    private static async Task<Exception?> Record(Func<Task> action)
    {
        try { await action(); return null; }
        catch (Exception e) { return e; }
    }

    [Fact]
    public async Task APutOnARouteWord_AloneOrAsTheFirstSegment_IsRefusedAndCreatesNothing()
    {
        foreach (var word in Words)
            foreach (var name in word == "folders" ? new[] { word } : [word, $"{word}/x"])
            {
                var res = await _h.Put(name, new { value = "some-value-123" }, _h.Admin);
                Assert.True(S(res) is 400 or 403 or 404 or 405, $"{name}: {S(res)}");
                Assert.Null(_h.Vault.DescribeSync(name));
            }
    }

    [Fact]
    public async Task ASecretDeeperInThePathMayUseTheWord()
    {
        Assert.Equal(201, S(await _h.Put("prod/folders", new { value = "some-value-123" }, _h.Admin)));
        Assert.Equal(201, S(await _h.Put("prod/import/x", new { value = "some-value-123" }, _h.Admin)));
    }

    [Fact]
    public async Task AnImportIntoSuchAFolder_AFolderRename_TheServiceAndTheCommandRefuseItToo()
    {
        Assert.Equal(400, S(await _h.Post("/import", new { format = "env", content = "DBPASS=abc-12345\n", folder = "import" }, _h.Admin)));
        Assert.Null(_h.Vault.DescribeSync("import/dbpass"));
        Assert.Equal(201, S(await _h.Put("a/b", new { value = "some-value-123" }, _h.Admin)));
        Assert.Equal(400, S(await _h.Post("/-/folders/a/rename", new { to = "export" }, _h.Admin)));
        Assert.NotNull(_h.Vault.DescribeSync("a/b"));
        var thrown = await Assert.ThrowsAnyAsync<CliSecretException>(() => _h.Vault.SetAsync("folders/x", "some-value-123"));
        Assert.Contains("route of the API", thrown.Message);
        var (_, _, body) = await ConfigCommands.RunAsync(_h.Host.Client, _h.Host.Service<ICliCommandRegistry>(), "secrets set overview/x --value some-value-123", _h.Admin);
        Assert.Equal(1, body.GetProperty("exitCode").GetInt32());
        Assert.Null(_h.Vault.DescribeSync("overview/x"));
    }

    [Fact]
    public async Task ARestoreFileWithSuchAName_IsAnInvalidRowAndWritesNothing()
    {
        var items = (await CliSecretsTransferPlans.BuildRestoreAsync(_h.Vault.ForCaller(new CliSecretPerson { Admin = true }), [new CliSecretExportItem { Name = "folders/x", Type = "text", Fields = new System.Text.Json.Nodes.JsonObject { ["value"] = "some-value-123" } }], "test")).Rows;
        Assert.Equal("invalid", items.Single().Action);
        Assert.Null(_h.Vault.DescribeSync("folders/x"));
    }

    // ---- group labels

    [Fact]
    public async Task RuleSubjectsOfKindGroup_CarryTheLabelOfTheGroup_LikeUsersDo()
    {
        await _h.Put("lab/s", new { value = "some-value-123" }, _h.Admin);
        Assert.Equal(200, S(await _h.Host.PutAsync("secrets/lab/s/-/rules", _h.Admin, new { rules = new[] { new { subject = new { kind = "group", id = "admin" }, actions = new[] { "read" } } } })));
        var access = await Json(await _h.Get("/lab/s/-/access", _h.Admin));
        var subject = access.GetProperty("rules")[0].GetProperty("subject");
        Assert.Equal("""{"kind":"group","id":"admin","label":"admin"}""", subject.GetRawText());
    }

    // ---- the original name of an imported key

    private const string Content = "DB_PASSWORD=aaaaaaaaaa1\nPlain=bbbbbbbbbb2\nalready-fine=cccccccccc3\n";

    [Fact]
    public async Task ThePreviewSaysWhatEachKeyBecameWhenItDiffers_AndOnlyThen()
    {
        var res = await _h.Post("/import/preview", new { format = "env", content = Content, folder = "app" }, _h.Writer);
        Assert.Equal(200, S(res));
        Assert.Equal(
            ["app/db-password|DB_PASSWORD", "app/plain|Plain", "app/already-fine|"],
            (await Json(res)).GetProperty("items").EnumerateArray().Select(r => $"{r.GetProperty("name").GetString()}|{(r.TryGetProperty("originalName", out var o) ? o.GetString() : "")}"));
    }

    [Fact]
    public async Task WithKeepNamesNothingDiffers()
    {
        var res = await _h.Post("/import/preview", new { format = "env", content = Content, keepNames = true }, _h.Writer);
        Assert.All((await Json(res)).GetProperty("items").EnumerateArray(), r => Assert.False(r.TryGetProperty("originalName", out _)));
    }

    [Fact]
    public async Task RowsThatClashAfterTheRename_AndTheWrittenResult_KeepTheOriginalToo()
    {
        var clash = await Json(await _h.Post("/import/preview", new { format = "env", content = "A_B=aaaaaaaaaa1\nA-B=bbbbbbbbbb2\n" }, _h.Writer));
        Assert.Equal(["create|A_B", "invalid|"], clash.GetProperty("items").EnumerateArray().Select(r => $"{r.GetProperty("action").GetString()}|{(r.TryGetProperty("originalName", out var o) ? o.GetString() : "")}"));
        var done = await Json(await _h.Post("/import", new { format = "env", content = Content }, _h.Writer));
        var item = done.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("name").GetString() == "db-password");
        Assert.Equal("DB_PASSWORD", item.GetProperty("originalName").GetString());
    }
}
