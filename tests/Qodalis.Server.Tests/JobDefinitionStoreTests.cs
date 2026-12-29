using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Expressions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Jobs.Definitions;
using Qodalis.Server.Plugin.Jobs.EfCore;

namespace Qodalis.Server.Tests;

/// <summary>The job definition store contract: one suite, run against the memory store, the JSON file and EF Core on SQLite (a subclass supplies the store). A fresh store per test.</summary>
public abstract class JobDefinitionStoreContract : IAsyncLifetime
{
    protected IQdJobDefinitionStore Store = null!;

    protected abstract Task<IQdJobDefinitionStore> MakeAsync();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    public async Task InitializeAsync()
    {
        Store = await MakeAsync();
        await Store.ReadyAsync();
    }

    public Task DisposeAsync() => CleanupAsync();

    internal static JsonObject DefinitionOf(string name, string? extra = null)
    {
        var d = new JsonObject { ["name"] = name, ["run"] = new JsonObject { ["type"] = "command", ["commands"] = new JsonArray("echo hi") } };
        if (extra != null) foreach (var (k, v) in (JsonObject)JsonNode.Parse(extra)!) d[k] = v?.DeepClone();
        return d;
    }

    internal static (JobDefinitionRecord Record, JobDefinitionVersionRecord Version) Rec(string name, int revision = 1, int version = 1, string? extra = null)
    {
        var def = DefinitionOf(name, extra);
        var now = $"2026-12-24T10:00:0{version}.000Z";
        return (new JobDefinitionRecord(name, def, revision, version, "2026-12-24T10:00:00.000Z", "ann", now, "ann"),
            new JobDefinitionVersionRecord(name, version, (JsonObject)def.DeepClone(), now, "ann", version == 1 ? null : $"v{version}"));
    }

    private static void SameJson(JsonNode? expected, JsonNode? actual) =>
        Assert.True(FlowExpression.DeepEqual(expected, actual), $"expected {FlowExpression.CompactJson(expected)} but got {FlowExpression.CompactJson(actual)}");

    [Fact]
    public async Task Insert_Get_ListByName_ADuplicateNameIsRefused()
    {
        var a = Rec("b-job");
        var b = Rec("a-job");
        Assert.True(await Store.InsertAsync(a.Record, a.Version));
        Assert.True(await Store.InsertAsync(b.Record, b.Version));
        Assert.False(await Store.InsertAsync(a.Record, a.Version));
        SameJson(DefinitionOf("a-job"), (await Store.GetAsync("a-job"))?.Definition);
        Assert.Null(await Store.GetAsync("nope"));
        Assert.Equal(["a-job", "b-job"], (await Store.ListAsync()).Select(r => r.Name));
    }

    [Fact]
    public async Task List_IsInUtf16CodeUnitOrder_ADashBeforeADigitBeforeALetter()
    {
        foreach (var name in new[] { "ab", "a-b", "a1", "b", "a" })
        {
            var r = Rec(name);
            await Store.InsertAsync(r.Record, r.Version);
        }
        Assert.Equal(["a", "a-b", "a1", "ab", "b"], (await Store.ListAsync()).Select(r => r.Name));
    }

    [Fact]
    public async Task Update_ChecksTheRevision_KeepsCreatedAt_AddsAVersion_AStaleRevisionChangesNothing()
    {
        var first = Rec("j");
        await Store.InsertAsync(first.Record, first.Version);
        var second = Rec("j", 2, 2, """{"title":"Two"}""");
        Assert.True(await Store.UpdateAsync(second.Record with { CreatedAt = "ignored", CreatedBy = "ignored" }, 1, second.Version));
        var stale = Rec("j", 3, 3, """{"title":"Three"}""");
        Assert.False(await Store.UpdateAsync(stale.Record, 1, stale.Version));
        var ghost = Rec("ghost", 2, 2);
        Assert.False(await Store.UpdateAsync(ghost.Record, 1, ghost.Version));
        var now = (await Store.GetAsync("j"))!;
        Assert.Equal((2, 2, "2026-12-24T10:00:00.000Z", "ann"), (now.Revision, now.Version, now.CreatedAt, now.CreatedBy));
        Assert.Equal("Two", (string)now.Definition["title"]!);
        Assert.Equal(2, (await Store.ListVersionsAsync("j", 0, 10)).Total);
        Assert.Null(await Store.GetAsync("ghost"));
    }

    [Fact]
    public async Task Versions_NewestFirst_Paged_WithTheDefinitionOnOne()
    {
        var v1 = Rec("j");
        await Store.InsertAsync(v1.Record, v1.Version);
        for (var n = 2; n <= 5; n++)
        {
            var next = Rec("j", n, n, $$"""{"title":"T{{n}}"}""");
            await Store.UpdateAsync(next.Record, n - 1, next.Version);
        }
        var page = await Store.ListVersionsAsync("j", 0, 2);
        Assert.Equal(5, page.Total);
        Assert.Equal([5, 4], page.Items.Select(v => v.Version));
        Assert.Equal(("ann", "v5"), (page.Items[0].SavedBy, page.Items[0].Note));
        Assert.Equal([1], (await Store.ListVersionsAsync("j", 4, 2)).Items.Select(v => v.Version));
        Assert.Equal("T3", (string)(await Store.GetVersionAsync("j", 3))!.Definition["title"]!);
        Assert.Null(await Store.GetVersionAsync("j", 9));
    }

    [Fact]
    public async Task Remove_DeletesTheDefinitionAndItsVersions()
    {
        var a = Rec("j");
        await Store.InsertAsync(a.Record, a.Version);
        await Store.RemoveAsync("j");
        Assert.Null(await Store.GetAsync("j"));
        Assert.Equal(0, (await Store.ListVersionsAsync("j", 0, 10)).Total);
        await Store.RemoveAsync("j");
        Assert.True(await Store.InsertAsync(a.Record, a.Version));
    }

    [Fact]
    public async Task Documents_Survive_NestedValues_Unicode_LongText()
    {
        var extra = new JsonObject
        {
            ["description"] = string.Concat(Enumerable.Repeat("Ünïcode ✓ ", 500)),
            ["tags"] = new JsonArray("a", "b"),
            ["retry"] = new JsonObject { ["times"] = 2, ["delay"] = "1m", ["strategy"] = "exponential" },
        };
        var a = Rec("j", 1, 1, extra.ToJsonString());
        await Store.InsertAsync(a.Record, a.Version);
        SameJson(DefinitionOf("j", extra.ToJsonString()), (await Store.GetAsync("j"))?.Definition);
    }

    [Fact]
    public async Task ConcurrentUpdatesOfOneRevision_OneWins()
    {
        var a = Rec("j");
        await Store.InsertAsync(a.Record, a.Version);
        var x = Rec("j", 2, 2, """{"title":"X"}""");
        var y = Rec("j", 2, 2, """{"title":"Y"}""");
        var results = await Task.WhenAll(Store.UpdateAsync(x.Record, 1, x.Version), Store.UpdateAsync(y.Record, 1, y.Version));
        Assert.Single(results, r => r);
        Assert.Equal(2, (await Store.ListVersionsAsync("j", 0, 10)).Total);
    }

    [Fact]
    public async Task ConcurrentInsertsOfOneName_OneWins()
    {
        var a = Rec("j");
        var b = Rec("j", 1, 1, """{"title":"Other"}""");
        var results = await Task.WhenAll(Store.InsertAsync(a.Record, a.Version), Store.InsertAsync(b.Record, b.Version));
        Assert.Single(results, r => r);
        Assert.Single(await Store.ListAsync());
        Assert.Equal(1, (await Store.ListVersionsAsync("j", 0, 10)).Total);
    }

    [Fact]
    public async Task TheStoreSharesNoJsonWithItsCallers()
    {
        var a = Rec("j");
        await Store.InsertAsync(a.Record, a.Version);
        a.Record.Definition["run"]!["type"] = "http";
        var read = (await Store.GetAsync("j"))!;
        Assert.Equal("command", (string)read.Definition["run"]!["type"]!);
        read.Definition["run"]!["type"] = "flow";
        Assert.Equal("command", (string)(await Store.GetAsync("j"))!.Definition["run"]!["type"]!);
    }
}

/// <summary>The contract on the in-memory store.</summary>
public sealed class InMemoryJobDefinitionStoreTests : JobDefinitionStoreContract
{
    protected override Task<IQdJobDefinitionStore> MakeAsync() => Task.FromResult<IQdJobDefinitionStore>(new InMemoryJobDefinitionStore());

    [Fact]
    public void TheStoreIsTheMemoryKind() => Assert.Equal("memory", Store.Kind);
}

/// <summary>The contract on the JSON file store, and the file itself.</summary>
public sealed class JsonJobDefinitionStoreTests : JobDefinitionStoreContract
{
    private readonly List<string> _dirs = [];

    private string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-jobdefs-{Guid.NewGuid():N}");
        _dirs.Add(dir);
        return dir;
    }

    protected override Task<IQdJobDefinitionStore> MakeAsync() => Task.FromResult<IQdJobDefinitionStore>(new JsonJobDefinitionStore(TempDir()));

    protected override Task CleanupAsync()
    {
        foreach (var dir in _dirs.Where(Directory.Exists)) Directory.Delete(dir, true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task TheStoreFile_IsWrittenAtomically_SurvivesARestart_AMissingFileIsAnEmptyStore()
    {
        var dir = TempDir();
        var first = new JsonJobDefinitionStore(dir);
        await first.ReadyAsync();
        Assert.Empty(await first.ListAsync());
        var a = Rec("j");
        await first.InsertAsync(a.Record, a.Version);
        var b = Rec("j", 2, 2, """{"title":"Two"}""");
        await first.UpdateAsync(b.Record, 1, b.Version);
        Assert.Equal(["definitions.json"], Directory.GetFiles(Path.Combine(dir, "jobs")).Select(Path.GetFileName));
        var file = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "jobs", "definitions.json")))!;
        Assert.Single((JsonArray)file["definitions"]!);
        Assert.Equal(2, ((JsonArray)file["versions"]!).Count);
        var second = new JsonJobDefinitionStore(dir);
        await second.ReadyAsync();
        Assert.Equal("Two", (string)(await second.GetAsync("j"))!.Definition["title"]!);
        Assert.Equal(2, (await second.ListVersionsAsync("j", 0, 10)).Total);
        Assert.Equal(Path.Combine(dir, "jobs", "definitions.json"), second.File);
        Assert.Equal("json", second.Kind);
    }

    [Fact]
    public async Task AFileThatIsNotJson_FailsReadyWithItsPath()
    {
        var dir = TempDir();
        Directory.CreateDirectory(Path.Combine(dir, "jobs"));
        var path = Path.Combine(dir, "jobs", "definitions.json");
        File.WriteAllText(path, "{ nope");
        var store = new JsonJobDefinitionStore(dir);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadyAsync());
        Assert.Contains("definitions.json is not valid JSON", error.Message);
        Assert.True(File.Exists(path));
    }
}

/// <summary>The EF Core store on SQLite (a file): the contract, the tables, a restart, and the order of first use with the job runs store.</summary>
public sealed class EfCoreJobDefinitionStoreTests : JobDefinitionStoreContract
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-jobdefs-ef-{Guid.NewGuid():N}.db");
    private readonly List<ServiceProvider> _providers = [];

    private string ConnectionString => $"Data Source={_file}";

    private IQdJobDefinitionStore Open()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd => qd.AddEfCoreJobStorage(o => o.UseSqlite(ConnectionString)));
        var sp = services.BuildServiceProvider();
        _providers.Add(sp);
        return sp.GetRequiredService<IQdJobDefinitionStore>();
    }

    protected override Task<IQdJobDefinitionStore> MakeAsync() => Task.FromResult(Open());

    protected override async Task CleanupAsync()
    {
        foreach (var sp in _providers) await sp.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private List<string> Query(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    private void Sql(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task APermissionOf30InADefinition_FollowsItsNewName_AtTheFirstStart_AndNothingElseChanges()
    {
        var (record, version) = Rec("old", extra: """{"permissions":["dashboard:install","jobs:run"],"description":"dashboard:install is an author text"}""");
        await Store.InsertAsync(record, version);

        var reopened = Open();
        var read = (await reopened.GetAsync("old"))!;
        Assert.Equal(["console:install", "jobs:run"], read.Definition["permissions"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal("dashboard:install is an author text", read.Definition["description"]!.GetValue<string>());
        var saved = Query("SELECT DefinitionJson FROM QdJobDefinitionVersions").Single();
        Assert.Contains("console:install", saved);
        Assert.DoesNotContain("\"dashboard:install\"", saved.Replace("\"description\":\"dashboard:install is an author text\"", ""));
    }

    [Fact]
    public void TheStoreIsTheSqlKind() => Assert.Equal("sql", Store.Kind);

    [Fact]
    public void TheTablesAreQdJobDefinitionsAndQdJobDefinitionVersions_WithTheirColumns()
    {
        var tables = Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE 'QdJobDefinition%' ORDER BY name");
        Assert.Equal(["QdJobDefinitionVersions", "QdJobDefinitions"], tables.OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal(["Name", "DefinitionJson", "Revision", "Version", "CreatedAt", "CreatedBy", "UpdatedAt", "UpdatedBy"], Query("SELECT name FROM pragma_table_info('QdJobDefinitions') ORDER BY cid"));
        Assert.Equal(["Name", "Version", "DefinitionJson", "SavedAt", "SavedBy", "Note"], Query("SELECT name FROM pragma_table_info('QdJobDefinitionVersions') ORDER BY cid"));
        // Keys: Name, and Name + Version
        Assert.Equal(["Name"], Query("SELECT name FROM pragma_table_info('QdJobDefinitions') WHERE pk > 0"));
        Assert.Equal(["Name", "Version"], Query("SELECT name FROM pragma_table_info('QdJobDefinitionVersions') WHERE pk > 0 ORDER BY pk"));
    }

    [Fact]
    public async Task ASecondStoreOnTheSameFile_SeesTheDataOfTheFirst_ARestart()
    {
        var a = Rec("j");
        await Store.InsertAsync(a.Record, a.Version);
        var second = Open();
        await second.ReadyAsync();
        Assert.Equal("j", (await second.GetAsync("j"))?.Name);
        // Two stores, one database: one revision, one winner
        var x = Rec("j", 2, 2, """{"title":"X"}""");
        var y = Rec("j", 2, 2, """{"title":"Y"}""");
        var results = await Task.WhenAll(Store.UpdateAsync(x.Record, 1, x.Version), second.UpdateAsync(y.Record, 1, y.Version));
        Assert.Single(results, r => r);
    }

    [Fact]
    public async Task TheJobRunsStoreAndTheDefinitionStore_ShareTheContext_TheOldTablesAreRenamedBeforeAnythingIsCreated()
    {
        var other = Path.Combine(Path.GetTempPath(), $"qd-jobdefs-ef-{Guid.NewGuid():N}.db");
        try
        {
            using (var connection = new SqliteConnection($"Data Source={other}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                // The tables of 1.0.0-beta.29: lower case with underscores, one run in them
                command.CommandText = """
                    CREATE TABLE job_executions (Id INTEGER NOT NULL CONSTRAINT PK_job_executions PRIMARY KEY AUTOINCREMENT,
                        ExecutionId TEXT NOT NULL, JobId TEXT NOT NULL, JobName TEXT NOT NULL, Status TEXT NOT NULL, StartedAt TEXT NOT NULL,
                        CompletedAt TEXT NULL, Duration INTEGER NULL, Error TEXT NULL, RetryAttempt INTEGER NOT NULL, Properties TEXT NULL);
                    INSERT INTO job_executions (ExecutionId, JobId, JobName, Status, StartedAt, RetryAttempt) VALUES ('e1', 'j', 'J', 'Completed', '2026-12-24 10:00:00', 0);
                    """;
                command.ExecuteNonQuery();
            }
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllers().AddQd(qd => qd.AddEfCoreJobStorage(o => o.UseSqlite($"Data Source={other}")));
            await using var sp = services.BuildServiceProvider();
            // The definition store runs first: it must adopt the legacy table, not create an empty QdJobExecutions beside it
            await sp.GetRequiredService<IQdJobDefinitionStore>().ReadyAsync();
            using var check = new SqliteConnection($"Data Source={other}");
            check.Open();
            using var count = check.CreateCommand();
            count.CommandText = "SELECT (SELECT COUNT(*) FROM QdJobExecutions) || ',' || (SELECT COUNT(*) FROM sqlite_master WHERE name = 'job_executions')";
            Assert.Equal("1,0", (string)count.ExecuteScalar()!);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(other);
        }
    }
}
