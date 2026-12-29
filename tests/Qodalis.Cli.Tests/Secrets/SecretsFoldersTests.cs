using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using static Qodalis.Cli.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>Folders of the vault (spec 1b.4), the service: records with a description and rules kept by the store, listed with counts, deleted when empty, renamed with their secrets and references.</summary>
public sealed class SecretsFoldersTests : IDisposable
{
    private readonly SecretsTempDir _dir = new();
    private readonly List<CliSecrets> _started = [];

    public void Dispose()
    {
        foreach (var s in _started) s.Stop();
        _dir.Dispose();
    }

    private CliSecrets Make(ICliSecretStore? store = null, CliSecretUsageStore? usage = null)
    {
        var s = new CliSecrets(new CliSecretsOptions { Store = store ?? new JsonFileSecretStore(_dir.File("secrets.json")), Keys = KeysOf(1), Logger = new SecretsTestLogger(), Usage = usage });
        _started.Add(s);
        return s;
    }

    private static CliSecretRule Rule(string kind, string id, params string[] actions) => new() { Subject = new CliSecretRuleSubject { Kind = kind, Id = id }, Actions = [.. actions] };

    private static JsonObject Fields(params (string, string)[] pairs) => new(pairs.Select(p => KeyValuePair.Create<string, JsonNode?>(p.Item1, p.Item2)));

    [Fact]
    public async Task AnExplicitFolderIsKept_AFileStoreAndASettingsStore_ListedBesideTheImpliedOnesWithItsCount_AndSurvivesARestart()
    {
        var shared = new InMemoryConfigStore();
        foreach (var make in new Func<ICliSecretStore>[] { () => new JsonFileSecretStore(_dir.File("secrets.json")), () => new ConfigStoreSecretStore(shared) })
        {
            var s = Make(make());
            await s.StartAsync();
            await s.SetAsync("prod/db", "prod-db-value-1");
            await s.PutFolderAsync("prod", new CliSecretFolderPut { Description = "Production", Rules = [Rule("user", "ann", "read")] });
            await s.PutFolderAsync("empty/deep", new CliSecretFolderPut { Description = "Nothing here yet" });
            Assert.Equal(
                [("empty", 0, (string?)null, false), ("empty/deep", 0, "Nothing here yet", true), ("prod", 1, "Production", true)],
                s.Folders().Select(f => (f.Path, f.Count, f.Description, f.Explicit)));
            s.Stop();
            var again = Make(make());
            await again.StartAsync();
            Assert.Equal([("empty/deep", "Nothing here yet", true), ("prod", "Production", true)], again.FolderRecords().Select(f => (f.Path, f.Description, f.Inherit)));
            Assert.Single(again.ExplainAccess("prod/db").Rules);
            again.Stop();
            File.Delete(_dir.File("secrets.json"));
        }
    }

    [Fact]
    public async Task AFolderPathIsValidated_TheBuiltInFoldersAndManagedNamesTakeNone()
    {
        var s = Make();
        await s.StartAsync();
        foreach (var bad in new[] { "", "$settings", "a//b", "a/-/b", "../x", "a b", "config:x" })
        {
            var e = await Assert.ThrowsAnyAsync<CliSecretException>(() => s.PutFolderAsync(bad, new CliSecretFolderPut()));
            Assert.Matches("invalid|managed", e.Code);
        }
        Assert.Equal("invalid", (await Assert.ThrowsAnyAsync<CliSecretException>(() => s.PutFolderAsync("a", new CliSecretFolderPut { Description = new string('x', 501) }))).Code);
        Assert.Equal("invalid", (await Assert.ThrowsAnyAsync<CliSecretException>(() => s.PutFolderAsync("a", new CliSecretFolderPut { Rules = [Rule("x", "y", "read")] }))).Code);
    }

    [Fact]
    public async Task Delete_OnlyAnEmptyFolder_OneWithSecretsOrFoldersBelowIsRefused_AnUnknownOneAnswersFalse()
    {
        var s = Make();
        await s.StartAsync();
        await s.PutFolderAsync("a", new CliSecretFolderPut());
        await s.PutFolderAsync("a/b", new CliSecretFolderPut());
        await s.SetAsync("a/b/c", "c-value-111111");
        Assert.Equal("not_empty", (await Assert.ThrowsAsync<CliSecretException>(() => s.DeleteFolderAsync("a"))).Code);
        Assert.Equal("not_empty", (await Assert.ThrowsAsync<CliSecretException>(() => s.DeleteFolderAsync("a/b"))).Code);
        await s.DeleteAsync("a/b/c");
        Assert.Equal("not_empty", (await Assert.ThrowsAsync<CliSecretException>(() => s.DeleteFolderAsync("a"))).Code);
        Assert.True(await s.DeleteFolderAsync("a/b"));
        Assert.True(await s.DeleteFolderAsync("a"));
        Assert.False(await s.DeleteFolderAsync("a"));
    }

    [Fact]
    public async Task Rename_TheSecretsWithVersionsEnvironmentsRulesExpiryAndUsageMoveUnderTheNewPathAndStillOpen_TheOldNamesAreGone()
    {
        var usage = new CliSecretUsageStore(null);
        var s = Make(null, usage);
        await s.StartAsync();
        await s.PutAsync("old/db", new CliSecretPut { Type = "login", Fields = Fields(("username", "ann"), ("password", "password-one-1")), Dates = new CliSecretDates { ExpiresAtSet = true, ExpiresAt = "2030-01-01T00:00:00Z" }, Comment = "first" });
        await s.PutAsync("old/db", new CliSecretPut { Fields = Fields(("password", "password-two-2")) });
        await s.PutAsync("old/db@prod", new CliSecretPut { Fields = Fields(("password", "prod-password-1")) });
        await s.SetAsync("old/deep/key", "deep-key-value-1");
        await s.SetRulesAsync("old/db", [Rule("user", "ann", "read")]);
        await s.PutFolderAsync("old", new CliSecretFolderPut { Description = "Old things" });
        await s.PutFolderAsync("old/deep", new CliSecretFolderPut { Description = "Deeper", Inherit = false });
        s.Use("flow:f-1").Get("old/db");
        var result = await s.RenameFolderAsync("old", "new/place");
        Assert.Equal(3, result.Renamed);
        Assert.Null(s.Get("old/db", "password"));
        Assert.Null(await s.DescribeAsync("old/db"));
        Assert.Equal("password-two-2", s.Get("new/place/db", "password"));
        Assert.Equal("deep-key-value-1", s.Get("new/place/deep/key"));
        Assert.Equal("password-one-1", await s.RevealVersionAsync("new/place/db", 1, "password"));
        Assert.Equal([(2L, (string?)null), (1L, "first")], (await s.VersionsAsync("new/place/db")).Items.Select(v => (v.Version, v.Comment)));
        var described = (await s.DescribeAsync("new/place/db"))!;
        Assert.Equal("2030-01-01T00:00:00.000Z", described.ExpiresAt);
        Assert.Equal(["prod"], described.Environments);
        Assert.Contains("ann", s.ExplainAccess("new/place/db").Rules.Select(r => r.Subject.Id));
        Assert.Equal("flow:f-1", usage.Consumers("new/place/db")[0].Consumer);
        Assert.Empty(usage.Consumers("old/db"));
        Assert.Equal([("new/place", "Old things", true), ("new/place/deep", "Deeper", false)], s.FolderRecords().Select(f => (f.Path, f.Description, f.Inherit)));
        s.Stop();
        // And it is what a restart reads: the records on disk were sealed again under the new names
        var again = Make();
        await again.StartAsync();
        Assert.Equal("password-two-2", again.Get("new/place/db", "password"));
        Assert.Equal("password-one-1", await again.RevealVersionAsync("new/place/db", 1, "password"));
    }

    [Fact]
    public async Task Rename_RefusesATargetThatExists_ATargetInsideTheFolder_ANameThatIsNotValid_AndAFolderWithAnUnreadableSecret_NothingChanges()
    {
        var s = Make();
        await s.StartAsync();
        await s.SetAsync("a/x", "a-x-value-11111");
        await s.SetAsync("b/x", "b-x-value-11111");
        Assert.Equal("exists", (await Assert.ThrowsAsync<CliSecretException>(() => s.RenameFolderAsync("a", "b"))).Code);
        Assert.Equal("invalid", (await Assert.ThrowsAnyAsync<CliSecretException>(() => s.RenameFolderAsync("a", "a/inner"))).Code);
        Assert.Equal("invalid", (await Assert.ThrowsAnyAsync<CliSecretException>(() => s.RenameFolderAsync("a", "bad name"))).Code);
        Assert.Equal("not_found", (await Assert.ThrowsAnyAsync<CliSecretException>(() => s.RenameFolderAsync("nothing", "else"))).Code);
        s.Stop();
        // A record sealed under a key the server does not know cannot be moved (its AAD names it)
        var store = new JsonFileSecretStore(_dir.File("secrets.json"));
        var record = (await store.ListAsync()).First(r => r.Name == "a/x");
        record.Kid = "ffffffffffffffff";
        await store.PutAsync(record);
        var t = Make();
        await t.StartAsync();
        Assert.Equal("unreadable", (await Assert.ThrowsAsync<CliSecretException>(() => t.RenameFolderAsync("a", "c"))).Code);
        Assert.False((await t.DescribeAsync("a/x"))!.Readable);
        Assert.Null(await t.DescribeAsync("c/x"));
    }

    [Fact]
    public async Task Rename_RewritesTheReferencesOfSettingsAndConnectionsInTheSameOperation_ReportsWhatItCannotRewrite_AndUndoesEverythingWhenARewriteFails()
    {
        var s = Make();
        await s.StartAsync();
        await s.SetAsync("prod/db", "prod-db-value-1");
        var calls = new List<string>();
        s.AddRenameRewriter(renames =>
        {
            calls.Add($"rewrite {string.Join(",", renames.Select(p => $"{p.Key}>{p.Value}"))}");
            return Task.FromResult(new CliSecretRewriteResult(2, null, () => { calls.Add("undo rewrite"); return Task.CompletedTask; }));
        });
        s.AddReferenceScanner(names => Task.FromResult<IReadOnlyList<CliSecretUnrewritten>>(names.Contains("prod/db") ? [new CliSecretUnrewritten("flow", "nightly", "f-1")] : []));
        var ok = await s.RenameFolderAsync("prod", "live");
        Assert.Equal(1, ok.Renamed);
        Assert.Equal(2, ok.References.Updated);
        Assert.Equal([new CliSecretUnrewritten("flow", "nightly", "f-1")], ok.Unrewritten);
        Assert.Equal(["rewrite prod/db>live/db"], calls);
        s.AddRenameRewriter(_ => throw new InvalidOperationException("the connections store is down"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.RenameFolderAsync("live", "again"));
        Assert.Contains("undo rewrite", calls);
        Assert.Equal("prod-db-value-1", s.Get("live/db"));
        Assert.Null(await s.DescribeAsync("again/db"));
        s.Stop();
        var again = Make();
        await again.StartAsync();
        Assert.Equal("prod-db-value-1", again.Get("live/db"));
        Assert.Null(await again.DescribeAsync("again/db"));
    }
}
