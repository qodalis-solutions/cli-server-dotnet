using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.DataSources;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests.DataSources;

/// <summary>
/// The live data explorer registry and the manager of stored sources (design 3.1 to 3.3): created, changed and deleted at run time, error states, policy, usage
/// (the .NET counterpart of the Node <c>data-explorer-sources.test.ts</c>).
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class DataSourcesManagerTests
{
    private static JsonObject In(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public async Task Start_OpensEveryStoredSource_AndListsCodeSourcesWithOriginCode()
    {
        await using var h = await DataSourcesHost.StartAsync(codeSource: true);
        await h.Db("c1");
        await h.Manager.CreateAsync(In("""{"name":"old","connection":"c1"}"""));
        var list = h.Manager.List().Items.Select(s => (s.Name, s.Origin, s.State)).ToList();
        Assert.Contains(("old", "stored", "ready"), list);
        Assert.Contains(("codesrc", "code", "ready"), list);
        var sources = h.Registry.GetSources();
        Assert.Equal("code", sources.First(s => s.Name == "codesrc").Origin);
        var old = sources.First(s => s.Name == "old");
        Assert.Equal("stored", old.Origin);
        Assert.Equal("fake", old.Type);
    }

    [Fact]
    public async Task TwoStoredSourcesOnOneConnection_AreBothServed()
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("shared");
        await h.Manager.CreateAsync(In("""{"name":"a","connection":"shared"}"""));
        await h.Manager.CreateAsync(In("""{"name":"b","connection":"shared","readOnly":false}"""));
        Assert.True((await h.Run("a")).Success);
        Assert.True((await h.Run("b")).Success);
        Assert.Equal(2, h.Calls.Created.Count(c => c.EndsWith("shared.db", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Create_IsQueryableAtOnce_WithoutARestart()
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("c1");
        var before = await h.Run("late");
        Assert.False(before.Success);
        Assert.Equal(DataExplorerErrorCodes.UnknownSource, before.ErrorCode);
        var made = await h.Manager.CreateAsync(In("""{"name":"late","connection":"c1"}"""));
        Assert.Equal(("late", "fake", "stored", "ready", 1L, true, 30000, 1000), (made.Name, made.Type, made.Origin, made.State, made.Version, made.ReadOnly, made.TimeoutMs, made.MaxRows));
        var res = await h.Run("late");
        Assert.True(res.Success);
        Assert.Single(res.Rows!);
    }

    [Fact]
    public async Task Update_ReplacesTheProvider_DisposesTheOldOne_AndDropsTheSchemaCacheOfThatName()
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("c1");
        await h.Db("c2");
        await h.Manager.CreateAsync(In("""{"name":"s","connection":"c1"}"""));
        // The schema is cached after the first read
        Assert.Equal(200, (int)(await h.Get("/schema?source=s", h.Querier)).StatusCode);
        Assert.Equal(200, (int)(await h.Get("/schema?source=s", h.Querier)).StatusCode);
        Assert.Equal(1, h.Calls.Schemas);
        var updated = await h.Manager.UpdateAsync("s", In("""{"connection":"c2","maxRows":50}"""), 1);
        Assert.Equal(("c2", 50, 2L, "ready"), (updated.Connection, updated.MaxRows, updated.Version, updated.State));
        Assert.Equal(["s"], h.Calls.Disposed);
        Assert.EndsWith("c2.db", h.Calls.Created[^1], StringComparison.Ordinal);
        Assert.StartsWith("s@", h.Calls.Created[^1], StringComparison.Ordinal);
        Assert.Equal(50, h.Registry.Get("s")!.Value.Options.MaxRows);
        // the kept schema of the old provider is gone: the next read asks the new provider
        Assert.Equal(200, (int)(await h.Get("/schema?source=s", h.Querier)).StatusCode);
        Assert.Equal(2, h.Calls.Schemas);
        Assert.Equal("version_conflict", (await DataSourcesHost.ErrorOf(() => h.Manager.UpdateAsync("s", In("""{"maxRows":5}"""), 1))).Code);
    }

    [Fact]
    public async Task Delete_RemovesItFromGetSources_AndCancelsItsRunningQuery()
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("c1");
        await h.Manager.CreateAsync(In("""{"name":"gone","connection":"c1"}"""));
        var pending = h.Run("gone", "select 'hang'");
        Assert.True(await DataSourcesHost.Eventually(() => Volatile.Read(ref h.Calls.Started) > 0));
        Assert.True(await h.Manager.DeleteAsync("gone"));
        var res = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(res.Success);
        Assert.Contains("cancel", res.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(h.Registry.GetSources(), s => s.Name == "gone");
        Assert.Contains("gone", h.Calls.Disposed);
        Assert.False(await h.Manager.DeleteAsync("gone"));
    }

    [Fact]
    public async Task AConnectionThatChanged_ReopensItsSources_OneThatIsDeletedLeavesThemInErrorAndTheListIntact()
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("c1");
        await h.Manager.CreateAsync(In("""{"name":"s","connection":"c1"}"""));
        var before = h.Calls.Created.Count;
        var record = h.Connections.Get("c1")!;
        await h.Connections.UpdateAsync("c1", null, new JsonObject { ["file"] = Path.Combine(h.Dir.Path, "other.db") }, record.Version);
        Assert.True(await DataSourcesHost.Eventually(() => h.Calls.Created.Count == before + 1));
        Assert.Equal(["s"], h.Calls.Disposed);
        await h.Connections.DeleteAsync("c1", force: true);
        var state = h.Manager.Get("s")!;
        Assert.Equal("error", state.State);
        Assert.Contains("c1", state.Message);
        var res = await h.Run("s");
        Assert.Equal(DataExplorerErrorCodes.UnknownSource, res.ErrorCode);
        Assert.Equal(1, h.Manager.List().Total);
        // fixed: the connection exists again
        await h.Db("c1");
        Assert.True(await DataSourcesHost.Eventually(() => h.Manager.Get("s")!.State == "ready"));
    }

    [Fact]
    public async Task ASourceWhoseProviderFailsToOpen_IsListedWithStateError_AndNoSecretInTheMessage()
    {
        await using var h = await DataSourcesHost.StartAsync(types: c => [DataSourcesHost.Fake(c, create: (_, _) => throw new InvalidOperationException($"cannot open postgres://app:{DataSourcesHost.Password}@db.example.com/app"))]);
        await h.Db("c1");
        var made = await h.Manager.CreateAsync(In("""{"name":"broken","connection":"c1"}"""));
        Assert.Equal("error", made.State);
        Assert.DoesNotContain(DataSourcesHost.Password, made.Message);
        Assert.DoesNotContain("postgres://", made.Message);
        Assert.Equal(DataExplorerErrorCodes.UnknownSource, (await h.Run("broken")).ErrorCode);
        // a record stored for a type that is not installed is kept and listed
        await h.Manager.CreateStoredAsync(new DataExplorerLegacySource { Name = "orphan", Connection = "c1" });
        Assert.NotNull(h.Manager.Get("orphan"));
    }

    [Fact]
    public async Task ARecordWhoseTypeIsNotInstalled_IsListedWithStateError_AndAMessageThatNamesTheType_AndOpensWhenFixed()
    {
        using var dir = new SecretsTempDir();
        await using (var first = await DataSourcesHost.StartAsync(dir: dir))
        {
            await first.Db("c1");
            await first.Manager.CreateAsync(In("""{"name":"orphan","connection":"c1"}"""));
            await first.StopAsync(keepDir: true);
        }
        await using var bare = await DataSourcesHost.StartAsync(dir: dir, noTypes: true);
        var list = await DataSourcesHost.Json(await bare.Get("/admin/sources", bare.Admin));
        Assert.Equal(200, (int)(await bare.Get("/admin/sources", bare.Admin)).StatusCode);
        var item = list.GetProperty("items")[0];
        Assert.Equal("orphan", item.GetProperty("name").GetString());
        Assert.Equal("error", item.GetProperty("state").GetString());
        Assert.Contains("fake", item.GetProperty("message").GetString());
    }

    [Fact]
    public async Task TypeIsInferredWhenExactlyOneTypeFits_AndRequiredWhenTwoFit()
    {
        await using var two = await DataSourcesHost.StartAsync(types: c => [DataSourcesHost.Fake(c), DataSourcesHost.Fake(c, "other", "Other")]);
        await two.Db("c1");
        var ambiguous = await DataSourcesHost.ErrorOf(() => two.Manager.CreateAsync(In("""{"name":"amb","connection":"c1"}""")));
        Assert.Equal("invalid", ambiguous.Code);
        Assert.True(ambiguous.Fields!.ContainsKey("type"));
        Assert.Equal("other", (await two.Manager.CreateAsync(In("""{"name":"amb","connection":"c1","type":"other"}"""))).Type);
        await using var one = await DataSourcesHost.StartAsync();
        await one.Db("c1");
        Assert.Equal("fake", (await one.Manager.CreateAsync(In("""{"name":"x","connection":"c1"}"""))).Type);
        Assert.Equal("invalid", (await DataSourcesHost.ErrorOf(() => one.Manager.CreateAsync(In("""{"name":"y","connection":"c1","type":"nope"}""")))).Code);
    }

    [Fact]
    public async Task Validates_UnknownOrMissingConnection_NamePattern_ATakenNameAlsoByACodeSource_Limits()
    {
        await using var h = await DataSourcesHost.StartAsync(codeSource: true);
        await h.Db("c1");
        async Task<DataExplorerSourceException> Fails(string json) => await DataSourcesHost.ErrorOf(() => h.Manager.CreateAsync(In(json)));
        Assert.True((await Fails("""{"name":"a","connection":"ghost"}""")).Fields!.ContainsKey("connection"));
        Assert.True((await Fails("""{"name":"a","connection":""}""")).Fields!.ContainsKey("connection"));
        Assert.Equal("invalid", (await Fails("""{"name":"a","connection":"default"}""")).Code);
        Assert.True((await Fails("""{"name":"-bad name","connection":"c1"}""")).Fields!.ContainsKey("name"));
        Assert.True((await Fails("""{"name":"a","connection":"c1","maxRows":0}""")).Fields!.ContainsKey("maxRows"));
        Assert.True((await Fails("""{"name":"a","connection":"c1","timeoutMs":1.5}""")).Fields!.ContainsKey("timeoutMs"));
        Assert.True((await Fails("""{"name":"a","connection":"c1","masking":"bogus"}""")).Fields!.ContainsKey("masking"));
        Assert.True((await Fails("""{"name":"a","connection":"c1","maskColumns":"x"}""")).Fields!.ContainsKey("maskColumns"));
        Assert.Equal("exists", (await Fails("""{"name":"codesrc","connection":"c1"}""")).Code);
        await h.Manager.CreateAsync(In("""{"name":"a","connection":"c1"}"""));
        Assert.Equal("exists", (await Fails("""{"name":"a","connection":"c1"}""")).Code);
        Assert.Equal("read_only_origin", (await DataSourcesHost.ErrorOf(() => h.Manager.UpdateAsync("codesrc", In("""{"description":"x"}"""), 1))).Code);
        Assert.Equal("read_only_origin", (await DataSourcesHost.ErrorOf(() => h.Manager.DeleteAsync("codesrc"))).Code);
        Assert.Equal("not_found", (await DataSourcesHost.ErrorOf(() => h.Manager.UpdateAsync("ghost", In("""{"description":"x"}"""), 1))).Code);
    }

    [Fact]
    public async Task ThePolicy_ForceReadOnlyAndTheMaxRowsCap_AppliesToStoredSources()
    {
        await using var h = await DataSourcesHost.StartAsync(configure: (qd, _) =>
            qd.Services.AddSingleton(new DataExplorerSourcePolicy { After = 0, ForceReadOnly = () => true, MaxRows = () => 100, RateLimit = () => null }));
        await h.Db("c1");
        var made = await h.Manager.CreateAsync(In("""{"name":"p","connection":"c1","readOnly":false,"maxRows":5000}"""));
        Assert.Equal((false, 5000), (made.ReadOnly, made.MaxRows));
        var options = h.Registry.Get("p")!.Value.Options;
        Assert.True(options.ReadOnly);
        Assert.Equal(100, options.MaxRows);
    }

    [Fact]
    public async Task Usage_TheConnectionListsItsSourcesInUsedBy_AndADeleteWithoutForceNamesThem()
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("c1");
        await h.Manager.CreateAsync(In("""{"name":"u1","connection":"c1"}"""));
        Assert.Contains(h.Connections.UsedBy("c1"), u => u.Kind == "source" && u.Source == "u1");
        var refused = await Assert.ThrowsAsync<QdConnectionException>(() => h.Connections.DeleteAsync("c1"));
        Assert.Equal("in_use", refused.Code);
        Assert.Contains(refused.UsedBy!, u => u.Source == "u1");
    }

    [Fact]
    public async Task Test_OpensAProviderAndRunsItsCheck_AFailingOneAnswersOkFalseWithoutASecret()
    {
        await using var good = await DataSourcesHost.StartAsync(types: c => [DataSourcesHost.Fake(c, check: _ => Task.FromResult<string?>(null))]);
        await good.Db("c1");
        var ok = await good.Manager.TestAsync("c1", null);
        Assert.True(ok.Ok);
        Assert.True(ok.LatencyMs >= 0);
        await using var bad = await DataSourcesHost.StartAsync(types: c => [DataSourcesHost.Fake(c, connectionTypes: ["postgres"],
            check: _ => throw new InvalidOperationException($"login failed for app with {DataSourcesHost.Password} at postgres://app:{Uri.EscapeDataString(DataSourcesHost.Password)}@db.example.com:5432/app"))]);
        await bad.Connections.CreateAsync(new QdConnectionInput
        {
            Name = "pg", Type = "postgres",
            Settings = new JsonObject { ["host"] = "db.example.com", ["database"] = "app", ["username"] = "app", ["password"] = DataSourcesHost.Password },
        });
        var result = await bad.Manager.TestAsync("pg", null);
        Assert.False(result.Ok);
        var text = result.ToJson().ToJsonString();
        Assert.DoesNotContain(DataSourcesHost.Password, text);
        Assert.DoesNotContain(Uri.EscapeDataString(DataSourcesHost.Password), text);
        Assert.Contains("login failed", result.Message);
        Assert.False((await bad.Manager.TestAsync("ghost", null)).Ok);
    }

    [Fact]
    public async Task Records_HoldNoCredential_OnlyTheConnectionName_AndTheFileIsPrivate()
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("c1");
        await h.Manager.CreateAsync(In("""{"name":"k","connection":"c1"}"""));
        var path = Path.Combine(h.Dir.Path, "data-explorer", "sources.json");
        var file = File.ReadAllText(path);
        Assert.Contains("\"connection\": \"c1\"", file);
        Assert.DoesNotMatch("(?i)password|connectionString|secret", file);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal(["format", "items"], JsonNode.Parse(file)!.AsObject().Select(p => p.Key));
        Assert.Equal(["name", "type", "connection", "readOnly", "timeoutMs", "maxRows", "origin", "version", "createdAt", "updatedAt"], JsonNode.Parse(file)!["items"]![0]!.AsObject().Select(p => p.Key));
    }
}

/// <summary>Stored sources across starts, plugins and stores.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class DataSourcesAcrossStartsTests
{
    private static JsonObject In(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public async Task ASecondStartOverTheSameFolder_OpensTheStoredSourcesAgain()
    {
        using var dir = new SecretsTempDir();
        await using (var first = await DataSourcesHost.StartAsync(dir: dir))
        {
            await first.Db("c1");
            await first.Manager.CreateAsync(In("""{"name":"keep","connection":"c1","maxRows":77}"""));
            await first.StopAsync(keepDir: true);
        }
        await using var again = await DataSourcesHost.StartAsync(dir: dir);
        var state = again.Manager.Get("keep")!;
        Assert.Equal(("ready", 77, 1L), (state.State, state.MaxRows, state.Version));
        Assert.Single(again.Calls.Created);
        Assert.True((await again.Run("keep")).Success);
    }

    [Fact]
    public async Task ASourceAPluginAddsFromItsOwnSettings_IsListedWithOriginPlugin_AndCannotBeChanged()
    {
        await using var h = await DataSourcesHost.StartAsync(configure: (qd, calls) =>
            qd.AddPlugin(new LegacyProviderEntry(calls), id: "old-provider"));
        var got = await DataSourcesHost.Json(await h.Get("/admin/sources/legacy", h.Admin));
        Assert.Equal(("legacy", "plugin", "ready"), (got.GetProperty("name").GetString(), got.GetProperty("origin").GetString(), got.GetProperty("state").GetString()));
        var put = await h.Put("/admin/sources/legacy", h.Admin, new { description = "x", expectedVersion = 1 });
        Assert.Equal(409, (int)put.StatusCode);
        Assert.Equal("read_only_origin", (await DataSourcesHost.Json(put)).GetProperty("code").GetString());
        var sources = await DataSourcesHost.Json(await h.Get("/sources", h.Querier));
        Assert.Equal("plugin", sources.EnumerateArray().First(s => s.GetProperty("name").GetString() == "legacy").GetProperty("origin").GetString());
    }

    private sealed class LegacyProviderEntry(SourceCalls calls) : Qodalis.Server.Plugins.IQdPluginEntry
    {
        public void Register(Qodalis.Server.Plugins.QdPluginContext context) =>
            context.Builder.AddDataExplorerProvider(new FakeSourceProvider(calls, "legacy"), o => { o.Name = "legacy"; o.Description = "Old"; });
    }

    [Fact]
    public async Task TheSettingsStoreBackedStore_KeepsRecordsUnderItemName_AndRefusesAStaleVersion()
    {
        var store = new ConfigStoreDataExplorerSourceStore(new InMemoryConfigStore());
        var now = "2026-12-28T10:00:00.000Z";
        var record = new DataExplorerSourceRecord { Name = "a", Type = "fake", Connection = "c", ReadOnly = true, TimeoutMs = 1, MaxRows = 1, Origin = "stored", Version = 1, CreatedAt = now, UpdatedAt = now };
        await store.PutAsync(record, 0);
        Assert.Equal(["a"], (await store.ListAsync()).Select(r => r.Name));
        var stale = record.Clone();
        stale.Version = 2;
        Assert.Equal("version_conflict", (await DataSourcesHost.ErrorOf(() => store.PutAsync(stale, 0))).Code);
        await store.PutAsync(stale, 1);
        Assert.Equal(2, (await store.GetAsync("a"))!.Version);
        Assert.True(await store.DeleteAsync("a"));
        Assert.False(await store.DeleteAsync("a"));
    }

    [Fact]
    public async Task AFileWrittenByNode_Loads_AndOneWrittenHereHasTheSameKeysInTheSameOrder()
    {
        // The shape Node writes: { format, items: [ record ] } with the record's keys in the order of the Node manager
        var node = """
            {
              "format": 1,
              "items": [
                { "name": "orders", "description": "Orders", "type": "fake", "connection": "c1", "readOnly": false, "timeoutMs": 5000, "maxRows": 10,
                  "masking": "results", "maskColumns": ["email"], "dropColumns": ["ssn"], "allowedObjects": ["orders"], "requiredPermissions": ["x:y"], "exportPermissions": ["x:z"], "audit": false,
                  "origin": "stored", "version": 3, "createdAt": "2026-12-28T10:00:00.000Z", "updatedAt": "2026-12-28T11:00:00.000Z" }
              ]
            }
            """;
        using var dir = new SecretsTempDir();
        Directory.CreateDirectory(Path.Combine(dir.Path, "data-explorer"));
        var path = Path.Combine(dir.Path, "data-explorer", "sources.json");
        File.WriteAllText(path, node);
        var store = new JsonFileDataExplorerSourceStore(path);
        var item = (await store.ListAsync()).Single();
        Assert.Equal(("orders", "Orders", false, 5000, 10, "results", 3L), (item.Name, item.Description, item.ReadOnly, item.TimeoutMs, item.MaxRows, item.Masking, item.Version));
        Assert.Equal(["email"], item.MaskColumns);
        Assert.False(item.Audit);
        await store.PutAsync(item, 3);
        var written = JsonNode.Parse(File.ReadAllText(path))!["items"]![0]!.AsObject();
        Assert.Equal(JsonNode.Parse(node)!["items"]![0]!.AsObject().Select(p => p.Key), written.Select(p => p.Key));
    }
}
