using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.EfCore;
using Qodalis.Server.Services;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The saved queries service (rules) over each store (memory, JSON file, EF Core on SQLite): the same behaviour.</summary>
public class DataExplorerSavedQueriesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qd-dx-sq-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _disposables = [];

    public DataExplorerSavedQueriesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var d in _disposables) d.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    public static IEnumerable<object[]> Stores() => new[] { "memory", "json", "efcore" }.Select(s => new object[] { s });

    private static readonly DataExplorerCaller Ann = new() { UserId = "ann", UserName = "Ann", HasPermission = p => p == "data:query" };
    private static readonly DataExplorerCaller Bob = new() { UserId = "bob", UserName = "Bob", HasPermission = p => p == "data:query" };
    private static readonly DataExplorerCaller Admin = new() { UserId = "root", UserName = "Root", HasPermission = _ => true };

    private IDataExplorerSavedQueryStore NewStore(string kind)
    {
        switch (kind)
        {
            case "memory": return new MemoryDataExplorerSavedQueryStore();
            case "json": return new JsonDataExplorerSavedQueryStore(Path.Combine(_dir, "saved-queries.json"), NullLogger.Instance);
            default:
                var services = new ServiceCollection();
                var file = Path.Combine(_dir, "sq.db");
                services.AddDbContextFactory<DataExplorerDbContext>(o => o.UseSqlite($"Data Source={file}"));
                var sp = services.BuildServiceProvider();
                _disposables.Add(sp);
                return new EfCoreDataExplorerSavedQueryStore<DataExplorerDbContext>(sp);
        }
    }

    private (DataExplorerSavedQueryService Service, ListAuditStore Audit) Service(string kind, params (string Name, string Language, bool Usable)[] sources)
    {
        var audit = new ListAuditStore();
        var sp = new ServiceCollection().AddSingleton<IAuditStore>(audit).BuildServiceProvider();
        _disposables.Add(sp);
        var views = (sources.Length == 0 ? [("db", "sql", true), ("mongo", "json", true), ("secret", "sql", false)] : sources)
            .Select(s => new DataExplorerSavedQuerySourceView(s.Name, s.Language, s.Usable)).ToList();
        return (new DataExplorerSavedQueryService(NewStore(kind), _ => views, sp), audit);
    }

    private static JsonObject Body(string name, string? source = "db", bool shared = false, string query = "SELECT 1", int? version = null, JsonObject? parameters = null)
    {
        var o = new JsonObject { ["name"] = name, ["query"] = query, ["shared"] = shared };
        if (source != null) o["source"] = source; else { o["source"] = null; o["language"] = "sql"; }
        if (version != null) o["version"] = version;
        if (parameters != null) o["parameters"] = parameters;
        return o;
    }

    private static async Task<DataExplorerSavedQueryException> Fails(Func<Task> action)
    {
        var ex = await Assert.ThrowsAsync<DataExplorerSavedQueryException>(action);
        return ex;
    }

    private static DataExplorerSavedQueryListRequest Page(DataExplorerSavedQueryScope scope = DataExplorerSavedQueryScope.All, string? source = null, string? q = null, int page = 1, int size = 20) =>
        new(source, q, scope, page, size);

    [Theory, MemberData(nameof(Stores))]
    public async Task Create_StoresAVersion1Query_WithTheOwnerAndTheLanguageOfItsSource(string kind)
    {
        var (service, audit) = Service(kind);
        var created = await service.CreateAsync(Ann, Body("Active users", parameters: new JsonObject { ["min"] = 3 }));
        Assert.Equal(("Active users", "db", "sql", 1, "ann", "Ann", false), (created.Name, created.Source, created.Language, created.Version, created.OwnerId, created.OwnerName, created.Shared));
        Assert.Equal(created.CreatedAt, created.UpdatedAt);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$", created.CreatedAt);
        Assert.Equal(3, (int)created.Parameters!["min"]!);
        Assert.Equal(created.Id, (await service.GetAsync(Ann, created.Id)).Id);
        var entry = Assert.Single(audit.Entries);
        Assert.Equal(("data_saved_query", "create"), (entry.Event, entry.Properties!["action"]));
        Assert.DoesNotContain("SELECT 1", System.Text.Json.JsonSerializer.Serialize(entry));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Create_ValidatesItsBody_WithNodesMessages(string kind)
    {
        var (service, _) = Service(kind);
        async Task<string> Msg(JsonNode? body) => (await Fails(() => service.CreateAsync(Ann, body))).Message;
        Assert.Equal("The request body must be a JSON object.", await Msg(new JsonArray()));
        Assert.Equal("\"name\" is required.", await Msg(new JsonObject { ["query"] = "x" }));
        Assert.Equal("\"name\" must be 1 to 120 characters.", await Msg(Body(new string('n', 121))));
        Assert.Equal("\"query\" is required.", await Msg(new JsonObject { ["name"] = "a", ["source"] = "db", ["query"] = "  " }));
        Assert.Equal("\"parameters\" must be an object.", await Msg(new JsonObject { ["name"] = "a", ["source"] = "db", ["query"] = "x", ["parameters"] = 5 }));
        Assert.Equal("\"shared\" must be true or false.", await Msg(new JsonObject { ["name"] = "a", ["source"] = "db", ["query"] = "x", ["shared"] = "yes" }));
        Assert.Equal("\"source\" is not a source you may use: secret.", await Msg(Body("a", "secret")));
        Assert.Equal("\"source\" is not a source you may use: nope.", await Msg(Body("a", "nope")));
        Assert.Equal("\"language\" is required when \"source\" is null.", await Msg(new JsonObject { ["name"] = "a", ["query"] = "x", ["source"] = null }));
        Assert.Equal(400, (await Fails(() => service.CreateAsync(Ann, new JsonObject { ["query"] = "x" }))).Status);
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Sharing_NeedsDataManage_ASharedQueryIsSeenByOthers_APrivateOneByItsOwnerOnly(string kind)
    {
        var (service, _) = Service(kind);
        var denied = await Fails(() => service.CreateAsync(Ann, Body("shared", shared: true)));
        Assert.Equal((403, "forbidden"), (denied.Status, denied.ErrorCode));
        Assert.Equal("forbidden: sharing a saved query needs permission data:manage", denied.Message);
        var priv = await service.CreateAsync(Ann, Body("private"));
        var shared = await service.CreateAsync(Admin, Body("team", shared: true));
        Assert.Equal(404, (await Fails(() => service.GetAsync(Bob, priv.Id))).Status);
        Assert.Equal(shared.Id, (await service.GetAsync(Bob, shared.Id)).Id);
        Assert.Equal(["private", "team"], (await service.ListAsync(Ann, Page())).Items.Select(q => q.Name));
        Assert.Equal(["team"], (await service.ListAsync(Bob, Page())).Items.Select(q => q.Name));
        Assert.Equal(["private"], (await service.ListAsync(Ann, Page(DataExplorerSavedQueryScope.Mine))).Items.Select(q => q.Name));
        Assert.Equal(["team"], (await service.ListAsync(Ann, Page(DataExplorerSavedQueryScope.Shared))).Items.Select(q => q.Name));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task ASharedQueryOfASourceTheCallerCannotUse_IsHidden_ExceptOrphansForManagers(string kind)
    {
        var (service, _) = Service(kind, ("db", "sql", true), ("other", "sql", false));
        var shared = await service.CreateAsync(Admin, Body("db one", "db", shared: true));
        Assert.Single((await service.ListAsync(Bob, Page())).Items);
        var (restricted, _) = Service(kind, ("db", "sql", false), ("other", "sql", false));
        Assert.Empty((await restricted.ListAsync(Bob, Page())).Items);
        Assert.Equal(404, (await Fails(() => restricted.GetAsync(Bob, shared.Id))).Status);
        _ = shared;
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task List_FiltersBySourceAndText_SortsByNameThenLastChange_AndPages(string kind)
    {
        var (service, _) = Service(kind);
        foreach (var n in new[] { "beta", "Alpha", "gamma", "alpine" }) await service.CreateAsync(Ann, Body(n));
        await service.CreateAsync(Ann, Body("mongo one", "mongo"));
        var all = await service.ListAsync(Ann, Page(size: 100));
        Assert.Equal(["Alpha", "alpine", "beta", "gamma", "mongo one"], all.Items.Select(q => q.Name));
        Assert.Equal(5, all.Total);
        Assert.Equal(["Alpha", "alpine"], (await service.ListAsync(Ann, Page(q: "AL"))).Items.Select(q => q.Name));
        Assert.Equal(["mongo one"], (await service.ListAsync(Ann, Page(source: "mongo"))).Items.Select(q => q.Name));
        var p2 = await service.ListAsync(Ann, Page(page: 2, size: 2));
        Assert.Equal(["beta", "gamma"], p2.Items.Select(q => q.Name));
        Assert.Equal(5, p2.Total);
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task Update_ComparesAndSets_AStaleVersionIsA409WithTheCurrentState(string kind)
    {
        var (service, audit) = Service(kind);
        var created = await service.CreateAsync(Ann, Body("one"));
        var updated = await service.UpdateAsync(Ann, created.Id, Body("two", version: 1, query: "SELECT 2"));
        Assert.Equal(("two", "SELECT 2", 2), (updated.Name, updated.Query, updated.Version));
        Assert.Equal(created.CreatedAt, updated.CreatedAt);
        var stale = await Fails(() => service.UpdateAsync(Ann, created.Id, Body("three", version: 1)));
        Assert.Equal((409, "version_conflict", 2), (stale.Status, stale.ErrorCode, stale.Current!.Version));
        Assert.Equal("two", stale.Current.Name);
        Assert.Equal("\"version\" is required and must be a whole number from 1.", (await Fails(() => service.UpdateAsync(Ann, created.Id, Body("x")))).Message);
        Assert.Equal(404, (await Fails(() => service.UpdateAsync(Ann, "missing", Body("x", version: 1)))).Status);
        Assert.Equal(["create", "update"], audit.Entries.Select(e => (string)e.Properties!["action"]!));
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task OfSeveralUpdatesWithTheSameVersion_ExactlyOneWins(string kind)
    {
        var (service, _) = Service(kind);
        var created = await service.CreateAsync(Ann, Body("race"));
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(async i =>
        {
            try { await service.UpdateAsync(Ann, created.Id, Body($"w{i}", version: 1)); return true; }
            catch (DataExplorerSavedQueryException e) when (e.Status == 409) { return false; }
        }));
        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(2, (await service.GetAsync(Ann, created.Id)).Version);
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task ChangingOrDeletingASharedQueryNeedsDataManage_APrivateOneIsItsOwners(string kind)
    {
        var (service, _) = Service(kind);
        var shared = await service.CreateAsync(Admin, Body("team", shared: true));
        Assert.Equal(403, (await Fails(() => service.UpdateAsync(Bob, shared.Id, Body("x", version: 1, shared: true)))).Status);
        Assert.Equal("forbidden: deleting a shared saved query needs permission data:manage", (await Fails(() => service.RemoveAsync(Bob, shared.Id))).Message);
        var mine = await service.CreateAsync(Ann, Body("mine"));
        Assert.Equal(403, (await Fails(() => service.UpdateAsync(Ann, mine.Id, Body("mine", version: 1, shared: true)))).Status);
        await service.RemoveAsync(Ann, mine.Id);
        Assert.Equal(404, (await Fails(() => service.GetAsync(Ann, mine.Id))).Status);
        await service.RemoveAsync(Admin, shared.Id);
        Assert.Equal(404, (await Fails(() => service.RemoveAsync(Admin, shared.Id))).Status);
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task AnOpenServerCaller_OwnsUnderAnonymous_AndMayManage(string kind)
    {
        var (service, _) = Service(kind);
        var created = await service.CreateAsync(null, Body("open", shared: true));
        Assert.Equal("anonymous", created.OwnerId);
        Assert.True(DataExplorerSavedQueryService.CanManage(null));
        Assert.Equal(created.Id, (await service.GetAsync(null, created.Id)).Id);
    }

    [Theory, MemberData(nameof(Stores))]
    public async Task AnOwnerHoldsAtMost500Queries(string kind)
    {
        var store = NewStore(kind);
        var owner = new DataExplorerSavedQueryOwner("ann", "Ann");
        for (var i = 0; i < DataExplorerSavedQueryLimits.MaxPerOwner; i++)
            await store.CreateAsync(new DataExplorerSavedQueryInput { Name = $"q{i}", Language = "sql", Query = "SELECT 1" }, owner);
        var service = new DataExplorerSavedQueryService(store, _ => [new DataExplorerSavedQuerySourceView("db", "sql", true)]);
        var ex = await Fails(() => service.CreateAsync(Ann, Body("one too many")));
        Assert.Equal((400, "You can keep at most 500 saved queries; delete some first."), (ex.Status, ex.Message));
        Assert.Equal(500, await store.CountByOwnerAsync("ann"));
    }

    [Fact]
    public async Task TheJsonStore_SurvivesARestart_AndRenamesACorruptFile()
    {
        var file = Path.Combine(_dir, "saved-queries.json");
        var first = new JsonDataExplorerSavedQueryStore(file, NullLogger.Instance);
        await first.CreateAsync(new DataExplorerSavedQueryInput { Name = "kept", Language = "sql", Query = "SELECT 1" }, new DataExplorerSavedQueryOwner("ann", "Ann"));
        var second = new JsonDataExplorerSavedQueryStore(file, NullLogger.Instance);
        await second.Ready;
        Assert.Equal("kept", (await second.ListAsync(new DataExplorerSavedQueryFilter { UserId = "ann", Sources = [] }))!.Items.Single().Name);
        File.WriteAllText(file, "{ not json");
        var third = new JsonDataExplorerSavedQueryStore(file, NullLogger.Instance);
        await third.Ready;
        Assert.Empty((await third.ListAsync(new DataExplorerSavedQueryFilter { UserId = "ann" })).Items);
        Assert.Single(Directory.GetFiles(_dir, "saved-queries.corrupt-*.json"));
    }

    [Fact]
    public async Task TheEfCoreStore_CreatesItsTable_AndKindIsDatabase()
    {
        var store = NewStore("efcore");
        await store.Ready;
        Assert.Equal("database", store.Kind);
        Assert.Equal("memory", NewStore("memory").Kind);
    }

    [Fact]
    public async Task TheHost_PrefersARegisteredStore_ThenTheChoice_AndOffMeansNone()
    {
        DataExplorerSavedQueryHost Host(string mode, IDataExplorerSavedQueryStore? registered = null)
        {
            var services = new ServiceCollection();
            services.AddSingleton(new DataExplorerSavedQueryChoice { Mode = () => mode, DataDirectory = _dir });
            services.AddSingleton<IDataExplorerRegistry>(new DataExplorerRegistry());
            if (registered != null) services.AddSingleton(registered);
            var sp = services.BuildServiceProvider();
            _disposables.Add(sp);
            return new DataExplorerSavedQueryHost(sp);
        }
        Assert.Equal("json", Host("auto").Store!.Kind);
        Assert.Equal("memory", Host("memory").Store!.Kind);
        Assert.Null(Host("off").Store);
        Assert.Equal("database", Host("auto", NewStore("efcore")).Store!.Kind);
        Assert.Null(Host("off").Service);
        await Task.CompletedTask;
    }
}
