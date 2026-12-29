using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using static Qodalis.Cli.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>
/// The secrets service, second round: typed secrets, versions and restore, keepVersions, a store written by the first round, rekey over the history, an unreadable
/// history entry, and no value in anything the service lets out (Node <c>secrets-versions.test.ts</c>).
/// </summary>
public sealed class SecretsVersionsTests : IDisposable
{
    private readonly SecretsTempDir _dir = new();
    private readonly List<CliSecrets> _started = [];

    public void Dispose()
    {
        foreach (var s in _started) s.Stop();
        _dir.Dispose();
    }

    private string FilePath => _dir.File("secrets.json");

    private static CliSecretKeys KeysOf(byte current, byte? previous = null) => CliSecretKeyLoader.Load(
        previous == null
            ? Env(("QCLI_SECRETS_KEY", Convert.ToHexString(Enumerable.Repeat(current, 32).ToArray())))
            : Env(("QCLI_SECRETS_KEY", Convert.ToHexString(Enumerable.Repeat(current, 32).ToArray())), ("QCLI_SECRETS_KEY_PREVIOUS", Convert.ToHexString(Enumerable.Repeat(previous.Value, 32).ToArray()))),
        Path.GetTempPath(), null, false);

    private static IReadOnlyDictionary<string, string?> Env(params (string, string)[] pairs) => SecretsFixtures.Env(pairs);

    private async Task<CliSecrets> Make(Action<CliSecretsOptions>? configure = null, CliSecretKeys? keys = null, SecretsTestLogger? logger = null)
    {
        var options = new CliSecretsOptions { Store = new JsonFileSecretStore(FilePath), Keys = keys ?? KeysOf(1), Logger = logger ?? new SecretsTestLogger() };
        configure?.Invoke(options);
        var s = new CliSecrets(options);
        _started.Add(s);
        await s.StartAsync();
        return s;
    }

    private JsonObject Stored() => JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();

    private JsonObject StoredItem(int i = 0) => Stored()["items"]![i]!.AsObject();

    private static CliSecretPut Fields(string type, string json, string? comment = null, string? by = null, long? expected = null) =>
        new() { Type = type, Fields = JsonNode.Parse(json)!.AsObject(), Comment = comment, By = by, ExpectedVersion = expected };

    private static CliSecretPut Patch(string json, string? comment = null, string? by = null) => new() { Fields = JsonNode.Parse(json)!.AsObject(), Comment = comment, By = by };

    // ---- typed secrets

    [Fact]
    public async Task ALoginKeepsItsFieldNamesInTheRecord_ItsPasswordIsTheDefaultValue_AndAFieldIsReadWithAHash()
    {
        var s = await Make();
        var info = await s.PutAsync("prod/db", Fields("login", """{"username":"ann","password":"hunter2-hunter2","url":"https://db.test"}"""));
        Assert.Equal(("prod/db", "login", 1L, true), (info.Name, info.Type, info.Version, info.Readable));
        Assert.Equal(["username", "password", "url"], info.Fields);
        Assert.Equal("hunter2-hunter2", s.Get("prod/db"));
        Assert.Equal("ann", s.Get("prod/db", "username"));
        Assert.Equal("https://db.test", s.Resolve("secret://prod/db#url"));
        Assert.Null(s.Resolve("secret://prod/db#nope"));
        Assert.Equal("hunter2-hunter2", s.Resolve("secret://prod/db"));
        Assert.Equal("ann", await s.ResolveAsync("secret://prod/db#username"));
        var text = File.ReadAllText(FilePath);
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain("ann", text.Replace("kid", "").Replace("annot", ""));
        var item = StoredItem();
        Assert.Equal(2, item["format"]!.GetValue<int>());
        Assert.Equal("login", item["type"]!.GetValue<string>());
        Assert.Equal(["username", "password", "url"], item["fields"]!.AsArray().Select(f => f!.GetValue<string>()));
    }

    [Fact]
    public async Task AJsonSecretIsReadByDotPath_AKeyvalueByKey_AFileAndACertificateCarryTheirPublicPart()
    {
        var s = await Make();
        await s.PutAsync("cfg/app", Fields("json", """{"$":{"smtp":{"user":"u","port":587},"list":[1,"x"]}}"""));
        Assert.Equal("u", s.Resolve("secret://cfg/app#smtp.user"));
        Assert.Equal("587", s.Resolve("secret://cfg/app#smtp.port"));
        Assert.Equal("x", s.Resolve("secret://cfg/app#list.1"));
        Assert.Equal("""{"smtp":{"user":"u","port":587},"list":[1,"x"]}""", s.Get("cfg/app"));
        Assert.Equal(["smtp", "list"], (await s.DescribeAsync("cfg/app"))!.Fields);
        await s.PutAsync("env/prod", Fields("keyvalue", """{"A":"1","b.c":"2"}"""));
        Assert.Equal("2", s.Resolve("secret://env/prod#b.c"));
        var file = await s.PutAsync("files/hello", Fields("file", """{"content":"aGVsbG8=","fileName":"hello.txt","contentType":"text/plain"}"""));
        Assert.Equal(new CliSecretFileInfo("hello.txt", "text/plain", 5), file.File);
        Assert.Equal("aGVsbG8=", s.Resolve("secret://files/hello#content"));
        var certs = Section("secretFields").GetProperty("certificates");
        var a = certs.GetProperty("a");
        var fields = new JsonObject { ["certificate"] = a.GetProperty("certificate").GetString(), ["privateKey"] = a.GetProperty("privateKey").GetString() };
        var cert = await s.PutAsync("tls/site", new CliSecretPut { Type = "certificate", Fields = fields });
        Assert.Equal("C=SE, O=Qodalis, CN=vault.example.test", cert.Certificate!.Subject);
        Assert.Matches("^[0-9A-F]{2}(:[0-9A-F]{2}){31}$", cert.Certificate.Fingerprint256);
        // the parsed part is in the record in the clear, the key is not
        Assert.DoesNotContain("PRIVATE KEY", File.ReadAllText(FilePath));
        var stored = Stored()["items"]!.AsArray().First(i => i!["name"]!.GetValue<string>() == "tls/site")!;
        Assert.Equal("C=SE, O=Qodalis, CN=vault.example.test", stored["certificate"]!["subject"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnUpdateChangesTheFieldsItNames_KeepsTheOthers_AndRemovesAFieldSetToNull()
    {
        var s = await Make();
        await s.PutAsync("l", Fields("login", """{"username":"ann","password":"one-one-one"}"""));
        var v2 = await s.PutAsync("l", Patch("""{"password":"two-two-two"}"""));
        Assert.Equal(2, v2.Version);
        Assert.Equal("ann", s.Get("l", "username"));
        Assert.Equal("two-two-two", s.Get("l"));
        var v3 = await s.PutAsync("l", Patch("""{"username":null}"""));
        Assert.Equal(3, v3.Version);
        Assert.Equal(["password"], v3.Fields);
        Assert.Null(s.Get("l", "username"));
        await Assert.ThrowsAsync<CliSecretFieldsException>(() => s.PutAsync("l", Patch("""{"password":null}""")));
        Assert.Equal("two-two-two", s.Get("l"));
    }

    [Fact]
    public async Task ATypeCannotChange_AStaleExpectedVersionConflicts_AValueOverTheLimitIsTooLarge_BadFieldsNameTheField()
    {
        var s = await Make();
        await s.PutAsync("l", Fields("login", """{"password":"abc-abc-abc"}"""));
        await Assert.ThrowsAsync<CliSecretTypeChangeException>(() => s.PutAsync("l", new CliSecretPut { Type = "text", Value = "x" }));
        await Assert.ThrowsAsync<CliSecretTypeChangeException>(() => s.SetAsync("l", "x"));
        await Assert.ThrowsAsync<CliSecretVersionConflictException>(() => s.PutAsync("l", new CliSecretPut { Fields = JsonNode.Parse("""{"password":"new-new-new"}""")!.AsObject(), ExpectedVersion = 7 }));
        Assert.Equal("abc-abc-abc", s.Get("l"));
        await Assert.ThrowsAsync<CliSecretTooLargeException>(() => s.PutAsync("big", new CliSecretPut { Type = "text", Value = new string('a', 65537) }));
        var bad = await Assert.ThrowsAsync<CliSecretFieldsException>(() => s.PutAsync("bad", Fields("login", """{"token":"x"}""")));
        Assert.Contains("token", bad.Fields.Keys);
        Assert.Equal("invalid", (await Assert.ThrowsAsync<CliSecretValueException>(() => s.PutAsync("new/one", new CliSecretPut { Description = "no content on a new secret" }))).Code);
        Assert.Equal("invalid", (await Assert.ThrowsAsync<CliSecretValueException>(() => s.PutAsync("status", new CliSecretPut { Value = "x" }))).Code);
        Assert.Equal("invalid", (await Assert.ThrowsAsync<CliSecretValueException>(() => s.PutAsync("a/-/b", new CliSecretPut { Value = "x" }))).Code);
    }

    // ---- versions

    [Fact]
    public async Task AChangeOfTheValueMakesVersionNPlus1AndMovesTheReplacedEnvelopeToTheHistory_AMetadataChangeOrTheSameValueMakeNone()
    {
        var s = await Make();
        await s.SetAsync("k", "value-one-one");
        var before = StoredItem();
        Assert.Null(before["history"]);
        var meta = await s.PutAsync("k", new CliSecretPut { Description = "about k" });
        Assert.Equal((1L, "about k"), (meta.Version, meta.Description));
        Assert.Equal(1, (await s.PutAsync("k", new CliSecretPut { Value = "value-one-one" })).Version);
        Assert.Equal(1, (await s.SetAsync("k", "value-one-one")).Version);
        var v2 = await s.PutAsync("k", new CliSecretPut { Value = "value-two-two", Comment = "rotated by hand", By = "ann" });
        Assert.Equal(2, v2.Version);
        var after = StoredItem();
        var history = after["history"]!.AsArray();
        Assert.Single(history);
        Assert.Equal(1, history[0]!["version"]!.GetValue<int>());
        Assert.Equal(before["kid"]!.GetValue<string>(), history[0]!["kid"]!.GetValue<string>());
        Assert.Equal(before["wrappedKey"]!.GetValue<string>(), history[0]!["wrappedKey"]!.GetValue<string>());
        Assert.Equal(before["value"]!.GetValue<string>(), history[0]!["value"]!.GetValue<string>());
        Assert.Empty(history[0]!["fields"]!.AsArray());
        Assert.DoesNotContain("value-one-one", after.ToJsonString());
    }

    [Fact]
    public async Task KeepsAtMostKeepVersions_NewestFirst_ZeroKeepsNone()
    {
        var s = await Make(o => o.KeepVersions = () => 3);
        for (var i = 1; i <= 7; i++) await s.SetAsync("k", $"value-number-{i}");
        Assert.Equal([6, 5, 4], StoredItem()["history"]!.AsArray().Select(h => h!["version"]!.GetValue<int>()));
        Assert.Equal([7L, 6, 5, 4], (await s.VersionsAsync("k")).Items.Select(v => v.Version));
        s.Stop();
        File.Delete(FilePath);
        var none = await Make(o => o.KeepVersions = () => 0);
        await none.SetAsync("k", "value-number-1");
        await none.SetAsync("k", "value-number-2");
        Assert.Null(StoredItem()["history"]);
        Assert.Equal([2L], (await none.VersionsAsync("k")).Items.Select(v => v.Version));
    }

    [Fact]
    public async Task TheDefaultIs10_AndAValueOutside0To50IsClamped()
    {
        var s = await Make();
        for (var i = 1; i <= 14; i++) await s.SetAsync("k", $"value-number-{i}");
        Assert.Equal(10, StoredItem()["history"]!.AsArray().Count);
        s.Stop();
        File.Delete(FilePath);
        var big = await Make(o => o.KeepVersions = () => 500);
        for (var i = 1; i <= 55; i++) await big.SetAsync("k", $"value-number-{i}");
        Assert.Equal(50, StoredItem()["history"]!.AsArray().Count);
    }

    [Fact]
    public async Task ListsWhoAndWhen_WhichVersionIsCurrent_TheFieldsAndWhichFieldsChanged_NeverAValue()
    {
        var s = await Make();
        await s.PutAsync("l", Fields("login", """{"username":"ann","password":"pass-pass-pass"}""", "first", "ann"));
        await s.PutAsync("l", Patch("""{"password":"pass-pass-two"}""", by: "bob"));
        await s.PutAsync("l", Patch("""{"url":"https://x.test"}""", "added a url", "bob"));
        var page = await s.VersionsAsync("l");
        Assert.Equal(3, page.Total);
        var items = page.Items;
        Assert.Equal((3L, true, "bob", "added a url"), (items[0].Version, items[0].Current, items[0].CreatedBy, items[0].Comment));
        Assert.Equal(["username", "password", "url"], items[0].Fields);
        Assert.Equal(["url"], items[0].ChangedFields);
        Assert.Equal((2L, false, "bob"), (items[1].Version, items[1].Current, items[1].CreatedBy));
        Assert.Equal(["password"], items[1].ChangedFields);
        Assert.Equal((1L, "ann", "first"), (items[2].Version, items[2].CreatedBy, items[2].Comment));
        Assert.Equal(["username", "password"], items[2].ChangedFields);
        Assert.All(items, v => Assert.True(v.Readable && v.CreatedAt.Length > 0));
        var shown = JsonSerializer.Serialize(items);
        Assert.DoesNotContain("pass-pass", shown);
        Assert.DoesNotContain("https://x.test", shown);
        Assert.Equal([1L], (await s.VersionsAsync("l", 2, 2)).Items.Select(v => v.Version));
    }

    [Fact]
    public async Task RevealsAnOldVersionAndRestoresItAsANewVersionWithAComment()
    {
        var s = await Make();
        await s.PutAsync("l", Fields("login", """{"username":"ann","password":"old-old-old"}"""));
        await s.PutAsync("l", Patch("""{"password":"new-new-new"}"""));
        Assert.Equal("old-old-old", await s.RevealVersionAsync("l", 1));
        Assert.Equal("ann", await s.RevealVersionAsync("l", 1, "username"));
        Assert.Equal("new-new-new", await s.RevealVersionAsync("l", 2));
        var restored = await s.RestoreAsync("l", 1, new CliSecretSetOptions { By = "cid" });
        Assert.Equal(3, restored.Version);
        Assert.Equal("old-old-old", s.Get("l"));
        var top = (await s.VersionsAsync("l")).Items[0];
        Assert.Equal((3L, true, "cid", "restored from v1"), (top.Version, top.Current, top.CreatedBy, top.Comment));
        await Assert.ThrowsAsync<CliSecretNotFoundException>(() => s.RevealVersionAsync("l", 9));
        await Assert.ThrowsAsync<CliSecretNotFoundException>(() => s.RestoreAsync("l", 9));
        // restoring what is already current makes no version
        Assert.Equal(3, (await s.RestoreAsync("l", 3)).Version);
    }

    [Fact]
    public async Task DeletesAVersionFromTheHistoryButNotTheCurrentOne()
    {
        var s = await Make();
        for (var i = 1; i <= 3; i++) await s.SetAsync("k", $"value-number-{i}");
        await s.DeleteVersionAsync("k", 2);
        Assert.Equal([3L, 1], (await s.VersionsAsync("k")).Items.Select(v => v.Version));
        Assert.Equal("invalid", (await Assert.ThrowsAsync<CliSecretValueException>(() => s.DeleteVersionAsync("k", 3))).Code);
        await Assert.ThrowsAsync<CliSecretNotFoundException>(() => s.DeleteVersionAsync("k", 2));
        Assert.Equal("value-number-3", s.Get("k"));
    }

    [Fact]
    public async Task AnUnreadableHistoryEntryIsListedAsSuch_CanBeDeleted_AndNeverBlocksTheCurrentValue()
    {
        var s = await Make();
        for (var i = 1; i <= 3; i++) await s.SetAsync("k", $"value-number-{i}");
        s.Stop();
        var data = Stored();
        data["items"]![0]!["history"]![0]!["value"] = Convert.ToBase64String(Enumerable.Repeat((byte)7, 40).ToArray());
        File.WriteAllText(FilePath, data.ToJsonString());
        var again = await Make();
        Assert.Equal("value-number-3", again.Get("k"));
        Assert.Equal([(3L, true), (2L, false), (1L, true)], (await again.VersionsAsync("k")).Items.Select(v => (v.Version, v.Readable)));
        Assert.Equal("tampered", (await Assert.ThrowsAsync<CliSecretUnreadableException>(() => again.RevealVersionAsync("k", 2))).Code);
        await again.DeleteVersionAsync("k", 2);
        Assert.Equal([3L, 1], (await again.VersionsAsync("k")).Items.Select(v => v.Version));
    }

    [Fact]
    public async Task RekeyWrapsTheDataKeysOfTheHistoryUnderTheCurrentKeyToo()
    {
        var first = await Make();
        await first.SetAsync("k", "value-number-1");
        await first.SetAsync("k", "value-number-2");
        first.Stop();
        var rotated = await Make(keys: KeysOf(2, 1));
        Assert.Equal(1, rotated.Status().NeedsRekey);
        Assert.Equal(new CliSecretsRekeyResult(1, 0), await rotated.RekeyAsync());
        var record = StoredItem();
        Assert.Equal(rotated.Status().Kid, record["kid"]!.GetValue<string>());
        Assert.Equal(rotated.Status().Kid, record["history"]![0]!["kid"]!.GetValue<string>());
        rotated.Stop();
        var only = await Make(keys: KeysOf(2));
        Assert.Equal("value-number-2", only.Get("k"));
        Assert.Equal("value-number-1", await only.RevealVersionAsync("k", 1));
    }

    // ---- a store written by the first round

    [Fact]
    public async Task AFirstRoundStoreLoadsUnchanged_ReadsAsATextSecret_AndIsRewrittenInTheNewShapeOnlyOnItsFirstChange()
    {
        var sealed_ = CliSecretCrypto.Seal("db:password", 3, "old-first-round", Enumerable.Repeat((byte)1, 32).ToArray());
        var record = new JsonObject
        {
            ["name"] = "db:password", ["description"] = "the db", ["owner"] = null, ["managed"] = false, ["version"] = 3, ["createdAt"] = "2026-12-01T00:00:00.000Z",
            ["updatedAt"] = "2026-12-02T00:00:00.000Z", ["rotatedAt"] = "2026-12-02T00:00:00.000Z", ["kid"] = sealed_.Kid, ["wrappedKey"] = sealed_.WrappedKey, ["value"] = sealed_.Value,
        };
        File.WriteAllText(FilePath, new JsonObject { ["format"] = 1, ["items"] = new JsonArray(record) }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        var bytes = File.ReadAllText(FilePath);
        var s = await Make();
        Assert.Equal("old-first-round", s.Get("db:password"));
        var info = (await s.DescribeAsync("db:password"))!;
        Assert.Equal(("text", 3L, true), (info.Type, info.Version, info.Readable));
        Assert.Empty(info.Fields);
        await s.ListAsync();
        await s.PutAsync("db:password", new CliSecretPut { Description = "the db" });
        Assert.Equal(bytes, File.ReadAllText(FilePath));
        await s.PutAsync("db:password", new CliSecretPut { Description = "the production db" });
        var afterMeta = StoredItem();
        Assert.Equal((3, "the production db", 2), (afterMeta["version"]!.GetValue<int>(), afterMeta["description"]!.GetValue<string>(), afterMeta["format"]!.GetValue<int>()));
        var changed = await s.SetAsync("db:password", "a-new-value-now");
        Assert.Equal(4, changed.Version);
        var item = StoredItem();
        Assert.Equal((2, "text", 4), (item["format"]!.GetValue<int>(), item["type"]!.GetValue<string>(), item["version"]!.GetValue<int>()));
        Assert.Single(item["history"]!.AsArray());
        Assert.Equal("old-first-round", await s.RevealVersionAsync("db:password", 3));
    }

    [Fact]
    public async Task APropertyALaterRoundWroteIsKeptWhenTheRecordIsWrittenAgain()
    {
        var s = await Make();
        await s.SetAsync("k", "value-number-1");
        s.Stop();
        var data = Stored();
        data["items"]![0]!["futureProp"] = new JsonObject { ["minLength"] = 12 };
        File.WriteAllText(FilePath, data.ToJsonString());
        var again = await Make();
        await again.SetAsync("k", "value-number-2");
        Assert.Equal(12, StoredItem()["futureProp"]!["minLength"]!.GetValue<int>());
    }

    // ---- no value leaves the service

    [Fact]
    public async Task NoValueLeavesTheService_NotInAListAnInfoAVersionListAnErrorMessageOrTheLogs()
    {
        var logger = new SecretsTestLogger();
        var s = await Make(logger: logger);
        const string secretValue = "zx9-top-secret-value-zx9";
        var shown = new List<string>
        {
            JsonSerializer.Serialize(await s.PutAsync("a/b", Fields("login", $$"""{"username":"name-visible-user","password":"{{secretValue}}"}"""))),
            JsonSerializer.Serialize(await s.PutAsync("a/b", Patch($$"""{"password":"{{secretValue}}-2"}"""))),
            JsonSerializer.Serialize(await s.ListAsync()),
            JsonSerializer.Serialize(await s.VersionsAsync("a/b")),
            JsonSerializer.Serialize(await s.DescribeAsync("a/b")),
        };
        var attempts = new Func<Task>[]
        {
            () => s.PutAsync("a/b", new CliSecretPut { Type = "text", Value = secretValue }),
            () => s.PutAsync("a/b", Patch($$"""{"token":"{{secretValue}}"}""")),
            () => s.PutAsync("x", Fields("login", $$"""{"password":5,"username":"{{secretValue}}"}""")),
            () => s.RestoreAsync("a/b", 99),
        };
        foreach (var attempt in attempts)
        {
            try { await attempt(); }
            catch (CliSecretException e) { shown.Add(e.Message + (e is CliSecretFieldsException f ? JsonSerializer.Serialize(f.Fields) : "")); }
        }
        shown.AddRange(logger.Lines);
        Assert.DoesNotContain(secretValue, string.Join("\n", shown));
        // user names are not secret, but a list never shows a value
        Assert.DoesNotContain("name-visible-user", string.Join("\n", shown.Take(5)));
    }
}
