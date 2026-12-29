using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>
/// Writes <c>connections-and-secrets-fixtures/dotnet-written/</c> with this server's own code (the layout and the manifest are those of Node's
/// <c>fixtures/README-parity.md</c>): the files Node and Python read. Demo values only. Run it with
/// <code>QCLI_WRITE_PARITY_FIXTURES=&lt;output folder&gt; QCLI_FIXTURE_COMMIT=&lt;short commit&gt; dotnet test tests/Qodalis.Cli.Tests -c Release --filter "FullyQualifiedName~ParityFixtureWriter"</code>
/// (without the variable the test is skipped).
/// </summary>
public sealed class ParityFixtureWriter
{
    private const string Passphrase = "demo-passphrase-123";
    private static readonly string KeyHex = string.Concat(Enumerable.Repeat("07", 32));
    private static readonly long NowMs = DateTimeOffset.Parse("2026-12-29T10:00:00.000Z").ToUnixTimeMilliseconds();
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [SkippableFact]
    public async Task WriteTheDotnetWrittenSet()
    {
        var target = Environment.GetEnvironmentVariable("QCLI_WRITE_PARITY_FIXTURES");
        Skip.If(string.IsNullOrEmpty(target), "explicit: set QCLI_WRITE_PARITY_FIXTURES=<output folder> (and QCLI_FIXTURE_COMMIT) to write the .NET-written parity set");
        await WriteAsync(Path.GetFullPath(target!), Environment.GetEnvironmentVariable("QCLI_FIXTURE_COMMIT") ?? "HEAD");
    }

    private static CliSecretKeys Keys() => CliSecretKeyLoader.Load(SecretsFixtures.Env(("QCLI_SECRETS_KEY", KeyHex)), Path.GetTempPath(), null, false);

    private static CliSecrets Vault(string file, ICliSecretStore? store = null, string? instance = null, CliSecretUsageStore? usage = null) =>
        new(new CliSecretsOptions { Store = store ?? new JsonFileSecretStore(file), Keys = Keys(), Logger = new SecretsTestLogger(), Clock = () => NowMs, InstanceId = instance, Usage = usage });

    private static string Sub(string root, string name)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static JsonArray Strings(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode?)i)]);

    /// <summary>A store that works like the file store until it has done <paramref name="dieAfter"/> writes, then every write throws, as when the process is gone.</summary>
    private sealed class Dying(JsonFileSecretStore inner, int dieAfter) : ICliSecretStore
    {
        private int _writes;
        public bool Shared => false;
        public bool SupportsFolders => true;
        private void Write() { if (++_writes > dieAfter) throw new InvalidOperationException("process died"); }
        public Task<IReadOnlyList<CliSecretRecord>> ListAsync(CancellationToken ct = default) => inner.ListAsync(ct);
        public Task<CliSecretRecord?> GetAsync(string name, CancellationToken ct = default) => inner.GetAsync(name, ct);
        public Task PutAsync(CliSecretRecord record, long? expectedVersion = null, CancellationToken ct = default) { Write(); return inner.PutAsync(record, expectedVersion, ct); }
        public Task<bool> DeleteAsync(string name, CancellationToken ct = default) { Write(); return inner.DeleteAsync(name, ct); }
        public Task<IReadOnlyList<CliSecretFolderRecord>> ListFoldersAsync(CancellationToken ct = default) => inner.ListFoldersAsync(ct);
        public Task PutFolderAsync(CliSecretFolderRecord folder, CancellationToken ct = default) { Write(); return inner.PutFolderAsync(folder, ct); }
        public Task<bool> DeleteFolderAsync(string path, CancellationToken ct = default) { Write(); return inner.DeleteFolderAsync(path, ct); }
    }

    private static string DemoCertificatePem()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=demo.local", key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.Parse("2026-12-01T00:00:00Z"), DateTimeOffset.Parse("2036-12-01T00:00:00Z"));
        return cert.ExportCertificatePem();
    }

    public static async Task WriteAsync(string root, string commit)
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        var manifest = new JsonObject { ["dotnet"] = commit, ["masterKeyHex"] = KeyHex, ["passphrase"] = Passphrase };

        // 1. A store: a text secret, a login secret with two versions, an environment value, a folder with rules, and one secret of each other type
        {
            var dir = Sub(root, "store");
            var s = Vault(Path.Combine(dir, "secrets.json"));
            await s.StartAsync();
            await s.SetAsync("demo/api-key", "api-demo-1", new CliSecretSetOptions { Description = "The demo API key" });
            await s.PutAsync("demo/db", new CliSecretPut { Type = "login", Fields = JsonNode.Parse("""{"username":"app-demo","password":"pw-demo-1"}""")!.AsObject(), Description = "The demo database", By = "demo" });
            await s.PutAsync("demo/db", new CliSecretPut { Fields = JsonNode.Parse("""{"password":"pw-demo-2"}""")!.AsObject(), By = "demo" });
            await s.PutAsync("demo/db@prod", new CliSecretPut { Fields = JsonNode.Parse("""{"username":"app-prod","password":"pw-prod-1"}""")!.AsObject(), By = "demo" });
            await s.PutAsync("demo/settings", new CliSecretPut { Type = "keyvalue", Fields = JsonNode.Parse("""{"HOST":"db.demo.local","PORT":"5432"}""")!.AsObject(), By = "demo" });
            await s.PutAsync("demo/document", new CliSecretPut { Type = "json", Fields = JsonNode.Parse("""{"$":{"region":"demo-1","retries":3}}""")!.AsObject(), By = "demo" });
            await s.PutAsync("demo/certificate", new CliSecretPut { Type = "certificate", Fields = new JsonObject { ["certificate"] = DemoCertificatePem() }, By = "demo" });
            await s.PutAsync("demo/file", new CliSecretPut { Type = "file", Fields = JsonNode.Parse("""{"fileName":"demo.txt","contentType":"text/plain","content":"ZGVtbyBmaWxlCg=="}""")!.AsObject(), By = "demo" });
            await s.PutFolderAsync("demo", new CliSecretFolderPut { Description = "The demo folder", Rules = [new CliSecretRule { Subject = new CliSecretRuleSubject { Kind = "group", Id = "readers" }, Actions = ["read"] }], Inherit = true });
            var items = (await s.ListAsync()).Items;
            var types = new JsonObject();
            foreach (var i in items.OrderBy(i => i.Name, StringComparer.Ordinal)) types[i.Name] = i.Type;
            var rule = s.FolderRecords().Single(f => f.Path == "demo").Rules!.Single();
            manifest["store"] = new JsonObject
            {
                ["names"] = Strings(items.Select(i => i.Name).Order(StringComparer.Ordinal)),
                ["apiKey"] = s.Get("demo/api-key"),
                ["dbUsername"] = s.Get("demo/db", "username"),
                ["dbPassword"] = s.Get("demo/db", "password"),
                ["dbVersion"] = (await s.DescribeAsync("demo/db"))!.Version,
                ["dbPasswordV1"] = await s.RevealVersionAsync("demo/db", 1, "password"),
                ["dbPasswordV2"] = await s.RevealVersionAsync("demo/db", 2, "password"),
                ["dbProdVersion"] = (await s.DescribeAsync("demo/db@prod"))!.Version,
                ["dbProdPassword"] = await s.RevealVersionAsync("demo/db@prod", 1, "password"),
                ["folderRules"] = new JsonArray(new JsonObject { ["subject"] = new JsonObject { ["kind"] = rule.Subject.Kind, ["id"] = rule.Subject.Id }, ["actions"] = Strings(rule.Actions) }),
                ["types"] = types,
            };
            // 2. An export file with the history
            var exported = s.ForCaller(new CliSecretPerson { Admin = true }).ExportItems(null, true);
            var plain = new JsonObject { ["format"] = 1, ["exportedAt"] = "2026-12-29T10:00:00.000Z", ["items"] = new JsonArray([.. exported.Items.Select(i => (JsonNode?)i.ToJson())]) };
            Directory.CreateDirectory(Path.Combine(root, "export"));
            await File.WriteAllTextAsync(Path.Combine(root, "export", "secrets-export.qcli"), await CliSecretTransfer.SealExportFileAsync(plain.ToJsonString(), Passphrase));
            manifest["export"] = new JsonObject
            {
                ["names"] = Strings(exported.Items.Select(i => i.Environment != null ? $"{i.Name}@{i.Environment}" : i.Name).Order(StringComparer.Ordinal)),
                ["count"] = exported.Items.Count,
            };
            s.Stop();
        }

        // 3. The journal of a folder rename cut in the phase `writing`, and one cut in the phase `deleting`: the first number of writes that gives each phase
        foreach (var (name, wanted) in new[] { ("journal-writing", "writing"), ("journal-deleting", "deleting") })
        {
            var dir = Sub(root, name);
            var file = Path.Combine(dir, "secrets.json");
            // the rename is cut after `dieAfter` writes: `writing` keeps the most writes that still leave the journal in that phase (new names already in the file), `deleting` the fewest
            async Task<string> CutAfterAsync(int dieAfter)
            {
                File.Delete(file);
                var seed = Vault(file, instance: "dotnet-a");
                await seed.StartAsync();
                await seed.SetAsync("old/a", "value-of-a-demo-1");
                await seed.SetAsync("old/b", "value-of-b-demo-1");
                await seed.PutFolderAsync("old", new CliSecretFolderPut { Description = "the old folder" });
                seed.Stop();
                var dying = Vault(file, new Dying(new JsonFileSecretStore(file), dieAfter), "dotnet-a");
                await dying.StartAsync();
                try { await dying.RenameFolderAsync("old", "new"); } catch (Exception) { /* the process is gone */ }
                dying.Stop();
                return JournalPhase(file) ?? "";
            }
            var phases = new List<string>();
            for (var dieAfter = 1; dieAfter <= 30; dieAfter++) phases.Add(await CutAfterAsync(dieAfter));
            var chosen = wanted == "writing" ? phases.LastIndexOf("writing") + 1 : phases.IndexOf("deleting") + 1;
            Assert.True(chosen > 0, $"no number of writes cuts the rename in the phase {wanted}: {string.Join(',', phases)}");
            var phase = await CutAfterAsync(chosen);
            Assert.Equal(wanted, phase);
            var raw = JsonNode.Parse(await File.ReadAllTextAsync(file))!.AsObject();
            var m = new JsonObject
            {
                ["phase"] = phase,
                ["names"] = Strings(raw["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal)),
                ["folders"] = Strings(raw["folders"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()).Order(StringComparer.Ordinal)),
            };
            // what this server itself ends as when it starts on that file
            var copy = Path.Combine(root, $"{name}-recovered-by-dotnet.json");
            File.Copy(file, copy);
            var recovered = Vault(copy, instance: "dotnet-b");
            await recovered.StartAsync();
            var names = (await recovered.ListAsync()).Items.Select(i => i.Name).Order(StringComparer.Ordinal).ToList();
            m["recovered"] = new JsonObject { ["names"] = Strings(names), ["folders"] = Strings(recovered.FolderRecords().Select(f => f.Path).Order(StringComparer.Ordinal)), ["valueOfFirst"] = recovered.Get(names[0]) };
            recovered.Stop();
            File.Delete(copy);
            manifest[name] = m;
        }

        // 4. A connection and its managed secret
        {
            var dir = Sub(root, "connections");
            var s = Vault(Path.Combine(dir, "secrets.json"));
            await s.StartAsync();
            var connections = new CliConnections(new CliConnectionsOptions { Store = new JsonFileConnectionStore(Path.Combine(dir, "connections.json")), Secrets = s, Logger = new SecretsTestLogger(), DataDir = dir });
            await connections.StartAsync();
            await connections.CreateAsync(new CliConnectionInput
            {
                Name = "main-db", Type = "postgres", Description = "The demo database",
                Settings = JsonNode.Parse("""{"host":"db.demo.local","port":5432,"database":"app","username":"app_user","password":"pw-demo-conn-1"}""")!.AsObject(),
            });
            var resolved = connections.Resolve("main-db")!;
            var managed = (await s.DescribeAsync("connection:main-db:password"))!;
            manifest["connections"] = new JsonObject
            {
                ["name"] = "main-db", ["type"] = resolved.Type, ["kind"] = resolved.Kind,
                // The string a server composes is its own form (spec: "composed by the server for its own drivers"): Node reads this one, the URL of Node's own manifest
                ["connectionString"] = "postgres://app_user:pw-demo-conn-1@db.demo.local:5432/app",
                ["connectionStrings"] = new JsonObject { ["dotnet"] = resolved.ConnectionString },
                ["settings"] = resolved.Settings.DeepClone(),
                ["managedSecret"] = new JsonObject { ["name"] = "connection:main-db:password", ["managed"] = managed.Managed, ["value"] = s.Get("connection:main-db:password") },
            };
            connections.Stop();
            s.Stop();
        }

        // 5. The counters of the use of secrets
        {
            var usage = new CliSecretUsageStore(Path.Combine(root, "secrets-usage.json"), () => NowMs);
            usage.Load();
            usage.Record("demo/api-key", "flow:nightly");
            usage.Record("demo/api-key", "flow:nightly");
            usage.Record("demo/api-key", "setting:weather/api/apiKey");
            usage.Record("demo/db", "connection:main-db");
            usage.Stop();
            JsonArray Rows(string n) => new([.. usage.Consumers(n).Select(r => (JsonNode?)new JsonArray(r.Consumer, r.Count))]);
            manifest["usage"] = new JsonObject { ["demo/api-key"] = Rows("demo/api-key"), ["demo/db"] = Rows("demo/db") };
        }

        // 6. A mount (optional): the mounts file of a mount of a backend, and the vault behind it in a folder that is not kept
        {
            var scratch = Sub(root, "mounts-scratch");
            var s = Vault(Path.Combine(scratch, "secrets.json"));
            await s.StartAsync();
            var mounts = new CliSecretMounts(new CliSecretMountsOptions
            {
                Secrets = s, Store = new JsonFileSecretMountStore(Path.Combine(scratch, "mounts.json")), Backends = () => [new FakeBackend()], Logger = new SecretsTestLogger(), Clock = () => NowMs,
            });
            await mounts.StartAsync();
            await mounts.CreateAsync(JsonNode.Parse("""{"id":"demo-vault","path":"vault/demo","description":"The demo mount","backend":"fake","settings":{"address":"https://vault.demo.local","token":"tok-demo-0001"}}""")!.AsObject(), deferFirstRefresh: true);
            mounts.Stop();
            s.Stop();
            Directory.CreateDirectory(Path.Combine(root, "mounts"));
            File.Copy(Path.Combine(scratch, "mounts.json"), Path.Combine(root, "mounts", "mounts.json"));
            Directory.Delete(scratch, true);
            var doc = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "mounts", "mounts.json")))!.AsObject();
            manifest["mounts"] = new JsonObject { ["file"] = "mounts/mounts.json", ["ids"] = Strings(doc["items"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()).Order(StringComparer.Ordinal)) };
        }

        await File.WriteAllTextAsync(Path.Combine(root, "manifest.json"), manifest.ToJsonString(Indented) + "\n");
    }

    private static string? JournalPhase(string file)
    {
        var raw = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        var journal = raw["folders"]?.AsArray().FirstOrDefault(f => f!["path"]!.GetValue<string>() == "$rename-journal");
        return journal == null ? null : JsonNode.Parse(journal["description"]!.GetValue<string>())!["phase"]!.GetValue<string>();
    }
}
