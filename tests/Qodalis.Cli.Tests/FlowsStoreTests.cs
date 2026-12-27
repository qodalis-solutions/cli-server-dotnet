using System.Data.Common;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Plugin.Databases.EfCore;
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
    private readonly List<(string Sql, Dictionary<string, object?> Parameters)> _commands = [];
    private readonly Dictionary<string, long> _verbs = [];
    private long _total;

    /// <summary>False: statements are only counted (<see cref="Total"/>, <see cref="Verbs"/>), not kept: a long measurement would hold every statement's text.</summary>
    public bool Keep { get; set; } = true;

    /// <summary>The number of statements and transactions recorded (also with <see cref="Keep"/> off).</summary>
    public long Total => Interlocked.Read(ref _total);

    /// <summary>The count of each first word (<c>SELECT</c>, <c>INSERT</c>, <c>BEGIN</c>, …).</summary>
    public Dictionary<string, long> Verbs
    {
        get
        {
            lock (_statements) return new Dictionary<string, long>(_verbs);
        }
    }

    /// <summary>A read this answers true for gets no rows (a check that missed a concurrent insert).</summary>
    public Func<string, bool>? Blind { get; set; }

    /// <summary>Runs before a statement that is not a read, with its text (lets a test make another store act at that moment).</summary>
    public Func<string, Task>? BeforeWrite { get; set; }

    /// <summary>Like <see cref="BeforeWrite"/> with the command itself: its connection and transaction let a test change a row inside the same transaction, with no second writer.</summary>
    public Func<DbCommand, Task>? BeforeWriteCommand { get; set; }

    public List<string> Statements
    {
        get
        {
            lock (_statements) return [.. _statements];
        }
    }

    /// <summary>The commands with their parameter values (a statement a test wants to run again, for <c>EXPLAIN QUERY PLAN</c>).</summary>
    public List<(string Sql, Dictionary<string, object?> Parameters)> Commands
    {
        get
        {
            lock (_statements) return [.. _commands];
        }
    }

    public void Reset()
    {
        lock (_statements)
        {
            _statements.Clear();
            _commands.Clear();
            _verbs.Clear();
            Interlocked.Exchange(ref _total, 0);
        }
    }

    private void Add(string text, DbCommand? command = null)
    {
        if (text.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase)) return;
        lock (_statements)
        {
            Interlocked.Increment(ref _total);
            var verb = text.TrimStart().Split(' ', 2)[0].ToUpperInvariant();
            _verbs[verb] = _verbs.GetValueOrDefault(verb) + 1;
            if (!Keep) return;
            _statements.Add(text.Trim());
            if (command != null)
            {
                var values = new Dictionary<string, object?>();
                foreach (DbParameter parameter in command.Parameters) values[parameter.ParameterName] = parameter.Value;
                _commands.Add((text.Trim(), values));
            }
        }
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Add(command.CommandText, command);
        if (Blind?.Invoke(command.CommandText) == true) return InterceptionResult<DbDataReader>.SuppressWithResult(new System.Data.DataTable().CreateDataReader());
        // EF reads back an INSERT's generated values through a reader: a write is any statement that is not a SELECT
        if (BeforeWrite != null && !command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) await BeforeWrite(command.CommandText);
        if (BeforeWriteCommand != null && !command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) await BeforeWriteCommand(command);
        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Add(command.CommandText, command);
        if (BeforeWrite != null) await BeforeWrite(command.CommandText);
        if (BeforeWriteCommand != null) await BeforeWriteCommand(command);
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
public sealed partial class EfCoreFlowsStoreTests : FlowsStoreContract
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

    [Fact]
    public async Task TheLastTriggerError_ClearingFlowsWithoutOneCostsOneRead_RecordingWithinTheMinuteWritesNothing()
    {
        var recorder = new SqlRecorder();
        var store = Open(recorder);
        var f = Flow();
        await store.InsertFlowAsync(f);
        recorder.Reset();
        Assert.Equal(0, await store.ClearTriggerErrorAsync([f.Id]));
        Assert.Single(recorder.Statements);
        Assert.StartsWith("SELECT", recorder.Statements[0], StringComparison.OrdinalIgnoreCase);
        Assert.True(await store.RecordTriggerErrorAsync(f.Id, new FlowTriggerError("one", "2026-12-28T10:00:00.000Z"), TimeSpan.FromMinutes(1)));
        recorder.Reset();
        Assert.False(await store.RecordTriggerErrorAsync(f.Id, new FlowTriggerError("two", "2026-12-28T10:00:20.000Z"), TimeSpan.FromMinutes(1)));
        Assert.DoesNotContain(recorder.Statements, sql => sql.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReadingTasksAtATime_CostsTwoStatementsForTheListAndOneForTheBadge_AndWritesNothing()
    {
        var recorder = new SqlRecorder();
        var store = Open(recorder);
        await store.InsertTaskAsync(new FlowTaskRecord { Id = "t1", RunId = "r1", FlowId = "f", FlowName = "refunds", NodeId = "ask", Visit = 1, Title = "T", Actors = new FlowActors { Users = ["ann"] }, DueAt = At(10), CreatedAt = At(1) });
        var mine = new FlowTaskMine("u-ann", [new FlowActorKey("user", "ann")]);
        recorder.Reset();
        var page = await store.ListTasksAsync(new FlowTaskQuery { Mine = mine, Status = ["open", "expired", "completed"], Now = At(20), Paging = new FlowPageRequest(1, 20) });
        Assert.Equal(["expired"], page.Items.Select(t => t.Status));
        Assert.Equal(2, recorder.Total);
        recorder.Reset();
        Assert.Equal(new FlowTaskCounts(0, 0), await store.CountTasksAsync(mine, At(20)));
        Assert.Equal(1, recorder.Total);
        Assert.All(recorder.Statements, sql => Assert.StartsWith("SELECT", sql, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("open", (await store.GetTaskAsync("t1"))!.Status);
    }

    [Fact]
    public async Task RunStats_GroupsInSql_BucketIsAPrefixOfCreatedAt_OnlyTheSampleReadsRows_AndWritesNothing()
    {
        var recorder = new SqlRecorder();
        var store = Open(recorder);
        var f = Flow();
        await store.InsertFlowAsync(f);
        await store.InsertRunsAsync([Run(f.Id, r => r with { Status = "completed", StartedAt = At(2), CompletedAt = At(3) })]);
        recorder.Reset();
        var query = new FlowStatsQuery("2026-12-01T00:00:00.000Z", "2027-01-01T00:00:00.000Z", 60, 5000);
        Assert.Single((await store.RunStatsAsync(query)).Sample);
        var sql = recorder.Statements;
        Assert.All(sql, s => Assert.StartsWith("SELECT", s, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(6, sql.Count);
        var bucket = Assert.Single(sql, s => s.Contains("substr(", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("GROUP BY", bucket, StringComparison.OrdinalIgnoreCase);
        // the length is a literal (EF inlines a constant), and the SELECT/GROUP BY go over the one alias of an inner query
        Assert.Matches(@"substr\(""\w+""\.""CreatedAt"", 0 \+ 1, 16\)", bucket);
        Assert.Equal(3, sql.Count(s => s.Contains("GROUP BY", StringComparison.OrdinalIgnoreCase)));
        Assert.Single(sql, s => s.Contains("ORDER BY", StringComparison.OrdinalIgnoreCase) && s.Contains("LIMIT", StringComparison.OrdinalIgnoreCase));
        recorder.Reset();
        await store.RunStatsAsync(query with { BucketSeconds = 3600 });
        Assert.Contains(recorder.Statements, s => s.Contains(", 0 + 1, 13)", StringComparison.OrdinalIgnoreCase));
    }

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
        Assert.Equal(["QcliFlowActions", "QcliFlowEventWaits", "QcliFlowHooks", "QcliFlowRunSteps", "QcliFlowRuns", "QcliFlowTaskActors", "QcliFlowTasks", "QcliFlowVersions", "QcliFlows"], Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name"));
        Assert.Equal(
            ["Id", "Name", "Title", "Description", "Enabled", "DraftJson", "DraftRevision", "PublishedVersion", "DraftChanged", "TriggerType", "TriggerEvent", "TriggerCron", "TriggerTimeZone", "TriggerFilter",
             "MaxConcurrentRuns", "Overlap", "MaxQueued", "RunnersJson", "Origin", "OriginSource", "OriginDetail", "ContentHash", "Missing", "EnabledBySource", "LastTriggerErrorJson", "LastRunId", "LastRunStatus", "LastRunAt", "CreatedAt", "CreatedBy", "UpdatedAt", "UpdatedBy"],
            Query("SELECT name FROM pragma_table_info('QcliFlows') ORDER BY cid"));
        Assert.Equal(["FlowId", "Version", "DefinitionJson", "Note", "PublishedAt", "PublishedBy"], Query("SELECT name FROM pragma_table_info('QcliFlowVersions') ORDER BY cid"));
        Assert.Equal(
            ["Id", "FlowId", "FlowName", "FlowVersion", "Status", "TriggerJson", "InputJson", "StateJson", "OutputJson", "ErrorJson", "DraftDefinitionJson", "CorrelationId", "Hops", "DedupKey", "CancelRequested", "PendingJson", "StartedBy",
             "CreatedAt", "StartedAt", "CompletedAt", "WakeAt", "ClaimToken", "LeaseUntil", "Debug", "WaitKind", "WaitNodeId", "WaitSince", "WaitRef", "WaitDetail", "WaitDataJson"],
            Query("SELECT name FROM pragma_table_info('QcliFlowRuns') ORDER BY cid"));
        Assert.Equal(["RunId", "Seq", "NodeId", "Type", "Status", "Visit", "Attempt", "Port", "InputJson", "OutputJson", "ErrorJson", "StartedAt", "CompletedAt", "TraceJson"], Query("SELECT name FROM pragma_table_info('QcliFlowRunSteps') ORDER BY cid"));
        Assert.Equal(["Id", "Name", "Title", "GroupName", "DefinitionJson", "Revision", "CreatedAt", "CreatedBy", "UpdatedAt", "UpdatedBy"], Query("SELECT name FROM pragma_table_info('QcliFlowActions') ORDER BY cid"));
        Assert.Equal(["IX_QcliFlowActions_Name"], Query("SELECT name FROM pragma_index_list('QcliFlowActions') WHERE origin = 'c'"));
        Assert.Equal(["IX_QcliFlows_Name"], Query("SELECT name FROM pragma_index_list('QcliFlows') WHERE origin = 'c'"));
        Assert.Equal(["IX_QcliFlowRuns_CompletedAt", "IX_QcliFlowRuns_CreatedAt", "IX_QcliFlowRuns_DedupKey", "IX_QcliFlowRuns_FlowId_CreatedAt", "IX_QcliFlowRuns_Status_CreatedAt", "IX_QcliFlowRuns_Status_FlowId", "IX_QcliFlowRuns_Status_WakeAt"],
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
        // A lost claim writes nothing: no run update, no step, no last-run column (the claim is read first, in the same transaction that keeps the signals)
        _recorder.Reset();
        Assert.False(await Store.SaveRunAsync(mine with { Status = "completed" }, "lost", new FlowStepWrites([Step(r.Id, 3)])));
        Assert.DoesNotContain(_recorder.Statements, s => s.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) || s.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase) || s.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase));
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

    // ------------------------------------------------------------------ binding points from the Node performance check

    /// <summary>Runs <c>EXPLAIN QUERY PLAN</c> on a recorded command with its parameter values.</summary>
    private List<string> Plan(string sql, Dictionary<string, object?> parameters)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var details = new List<string>();
        while (reader.Read()) details.Add(reader.GetString(3));
        return details;
    }

    /// <summary>No line of the plan reads the runs table (under any alias the statement gives it) without an index.</summary>
    private static void AssertNoTableScan(List<string> plan, string sql)
    {
        var aliases = System.Text.RegularExpressions.Regex.Matches(sql, "\"QcliFlowRuns\"( AS \"(\\w+)\")?").Select(m => m.Groups[2].Success ? m.Groups[2].Value : "QcliFlowRuns").Distinct().ToList();
        foreach (var d in plan)
            Assert.False(d.StartsWith("SCAN ", StringComparison.Ordinal) && !d.Contains("USING") && aliases.Any(a => System.Text.RegularExpressions.Regex.IsMatch(d, $@"^SCAN {a}\b")), $"{d} in {string.Join(" | ", plan)}");
    }

    [Fact]
    public async Task TheClaimCandidates_AreOneStatementOfThreeIndexedBranches_EachCutAtTheCap_NoneLookingAtCancelRequested()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        await Store.InsertRunsAsync(Enumerable.Range(0, 5).Select(i => Run(f.Id, r => r with { CreatedAt = At(i) })).ToList());
        _recorder.Reset();
        Assert.Equal(5, (await Store.ClaimRunsAsync(At(100), 10, Claim(), Unlimited)).Count);
        var (sql, parameters) = _recorder.Commands.First(c => c.Sql.Contains("UNION ALL"));
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(sql, "UNION ALL").Count);
        // One branch per kind of due run, each with its own LIMIT (the cap, 100 here), and the cut of the union
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(sql, "LIMIT 100").Count);
        Assert.Matches("\"Status\" = 'queued'", sql);
        Assert.Matches("\"Status\" = 'waiting'", sql);
        Assert.Matches("\"Status\" = 'running'", sql);
        Assert.DoesNotMatch("WHERE[^()]*\"CancelRequested\"|\"CancelRequested\" =|OR \"[a-z]\"\\.\"CancelRequested\"", sql);
        Assert.Equal(1, _recorder.Statements.Count(s => s.Contains("UNION ALL")));
        // Every branch searches the runs table through an index; none scans it
        var plan = Plan(sql, parameters);
        AssertNoTableScan(plan, sql);
        Assert.True(plan.Count(d => d.Contains("USING") && d.Contains("INDEX")) >= 3, string.Join("\n", plan));
    }

    [Fact]
    public async Task ThePerFlowActiveCountOfAClaim_IsGroupedByFlowOverTheStatusIndexAlone_NotFilteredByAListOfFlows()
    {
        var f = Flow();
        var g = Flow();
        await Store.InsertFlowAsync(f);
        await Store.InsertFlowAsync(g);
        await Store.InsertRunsAsync([Run(f.Id, r => r with { Status = "running", ClaimToken = "x", LeaseUntil = At(900) }), Run(f.Id), Run(g.Id)]);
        _recorder.Reset();
        Assert.Single(await Store.ClaimRunsAsync(At(100), 10, Claim(), _ => 1));
        var count = _recorder.Statements.Single(s => s.Contains("GROUP BY"));
        Assert.DoesNotMatch("\"FlowId\" IN|FlowId\" = ", count);
        Assert.Matches("\"Status\" IN", count);
    }

    [Fact]
    public async Task StepRows_AreWrittenInMultiRowInsertsOfAtMost10OnSqlite()
    {
        var (_, r, mine) = await ClaimedAsync();
        _recorder.Reset();
        Assert.True(await Store.SaveRunAsync(mine, "mine", new FlowStepWrites(Enumerable.Range(1, 50).Select(i => Step(r.Id, i)).ToList())));
        Assert.Equal(5, _recorder.Statements.Count(s => s.StartsWith("INSERT INTO \"QcliFlowRunSteps\"", StringComparison.Ordinal)));
        _recorder.Reset();
        Assert.True(await Store.SaveRunAsync(mine, "mine", new FlowStepWrites(Enumerable.Range(1, 250).Select(i => Step(r.Id, i, s => s with { Status = "completed", Output = new JsonObject { ["n"] = i } })).ToList())));
        var inserts = _recorder.Statements.Where(s => s.StartsWith("INSERT INTO \"QcliFlowRunSteps\"", StringComparison.Ordinal)).ToList();
        Assert.Equal(25, inserts.Count);
        Assert.Equal(Enumerable.Repeat(10, 25), inserts.Select(s => System.Text.RegularExpressions.Regex.Matches(s, @"\), \(").Count + 1));
        Assert.Equal(250, (await Store.ListStepsAsync(r.Id, Paging(1, 1000))).Total);
        var rows = (await Store.ListStepsAsync(r.Id, Paging(1, 1000))).Items;
        Assert.Equal("completed", rows[249].Status);
        Assert.Equal(250, (int?)rows[249].Output?["n"]);
        Assert.Equal(1, (int?)rows[0].Input?["seq"]);
    }

    [Theory]
    [InlineData("Npgsql.EntityFrameworkCore.PostgreSQL", 100, 50)]
    [InlineData("Microsoft.EntityFrameworkCore.SqlServer", 100, 50)]
    [InlineData("Pomelo.EntityFrameworkCore.MySql", 100, 50)]
    [InlineData("Microsoft.EntityFrameworkCore.Sqlite", 10, 50)]
    [InlineData(null, 100, 50)]
    public void InsertBatchSizes_DependOnTheProvider_TheContractsSizesForRemoteDatabases(string? provider, int steps, int runs)
    {
        Assert.Equal(steps, EfCoreFlowsStore<FlowsDbContext>.StepChunkFor(provider));
        Assert.Equal(runs, EfCoreFlowsStore<FlowsDbContext>.RunChunkFor(provider));
        // Parameters per statement stay under SQL Server's 2,100
        Assert.True(EfCoreFlowsStore<FlowsDbContext>.StepChunkFor(provider) * 13 < 2100);
        Assert.True(EfCoreFlowsStore<FlowsDbContext>.RunChunkFor(provider) * 22 < 2100);
    }

    [Fact]
    public async Task ManyWritersAtOnceOnTheSqliteFile_AllSucceed_QueuedInProcessNotLeftToTheBusyHandler()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => Task.Run(() => Store.InsertRunAsync(Run(f.Id, r => r with { Id = $"w{i:D3}", CreatedAt = At(i), DedupKey = $"w{i}" })))));
        Assert.All(results, Assert.True);
        Assert.Equal(60, (await Store.ListRunsAsync(new FlowRunQuery { Paging = Paging(1, 1) })).Total);
        var claimed = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => Store.ClaimRunsAsync(At(1000), 10, new FlowClaim($"t{i}", At(2000)), _ => 100))));
        Assert.Equal(60, claimed.Sum(c => c.Count));
    }

    [Fact]
    public async Task ABatchOfTriggerStarts_IsMultiRowInsertsOf50_AndOneLastRunUpdatePerFlow()
    {
        var f = Flow();
        var g = Flow();
        await Store.InsertFlowAsync(f);
        await Store.InsertFlowAsync(g);
        var runs = Enumerable.Range(0, 120).Select(i => Run(i % 2 == 0 ? f.Id : g.Id, r => r with { CreatedAt = At(i), DedupKey = $"k{i}" })).ToList();
        _recorder.Reset();
        Assert.Equal(120, await Store.InsertRunsAsync(runs));
        var statements = _recorder.Statements;
        var inserts = statements.Where(s => s.StartsWith("INSERT INTO \"QcliFlowRuns\"", StringComparison.Ordinal)).ToList();
        Assert.Equal([50, 50, 20], inserts.Select(s => System.Text.RegularExpressions.Regex.Matches(s, @"\), \(").Count + 1));
        Assert.Equal(2, statements.Count(s => s.StartsWith("UPDATE \"QcliFlows\"", StringComparison.Ordinal)));
        Assert.Single(statements.Where(s => s == "BEGIN"));
        Assert.Single(statements.Where(s => s.StartsWith("SELECT", StringComparison.Ordinal)));
        Assert.Equal(120, (await Store.ListRunsAsync(new FlowRunQuery { Paging = Paging(1, 1) })).Total);
        // The stored rows are whole: a run read back has its documents and dedup key
        var read = (await Store.GetRunAsync(runs[7].Id))!;
        Assert.Equal("k7", read.DedupKey);
        Assert.Equal(1, (int?)read.Input?["a"]);
        Assert.Equal(runs[7].FlowId, read.FlowId);
    }

    [Fact]
    public async Task ARunsListFilteredByStatuses_IsAUnionOfOneIndexedQueryPerStatus_NoScanOfTheRunsTable_SameAnswersAsTheMemoryStore()
    {
        var f = Flow();
        var g = Flow();
        await Store.InsertFlowAsync(f);
        await Store.InsertFlowAsync(g);
        string[] statuses = ["queued", "completed", "failed", "cancelled"];
        var memory = new InMemoryFlowsStore();
        await memory.InsertFlowAsync(f);
        await memory.InsertFlowAsync(g);
        var runs = Enumerable.Range(0, 120).Select(i => Run(i % 2 == 1 ? f.Id : g.Id, r => r with { Id = $"r{i:D3}", Status = statuses[i % 4], CreatedAt = At(i) })).ToList();
        await Store.InsertRunsAsync(runs);
        await memory.InsertRunsAsync(runs);
        _recorder.Reset();
        foreach (var query in new[]
        {
            new FlowRunQuery { Status = ["queued", "failed"], Paging = Paging(1, 10) },
            new FlowRunQuery { Status = ["completed", "failed", "cancelled"], Paging = Paging(3, 7) },
            new FlowRunQuery { Status = ["queued", "failed"], FlowId = f.Id, Paging = Paging(1, 50) },
            new FlowRunQuery { Status = ["queued", "cancelled"], From = At(20), To = At(100), Paging = Paging(2, 5) },
        })
        {
            var a = await Store.ListRunsAsync(query);
            var b = await memory.ListRunsAsync(query);
            Assert.Equal(b.Total, a.Total);
            Assert.Equal(b.Items.Select(r => r.Id), a.Items.Select(r => r.Id));
        }
        var unions = _recorder.Commands.Where(c => c.Sql.Contains("UNION ALL")).ToList();
        Assert.True(unions.Count >= 4);
        foreach (var (sql, parameters) in unions)
        {
            // One branch per status, each cut by its own LIMIT, and no run document column
            Assert.True(System.Text.RegularExpressions.Regex.Matches(sql, "UNION ALL").Count >= 1);
            var plan = Plan(sql, parameters);
            AssertNoTableScan(plan, sql);
            var searches = plan.Count(d => System.Text.RegularExpressions.Regex.IsMatch(d, @"^SEARCH \w+( AS \w+)? USING (COVERING )?INDEX"));
            Assert.True(searches >= System.Text.RegularExpressions.Regex.Matches(sql, "UNION ALL").Count + 1, string.Join("\n", plan));
        }
    }

    [Fact]
    public async Task TheStatusIndexesAreAddedToATableOfAnEarlierVersion_WhenTheStoreOpens()
    {
        // The tables of the first release did not have (Status, CreatedAt) and (Status, FlowId)
        await Store.InsertFlowAsync(Flow());
        string[] added = ["IX_QcliFlowRuns_Status_CreatedAt", "IX_QcliFlowRuns_Status_FlowId"];
        Assert.Equal(added, Query("SELECT name FROM pragma_index_list('QcliFlowRuns') WHERE name LIKE 'IX_QcliFlowRuns_Status_%' AND name NOT LIKE '%WakeAt' ORDER BY name"));
        using (var connection = new SqliteConnection(ConnectionString))
        {
            connection.Open();
            using var drop = connection.CreateCommand();
            drop.CommandText = "DROP INDEX IX_QcliFlowRuns_Status_CreatedAt; DROP INDEX IX_QcliFlowRuns_Status_FlowId";
            drop.ExecuteNonQuery();
        }
        Assert.Empty(Query("SELECT name FROM pragma_index_list('QcliFlowRuns') WHERE name IN ('IX_QcliFlowRuns_Status_CreatedAt', 'IX_QcliFlowRuns_Status_FlowId')"));
        var restarted = Open();
        await restarted.ReadyAsync();
        Assert.Equal(added, Query("SELECT name FROM pragma_index_list('QcliFlowRuns') WHERE name IN ('IX_QcliFlowRuns_Status_CreatedAt', 'IX_QcliFlowRuns_Status_FlowId') ORDER BY name"));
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


/// <summary>The contract on the EF Core store on PostgreSQL (the claim lock across replicas, the lost-cancel rule, the close-tasks update): runs when <c>QCLI_TEST_POSTGRES</c> is set.</summary>
public sealed class EfCorePostgresFlowsStoreTests : FlowsStoreContract
{
    private readonly List<ServiceProvider> _providers = [];
    private Func<Task>? _drop;
    private string _connectionString = "";

    internal IFlowsStore Open(SqlRecorder? recorder = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddCli(cli => cli.AddFlowsEfCore(o =>
        {
            o.UseNpgsql(_connectionString);
            if (recorder != null) o.AddInterceptors(recorder);
        }));
        var sp = services.BuildServiceProvider();
        _providers.Add(sp);
        return sp.GetRequiredService<IFlowsStore>();
    }

    protected override async Task<IFlowsStore> MakeAsync()
    {
        (_connectionString, _drop) = await PostgresTestSupport.NewDatabaseAsync();
        return Open();
    }

    [SkippableFact]
    public async Task AnExistingDatabase_GainsTheLastTriggerErrorColumn_AndKeepsItsRows()
    {
        var store = Open();
        var f = Flow();
        await store.InsertFlowAsync(f);
        await using (var connection = new Npgsql.NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            await using var drop = new Npgsql.NpgsqlCommand("ALTER TABLE \"QcliFlows\" DROP COLUMN \"LastTriggerErrorJson\"", connection);
            await drop.ExecuteNonQueryAsync();
        }
        await using (var db = new FlowsDbContext(new DbContextOptionsBuilder<FlowsDbContext>().UseNpgsql(_connectionString).Options))
            Assert.Equal(["LastTriggerErrorJson"], await QcliEfStoreSchema.EnsureColumnsAsync(db, "QcliFlows", ["LastTriggerErrorJson"]));
        var again = Open();
        Assert.Equal(f.Id, (await again.GetFlowAsync(f.Name))!.Id);
        Assert.True(await again.RecordTriggerErrorAsync(f.Id, new FlowTriggerError("later", "2026-12-28T10:00:00.000Z", "forbidden"), TimeSpan.FromMinutes(1)));
        Assert.Equal("later", (await again.GetFlowAsync(f.Id))!.LastTriggerError!.Message);
    }

    // ------------------------------------------------------------------ replicas: two stores on one database (the claim lock of contract section 9a)

    [SkippableFact]
    public async Task ARunIsClaimedByExactlyOne_TwoReplicas()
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
        Assert.False(await b.SaveRunAsync(fromA[0] with { Status = "completed" }, "B"));
        Assert.True(await b.SaveRunAsync(fromA[0] with { Status = "completed" }, "A"));
    }

    [SkippableFact]
    public async Task OneRunTwoReplicasAtOnce_ExactlyOneWins()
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
            var winners = (await Task.WhenAll(ta, tb)).SelectMany(x => x).Where(x => x.Id == r.Id).ToList();
            Assert.Single(winners);
            var read = (await a.GetRunAsync(r.Id))!;
            Assert.Equal(winners[0].ClaimToken, read.ClaimToken);
            await a.SaveRunAsync(read with { Status = "completed", CompletedAt = At(2000), ClaimToken = null, LeaseUntil = null }, read.ClaimToken!);
        }
    }

    [SkippableFact]
    public async Task TheCapOfAFlow_HoldsAcrossReplicasClaimingAtOnce()
    {
        var a = Open();
        var b = Open();
        var f = Flow();
        await a.InsertFlowAsync(f);
        for (var round = 0; round < 20; round++)
        {
            await a.InsertRunsAsync(Enumerable.Range(0, 4).Select(i => Run(f.Id, r => r with { CreatedAt = At(round * 10 + i) })).ToList());
            using var gate = new ManualResetEventSlim(false);
            // each replica asks for as many as it may: the flow allows 2 running at once in all
            Task<IReadOnlyList<FlowRunRecord>> Go(IFlowsStore s, string token) => Task.Run(() =>
            {
                gate.Wait();
                return s.ClaimRunsAsync(At(5000 + round), 10, new FlowClaim(token, At(9000)), _ => 2);
            });
            var ta = Go(a, $"A{round}");
            var tb = Go(b, $"B{round}");
            gate.Set();
            var claimed = (await Task.WhenAll(ta, tb)).SelectMany(x => x).ToList();
            Assert.True(claimed.Count <= 2, $"round {round}: {claimed.Count} runs of a flow capped at 2 were claimed");
            foreach (var run in claimed) await a.SaveRunAsync(run with { Status = "completed", CompletedAt = At(6000), ClaimToken = null, LeaseUntil = null }, run.ClaimToken!);
            // the rest are finished so the next round starts clean
            foreach (var left in (await a.ListRunsAsync(new FlowRunQuery { Status = ["queued"], Paging = Paging(1, 100) })).Items)
            {
                var got = await a.ClaimRunsAsync(At(7000), 10, new FlowClaim("sweep", At(9000)), Unlimited);
                foreach (var run in got) await a.SaveRunAsync(run with { Status = "completed", CompletedAt = At(6000), ClaimToken = null, LeaseUntil = null }, "sweep");
                break;
            }
        }
    }

    [SkippableFact]
    public async Task AReplicaThatClaimsWhileAnotherIsClaiming_WaitsForTheClaimLock_AndTakesWhatIsLeft()
    {
        var recorder = new SqlRecorder();
        var a = Open(recorder);
        var b = Open();
        var f = Flow();
        await a.InsertFlowAsync(f);
        await a.InsertRunsAsync(Enumerable.Range(0, 5).Select(i => Run(f.Id, r => r with { CreatedAt = At(i) })).ToList());
        Task<IReadOnlyList<FlowRunRecord>>? other = null;
        // After A has read its candidates and before its update runs, B starts to claim: the lock A holds makes it wait (it is not awaited here, or A would wait for B)
        recorder.BeforeWrite = sql =>
        {
            if (other == null && sql.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) && sql.Contains("ClaimToken")) other = Task.Run(() => b.ClaimRunsAsync(At(100), 50, new FlowClaim("B", At(200)), Unlimited));
            return Task.CompletedTask;
        };
        var fromA = await a.ClaimRunsAsync(At(100), 50, new FlowClaim("A", At(200)), Unlimited);
        Assert.NotNull(other);
        var fromB = await other!.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(5, fromA.Count);
        Assert.Empty(fromB);
    }

    [SkippableFact]
    public async Task AScheduleThatFiresOnBothReplicas_CreatesOneRun_TheDedupKey()
    {
        var a = Open();
        var b = Open();
        var f = Flow();
        await a.InsertFlowAsync(f);
        var key = $"schedule:{f.Id}:2026-12-24T10:00";
        Assert.True(await a.InsertRunAsync(Run(f.Id, r => r with { DedupKey = key })));
        Assert.False(await b.InsertRunAsync(Run(f.Id, r => r with { DedupKey = key })));
        var key2 = "event:f:2";
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(() => (i % 2 == 0 ? a : b).InsertRunAsync(Run(f.Id, r => r with { DedupKey = key2 })))));
        Assert.Single(results.Where(x => x));
    }

    protected override async Task CleanupAsync()
    {
        foreach (var sp in _providers) await sp.DisposeAsync();
        if (_drop != null) await _drop();
    }
}


/// <summary>The contract on the EF Core store on SQL Server: runs when <c>QCLI_TEST_MSSQL</c> is set.</summary>
public sealed class EfCoreSqlServerFlowsStoreTests : FlowsStoreContract
{
    private readonly List<ServiceProvider> _providers = [];
    private Func<Task>? _drop;
    private string _connectionString = "";

    private IFlowsStore Open()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddCli(cli => cli.AddFlowsEfCore(o => MssqlTestSupport.Use(o, _connectionString)));
        var sp = services.BuildServiceProvider();
        _providers.Add(sp);
        return sp.GetRequiredService<IFlowsStore>();
    }

    protected override async Task<IFlowsStore> MakeAsync()
    {
        (_connectionString, _drop) = await MssqlTestSupport.NewDatabaseAsync();
        return Open();
    }

    protected override async Task CleanupAsync()
    {
        foreach (var p in _providers) await p.DisposeAsync();
        if (_drop != null) await _drop();
    }

    [SkippableFact]
    public async Task AnExistingDatabase_GainsTheLastTriggerErrorColumn_AndKeepsItsRows()
    {
        var store = Open();
        var f = Flow();
        await store.InsertFlowAsync(f);
        await using (var connection = new Microsoft.Data.SqlClient.SqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            await using var drop = new Microsoft.Data.SqlClient.SqlCommand("ALTER TABLE [QcliFlows] DROP COLUMN [LastTriggerErrorJson]", connection);
            await drop.ExecuteNonQueryAsync();
        }
        var options = new DbContextOptionsBuilder<FlowsDbContext>();
        MssqlTestSupport.Use(options, _connectionString);
        await using (var db = new FlowsDbContext(options.Options))
            Assert.Equal(["LastTriggerErrorJson"], await QcliEfStoreSchema.EnsureColumnsAsync(db, "QcliFlows", ["LastTriggerErrorJson"]));
        var again = Open();
        Assert.Equal(f.Id, (await again.GetFlowAsync(f.Name))!.Id);
        Assert.True(await again.RecordTriggerErrorAsync(f.Id, new FlowTriggerError("later", "2026-12-28T10:00:00.000Z", "forbidden"), TimeSpan.FromMinutes(1)));
        Assert.Equal("later", (await again.GetFlowAsync(f.Id))!.LastTriggerError!.Message);
    }
}
