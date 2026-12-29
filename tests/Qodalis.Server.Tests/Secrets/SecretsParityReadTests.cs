using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Connections;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>
/// Files written by another server are read here with this server's real code: a secrets store, an export file, the journals of a folder rename cut in each phase,
/// a connections file with its managed secret and the counters of use. <c>manifest.json</c> holds what the writer itself read back from them. Layout and manifest:
/// Node's <c>fixtures/README-parity.md</c>. One reader for every writer: <c>node-written</c> and <c>dotnet-written</c> are kept in
/// <c>connections-and-secrets-fixtures/</c>, <c>python-written</c> is read when that folder is there (a sibling set copied in) and skipped, visibly, when it is not.
/// </summary>
public abstract class SecretsParityReadTests : IDisposable
{
    private readonly string _writer;
    private JsonObject? _manifest;
    private static readonly long NowMs = DateTimeOffset.Parse("2026-12-29T10:00:00.000Z").ToUnixTimeMilliseconds();

    protected SecretsParityReadTests(string writer) => _writer = writer;

    private string Fixtures
    {
        get
        {
            var root = Path.Combine(AppContext.BaseDirectory, "connections-and-secrets-fixtures", _writer);
            Skip.IfNot(File.Exists(Path.Combine(root, "manifest.json")), $"{_writer}: not there yet (tests/Qodalis.Server.Tests/connections-and-secrets-fixtures/{_writer}/manifest.json; see Node's fixtures/README-parity.md)");
            return root;
        }
    }

    /// <summary>The export file of the set: <c>secrets-export.qd</c> since 3.1.0, another extension in the sets 3.0.0 wrote.</summary>
    private string ExportFile => Directory.EnumerateFiles(Path.Combine(Fixtures, "export"), "secrets-export.*").Single();

    private JsonObject Manifest => _manifest ??= JsonNode.Parse(File.ReadAllText(Path.Combine(Fixtures, "manifest.json")))!.AsObject();

    private readonly SecretsTempDir _tmp = new();
    private readonly List<QdSecrets> _started = [];

    public void Dispose()
    {
        foreach (var s in _started) s.Stop();
        _tmp.Dispose();
    }

    /// <summary>A copy of one folder of the fixtures: the files are never written in place.</summary>
    private string CopyOf(string name)
    {
        var target = Path.Combine(_tmp.Path, name);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Fixtures, name))) File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        return target;
    }

    private QdSecretKeys Keys() => QdSecretKeyLoader.Load(SecretsFixtures.Env(("QD_SECRETS_KEY", Manifest["masterKeyHex"]!.GetValue<string>())), Path.GetTempPath(), null, false);

    private async Task<QdSecrets> Vault(string folder, Action<QdSecretsOptions>? configure = null)
    {
        var options = new QdSecretsOptions { Store = new JsonFileSecretStore(Path.Combine(folder, "secrets.json")), Keys = Keys(), Logger = new SecretsTestLogger(), Clock = () => NowMs };
        configure?.Invoke(options);
        var s = new QdSecrets(options);
        _started.Add(s);
        await s.StartAsync();
        return s;
    }

    private static string[] Names(JsonNode? array) => array!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

    // ---- a store

    [SkippableFact]
    public async Task AStoreWrittenByTheOtherServer_TheValuesTheVersionsTheEnvironmentRecordAndTheFolderRulesAreRead()
    {
        var expected = Manifest["store"]!.AsObject();
        var s = await Vault(CopyOf("store"));
        Assert.Equal(Names(expected["names"]), (await s.ListAsync()).Items.Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Equal(("api-demo-1", expected["apiKey"]!.GetValue<string>()), (s.Get("demo/api-key"), "api-demo-1"));
        Assert.Equal(expected["dbUsername"]!.GetValue<string>(), s.Get("demo/db", "username"));
        Assert.Equal(expected["dbPassword"]!.GetValue<string>(), s.Get("demo/db", "password"));
        Assert.Equal("pw-demo-2", s.Get("demo/db", "password"));
        Assert.Equal(expected["dbVersion"]!.GetValue<long>(), (await s.DescribeAsync("demo/db"))!.Version);
        Assert.Equal(expected["dbPasswordV1"]!.GetValue<string>(), await s.RevealVersionAsync("demo/db", 1, "password"));
        Assert.Equal("pw-demo-1", await s.RevealVersionAsync("demo/db", 1, "password"));
        Assert.Equal(expected["dbPasswordV2"]!.GetValue<string>(), await s.RevealVersionAsync("demo/db", 2, "password"));
        var env = (await s.DescribeAsync("demo/db@prod"))!;
        Assert.Equal(("prod", expected["dbProdVersion"]!.GetValue<long>()), (env.Environment, env.Version));
        Assert.Equal(expected["dbProdPassword"]!.GetValue<string>(), await s.RevealVersionAsync("demo/db@prod", 1, "password"));
        var rules = s.FolderRecords().Single(f => f.Path == "demo").Rules;
        var want = expected["folderRules"]!.AsArray().Single()!.AsObject();
        var rule = Assert.Single(rules);
        Assert.Equal(want["subject"]!["kind"]!.GetValue<string>(), rule.Subject.Kind);
        Assert.Equal(want["subject"]!["id"]!.GetValue<string>(), rule.Subject.Id);
        Assert.Equal(Names(want["actions"]), rule.Actions);
        Assert.Equal("The demo API key", (await s.DescribeAsync("demo/api-key"))!.Description);
        // optional key: the type of each secret, by name
        if (expected["types"] is JsonObject types)
            foreach (var (name, type) in types) Assert.Equal(type!.GetValue<string>(), (await s.DescribeAsync(name))!.Type);
    }

    [SkippableFact]
    public async Task TheMountsFile_WhenTheManifestNamesOne_HoldsTheMountsItSays()
    {
        _ = Fixtures;
        Skip.If(Manifest["mounts"] is not JsonObject, $"{_writer}: the manifest names no mounts file (optional key)");
        var mounts = Manifest["mounts"]!.AsObject();
        var doc = await new JsonFileSecretMountStore(Path.Combine(Fixtures, mounts["file"]!.GetValue<string>())).LoadAsync();
        Assert.Equal(Names(mounts["ids"]).Order(StringComparer.Ordinal), doc.Items.Select(i => i.Id).Order(StringComparer.Ordinal));
    }

    [SkippableFact]
    public async Task AValueWrittenHereNextToThem_IsReadBack_AndTheRecordsOfNodeStayReadable()
    {
        var folder = CopyOf("store");
        var s = await Vault(folder);
        await s.SetAsync("demo/other", "other-demo-1");
        await s.PutAsync("demo/db", new QdSecretPut { Fields = JsonNode.Parse("""{"password":"pw-demo-3"}""")!.AsObject(), By = "dotnet" });
        s.Stop();
        var again = await Vault(folder);
        Assert.Equal("other-demo-1", again.Get("demo/other"));
        Assert.Equal(3, (await again.DescribeAsync("demo/db"))!.Version);
        Assert.Equal(["pw-demo-1", "pw-demo-2", "pw-demo-3"], [await again.RevealVersionAsync("demo/db", 1, "password"), await again.RevealVersionAsync("demo/db", 2, "password"), await again.RevealVersionAsync("demo/db", 3, "password")]);
        Assert.Equal("api-demo-1", again.Get("demo/api-key"));
    }

    // ---- an export

    private async Task<string> OpenExport(string passphrase) =>
        await QdSecretTransfer.OpenExportFileAsync(await File.ReadAllTextAsync(ExportFile), passphrase);

    [SkippableFact]
    public async Task AnExportWrittenByTheOtherServer_OpensWithItsPassphrase_AndHoldsTheSecretsTheEnvironmentRecordAndTheHistory()
    {
        var plain = await OpenExport(Manifest["passphrase"]!.GetValue<string>());
        var doc = JsonNode.Parse(plain)!.AsObject();
        Assert.Equal(1, doc["format"]!.GetValue<int>());
        var items = doc["items"]!.AsArray().Select(i => i!.AsObject()).ToList();
        Assert.Equal(Names(Manifest["export"]!["names"]), items.Select(i => i["environment"] != null ? $"{i["name"]!.GetValue<string>()}@{i["environment"]!.GetValue<string>()}" : i["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        var db = items.Single(i => i["name"]!.GetValue<string>() == "demo/db" && i["environment"] == null);
        Assert.Equal(("login", "pw-demo-2"), (db["type"]!.GetValue<string>(), db["fields"]!["password"]!.GetValue<string>()));
        Assert.Contains("pw-demo-1", db["history"]!.AsArray().Select(h => h!.ToJsonString()).ToList().Single(h => h.Contains("pw-demo-1")), StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task AnExportWrittenByTheOtherServer_RestoresIntoAnEmptyVaultHere_WithTheCurrentValuesAndTheEnvironmentRecord()
    {
        var items = QdSecretsTransferPlans.ItemsOfExport(await OpenExport(Manifest["passphrase"]!.GetValue<string>())).Items;
        var folder = Path.Combine(_tmp.Path, "target");
        Directory.CreateDirectory(folder);
        var s = await Vault(folder);
        var view = s.ForCaller(new QdSecretPerson { Admin = true });
        var plan = await QdSecretsTransferPlans.BuildRestoreAsync(view, items, "dotnet");
        var result = await QdSecretsTransferPlans.ApplyAsync(view, plan, null);
        Assert.Equal((Manifest["export"]!["count"]!.GetValue<int>(), 0), (result.Created, result.Updated));
        Assert.Equal("pw-demo-2", s.Get("demo/db", "password"));
        Assert.Equal("api-demo-1", s.Get("demo/api-key"));
        Assert.Equal("pw-prod-1", await s.RevealVersionAsync("demo/db@prod", 1, "password"));
        // A restore writes the current value of every record (the history travels in the file but is not replayed, as in Node)
        Assert.Equal(1, (await s.DescribeAsync("demo/db"))!.Version);
    }

    [SkippableFact]
    public async Task AWrongPassphraseIsRefused()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => OpenExport("not-the-demo-passphrase"));
    }

    // ---- the rename journals

    [SkippableTheory]
    [InlineData("journal-writing", "writing")]
    [InlineData("journal-deleting", "deleting")]
    public void TheJournalFilesAreWhatTheManifestSaysBeforeTheyAreOpened(string name, string phase)
    {
        var raw = JsonNode.Parse(File.ReadAllText(Path.Combine(Fixtures, name, "secrets.json")))!.AsObject();
        var journal = raw["folders"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == "$rename-journal")!;
        Assert.Equal(phase, JsonNode.Parse(journal["description"]!.GetValue<string>())!["phase"]!.GetValue<string>());
        Assert.Equal(Manifest[name]!["phase"]!.GetValue<string>(), phase);
        Assert.Equal(Names(Manifest[name]!["names"]), raw["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));
    }

    [SkippableFact]
    public async Task StartingOnAJournalCutInThePhaseWriting_RecoversToTheEndStateTheWriterRecoversTo()
    {
        await RecoversLikeNode("journal-writing");
    }

    [SkippableFact]
    public async Task StartingOnAJournalCutInThePhaseDeleting_RecoversToTheEndStateTheWriterRecoversTo()
    {
        await RecoversLikeNode("journal-deleting");
    }

    private async Task RecoversLikeNode(string name)
    {
        var expected = Manifest[name]!["recovered"]!.AsObject();
        var folder = CopyOf(name);
        var s = await Vault(folder);
        var names = (await s.ListAsync()).Items.Select(i => i.Name).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(Names(expected["names"]), names);
        Assert.Equal(Names(expected["folders"]), s.FolderRecords().Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.Equal(expected["valueOfFirst"]!.GetValue<string>(), s.Get(names[0]));
        s.Stop();
        var raw = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "secrets.json")))!.AsObject();
        Assert.DoesNotContain(raw["folders"]?.AsArray() ?? [], f => f!["path"]!.GetValue<string>() == "$rename-journal");
        Assert.Equal(Names(expected["names"]), raw["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal));
    }

    // ---- a connection

    [SkippableFact]
    public async Task AConnectionWrittenByTheOtherServer_ResolvesWithThePasswordOfItsManagedSecret()
    {
        var expected = Manifest["connections"]!.AsObject();
        var folder = CopyOf("connections");
        var s = await Vault(folder);
        var connections = new QdConnections(new QdConnectionsOptions
        {
            Store = new JsonFileConnectionStore(Path.Combine(folder, "connections.json")), Secrets = s, Logger = new SecretsTestLogger(), DataDir = folder,
        });
        await connections.StartAsync();
        try
        {
            var record = connections.Get("main-db")!;
            Assert.Equal(("postgres", "The demo database"), (record.Type, record.Description));
            Assert.DoesNotContain("pw-demo-conn-1", JsonSerializer.Serialize(record.ToJson()));
            var resolved = connections.Resolve("main-db")!;
            Assert.Equal((expected["type"]!.GetValue<string>(), expected["kind"]!.GetValue<string>()), (resolved.Type, resolved.Kind));
            // The string is composed in this platform's own form (the fixture's `connectionStrings` carries the ADO.NET forms of dotnet; Node's is the URL
            // `expected.connectionString`): the same host, port, database, user and the password of the managed secret
            Assert.Equal("postgres://app_user:pw-demo-conn-1@db.demo.local:5432/app", expected["connectionString"]!.GetValue<string>());
            // a writer that is a .NET server also names the string it composed itself
            if (expected["connectionStrings"]?["dotnet"] is JsonValue own) Assert.Equal(own.GetValue<string>(), resolved.ConnectionString);
            foreach (var part in new[] { "Host=db.demo.local", "Port=5432", "Database=app", "Username=app_user", "Password=pw-demo-conn-1" })
                Assert.Contains(part, resolved.ConnectionString);
            Assert.True(JsonNode.DeepEquals(expected["settings"], resolved.Settings));
            var managed = expected["managedSecret"]!.AsObject();
            var info = (await s.DescribeAsync(managed["name"]!.GetValue<string>()))!;
            Assert.True(info.Managed);
            Assert.Equal(managed["value"]!.GetValue<string>(), s.Get(managed["name"]!.GetValue<string>()));
            // the default of its kind is the one Node chose
            Assert.Equal("main-db", connections.Resolve(null, "sql")!.Name);
        }
        finally { connections.Stop(); }
    }

    // ---- the counters of use

    [SkippableFact]
    public void UsageCountersWrittenByTheOtherServer_AreLoadedWithTheirConsumersAndCounts()
    {
        var usage = new QdSecretUsageStore(Path.Combine(Fixtures, "secrets-usage.json"), () => NowMs);
        try
        {
            usage.Load();
            foreach (var (name, rows) in Manifest["usage"]!.AsObject())
                Assert.Equal(rows!.AsArray().Select(r => (r![0]!.GetValue<string>(), r[1]!.GetValue<int>())), usage.Consumers(name).Select(r => (r.Consumer, r.Count)));
            var first = usage.Consumers("demo/api-key")[0];
            Assert.Equal("2026-12-29T10:00:00.000Z", first.FirstUsedAt);
            Assert.Equal(3, usage.Consumers("demo/api-key").Sum(r => r.Count));
        }
        finally { usage.Dispose(); }
    }
}

/// <summary>Skipped, visibly, until a <c>node-written/</c> set of 3.1.0 is copied next to the others.</summary>
public sealed class SecretsNodeWrittenTests() : SecretsParityReadTests("node-written");

public sealed class SecretsDotnetWrittenTests() : SecretsParityReadTests("dotnet-written");

/// <summary>Skipped, visibly, until a <c>python-written/</c> set of 3.1.0 is copied next to the others.</summary>
public sealed class SecretsPythonWrittenTests() : SecretsParityReadTests("python-written");

// The sets 3.0.0 wrote (frozen: an install upgrading from 3.0.0 has files like these): every secret, version and export still opens with the
// vault's frozen additional authenticated data (spec 2026-12-29-qd-rename-design, "What the rename must not touch")
public sealed class Secrets30NodeWrittenTests() : SecretsParityReadTests("3.0.0/node-written");

public sealed class Secrets30DotnetWrittenTests() : SecretsParityReadTests("3.0.0/dotnet-written");

public sealed class Secrets30PythonWrittenTests() : SecretsParityReadTests("3.0.0/python-written");
