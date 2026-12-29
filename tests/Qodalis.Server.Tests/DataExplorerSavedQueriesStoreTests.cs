using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.DataExplorer.EfCore;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The three stores (memory, JSON file, EF Core on SQLite) against one suite, and the store specific parts. Port of the
/// "saved query store" and "the service apart from HTTP" parts of Node's <c>data-explorer-saved-queries.test.ts</c>.
/// </summary>
[Collection(DataExplorerTimingCollection.Name)]
public class DataExplorerSavedQueriesStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qd-dx-sqs-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _disposables = [];

    public DataExplorerSavedQueriesStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var d in _disposables) d.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    public static IEnumerable<object[]> Stores() => new[] { "memory", "json", "database" }.Select(s => new object[] { s });

    private IDataExplorerSavedQueryStore NewStore(string kind)
    {
        switch (kind)
        {
            case "memory": return new MemoryDataExplorerSavedQueryStore();
            case "json": return new JsonDataExplorerSavedQueryStore(Path.Combine(_dir, $"{Guid.NewGuid():N}", "saved-queries.json"), NullLogger.Instance);
            default:
                var services = new ServiceCollection();
                var file = Path.Combine(_dir, $"{Guid.NewGuid():N}.db");
                services.AddDbContextFactory<DataExplorerDbContext>(o => o.UseSqlite($"Data Source={file}"));
                var sp = services.BuildServiceProvider();
                _disposables.Add(sp);
                return new EfCoreDataExplorerSavedQueryStore<DataExplorerDbContext>(sp);
        }
    }

    private static DataExplorerSavedQueryInput Input(string name = "q", Action<DataExplorerSavedQueryInput>? configure = null)
    {
        var input = new DataExplorerSavedQueryInput { Name = name, Source = "pg", Language = "sql", Query = "select 1" };
        configure?.Invoke(input);
        return input;
    }

    private static DataExplorerSavedQueryOwner Owner(string id) => new(id, $"name-{id}");

    private static DataExplorerSavedQueryFilter Filter(Action<DataExplorerSavedQueryFilter>? configure = null)
    {
        var filter = new DataExplorerSavedQueryFilter { UserId = "u1", Manage = false, Sources = ["pg", "lite"], KnownSources = ["pg", "lite", "secret"], Languages = ["sql"], Scope = DataExplorerSavedQueryScope.All, Page = 1, Size = 20 };
        configure?.Invoke(filter);
        return filter;
    }

    private static async Task<string[]> Names(IDataExplorerSavedQueryStore store, Action<DataExplorerSavedQueryFilter>? configure = null) =>
        (await store.ListAsync(Filter(configure))).Items.Select(q => q.Name).ToArray();

    [Theory, MemberData(nameof(Stores))]
    public async Task ReportsItsKind_AndBecomesReady(string kind)
    {
        var store = NewStore(kind);
        Assert.Equal(kind, store.Kind);
        await store.Ready;
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Creates_Version1NewIdBothTimesNowCopiesKept_Gets_AndAnswersNullForAnUnknownId(string kind)
    {
        var store = NewStore(kind);
        var before = DateTimeOffset.UtcNow.AddMilliseconds(-1);
        var created = await store.CreateAsync(Input("first", i => { i.Description = "d"; i.Parameters = new JsonObject { ["a"] = 1, ["b"] = new JsonArray("x") }; }), Owner("u1"));
        Assert.Equal(("first", "d", "pg", "sql", "select 1", false, "u1", "name-u1", 1), (created.Name, created.Description, created.Source, created.Language, created.Query, created.Shared, created.OwnerId, created.OwnerName, created.Version));
        Assert.Equal("{\"a\":1,\"b\":[\"x\"]}", created.Parameters!.ToJsonString());
        Assert.True(Guid.TryParse(created.Id, out _));
        Assert.Equal(created.CreatedAt, created.UpdatedAt);
        Assert.True(DateTimeOffset.Parse(created.CreatedAt) >= before);
        Assert.Equal(JsonSerializer.Serialize(created), JsonSerializer.Serialize(await store.GetAsync(created.Id)));
        Assert.Null(await store.GetAsync("nope"));
        created.Parameters["a"] = 99;
        Assert.Equal("{\"a\":1,\"b\":[\"x\"]}", (await store.GetAsync(created.Id))!.Parameters!.ToJsonString());
        Assert.True(await store.DeleteAsync(created.Id));
        Assert.False(await store.DeleteAsync(created.Id));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task StoresHostileTextAsData_QuotesSqlUnicodePercentSigns(string kind)
    {
        var store = NewStore(kind);
        var name = "x'); DROP TABLE y; -- \"é\" 日本 % _";
        var created = await store.CreateAsync(Input(name, i => { i.Query = $"select '{name}'"; i.Parameters = new JsonObject { ["k'"] = "v'" }; }), Owner("u1"));
        var read = (await store.GetAsync(created.Id))!;
        Assert.Equal((name, $"select '{name}'", "v'"), (read.Name, read.Query, (string)read.Parameters!["k'"]!));
        await store.DeleteAsync(created.Id);
    }

    /// <summary>The queries of Node's listing suite: who owns what, shared or not, on which source.</summary>
    private static async Task<IDataExplorerSavedQueryStore> Listing(IDataExplorerSavedQueryStore store)
    {
        async Task Make(string name, string who, Action<DataExplorerSavedQueryInput>? configure = null) => await store.CreateAsync(Input(name, configure), Owner(who));
        await Make("alpha", "u1");
        await Make("Beta", "u1", i => i.Shared = true);
        await Make("gamma", "u2", i => i.Description = "the Quick fox");
        await Make("delta", "u2", i => i.Shared = true);
        await Make("epsilon", "u2", i => { i.Shared = true; i.Source = "secret"; });
        await Make("zeta", "u2", i => { i.Shared = true; i.Source = null; });
        await Make("eta", "u2", i => { i.Shared = true; i.Source = null; i.Language = "json"; });
        await Make("theta", "u2", i => { i.Shared = true; i.Source = "gone"; });
        await Make("iota", "u1", i => i.Source = "gone");
        return store;
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Listing_ShowsACallerTheirOwnQueriesAndTheSharedOnesOfTheSourcesAndLanguagesTheyMayUse(string kind)
    {
        var store = await Listing(NewStore(kind));
        Assert.Equal(["alpha", "Beta", "delta", "iota", "zeta"], await Names(store));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Listing_ScopeMineIsTheirOwnOnly_ScopeSharedIsTheSharedOnesTheirOwnIncluded(string kind)
    {
        var store = await Listing(NewStore(kind));
        Assert.Equal(["alpha", "Beta", "iota"], await Names(store, f => f.Scope = DataExplorerSavedQueryScope.Mine));
        Assert.Equal(["Beta", "delta", "zeta"], await Names(store, f => f.Scope = DataExplorerSavedQueryScope.Shared));
        Assert.Empty(await Names(store, f => { f.Scope = DataExplorerSavedQueryScope.Mine; f.UserId = "nobody"; }));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Listing_AManagerAlsoSeesSharedQueriesOfSourcesThatNoLongerExist_NeverThoseOfSourcesTheyMayNotUse(string kind)
    {
        var store = await Listing(NewStore(kind));
        Assert.Equal(["alpha", "Beta", "delta", "iota", "theta", "zeta"], await Names(store, f => f.Manage = true));
        Assert.Equal(["Beta", "delta", "theta", "zeta"], await Names(store, f => { f.Manage = true; f.Scope = DataExplorerSavedQueryScope.Shared; }));
        Assert.Equal(["alpha", "Beta", "delta", "epsilon", "eta", "iota", "theta", "zeta"],
            await Names(store, f => { f.Manage = true; f.Sources = ["pg", "lite", "secret"]; f.Languages = ["sql", "json"]; }));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Listing_ALanguageTheCallerMayUseMakesTheAnySourceQueriesOfThatLanguageVisible(string kind)
    {
        var store = await Listing(NewStore(kind));
        Assert.Equal(["alpha", "Beta", "eta", "iota"], await Names(store, f => { f.Languages = ["json"]; f.Sources = []; }));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Listing_SourceNarrowsToThatSourcePlusTheAnySourceQueriesOfItsLanguage(string kind)
    {
        var store = await Listing(NewStore(kind));
        Assert.Equal(["alpha", "Beta", "delta", "zeta"], await Names(store, f => { f.Source = "pg"; f.SourceLanguage = "sql"; }));
        Assert.Equal(["alpha", "Beta", "delta"], await Names(store, f => f.Source = "pg"));
        Assert.Equal(["iota"], await Names(store, f => f.Source = "gone"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Listing_QIsACaseInsensitiveSubstringOfTheNameOrTheDescription(string kind)
    {
        var store = await Listing(NewStore(kind));
        Assert.Equal(["Beta", "zeta"], await Names(store, f => f.Q = "ETA"));
        Assert.Equal(["gamma"], await Names(store, f => { f.Q = "quick FOX"; f.UserId = "u2"; }));
        Assert.Empty(await Names(store, f => f.Q = "nothing"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Listing_QTakesPercentAndUnderscoreLiterally(string kind)
    {
        var store = await Listing(NewStore(kind));
        await store.CreateAsync(Input("50% off_now!"), Owner("u1"));
        await store.CreateAsync(Input("plain"), Owner("u1"));
        Assert.Equal(["50% off_now!"], await Names(store, f => f.Q = "%"));
        Assert.Equal(["50% off_now!"], await Names(store, f => f.Q = "_"));
        Assert.Equal(["50% off_now!"], await Names(store, f => f.Q = "!"));
        Assert.Empty(await Names(store, f => f.Q = "["));
        Assert.Equal(["50% off_now!"], await Names(store, f => f.Q = "off_now"));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Listing_PagesTheOrderedListAndCountsTheTotal(string kind)
    {
        var store = await Listing(NewStore(kind));
        var first = await store.ListAsync(Filter(f => f.Size = 2));
        Assert.Equal(["alpha", "Beta"], first.Items.Select(q => q.Name));
        Assert.Equal(5, first.Total);
        Assert.Equal(["delta", "iota"], (await store.ListAsync(Filter(f => { f.Size = 2; f.Page = 2; }))).Items.Select(q => q.Name));
        Assert.Equal(["zeta"], (await store.ListAsync(Filter(f => { f.Size = 2; f.Page = 3; }))).Items.Select(q => q.Name));
        Assert.Empty((await store.ListAsync(Filter(f => { f.Size = 2; f.Page = 4; }))).Items);
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Listing_OrdersByNameWithoutRegardToCase_ThenByTheLastChangeFirst(string kind)
    {
        var store = NewStore(kind);
        var older = await store.CreateAsync(Input("same"), Owner("u1"));
        await Task.Delay(5);
        var newer = await store.CreateAsync(Input("SAME"), Owner("u1"));
        Assert.Equal([newer.Id, older.Id], (await store.ListAsync(Filter(f => f.Q = "same"))).Items.Select(q => q.Id));
        await Task.Delay(5);
        var updated = await store.UpdateAsync(older.Id, Input("same"), 1);
        Assert.True(updated.Ok);
        Assert.Equal([older.Id, newer.Id], (await store.ListAsync(Filter(f => f.Q = "same"))).Items.Select(q => q.Id));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Update_WithTheRightVersion_NewFieldsVersionPlusOneSameOwnerAndCreationTimeNewUpdateTime(string kind)
    {
        var store = NewStore(kind);
        var created = await store.CreateAsync(Input("u", i => i.Parameters = new JsonObject { ["a"] = 1 }), Owner("u1"));
        await Task.Delay(5);
        var result = await store.UpdateAsync(created.Id, Input("renamed", i => { i.Description = "dd"; i.Source = null; i.Language = "json"; i.Query = "{}"; i.Shared = true; }), 1);
        Assert.True(result.Ok);
        var q = result.Query!;
        Assert.Equal((created.Id, "renamed", "dd", null, "json", "{}", true, "u1", "name-u1", created.CreatedAt, 2),
            (q.Id, q.Name, q.Description, q.Source, q.Language, q.Query, q.Shared, q.OwnerId, q.OwnerName, q.CreatedAt, q.Version));
        Assert.Null(q.Parameters);
        Assert.True(string.CompareOrdinal(q.UpdatedAt, created.UpdatedAt) > 0);
        Assert.Equal(JsonSerializer.Serialize(q), JsonSerializer.Serialize(await store.GetAsync(created.Id)));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Update_TwoUpdatesOfTheSameVersionAtOnce_ExactlyOneWins_TheOtherGetsTheConflict(string kind)
    {
        var store = NewStore(kind);
        for (var round = 0; round < 15; round++)
        {
            var created = await store.CreateAsync(Input($"race-{round}"), Owner("u1"));
            var results = await Task.WhenAll(
                Task.Run(() => store.UpdateAsync(created.Id, Input($"a-{round}"), 1)),
                Task.Run(() => store.UpdateAsync(created.Id, Input($"b-{round}"), 1)));
            Assert.Single(results, r => r.Ok);
            var loser = Assert.Single(results, r => !r.Ok);
            Assert.False(loser.Missing);
            Assert.Equal(2, loser.Query!.Version);
            var stored = (await store.GetAsync(created.Id))!;
            Assert.Equal(2, stored.Version);
            Assert.Equal(results.Single(r => r.Ok).Query!.Name, stored.Name);
        }
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Update_AWrongVersionIsAConflictThatCarriesTheStoredQueryAndChangesNothing_AMissingIdIsMissing(string kind)
    {
        var store = NewStore(kind);
        var created = await store.CreateAsync(Input("v"), Owner("u1"));
        Assert.True((await store.UpdateAsync(created.Id, Input("v2"), 1)).Ok);
        var stale = await store.UpdateAsync(created.Id, Input("v3"), 1);
        Assert.False(stale.Ok);
        Assert.False(stale.Missing);
        Assert.Equal(("v2", 2), (stale.Query!.Name, stale.Query.Version));
        Assert.Equal("v2", (await store.GetAsync(created.Id))!.Name);
        Assert.True((await store.UpdateAsync("nope", Input(), 1)).Missing);
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Update_OfTwoConcurrentUpdatesWithTheSameVersionExactlyOneWins(string kind)
    {
        var store = NewStore(kind);
        var created = await store.CreateAsync(Input("race"), Owner("u1"));
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => store.UpdateAsync(created.Id, Input($"race-{i}"), 1)));
        Assert.Single(results, r => r.Ok);
        Assert.Equal(5, results.Count(r => !r.Ok && !r.Missing));
        var winner = results.Single(r => r.Ok).Query!;
        var stored = (await store.GetAsync(created.Id))!;
        Assert.Equal((2, winner.Name), (stored.Version, stored.Name));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task CountsTheQueriesOfAnOwner(string kind)
    {
        var store = NewStore(kind);
        var a = await store.CreateAsync(Input(), Owner("counted"));
        var b = await store.CreateAsync(Input("q", i => i.Shared = true), Owner("counted"));
        Assert.Equal(2, await store.CountByOwnerAsync("counted"));
        Assert.Equal(0, await store.CountByOwnerAsync("nobody-at-all"));
        await store.DeleteAsync(a.Id);
        await store.DeleteAsync(b.Id);
        Assert.Equal(0, await store.CountByOwnerAsync("counted"));
    }

    // ── the JSON file store ───────────────────────────────────────────────

    [Fact]
    public async Task TheJsonStore_SurvivesARestart_ASecondInstanceOnTheSameFileHasTheQueriesTheVersionsAndTheOrder()
    {
        var file = Path.Combine(_dir, "nested", "saved-queries.json");
        var first = new JsonDataExplorerSavedQueryStore(file);
        var a = await first.CreateAsync(Input("a", i => i.Parameters = new JsonObject { ["p"] = 1 }), Owner("u1"));
        await first.CreateAsync(Input("b", i => i.Shared = true), Owner("u2"));
        await first.UpdateAsync(a.Id, Input("a2"), 1);
        var second = new JsonDataExplorerSavedQueryStore(file);
        Assert.Equal(["a2", "b"], await Names(second));
        var read = (await second.GetAsync(a.Id))!;
        Assert.Equal(("a2", 2), (read.Name, read.Version));
        Assert.Null(read.Parameters);
        Assert.Equal(1, await second.CountByOwnerAsync("u1"));
        await second.DeleteAsync(a.Id);
        Assert.Equal(["b"], await Names(new JsonDataExplorerSavedQueryStore(file)));
        // the file holds no leftover temp file and is valid JSON
        Assert.Equal(["saved-queries.json"], Directory.GetFiles(Path.GetDirectoryName(file)!).Select(Path.GetFileName));
        Assert.Single(JsonNode.Parse(File.ReadAllText(file))!["items"]!.AsArray());
    }

    [Fact]
    public async Task TheJsonStore_StartsEmptyFromAMissingFile_AndDoesNotCreateItUntilSomethingIsWritten()
    {
        var file = Path.Combine(_dir, "missing", "saved-queries.json");
        var store = new JsonDataExplorerSavedQueryStore(file);
        Assert.Equal(0, (await store.ListAsync(Filter())).Total);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task TheJsonStore_RecoversFromACorruptFile_MovesItAside_StartsEmpty_WarnsOnce_AndWritesAFreshFile()
    {
        var file = Path.Combine(_dir, "saved-queries.json");
        File.WriteAllText(file, "{ \"items\": [ {\"id\": ");
        var logs = new CapturingLoggerProvider();
        var store = new JsonDataExplorerSavedQueryStore(file, logs.CreateLogger("test"));
        Assert.Equal(0, (await store.ListAsync(Filter())).Total);
        Assert.Single(logs.Messages);
        var moved = Directory.GetFiles(_dir, "saved-queries.corrupt-*.json");
        Assert.Single(moved);
        Assert.Contains("\"items\"", File.ReadAllText(moved[0]));
        Assert.False(File.Exists(file));
        await store.CreateAsync(Input("fresh"), Owner("u1"));
        Assert.Single(JsonNode.Parse(File.ReadAllText(file))!["items"]!.AsArray());
    }

    [Fact]
    public async Task TheJsonStore_TreatsAFileOfTheWrongShapeAsCorrupt_AndDropsADamagedEntry()
    {
        var file = Path.Combine(_dir, "saved-queries.json");
        File.WriteAllText(file, "[1, 2]");
        var logs = new CapturingLoggerProvider();
        Assert.Equal(0, (await new JsonDataExplorerSavedQueryStore(file, logs.CreateLogger("test")).ListAsync(Filter())).Total);
        Assert.Single(logs.Messages);

        var good = new JsonObject
        {
            ["id"] = "g", ["name"] = "good", ["description"] = "", ["source"] = "pg", ["language"] = "sql", ["query"] = "select 1", ["shared"] = false, ["ownerId"] = "u1",
            ["ownerName"] = "", ["createdAt"] = "2026-01-01T00:00:00.000Z", ["updatedAt"] = "2026-01-01T00:00:00.000Z", ["version"] = 1,
        };
        var second = Path.Combine(_dir, "two.json");
        File.WriteAllText(second, new JsonObject { ["format"] = 1, ["items"] = new JsonArray(good, new JsonObject { ["id"] = 5 }, "x") }.ToJsonString());
        Assert.Equal(["good"], await Names(new JsonDataExplorerSavedQueryStore(second)));
    }

    [Fact]
    public async Task TheJsonStore_UndoesAChangeWhoseWriteFailed()
    {
        var file = Path.Combine(_dir, "saved-queries.json");
        var store = new JsonDataExplorerSavedQueryStore(file);
        var a = await store.CreateAsync(Input("a"), Owner("u1"));
        // a directory where the temp file goes makes the write fail
        var blocker = $"{file}.{Environment.ProcessId}.tmp";
        Directory.CreateDirectory(blocker);
        await Assert.ThrowsAnyAsync<Exception>(() => store.CreateAsync(Input("b"), Owner("u1")));
        await Assert.ThrowsAnyAsync<Exception>(() => store.UpdateAsync(a.Id, Input("a2"), 1));
        await Assert.ThrowsAnyAsync<Exception>(() => store.DeleteAsync(a.Id));
        Assert.Equal(["a"], await Names(store));
        Assert.Equal(1, (await store.GetAsync(a.Id))!.Version);
        Directory.Delete(blocker);
        Assert.True((await store.UpdateAsync(a.Id, Input("a2"), 1)).Ok);
    }

    // ── the database store ────────────────────────────────────────────────

    private string TableList(string file, string type, string? table = null)
    {
        using var connection = new SqliteConnection($"Data Source={file};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT name FROM sqlite_master WHERE type = '{type}'" + (table == null ? "" : $" AND tbl_name = '{table}'");
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return string.Join(",", names);
    }

    [Fact]
    public async Task TheDatabaseStore_MakesItsTable_NamedByTheNamingHelperWithIndexesOnOwnerIdAndSource_AndHonoursATablePrefix()
    {
        var file = Path.Combine(_dir, "names.db");
        await using (var h = await UsersTestHost.StartAsync(configureQd: qd => qd.AddDataExplorerEfCore(o => o.UseSqlite($"Data Source={file}"), o => o.TablePrefix = "Zz")))
        {
            var store = h.Host.Services.GetRequiredService<IDataExplorerSavedQueryStore>();
            await store.Ready;
            await store.CreateAsync(Input("kept"), Owner("u1"));
        }
        SqliteConnection.ClearAllPools();
        Assert.Contains("ZzDataExplorerSavedQueries", TableList(file, "table").Split(','));
        var indexes = TableList(file, "index", "ZzDataExplorerSavedQueries").Split(',');
        Assert.Contains("IX_ZzDataExplorerSavedQueries_OwnerId", indexes);
        Assert.Contains("IX_ZzDataExplorerSavedQueries_Source", indexes);
        using var connection = new SqliteConnection($"Data Source={file};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(ZzDataExplorerSavedQueries)";
        var columns = new List<string>();
        using (var reader = command.ExecuteReader()) while (reader.Read()) columns.Add(reader.GetString(1));
        foreach (var column in new[] { "Id", "Name", "Description", "Source", "Language", "Query", "Parameters", "Shared", "OwnerId", "OwnerName", "CreatedAt", "UpdatedAt", "Version" })
            Assert.Contains(column, columns);
    }

    [Fact]
    public async Task TheDatabaseStore_SurvivesARestartOnTheSameDatabase()
    {
        var file = Path.Combine(_dir, "restart.db");
        string id;
        string json;
        await using (var first = await UsersTestHost.StartAsync(configureQd: qd => qd.AddDataExplorerEfCore(o => o.UseSqlite($"Data Source={file}"))))
        {
            var created = await first.Host.Services.GetRequiredService<IDataExplorerSavedQueryStore>().CreateAsync(Input("kept"), Owner("u1"));
            (id, json) = (created.Id, JsonSerializer.Serialize(created));
        }
        SqliteConnection.ClearAllPools();
        await using var second = await UsersTestHost.StartAsync(configureQd: qd => qd.AddDataExplorerEfCore(o => o.UseSqlite($"Data Source={file}")));
        Assert.Equal(json, JsonSerializer.Serialize(await second.Host.Services.GetRequiredService<IDataExplorerSavedQueryStore>().GetAsync(id)));
    }

    // ── the service apart from HTTP ───────────────────────────────────────

    private static readonly DataExplorerSavedQuerySourceView[] Views = [new("main", "sql", true), new("secret", "sql", false)];

    private static DataExplorerCaller Caller(string userId) => new() { UserId = userId, UserName = userId, HasPermission = _ => false };

    /// <summary>An audit store that fails the way the Node sink does (throws, or returns a failed task).</summary>
    private sealed class FlakyAuditStore : IAuditStore
    {
        public string Mode { get; set; } = "ok";
        public List<AuditEntry> Entries { get; } = [];

        public Task LogAsync(AuditEntry entry)
        {
            if (Mode == "throw") throw new InvalidOperationException("sink down");
            if (Mode == "reject") return Task.FromException(new InvalidOperationException("sink down"));
            Entries.Add(entry);
            return Task.CompletedTask;
        }

        public Task<List<AuditEntry>> GetEntriesAsync(AuditQueryOptions? options = null) => Task.FromResult(Entries.ToList());

        public Task ClearAsync() { Entries.Clear(); return Task.CompletedTask; }
    }

    [Fact]
    public async Task TheService_WritesAuditEntriesWithoutTheQueryText_AndAnAuditSinkThatThrowsOrRejectsDoesNotFailTheWrite()
    {
        var audit = new FlakyAuditStore();
        var services = new ServiceCollection().AddSingleton<IAuditStore>(audit).BuildServiceProvider();
        _disposables.Add(services);
        var service = new DataExplorerSavedQueryService(new MemoryDataExplorerSavedQueryStore(), _ => Views, services);
        var created = await service.CreateAsync(Caller("a"), new JsonObject { ["name"] = "n", ["source"] = "main", ["query"] = "SELECT private_text" });
        var entry = Assert.Single(audit.Entries);
        Assert.Equal(("data_saved_query", "a", "a", "n", "create", created.Id), (entry.Event, entry.UserId, entry.Username, entry.Details, entry.Properties!["action"], entry.Properties["id"]));
        Assert.Equal((false, "n"), (entry.Properties["shared"], entry.Properties["name"]));
        Assert.DoesNotContain("private_text", JsonSerializer.Serialize(entry));
        audit.Mode = "reject";
        await service.UpdateAsync(Caller("a"), created.Id, new JsonObject { ["name"] = "n2", ["source"] = "main", ["query"] = "SELECT 2", ["version"] = 1 });
        audit.Mode = "throw";
        await service.RemoveAsync(Caller("a"), created.Id);
        Assert.Single(audit.Entries);
    }

    [Fact]
    public async Task TheService_AnOpenServerWithNoPermissionFunctionAllowsEverything_TheOwnerIsAnonymous()
    {
        var service = new DataExplorerSavedQueryService(new MemoryDataExplorerSavedQueryStore(), _ => Views.Select(v => v with { Usable = true }).ToList());
        var created = await service.CreateAsync(null, new JsonObject { ["name"] = "open", ["source"] = "main", ["query"] = "SELECT 1", ["shared"] = true });
        Assert.Equal(("anonymous", "", true), (created.OwnerId, created.OwnerName, created.Shared));
        Assert.Single((await service.ListAsync(null, new DataExplorerSavedQueryListRequest(null, null, DataExplorerSavedQueryScope.Mine, 1, 10))).Items);
        var updated = await service.UpdateAsync(null, created.Id, new JsonObject { ["name"] = "open", ["source"] = "main", ["query"] = "SELECT 2", ["shared"] = false, ["version"] = 1 });
        Assert.Equal((false, 2, "anonymous"), (updated.Shared, updated.Version, updated.OwnerId));
        await service.RemoveAsync(null, created.Id);
    }
}
