using System.Data.Common;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Plugin.Flows.EfCore;

namespace Qodalis.Cli.Tests;

/// <summary>The contract on the in-memory store.</summary>
public sealed class InMemoryFlowsStoreTests : FlowsStoreContract
{
    protected override Task<IFlowsStore> MakeAsync() => Task.FromResult<IFlowsStore>(new InMemoryFlowsStore());

    [Fact]
    public async Task KeepsTheNewest1000FinishedRuns_AndTheirSteps()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var runs = Enumerable.Range(0, 1010).Select(i => Run(f.Id, r => r with { CreatedAt = At(i), Status = "completed", CompletedAt = At(i + 1) })).ToList();
        for (var i = 0; i < runs.Count; i += 100) await Store.InsertRunsAsync(runs.Skip(i).Take(100).ToList());
        Assert.Equal(1000, (await Store.ListRunsAsync(new FlowRunQuery { Paging = Paging(1, 1) })).Total);
        Assert.Null(await Store.GetRunAsync(runs[0].Id));
        Assert.Null(await Store.GetRunAsync(runs[9].Id));
        Assert.NotNull(await Store.GetRunAsync(runs[10].Id));
        // Unfinished runs are never trimmed
        var queued = Run(f.Id, r => r with { CreatedAt = At(0) });
        await Store.InsertRunAsync(queued);
        Assert.NotNull(await Store.GetRunAsync(queued.Id));
    }

    [Fact]
    public async Task DoesNotShareObjectsWithItsCallers()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        f.Draft["nodes"]!.AsArray().Clear();
        var read = (await Store.GetFlowAsync(f.Id))!;
        Assert.Single(read.Draft["nodes"]!.AsArray());
        read.Draft["nodes"]!.AsArray().Clear();
        Assert.Single((await Store.GetFlowAsync(f.Id))!.Draft["nodes"]!.AsArray());
    }
}

/// <summary>Records the statements and transactions of a context (what the counted tests of contract section 9a read).</summary>
public sealed class SqlRecorder : DbCommandInterceptor, IDbTransactionInterceptor
{
    private readonly List<string> _statements = [];

    /// <summary>A read this answers true for gets no rows (a check that missed a concurrent insert).</summary>
    public Func<string, bool>? Blind { get; set; }

    /// <summary>Runs before a statement that is not a read, with its text (lets a test make another store act at that moment).</summary>
    public Func<string, Task>? BeforeWrite { get; set; }

    public List<string> Statements
    {
        get
        {
            lock (_statements) return [.. _statements];
        }
    }

    public void Reset()
    {
        lock (_statements) _statements.Clear();
    }

    private void Add(string text)
    {
        if (text.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase)) return;
        lock (_statements) _statements.Add(text.Trim());
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Add(command.CommandText);
        if (Blind?.Invoke(command.CommandText) == true) return InterceptionResult<DbDataReader>.SuppressWithResult(new System.Data.DataTable().CreateDataReader());
        // EF reads back an INSERT's generated values through a reader: a write is any statement that is not a SELECT
        if (BeforeWrite != null && !command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) await BeforeWrite(command.CommandText);
        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Add(command.CommandText);
        if (BeforeWrite != null) await BeforeWrite(command.CommandText);
        return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Add(command.CommandText);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
    {
        Add("BEGIN");
        return new(result);
    }

    public ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        Add("COMMIT");
        return new(result);
    }

    public ValueTask TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Add("ROLLBACK");
        return ValueTask.CompletedTask;
    }
}

/// <summary>The EF Core store on SQLite (a file): the contract, the tables of the spec, the statements the store sends, and two contexts on one file.</summary>
public sealed class EfCoreFlowsStoreTests : FlowsStoreContract
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qcli-flows-ef-{Guid.NewGuid():N}.db");
    private readonly List<ServiceProvider> _providers = [];
    private readonly SqlRecorder _recorder = new();

    private string ConnectionString => $"Data Source={_file}";

    private IFlowsStore Open(SqlRecorder? recorder = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddCli(cli => cli.AddFlowsEfCore(o => o.UseSqlite(ConnectionString).AddInterceptors(recorder ?? _recorder)));
        var sp = services.BuildServiceProvider();
        _providers.Add(sp);
        return sp.GetRequiredService<IFlowsStore>();
    }

    protected override Task<IFlowsStore> MakeAsync() => Task.FromResult(Open());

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

    [Fact]
    public void TheStoreIsTheSqlKind() => Assert.Equal("sql", Store.Kind);

    [Fact]
    public void TheTablesAreTheOnesOfTheSpec_WithTheirColumnsAndIndexes()
    {
        Assert.Equal(["QcliFlowRunSteps", "QcliFlowRuns", "QcliFlowVersions", "QcliFlows"], Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name"));
        Assert.Equal(
            ["Id", "Name", "Title", "Description", "Enabled", "DraftJson", "DraftRevision", "PublishedVersion", "DraftChanged", "TriggerType", "TriggerEvent", "TriggerCron", "TriggerTimeZone", "TriggerFilter",
             "MaxConcurrentRuns", "Overlap", "MaxQueued", "Origin", "OriginSource", "OriginDetail", "ContentHash", "Missing", "EnabledBySource", "LastRunId", "LastRunStatus", "LastRunAt", "CreatedAt", "CreatedBy", "UpdatedAt", "UpdatedBy"],
            Query("SELECT name FROM pragma_table_info('QcliFlows') ORDER BY cid"));
        Assert.Equal(["FlowId", "Version", "DefinitionJson", "Note", "PublishedAt", "PublishedBy"], Query("SELECT name FROM pragma_table_info('QcliFlowVersions') ORDER BY cid"));
        Assert.Equal(
            ["Id", "FlowId", "FlowName", "FlowVersion", "Status", "TriggerJson", "InputJson", "StateJson", "OutputJson", "ErrorJson", "DraftDefinitionJson", "CorrelationId", "Hops", "DedupKey", "CancelRequested", "StartedBy",
             "CreatedAt", "StartedAt", "CompletedAt", "WakeAt", "ClaimToken", "LeaseUntil"],
            Query("SELECT name FROM pragma_table_info('QcliFlowRuns') ORDER BY cid"));
        Assert.Equal(["RunId", "Seq", "NodeId", "Type", "Status", "Visit", "Attempt", "Port", "InputJson", "OutputJson", "ErrorJson", "StartedAt", "CompletedAt"], Query("SELECT name FROM pragma_table_info('QcliFlowRunSteps') ORDER BY cid"));
        Assert.Equal(["IX_QcliFlows_Name"], Query("SELECT name FROM pragma_index_list('QcliFlows') WHERE origin = 'c'"));
        Assert.Equal(["IX_QcliFlowRuns_CompletedAt", "IX_QcliFlowRuns_CreatedAt", "IX_QcliFlowRuns_DedupKey", "IX_QcliFlowRuns_FlowId_CreatedAt", "IX_QcliFlowRuns_Status_WakeAt"],
            Query("SELECT name FROM pragma_index_list('QcliFlowRuns') WHERE origin = 'c' ORDER BY name"));
        Assert.Equal(1, Query("SELECT \"unique\" FROM pragma_index_list('QcliFlowRuns') WHERE name = 'IX_QcliFlowRuns_DedupKey'").Count);
    }

    [Fact]
    public async Task Dates_AreIsoTextAndDocumentsAreJsonText()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        Assert.Equal([At(0)], Query($"SELECT CreatedAt FROM QcliFlows WHERE Id = '{f.Id}'"));
        Assert.Equal(["text"], Query($"SELECT typeof(DraftJson) FROM QcliFlows WHERE Id = '{f.Id}'"));
        Assert.Equal(["text"], Query($"SELECT typeof(UpdatedAt) FROM QcliFlows WHERE Id = '{f.Id}'"));
    }

    // ------------------------------------------------------------------ section 9a: counted statements

    private static bool IsRead(string sql) => sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task ListingFlowsAndRuns_ReadsNoDocumentColumn()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        await Store.InsertRunAsync(Run(f.Id));
        _recorder.Reset();
        await Store.ListFlowsAsync(new FlowListQuery { Paging = Paging() });
        await Store.ListFlowsAsync(new FlowListQuery { Q = "x", Enabled = true, Origin = "files", Paging = Paging() });
        await Store.ListRunsAsync(new FlowRunQuery { Paging = Paging() });
        await Store.ListRunsAsync(new FlowRunQuery { FlowId = f.Id, Status = ["queued"], Paging = Paging() });
        await Store.ListVersionsAsync(f.Id, Paging());
        await Store.ListTriggerFlowsAsync();
        await Store.ChangeStampAsync();
        var reads = _recorder.Statements.Where(IsRead).ToList();
        Assert.True(reads.Count >= 10, string.Join("\n", reads));
        foreach (var sql in reads)
        {
            Assert.DoesNotMatch(@"SELECT\s+\*", sql);
            foreach (var document in new[] { "DraftJson", "DefinitionJson", "TriggerJson", "InputJson", "StateJson", "OutputJson", "DraftDefinitionJson" }) Assert.DoesNotContain(document, sql);
        }
    }

    [Fact]
    public async Task AClaimTickWithNothingDue_MakesOneQuery()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        await Store.InsertRunAsync(Run(f.Id, r => r with { Status = "waiting", WakeAt = At(999) }));
        await Store.InsertRunAsync(Run(f.Id, r => r with { Status = "running", ClaimToken = "x", LeaseUntil = At(999) }));
        _recorder.Reset();
        Assert.Empty(await Store.ClaimRunsAsync(At(10), 10, Claim(), Unlimited));
        Assert.Single(_recorder.Statements);
    }

    [Fact]
    public async Task AClaimTickWithWork_IsOneCandidateQuery_OneGroupedCount_OneConditionalUpdate_AndTheRead()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        await Store.InsertRunsAsync(new[] { 1, 2, 3 }.Select(s => Run(f.Id, r => r with { CreatedAt = At(s) })).ToList());
        _recorder.Reset();
        var claimed = await Store.ClaimRunsAsync(At(10), 10, Claim(), Unlimited);
        Assert.Equal(3, claimed.Count);
        var statements = _recorder.Statements;
        Assert.Equal(["SELECT", "SELECT", "UPDATE", "SELECT"], statements.Select(s => s.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToUpperInvariant()));
        Assert.Matches("GROUP BY", statements[1]);
        // The claim repeats the due condition in the update itself
        Assert.Matches("\"Status\" = 'queued'", statements[2]);
        Assert.Matches("\"LeaseUntil\"", statements[2]);
    }

    [Fact]
    public async Task ACheckpoint_IsOneTransaction()
    {
        var (_, r, mine) = await ClaimedAsync();
        _recorder.Reset();
        Assert.True(await Store.SaveRunAsync(mine with { StartedAt = At(10) }, "mine", new FlowStepWrites([Step(r.Id, 1), Step(r.Id, 2)], [Step(r.Id, 1, s => s with { Status = "completed", CompletedAt = At(11) })])));
        var statements = _recorder.Statements;
        Assert.Single(statements.Where(s => s == "BEGIN"));
        Assert.Single(statements.Where(s => s == "COMMIT"));
        Assert.Equal("BEGIN", statements[0]);
        Assert.Equal("COMMIT", statements[^1]);
        Assert.DoesNotContain("ROLLBACK", statements);
        // A lost claim writes no step and moves no last-run column
        _recorder.Reset();
        Assert.False(await Store.SaveRunAsync(mine with { Status = "completed" }, "lost", new FlowStepWrites([Step(r.Id, 3)])));
        Assert.DoesNotContain(_recorder.Statements, s => s.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) || s.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase));
        Assert.Single(_recorder.Statements.Where(s => s.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)));
    }

    private async Task<(FlowRecord Flow, FlowRunRecord Run, FlowRunRecord Mine)> ClaimedAsync()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var r = Run(f.Id);
        await Store.InsertRunAsync(r);
        return (f, r, (await Store.ClaimRunsAsync(At(10), 5, Claim("mine"), Unlimited)).Single());
    }

    [Fact]
    public async Task TheActiveRunCount_IsOneGroupedQuery()
    {
        var f = Flow();
        var g = Flow(x => x with { Name = "g" });
        await Store.InsertFlowAsync(f);
        await Store.InsertFlowAsync(g);
        await Store.InsertRunsAsync([Run(f.Id, r => r with { Status = "running", ClaimToken = "x", LeaseUntil = At(900) }), Run(g.Id, r => r with { Status = "waiting", WakeAt = At(900) }), Run(g.Id, r => r with { Status = "waiting", WakeAt = At(900) })]);
        _recorder.Reset();
        var counts = await Store.ActiveRunCountsAsync([f.Id, g.Id]);
        Assert.Single(_recorder.Statements);
        Assert.Matches("GROUP BY", _recorder.Statements[0]);
        Assert.Equal(1, counts[f.Id]);
        Assert.Equal(2, counts[g.Id]);
    }

    [Fact]
    public async Task ABatchOfRuns_IsOneTransaction_AndANewFlowIsASingleStatement()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        _recorder.Reset();
        await Store.InsertRunsAsync(new[] { 1, 2, 3, 4 }.Select(s => Run(f.Id, r => r with { CreatedAt = At(s), DedupKey = $"k{s}" })).ToList());
        Assert.Single(_recorder.Statements.Where(s => s == "BEGIN"));
        _recorder.Reset();
        await Store.InsertFlowAsync(Flow());
        Assert.Single(_recorder.Statements);
    }

    [Fact]
    public void TheNewestFirstListing_UsesTheCreatedAtIndex()
    {
        var plan = Query("EXPLAIN QUERY PLAN SELECT \"Id\" FROM \"QcliFlowRuns\" ORDER BY \"CreatedAt\" DESC, \"Id\" DESC LIMIT 20");
        Assert.Contains(plan.Concat(QueryDetails("EXPLAIN QUERY PLAN SELECT \"Id\" FROM \"QcliFlowRuns\" ORDER BY \"CreatedAt\" DESC, \"Id\" DESC LIMIT 20")), d => d.Contains("IX_QcliFlowRuns_CreatedAt"));
    }

    private List<string> QueryDetails(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var details = new List<string>();
        while (reader.Read()) details.Add(reader.GetString(3));
        return details;
    }

    // ------------------------------------------------------------------ two contexts on one file

    [Fact]
    public async Task ARunIsClaimedByExactlyOne_TwoContextsOnOneFile()
    {
        var a = Open();
        var b = Open();
        var f = Flow();
        await a.InsertFlowAsync(f);
        await a.InsertRunsAsync(Enumerable.Range(0, 30).Select(i => Run(f.Id, r => r with { CreatedAt = At(i) })).ToList());
        var fromA = await a.ClaimRunsAsync(At(100), 20, new FlowClaim("A", At(200)), Unlimited);
        var fromB = await b.ClaimRunsAsync(At(100), 20, new FlowClaim("B", At(200)), Unlimited);
        Assert.Equal(20, fromA.Count);
        Assert.Equal(10, fromB.Count);
        Assert.Equal(30, fromA.Concat(fromB).Select(r => r.Id).Distinct().Count());
        // What A holds, B cannot save, and the reverse
        Assert.False(await b.SaveRunAsync(fromA[0] with { Status = "completed" }, "B"));
        Assert.True(await b.SaveRunAsync(fromA[0] with { Status = "completed" }, "A"));
    }

    [Fact]
    public async Task OneRunTwoClaimersAtOnce_ExactlyOneWins()
    {
        var a = Open();
        var b = Open();
        var f = Flow();
        await a.InsertFlowAsync(f);
        for (var round = 0; round < 25; round++)
        {
            var r = Run(f.Id, x => x with { CreatedAt = At(round) });
            await a.InsertRunAsync(r);
            using var gate = new ManualResetEventSlim(false);
            Task<IReadOnlyList<FlowRunRecord>> Go(IFlowsStore s, string token) => Task.Run(() =>
            {
                gate.Wait();
                return s.ClaimRunsAsync(At(1000 + round), 1, new FlowClaim(token, At(5000)), Unlimited);
            });
            var ta = Go(a, $"A{round}");
            var tb = Go(b, $"B{round}");
            gate.Set();
            var results = await Task.WhenAll(ta, tb);
            var winners = results.SelectMany(x => x).Where(x => x.Id == r.Id).ToList();
            Assert.Single(winners);
            var read = (await a.GetRunAsync(r.Id))!;
            Assert.Equal(winners[0].ClaimToken, read.ClaimToken);
            // Finish it so the next round starts from an unclaimed table
            await a.SaveRunAsync(read with { Status = "completed", CompletedAt = At(2000), ClaimToken = null, LeaseUntil = null }, read.ClaimToken!);
        }
    }

    [Fact]
    public async Task ARunAnotherInstanceClaimsBetweenTheCandidateQueryAndTheUpdate_IsNotClaimedTwice()
    {
        var recorder = new SqlRecorder();
        var a = Open(recorder);
        var b = Open();
        var f = Flow();
        await a.InsertFlowAsync(f);
        await a.InsertRunsAsync(Enumerable.Range(0, 5).Select(i => Run(f.Id, r => r with { CreatedAt = At(i) })).ToList());
        var acted = false;
        // After A has read its candidates and before its update runs, B claims them all
        recorder.BeforeWrite = async sql =>
        {
            if (acted || !sql.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) || !sql.Contains("ClaimToken")) return;
            acted = true;
            await b.ClaimRunsAsync(At(100), 50, new FlowClaim("B", At(200)), Unlimited);
        };
        var fromA = await a.ClaimRunsAsync(At(100), 50, new FlowClaim("A", At(200)), Unlimited);
        Assert.True(acted);
        Assert.Empty(fromA);
        var first = (await a.ListRunsAsync(new FlowRunQuery { Paging = Paging() })).Items[0];
        Assert.Equal("B", (await b.GetRunAsync(first.Id))?.ClaimToken);
    }

    [Fact]
    public async Task AScheduleThatFiresOnBothInstances_CreatesOneRun_TheDedupKey()
    {
        var a = Open();
        var b = Open();
        var f = Flow();
        await a.InsertFlowAsync(f);
        var key = $"schedule:{f.Id}:2026-12-24T10:00";
        Assert.True(await a.InsertRunAsync(Run(f.Id, r => r with { DedupKey = key })));
        Assert.False(await b.InsertRunAsync(Run(f.Id, r => r with { DedupKey = key })));
        Assert.Equal(0, await b.InsertRunsAsync([Run(f.Id, r => r with { DedupKey = key })]));
        Assert.Equal(1, (await a.ListRunsAsync(new FlowRunQuery { Paging = Paging() })).Total);
        // Both at once
        var key2 = "event:f:2";
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(() => (i % 2 == 0 ? a : b).InsertRunAsync(Run(f.Id, r => r with { DedupKey = key2 })))));
        Assert.Single(results.Where(x => x));
    }

    [Fact]
    public async Task AUniqueViolationOnADedupKey_ARaceTheCheckMissed_IsTheSameAsAnExistingKey()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var key = "event:f:1";
        Assert.True(await Store.InsertRunAsync(Run(f.Id, r => r with { DedupKey = key })));
        // This store's check is blind: it sees no key, so the insert meets the unique index
        var recorder = new SqlRecorder { Blind = sql => sql.Contains("\"DedupKey\"") && sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) };
        var a = Open(recorder);
        Assert.False(await a.InsertRunAsync(Run(f.Id, r => r with { DedupKey = key })));
        Assert.Equal(2, await a.InsertRunsAsync([Run(f.Id, r => r with { DedupKey = key }), Run(f.Id, r => r with { DedupKey = "event:f:2" }), Run(f.Id)]));
        Assert.Equal(3, (await Store.ListRunsAsync(new FlowRunQuery { Paging = Paging() })).Total);
    }

    // ------------------------------------------------------------------ a host's context

    private sealed class FlowsHostDbContext(DbContextOptions<FlowsHostDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyQcliFlows();
    }

    [Fact]
    public async Task AHostsContext_WithTheEntitiesMappedIn_CreatesTheSameTables()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qcli-flows-host-{Guid.NewGuid():N}.db");
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContextFactory<FlowsHostDbContext>(o => o.UseSqlite($"Data Source={file}"));
            services.AddControllers().AddCli(cli => cli.AddFlowsEfCore<FlowsHostDbContext>(o => o.EnsureCreated = true));
            await using var sp = services.BuildServiceProvider();
            var store = sp.GetRequiredService<IFlowsStore>();
            var f = Flow();
            await store.InsertFlowAsync(f);
            Assert.Equal(f.Name, (await store.GetFlowAsync(f.Id))?.Name);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }
}
