using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>A provider with execute, explain and a streaming export; every call is recorded (port of the Node follow-up test's <c>provider()</c>).</summary>
internal sealed class FollowupProvider : IDataExplorerProvider
{
    private readonly object _gate = new();

    public List<(string Op, string Query)> Calls { get; } = [];
    public bool ReadOnlyQueries { get; set; }
    public Func<DataExplorerExecutionContext, DataExplorerResult>? OnExecute { get; set; }

    public int Count(string op) { lock (_gate) return Calls.Count(c => c.Op == op); }

    public static DataExplorerResult OkResult(Action<DataExplorerResult>? configure = null)
    {
        var result = new DataExplorerResult { Success = true, Source = "db", Columns = ["n"], Rows = [new object?[] { 1 }!], RowCount = 1, ExecutionTime = 1 };
        configure?.Invoke(result);
        return result;
    }

    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        lock (_gate) Calls.Add(("execute", context.Query));
        return Task.FromResult(OnExecute?.Invoke(context) ?? OkResult());
    }

    public Task<DataExplorerPlanResult?> ExplainAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        lock (_gate) Calls.Add(("explain", context.Query));
        return Task.FromResult<DataExplorerPlanResult?>(new DataExplorerPlanResult { Format = DataExplorerPlanFormat.Text, Text = "plan", Raw = "plan" });
    }

    public async Task<bool> ExportRowsAsync(DataExplorerExecutionContext context, Func<List<string>?, List<object>, Task> onRows, CancellationToken cancellationToken = default)
    {
        lock (_gate) Calls.Add(("export", context.Query));
        await onRows(["n"], [new object?[] { 1 }!, new object?[] { 2 }!]);
        return true;
    }
}

/// <summary>A provider whose export streams the chunks it is given (a field that first appears in a later chunk).</summary>
internal sealed class ChunkedExportProvider(params (string[] Columns, object?[][] Rows)[] chunks) : IDataExplorerProvider
{
    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(FollowupProvider.OkResult());

    public async Task<bool> ExportRowsAsync(DataExplorerExecutionContext context, Func<List<string>?, List<object>, Task> onRows, CancellationToken cancellationToken = default)
    {
        foreach (var (columns, rows) in chunks) await onRows(columns.ToList(), rows.Select(r => (object)r).ToList());
        return true;
    }
}

/// <summary>
/// The follow-up items of the data explorer workbench: the query length limit, the dialect passed to the policy, export
/// that only reads, several result sets from one statement, export columns per format. Port of Node's
/// <c>data-explorer-followup.test.ts</c> (the routes part is in <see cref="DataExplorerFollowupRoutesTests"/>).
/// </summary>
public class DataExplorerFollowupTests
{
    private static readonly DataExplorerCaller Alice = new() { UserId = "alice", UserName = "Alice", HasPermission = _ => true };
    private static readonly string Long = $"SELECT 1 -- {new string('x', 100_000)}";

    private static (DataExplorerExecutorService Executor, DataExplorerRegistry Registry) Harness(IDataExplorerProvider provider, Action<DataExplorerProviderOptions>? configure = null)
    {
        var options = new DataExplorerProviderOptions { Name = "db", Description = "Test db" };
        configure?.Invoke(options);
        var registry = new DataExplorerRegistry();
        registry.Register(provider, options);
        var services = new ServiceCollection().AddSingleton<IAuditStore>(new ListAuditStore()).BuildServiceProvider();
        return (new DataExplorerExecutorService(registry, NullLogger<DataExplorerExecutorService>.Instance, services), registry);
    }

    private static DataExplorerExecuteRequest Q(string query, Action<DataExplorerExecuteRequest>? configure = null)
    {
        var r = new DataExplorerExecuteRequest { Source = "db", Query = query };
        configure?.Invoke(r);
        return r;
    }

    private static DataExplorerExplainRequest Explain(string query) => new() { Source = "db", Query = query };

    private static Task<DataExplorerOperationResult<DataExplorerExportResult>> Export(DataExplorerExecutorService executor, string query, DataExplorerExportSink? sink = null) =>
        executor.ExportRowsAsync(new DataExplorerExportRequest { Source = "db", Query = query }, Alice, null, sink ?? ((_, _) => Task.CompletedTask));

    private static string Js(object? value) => JsonSerializer.Serialize(value);

    // ── 1. Query length ───────────────────────────────────────────────────

    [Fact]
    public async Task QueryLength_ExecuteRefusesATextOver100000CharactersFirst_WithQueryTooLong_AndTheProviderIsNeverCalled()
    {
        var provider = new FollowupProvider();
        var (executor, _) = Harness(provider, o => o.ReadOnly = false);
        var result = await executor.ExecuteAsync(Q(Long), Alice);
        Assert.False(result.Success);
        Assert.Equal(DataExplorerErrorCodes.QueryTooLong, result.ErrorCode);
        Assert.Matches("100,000", result.Error);
        // also for a script and for a confirmation request
        Assert.Equal(DataExplorerErrorCodes.QueryTooLong, (await executor.ExecuteAsync(Q($"{Long}; SELECT 2", r => r.ConfirmWrites = true), Alice)).ErrorCode);
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task QueryLength_ATextOfExactly100000CharactersStillRuns()
    {
        var provider = new FollowupProvider();
        var (executor, _) = Harness(provider);
        var query = $"SELECT 1 -- {new string('x', 100_000 - 12)}";
        Assert.Equal(100_000, query.Length);
        Assert.True((await executor.ExecuteAsync(Q(query), Alice)).Success);
        Assert.Single(provider.Calls);
    }

    [Fact]
    public async Task QueryLength_ExplainAndExportByQueryRefuseItTheSameWay()
    {
        var provider = new FollowupProvider();
        var (executor, _) = Harness(provider);
        var explain = await executor.ExplainAsync(Explain(Long), Alice);
        Assert.Equal((false, DataExplorerErrorCodes.QueryTooLong), (explain.Success, explain.ErrorCode));
        var export = await Export(executor, Long);
        Assert.Equal((false, DataExplorerErrorCodes.QueryTooLong), (export.Success, export.ErrorCode));
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task QueryLength_TheConfirmationRunsNoCountQueryThatIsOverTheLimit()
    {
        var provider = new FollowupProvider();
        var (executor, _) = Harness(provider, o => o.ReadOnly = false);
        // The statement fits; the count query made from it ("SELECT COUNT(*) FROM t WHERE ...") does not
        var prefix = "DELETE FROM t WHERE ";
        var statement = prefix + new string('a', 100_000 - prefix.Length);
        Assert.Equal(100_000, statement.Length);
        var result = await executor.ExecuteAsync(Q(statement, r => r.ConfirmWrites = true), Alice);
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired, result.ErrorCode);
        Assert.Null(result.Confirmation!.Statements[0].EstimatedRows);
        Assert.Empty(provider.Calls);
    }

    // ── 2. The dialect ────────────────────────────────────────────────────

    [Fact]
    public async Task Dialect_APostgresReadOnlySourceRunsAColumnCalledBackupAndAnAliasCalledCheckpoint_AlsoInExplainAndExport()
    {
        var provider = new FollowupProvider();
        var (executor, _) = Harness(provider, o => { o.Dialect = DataExplorerDialect.Postgres; o.ReadOnly = true; });
        var a = await executor.ExecuteAsync(Q("SELECT o.backup FROM orders o"), Alice);
        var b = await executor.ExecuteAsync(Q("SELECT 1 AS checkpoint"), Alice);
        Assert.Null(a.ErrorCode);
        Assert.Null(b.ErrorCode);
        Assert.True(a.Success && b.Success);
        Assert.Equal(2, provider.Count("execute"));
        Assert.True((await executor.ExplainAsync(Explain("SELECT o.backup FROM orders o"), Alice)).Success);
        Assert.True((await Export(executor, "SELECT 1 AS checkpoint")).Success);
    }

    [Fact]
    public async Task Dialect_APostgresSourceReadsSelect1ShutdownAsAnAlias_ButASqlServerOneRefusesIt()
    {
        // The dialect-less reading is the strictest: `SELECT 1 SHUTDOWN` is refused under SQL Server's reading and with no dialect,
        // allowed under PostgreSQL's. Only a policy that gets the source's dialect can tell the two sources apart.
        var postgres = new FollowupProvider();
        var (pg, _) = Harness(postgres, o => { o.Dialect = DataExplorerDialect.Postgres; o.ReadOnly = true; });
        var run = await pg.ExecuteAsync(Q("SELECT 1 SHUTDOWN"), Alice);
        Assert.True(run.Success, run.Error);
        var plan = await pg.ExplainAsync(Explain("SELECT 1 SHUTDOWN"), Alice);
        Assert.True(plan.Success, plan.Error);
        // (An export also needs the statement to read: `statementKind` takes no dialect, so it is refused there as in Node.)
        var none = new FollowupProvider();
        var (plain, _) = Harness(none, o => o.ReadOnly = true);
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await plain.ExecuteAsync(Q("SELECT 1 SHUTDOWN"), Alice)).ErrorCode);
        Assert.Empty(none.Calls);
    }

    [Fact]
    public async Task Dialect_ASqlServerReadOnlySourceRefusesSelect1Shutdown_InExecuteExplainAndExport()
    {
        var provider = new FollowupProvider();
        var (executor, _) = Harness(provider, o => { o.Dialect = DataExplorerDialect.Mssql; o.ReadOnly = true; });
        var run = await executor.ExecuteAsync(Q("SELECT 1 SHUTDOWN"), Alice);
        Assert.Equal((false, DataExplorerErrorCodes.ReadOnly), (run.Success, run.ErrorCode));
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await executor.ExplainAsync(Explain("SELECT 1 SHUTDOWN"), Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await Export(executor, "SELECT 1 SHUTDOWN")).ErrorCode);
        Assert.Empty(provider.Calls);
    }

    // ── 3. Export only reads ──────────────────────────────────────────────

    [Theory]
    [InlineData(DataExplorerLanguage.Sql, "INSERT INTO t (a) VALUES (1) RETURNING a")]
    [InlineData(DataExplorerLanguage.Sql, "UPDATE t SET a = 1")]
    [InlineData(DataExplorerLanguage.Json, "db.items.insertOne({\"a\":1})")]
    public async Task ExportOnlyReads_RefusesAWriteOnAWritableSource_WithNotSupported_AndNeverCallsTheProvider(DataExplorerLanguage language, string query)
    {
        var provider = new FollowupProvider();
        var (executor, _) = Harness(provider, o => { o.Language = language; o.ReadOnly = false; });
        var result = await Export(executor, query);
        Assert.Equal((false, DataExplorerErrorCodes.NotSupported, "Only a query that reads can be exported"), (result.Success, result.ErrorCode, result.Error));
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task ExportOnlyReads_ARefusesSeveralStatementsWithSingleStatement_AndASelectExports()
    {
        var provider = new FollowupProvider();
        var (executor, _) = Harness(provider, o => o.ReadOnly = false);
        Assert.Equal(DataExplorerErrorCodes.SingleStatement, (await Export(executor, "SELECT 1; SELECT 2")).ErrorCode);
        Assert.False((await Export(executor, "SELECT 1; DELETE FROM t")).Success);
        Assert.Empty(provider.Calls);
        var rows = new List<object>();
        var ok = await Export(executor, "SELECT n FROM t", (_, r) => { rows.AddRange(r); return Task.CompletedTask; });
        Assert.True(ok.Success);
        Assert.Equal(2, ok.Value!.Rows);
        Assert.Equal(1, provider.Count("export"));
    }

    [Fact]
    public async Task ExportOnlyReads_OnAReadOnlySourceAWriteIsStillReadOnlyFirst()
    {
        var provider = new FollowupProvider();
        var (executor, _) = Harness(provider);
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await Export(executor, "UPDATE t SET a = 1")).ErrorCode);
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task ExportOnlyReads_AMongoFindAndAnElasticsearchSearchStillExport()
    {
        var provider = new FollowupProvider();
        var (mongo, _) = Harness(provider, o => { o.Language = DataExplorerLanguage.Json; o.ReadOnly = false; });
        Assert.True((await Export(mongo, "db.items.find({})")).Success);
        var (es, _) = Harness(provider, o => { o.Language = DataExplorerLanguage.Elasticsearch; o.ReadOnly = false; });
        Assert.True((await Export(es, "POST /docs/_search\n{}")).Success);
        Assert.Equal(2, provider.Count("export"));
    }

    // ── 4. Several result sets from one statement ─────────────────────────

    private static DataExplorerResultSet SetOf(string statement, object?[][] rows, params string[] columns) => new()
    {
        Columns = columns.Length == 0 ? ["n"] : columns.ToList(),
        Rows = rows.Select(r => (object)r).ToList(),
        RowCount = rows.Length,
        Truncated = false,
        ExecutionTime = 1,
        Statement = statement,
    };

    [Fact]
    public async Task ResultSets_KeepTheSetsTheProviderReturns_FinishEachOne_AndMirrorTheFirstAtTheTop()
    {
        var provider = new FollowupProvider
        {
            OnExecute = _ => FollowupProvider.OkResult(r =>
            {
                r.Columns = ["stale"];
                r.Rows = [new object?[] { "stale" }!];
                r.Results =
                [
                    SetOf("first", [[1], [2], [3]], "id"),
                    SetOf("second", [[1L << 60, "x", "secret"]], "big", "email", "ssn"),
                ];
            }),
        };
        var (executor, _) = Harness(provider, o => { o.MaxRows = 2; o.MaskColumns = ["email"]; o.DropColumns = ["ssn"]; });
        var result = await executor.ExecuteAsync(Q("SELECT 1"), Alice);
        Assert.True(result.Success);
        Assert.Equal(2, result.Results!.Count);
        // the row cap; the top level mirrors the first
        var first = result.Results[0];
        Assert.Equal(("first", "[\"id\"]", "[[1],[2]]", 2, true), (first.Statement, Js(first.Columns), Js(first.Rows), first.RowCount, first.Truncated));
        Assert.Equal(("[\"id\"]", "[[1],[2]]", 2, true), (Js(result.Columns), Js(result.Rows), result.RowCount, result.Truncated));
        // column policy, value normalisation and column types on the second set
        var second = result.Results[1];
        Assert.Equal(("second", "[\"big\",\"email\"]", "[[\"1152921504606846976\",\"***\"]]"), (second.Statement, Js(second.Columns), Js(second.Rows)));
        Assert.Equal(2, second.ColumnTypes!.Count);
        Assert.Equal(["2 rows", "1 rows"], result.Messages);
    }

    [Fact]
    public async Task ResultSets_AProviderWithoutResultsKeepsTodaysSingleSet()
    {
        var (executor, _) = Harness(new FollowupProvider());
        var result = await executor.ExecuteAsync(Q("SELECT 1"), Alice);
        var only = Assert.Single(result.Results!);
        Assert.Equal(("[\"n\"]", "[[1]]"), (Js(only.Columns), Js(only.Rows)));
    }

    [Fact]
    public async Task ResultSets_AnEmptyResultsListFallsBackToTheTopLevelFields()
    {
        var (executor, _) = Harness(new FollowupProvider { OnExecute = _ => FollowupProvider.OkResult(r => r.Results = []) });
        var result = await executor.ExecuteAsync(Q("SELECT 1"), Alice);
        Assert.Single(result.Results!);
        Assert.Equal("[[1]]", Js(result.Rows));
    }

    [Fact]
    public async Task ResultSets_AWholeAnswerIsWithheldWhenASetBringsBackAMaskedColumnUnderAnotherName()
    {
        var provider = new FollowupProvider { OnExecute = _ => FollowupProvider.OkResult(r => r.Results = [SetOf("a", [[1]]), SetOf("b", [["x"]], "renamed")]) };
        var (executor, _) = Harness(provider, o => o.MaskColumns = ["email"]);
        var result = await executor.ExecuteAsync(Q("SELECT email AS renamed FROM users"), Alice);
        Assert.Equal((false, DataExplorerErrorCodes.MaskedColumn), (result.Success, result.ErrorCode));
        Assert.Null(result.Results);
    }

    // ── a failed result has the one shape ─────────────────────────────────

    private sealed class BlockedProvider : IDataExplorerProvider
    {
        public TaskCompletionSource Started { get; } = new();

        public async Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return FollowupProvider.OkResult();
        }
    }

    [Fact]
    public async Task APluginsCancelledRun_AnswersTheFailedShape_RowsAnEmptyArray_ColumnsNull()
    {
        var provider = new BlockedProvider();
        var (executor, registry) = Harness(provider);
        var service = new DataExplorerService(registry, executor);
        using var cts = new CancellationTokenSource();
        var running = service.ExecuteAsync(new QdDataExplorerRequest { Source = "db", Query = "SELECT 1" }, cts.Token);
        await provider.Started.Task;
        cts.Cancel();
        var result = await running;
        Assert.False(result.Success);
        Assert.Equal(DataExplorerErrorCodes.Cancelled, result.ErrorCode);
        Assert.Equal("[]", Js(result.Rows));
        Assert.Null(result.Columns);
        Assert.Equal((0, false), (result.RowCount, result.Truncated));
        // and an unknown source
        var unknown = await service.ExecuteAsync(new QdDataExplorerRequest { Source = "zzz", Query = "SELECT 1" });
        Assert.Equal((false, DataExplorerErrorCodes.UnknownSource, "[]"), (unknown.Success, unknown.ErrorCode, Js(unknown.Rows)));
    }

    // ── the README ────────────────────────────────────────────────────────

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "plugins")) && Directory.Exists(Path.Combine(dir.FullName, "src", "Qodalis.Server"))) return dir.FullName;
        throw new InvalidOperationException("repository root not found");
    }

    [Fact]
    public void Readme_HoldsWhatTheseChecksCannotStop_WordForWordAsThePolicyFileStatesIt()
    {
        var root = RepoRoot();
        var policy = File.ReadAllText(Path.Combine(root, "src", "Qodalis.Server", "Services", "DataExplorerPolicy.cs"));
        string Plain(string text) => System.Text.RegularExpressions.Regex.Replace(text, "</?c>", "`").Replace("&lt;", "<").Replace("&gt;", ">");
        var expected = System.Text.RegularExpressions.Regex.Matches(policy, "/// <item><description>(.*?)</description></item>").Select(m => "- " + Plain(m.Groups[1].Value)).ToList();
        Assert.Equal(12, expected.Count);
        Assert.Contains("Give the source a database account that cannot read or change what must be protected.", policy);
        var readme = File.ReadAllText(Path.Combine(root, "README.md")).Replace("\r\n", "\n");
        var from = readme.IndexOf("#### What these checks cannot stop", StringComparison.Ordinal);
        Assert.True(from > 0);
        var next = new[] { readme.IndexOf("\n## ", from, StringComparison.Ordinal), readme.IndexOf("\n#### ", from + 5, StringComparison.Ordinal) }.Where(i => i > 0).Min();
        var section = readme[from..next];
        Assert.Equal(expected, section.Split('\n').Where(l => l.StartsWith("- ", StringComparison.Ordinal)).ToList());
        Assert.EndsWith("Give the source a database account that cannot read or change what must be protected.", section.TrimEnd());
        Assert.Contains("at most 100,000 characters", readme);
        Assert.Contains("Only a query that reads can be exported", readme);
    }

    // ── 5. Export columns per format ──────────────────────────────────────

    private static async Task<string> Exported(DataExplorerExportFormat format, params (string[]? Columns, object[] Rows)[] chunks)
    {
        var stream = new MemoryStream();
        var writer = new DataExplorerExportWriter(format, stream);
        foreach (var (columns, rows) in chunks) await writer.OnRowsAsync(columns?.ToList(), rows);
        await writer.EndAsync();
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static object[] Rows(params object?[][] rows) => rows.Select(r => (object)r).ToArray();

    // The second chunk has a field the first did not (Elasticsearch keeps growing its column list)
    private static readonly (string[] Columns, object[] Rows) First = (["_id", "a"], Rows(["1", "x"]));
    private static readonly (string[] Columns, object[] Rows) Second = (["_id", "a", "b"], Rows(["2", "y", "late"]));
    private const string LateJson = "[{\"_id\":\"1\",\"a\":\"x\"},{\"_id\":\"2\",\"a\":\"y\",\"b\":\"late\"}]";

    private static string Compact(string json) => JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>(json));

    [Fact]
    public async Task ExportColumns_Json_EachRowHasItsOwnKeys_SoAFieldThatFirstAppearsInALaterChunkIsExported()
    {
        Assert.Equal(LateJson, Compact(await Exported(DataExplorerExportFormat.Json, First, Second)));
    }

    [Fact]
    public async Task ExportColumns_Ndjson_TheSame_OneLinePerRow()
    {
        var text = await Exported(DataExplorerExportFormat.Ndjson, First, Second);
        Assert.Equal(["{\"_id\":\"1\",\"a\":\"x\"}", "{\"_id\":\"2\",\"a\":\"y\",\"b\":\"late\"}"], text.Trim().Split('\n'));
    }

    [Fact]
    public async Task ExportColumns_JsonAndNdjsonWithObjectRowsKeepEachRowsOwnKeys_AndAChunkOfTheSameWidthButOtherColumnsIsNotMixedUp()
    {
        var objects = await Exported(DataExplorerExportFormat.Ndjson,
            (null, [new Dictionary<string, object?> { ["a"] = 1 }]), (null, [new Dictionary<string, object?> { ["b"] = 2 }]));
        Assert.Equal(["{\"a\":1}", "{\"b\":2}"], objects.Trim().Split('\n'));
        var same = await Exported(DataExplorerExportFormat.Json, (["a"], Rows([1])), (["b"], Rows([2])));
        Assert.Equal("[{\"a\":1},{\"b\":2}]", Compact(same));
    }

    [Fact]
    public async Task ExportColumns_Csv_TheHeaderComesFromTheFirstChunk_AValueForAColumnNotInItIsDropped_TheExportGoesOn()
    {
        Assert.Equal("﻿_id,a\r\n1,x\r\n2,y\r\n", await Exported(DataExplorerExportFormat.Csv, First, Second));
    }

    [Fact]
    public async Task ExportColumns_Csv_ALaterChunkWithTheColumnsInAnotherOrderOrFewerLinesUpUnderTheHeader()
    {
        var text = await Exported(DataExplorerExportFormat.Csv, (["_id", "a"], Rows(["1", "x"])), (["a", "_id"], Rows(["y", "2"])), (["_id"], Rows(["3"])));
        Assert.Equal("﻿_id,a\r\n1,x\r\n2,y\r\n3,\r\n", text);
    }

    [Fact]
    public async Task ExportColumns_Csv_ARepeatedColumnNameKeepsItsPositions()
    {
        var text = await Exported(DataExplorerExportFormat.Csv, (["id", "id"], Rows([1, 2])), (["id", "id"], Rows([3, 4])));
        Assert.Equal("﻿id,id\r\n1,2\r\n3,4\r\n", text);
    }

    [Fact]
    public async Task ExportColumns_ThroughTheExecutor_AProviderThatStreamsTwoChunksWithANewFieldKeepsTheRowsOfBoth()
    {
        // The executor passes the chunks on as they are (the writer decides what a format does with the new field)
        var streaming = new ChunkedExportProvider((["_id", "a"], [["1", "x"]]), (["_id", "a", "b"], [["2", "y", "late"]]));
        var (executor, _) = Harness(streaming);
        var chunks = new List<(string Columns, string Rows)>();
        var result = await Export(executor, "SELECT n", (c, r) => { chunks.Add((Js(c), Js(r))); return Task.CompletedTask; });
        Assert.True(result.Success);
        Assert.Equal(2, result.Value!.Rows);
        Assert.Equal([("[\"_id\",\"a\"]", "[[\"1\",\"x\"]]"), ("[\"_id\",\"a\",\"b\"]", "[[\"2\",\"y\",\"late\"]]")], chunks);
    }
}

/// <summary>The routes of the follow-up items, over a protected server (users plugin): 413 for a long query, export refusals as JSON, the columns of two chunks, <c>GET /saved-queries/{id}</c>.</summary>
public sealed class DataExplorerFollowupRoutesTests : IAsyncLifetime
{
    private const string De = "/api/qd/data-explorer";
    private UsersTestHost _h = null!;
    private FollowupProvider _db = null!;
    private string _token = null!;

    public async Task InitializeAsync()
    {
        _db = new FollowupProvider
        {
            OnExecute = context => context.Query.Contains("boom") ? throw new InvalidOperationException("boom") : FollowupProvider.OkResult(),
        };
        _h = await UsersTestHost.StartAsync(configureQd: qd =>
        {
            qd.Services.AddSingleton<IDataExplorerSavedQueryStore>(new MemoryDataExplorerSavedQueryStore());
            qd.AddDataExplorerProvider(_db, o => { o.Name = "db"; o.Description = "Test db"; o.ReadOnly = false; });
            qd.AddDataExplorerProvider(
                new ChunkedExportProvider((["_id", "a"], [["1", "x"]]), (["_id", "a", "b"], [["2", "y", "late"]])),
                o => { o.Name = "chunks"; o.Description = "Two chunks"; });
        });
        _token = await _h.UserWithPermissionsAsync(await _h.RootTokenAsync(), "analyst", "data:query", "data:export", "commands:execute");
    }

    public Task DisposeAsync() => _h.DisposeAsync().AsTask();

    private async Task<(HttpResponseMessage Res, string Text)> Post(string url, object body)
    {
        var res = await _h.PostAsync(De + url, _token, body);
        return (res, await res.Content.ReadAsStringAsync());
    }

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    [Fact]
    public async Task QueryLengthRoutes_ExecuteStays200WithSuccessFalse_ExplainAndExportAnswer413_AQueryThatIsNoStringIs400()
    {
        var longQuery = $"SELECT 1 -- {new string('x', 100_000)}";
        var (execute, executeText) = await Post("/execute", new { source = "db", query = longQuery });
        Assert.Equal(200, (int)execute.StatusCode);
        var run = Json(executeText);
        Assert.False(run.GetProperty("success").GetBoolean());
        Assert.Equal("query_too_long", run.GetProperty("errorCode").GetString());

        var (explain, explainText) = await Post("/explain", new { source = "db", query = longQuery });
        Assert.Equal(413, (int)explain.StatusCode);
        var plan = Json(explainText);
        Assert.Equal(["error", "errorCode"], plan.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Contains("100,000", plan.GetProperty("error").GetString());
        Assert.Equal("query_too_long", plan.GetProperty("errorCode").GetString());

        var (export, exportText) = await Post("/export", new { source = "db", query = longQuery, format = "csv" });
        Assert.Equal(413, (int)export.StatusCode);
        Assert.StartsWith("application/json", export.Content.Headers.ContentType!.ToString());
        Assert.Equal("query_too_long", Json(exportText).GetProperty("errorCode").GetString());
        Assert.Empty(_db.Calls);

        foreach (var (path, body) in new (string, object)[]
                 {
                     ("/execute", new { source = "db", query = 5 }),
                     ("/explain", new { source = "db", query = new { a = 1 } }),
                     ("/export", new { source = "db", query = new[] { "SELECT 1" }, format = "csv" }),
                 })
        {
            var (res, text) = await Post(path, body);
            Assert.Equal(400, (int)res.StatusCode);
            Assert.True(Json(text).TryGetProperty("error", out _), path);
        }
        Assert.Empty(_db.Calls);
    }

    [Theory]
    [InlineData("db", "SELECT 1 -- LONG", "query_too_long")]
    [InlineData("db", "SELECT boom", null)]
    [InlineData("chunks", "DELETE FROM t", "read_only")]
    [InlineData("nowhere", "SELECT 1", "unknown_source")]
    public async Task AFailedResultOnTheWire_HasRowsAnEmptyArray_ColumnsNull_RowCountZero_NotTruncated_AsNodeSendsIt(string source, string query, string? code)
    {
        if (query.EndsWith("LONG")) query = $"SELECT 1 -- {new string('x', 100_000)}";
        var (res, text) = await Post("/execute", new { source, query });
        Assert.Equal(200, (int)res.StatusCode);
        var body = Json(text);
        Assert.False(body.GetProperty("success").GetBoolean());
        Assert.Equal("[]", body.GetProperty("rows").GetRawText());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("columns").ValueKind);
        Assert.Equal((0, false), (body.GetProperty("rowCount").GetInt32(), body.GetProperty("truncated").GetBoolean()));
        Assert.Equal(JsonValueKind.String, body.GetProperty("error").ValueKind);
        Assert.Equal(source, body.GetProperty("source").GetString());
        Assert.Equal(code == null, !body.TryGetProperty("errorCode", out _));
        if (code != null) Assert.Equal(code, body.GetProperty("errorCode").GetString());
        Assert.False(body.TryGetProperty("results", out var results) && results.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task ExportOnlyReadsRoute_AnswersAJsonBodyNotAFile_ForBothRefusals()
    {
        var (write, writeText) = await Post("/export", new { source = "db", query = "UPDATE t SET a = 1", format = "csv" });
        Assert.Equal(200, (int)write.StatusCode);
        Assert.StartsWith("application/json", write.Content.Headers.ContentType!.ToString());
        Assert.Null(write.Content.Headers.ContentDisposition);
        Assert.Equal(
            Compact("{\"success\":false,\"source\":\"db\",\"error\":\"Only a query that reads can be exported\",\"errorCode\":\"not_supported\"}"),
            Compact(writeText));
        var (many, manyText) = await Post("/export", new { source = "db", query = "SELECT 1; SELECT 2", format = "json" });
        Assert.Equal(200, (int)many.StatusCode);
        var body = Json(manyText);
        Assert.False(body.GetProperty("success").GetBoolean());
        Assert.Equal("single_statement", body.GetProperty("errorCode").GetString());
        Assert.Empty(_db.Calls);
    }

    private static string Compact(string json) => JsonSerializer.Serialize(Json(json));

    [Fact]
    public async Task ExportColumnsRoute_AProviderThatStreamsTwoChunksWithANewField_InTheThreeFormats()
    {
        // The bytes, not the decoded text: the content reader drops a byte order mark
        async Task<string> Get(string format)
        {
            var res = await _h.PostAsync(De + "/export", _token, new { source = "chunks", query = "SELECT n", format });
            return Encoding.UTF8.GetString(await res.Content.ReadAsByteArrayAsync());
        }
        Assert.Equal("﻿_id,a\r\n1,x\r\n2,y\r\n", await Get("csv"));
        var objects = "[{\"_id\":\"1\",\"a\":\"x\"},{\"_id\":\"2\",\"a\":\"y\",\"b\":\"late\"}]";
        Assert.Equal(objects, Compact(await Get("json")));
        Assert.Equal(["{\"_id\":\"1\",\"a\":\"x\"}", "{\"_id\":\"2\",\"a\":\"y\",\"b\":\"late\"}"], (await Get("ndjson")).Trim().Split('\n'));
    }

    [Fact]
    public async Task SavedQueryById_Is200WithTheStoredRecord_AndA404ErrorForAnUnknownId()
    {
        var created = await _h.PostAsync(De + "/saved-queries", _token, new { name = "All orders", description = "d", source = "db", query = "SELECT * FROM orders", shared = false });
        Assert.Equal(201, (int)created.StatusCode);
        var id = (await UsersTestHost.ReadJsonAsync(created)).GetProperty("id").GetString()!;
        var one = await _h.GetAsync($"{De}/saved-queries/{id}", _token);
        Assert.Equal(200, (int)one.StatusCode);
        var record = await UsersTestHost.ReadJsonAsync(one);
        Assert.Equal(
            ["createdAt", "description", "id", "language", "name", "ownerId", "ownerName", "query", "shared", "source", "updatedAt", "version"],
            record.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(("All orders", "db", "sql", "SELECT * FROM orders", false, 1), (
            record.GetProperty("name").GetString(), record.GetProperty("source").GetString(), record.GetProperty("language").GetString(),
            record.GetProperty("query").GetString(), record.GetProperty("shared").GetBoolean(), record.GetProperty("version").GetInt32()));
        Assert.Equal(id, record.GetProperty("id").GetString());
        var missing = await _h.GetAsync($"{De}/saved-queries/nope", _token);
        Assert.Equal(404, (int)missing.StatusCode);
        Assert.Equal(JsonValueKind.String, (await UsersTestHost.ReadJsonAsync(missing)).GetProperty("error").ValueKind);
    }
}
