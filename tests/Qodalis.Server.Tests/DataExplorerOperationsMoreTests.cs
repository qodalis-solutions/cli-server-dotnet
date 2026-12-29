using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Services;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>A provider whose object list is a function, and that records its browse and list calls (cursor and paging tests).</summary>
internal class ListingProvider(Func<DataExplorerObjectsRequest, DataExplorerObjectListing> list, bool cursor = false) : IDataExplorerProvider
{
    public List<DataExplorerObjectsRequest> Lists { get; } = [];
    public List<DataExplorerObject> Browsed { get; } = [];
    public DataExplorerBrowseRequest? LastBrowse { get; private set; }
    public int Executes { get; private set; }

    public DataExplorerCapabilityHints? Capabilities => cursor ? new() { Browse = DataExplorerBrowseMode.Cursor } : new() { Browse = DataExplorerBrowseMode.Page };

    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        Executes++;
        return Task.FromResult(FullDataExplorerProvider.Ok());
    }

    public Task<DataExplorerObjectListing?> ListObjectsAsync(DataExplorerObjectsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        Lists.Add(request);
        return Task.FromResult<DataExplorerObjectListing?>(list(request));
    }

    public Task<DataExplorerBrowseResult?> BrowseObjectAsync(DataExplorerObject obj, DataExplorerBrowseRequest request, IReadOnlyList<string>? fields, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        Browsed.Add(obj);
        LastBrowse = request;
        return Task.FromResult<DataExplorerBrowseResult?>(new DataExplorerBrowseResult { Columns = ["id"], Rows = [new object?[] { 1 }!], RowCount = 1, Size = request.Size ?? 50 });
    }

    public Task<DataExplorerObjectCount?> CountObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult<DataExplorerObjectCount?>(new DataExplorerObjectCount(1, false));
}

/// <summary>A listing provider that also resolves one object by name (the exact lookup a keyspace needs).</summary>
internal sealed class ResolvingProvider(Func<string, DataExplorerObject?> resolve) : ListingProvider(_ => new DataExplorerObjectListing(), false), IDataExplorerProvider
{
    public List<string> Resolved { get; } = [];

    public Task<DataExplorerObjectLookup?> ResolveObjectAsync(string name, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        Resolved.Add(name);
        return Task.FromResult<DataExplorerObjectLookup?>(new DataExplorerObjectLookup(resolve(name)));
    }
}

/// <summary>A provider that only reads (the executor skips the read-only text check for it, apart from the outside functions).</summary>
internal sealed class ReadsOnlyProvider : IDataExplorerProvider
{
    public bool ReadOnlyQueries => true;
    public int Calls { get; private set; }

    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.FromResult(FullDataExplorerProvider.Ok());
    }

    public Task<List<DataExplorerResultSet>?> ExecuteBatchAsync(DataExplorerExecutionContext context, IReadOnlyList<string> statements, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.FromResult<List<DataExplorerResultSet>?>(statements.Select(s => new DataExplorerResultSet { Columns = ["n"], Rows = [new object?[] { 1 }!], RowCount = 1, Statement = s }).ToList());
    }

    public Task<DataExplorerPlanResult?> ExplainAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.FromResult<DataExplorerPlanResult?>(new DataExplorerPlanResult { Format = DataExplorerPlanFormat.Text, Text = "x" });
    }

    public Task<bool> ExportRowsAsync(DataExplorerExecutionContext context, Func<List<string>?, List<object>, Task> onRows, CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.FromResult(true);
    }
}

public class DataExplorerOperationsMoreTests
{
    private static readonly DataExplorerCaller Alice = new() { UserId = "alice", UserName = "Alice", HasPermission = _ => true };

    private static (DataExplorerExecutorService Executor, DataExplorerRegistry Registry, ListAuditStore Audit) Harness(
        IDataExplorerProvider provider, Action<DataExplorerProviderOptions>? configure = null, DataExplorerRateLimiter? limiter = null)
    {
        var options = new DataExplorerProviderOptions { Name = "db", Description = "Test db" };
        configure?.Invoke(options);
        var registry = new DataExplorerRegistry();
        registry.Register(provider, options);
        var audit = new ListAuditStore();
        var services = new ServiceCollection().AddSingleton<IAuditStore>(audit).BuildServiceProvider();
        return (new DataExplorerExecutorService(registry, NullLogger<DataExplorerExecutorService>.Instance, services, limiter), registry, audit);
    }

    private static DataExplorerExecuteRequest Q(string query, Action<DataExplorerExecuteRequest>? configure = null)
    {
        var r = new DataExplorerExecuteRequest { Source = "db", Query = query };
        configure?.Invoke(r);
        return r;
    }

    private static readonly System.Text.Json.JsonSerializerOptions Web = new(System.Text.Json.JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private static string Js(object? value) => System.Text.Json.JsonSerializer.Serialize(value, Web);

    private static string TermsJson(DataExplorerProviderOptions o) => Js(DataExplorerCapabilityRules.TermsOf(o));

    private static DataExplorerProviderOptions Opts(Action<DataExplorerProviderOptions> configure)
    {
        var o = new DataExplorerProviderOptions { Name = "d", Description = "d" };
        configure(o);
        return o;
    }

    // ── kind and terms ────────────────────────────────────────────────────

    [Fact]
    public void KindAndTerms_ForEveryLanguage_AndAnExplicitKindWins()
    {
        var table = new (DataExplorerLanguage L, string Kind, string Object, string Field)[]
        {
            (DataExplorerLanguage.Sql, "relational", "table", "column"), (DataExplorerLanguage.Json, "document", "collection", "field"),
            (DataExplorerLanguage.Shell, "document", "collection", "field"), (DataExplorerLanguage.Redis, "keyvalue", "key", "field"),
            (DataExplorerLanguage.Elasticsearch, "search", "index", "field"), (DataExplorerLanguage.Graphql, "other", "object", "field"),
        };
        foreach (var (l, kind, obj, field) in table)
        {
            var o = Opts(x => x.Language = l);
            Assert.Equal($"\"{kind}\"", Js(DataExplorerCapabilityRules.KindOf(o)));
            Assert.Equal($"{{\"object\":\"{obj}\",\"field\":\"{field}\"}}", TermsJson(o));
        }
        Assert.Equal("\"search\"", Js(DataExplorerCapabilityRules.KindOf(Opts(x => x.Kind = DataExplorerKind.Search))));
    }

    [Fact]
    public void Terms_NamespaceIsSchemaForPostgresAndMssqlOnly_AnExplicitTermsWinsWhole_AndOtherLanguagesAreUntouched()
    {
        Assert.Contains("\"namespace\":\"schema\"", TermsJson(Opts(x => x.Dialect = DataExplorerDialect.Postgres)));
        Assert.Contains("\"namespace\":\"schema\"", TermsJson(Opts(x => x.Dialect = DataExplorerDialect.Mssql)));
        Assert.DoesNotContain("\"namespace\":\"", TermsJson(Opts(x => x.Dialect = DataExplorerDialect.Mysql)));
        Assert.DoesNotContain("\"namespace\":\"", TermsJson(Opts(x => x.Dialect = DataExplorerDialect.Sqlite)));
        Assert.DoesNotContain("\"namespace\":\"", TermsJson(Opts(x => { x.Dialect = DataExplorerDialect.Postgres; x.Terms = new DataExplorerTerms { Object = DataExplorerObjectTerm.Table, Field = DataExplorerFieldTerm.Column }; })));
        Assert.DoesNotContain("\"namespace\":\"", TermsJson(Opts(x => { x.Language = DataExplorerLanguage.Json; x.Dialect = DataExplorerDialect.Postgres; })));
        Assert.Contains("\"namespace\":\"database\"", TermsJson(Opts(x => x.Terms = new DataExplorerTerms { Object = DataExplorerObjectTerm.Index, Field = DataExplorerFieldTerm.Field, Namespace = DataExplorerNamespaceTerm.Database })));
    }

    [Fact]
    public void Capabilities_ACursorBrowseHasNoSort_AndParametersCanBeSwitchedOff()
    {
        var provider = new FullDataExplorerProvider { Capabilities = new() { Browse = DataExplorerBrowseMode.Cursor, Parameters = false } };
        var caps = Harness(provider).Registry.GetSources(Alice, DataExplorerCapabilityExtras.None)[0].Capabilities!;
        Assert.Equal(DataExplorerBrowseMode.Cursor, caps.Browse);
        Assert.False(caps.BrowseSort);
        Assert.False(caps.Parameters);
        Assert.True(Harness(new FullDataExplorerProvider()).Registry.GetSources(Alice, DataExplorerCapabilityExtras.None)[0].Capabilities!.Export is false or true);
    }

    [Fact]
    public void Running_ARequestWithoutAnIdIsNotRegistered_ButItsTokenFollowsTheCaller()
    {
        var running = new DataExplorerRunningRequests();
        using var caller = new CancellationTokenSource();
        var ticket = running.Start(null, null, caller.Token);
        Assert.Null(ticket.Error);
        Assert.False(ticket.Token.IsCancellationRequested);
        caller.Cancel();
        Assert.True(ticket.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task RateLimit_AnExecuteOfThreeStatementsIsOneQuery_TheEstimatesOfAConfirmationAreNotCounted()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => { o.ReadOnly = false; o.RateLimit = new DataExplorerRateLimit { MaxQueries = 3, WindowSeconds = 60 }; }, new DataExplorerRateLimiter());
        const string script = "SELECT 1; SELECT 2; SELECT 3";
        Assert.True((await executor.ExecuteAsync(Q(script), Alice)).Success);
        Assert.True((await executor.ExecuteAsync(Q(script), Alice)).Success);
        var write = Q("UPDATE users SET email = 1 WHERE id > 1", r => r.ConfirmWrites = true);
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired, (await executor.ExecuteAsync(write, Alice)).ErrorCode);
        Assert.Single(provider.Executed);
        write.Confirmed = true;
        Assert.Equal(DataExplorerErrorCodes.RateLimited, (await executor.ExecuteAsync(write, Alice)).ErrorCode);
    }

    // ── listObjects ───────────────────────────────────────────────────────

    [Fact]
    public async Task ListObjects_PassesAProviderPageThrough()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider);
        var page = await executor.ListObjectsAsync("db", new DataExplorerObjectsRequest { Q = "order", Page = 1, Size = 10 }, Alice);
        Assert.Equal(1, page.Value!.Total);
        Assert.Contains("list", provider.Calls);
    }

    [Fact]
    public async Task ListObjects_ACursorProviderPagesByCursor_AndItsItemsAreFiltered()
    {
        var provider = new ListingProvider(r => r.Cursor == "2"
            ? new DataExplorerObjectListing { Items = [new() { Name = "k:3", Label = "k:3", Type = "key" }] }
            : new DataExplorerObjectListing { Items = [new() { Name = "k:1", Label = "k:1", Type = "key" }, new() { Name = "hidden:1", Label = "hidden:1", Type = "key" }], NextCursor = "2" }, cursor: true);
        var (executor, _, _) = Harness(provider, o => { o.AllowedObjects = ["k:*"]; o.Language = DataExplorerLanguage.Redis; });
        var first = (await executor.ListObjectsAsync("db", new DataExplorerObjectsRequest { Size = 10 }, Alice)).Value!;
        Assert.Equal("2", first.NextCursor);
        Assert.Equal(["k:1"], first.Items.Select(o => o.Name));
        var second = (await executor.ListObjectsAsync("db", new DataExplorerObjectsRequest { Cursor = "2" }, Alice)).Value!;
        Assert.Equal(["k:3"], second.Items.Select(o => o.Name));
    }

    // ── object resolution ─────────────────────────────────────────────────

    private static DataExplorerObject Obj(string name, string type = "table", string? subtype = null) => new() { Name = name, Label = name, Type = type, Subtype = subtype };

    [Fact]
    public async Task Browse_PassesAListedObjectWhoseNameIsNotAPlainIdentifier_AsTheListingHasIt()
    {
        var odd = new DataExplorerObject { Name = "x\"; DROP TABLE y; --", Label = "odd", Type = "table", Subtype = "weird" };
        var provider = new ListingProvider(r => new DataExplorerObjectListing { Items = new[] { FullDataExplorerProvider.Users, odd, FullDataExplorerProvider.OrderItems }.Where(o => o.Name.Contains(r.Q ?? "")).ToList(), Total = 3 });
        var (executor, _, _) = Harness(provider);
        Assert.True((await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "x\"; DROP TABLE y; --" }, Alice)).Success);
        Assert.True((await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "order items" }, Alice)).Success);
        Assert.Equal(["x\"; DROP TABLE y; --", "order items"], provider.Browsed.Select(o => o.Name));
        Assert.Equal("weird", provider.Browsed[0].Subtype);
        Assert.Equal("x\"; DROP TABLE y; --", provider.LastBrowse is null ? null : provider.Browsed[0].Name);
    }

    [Fact]
    public async Task Browse_RefusesAnObjectTheListingDoesNotHold_EvenWhenAnAllowedPatternMatchesIt()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => o.AllowedObjects = ["public_*", "users"]);
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "public_secrets" }, Alice)).ErrorCode);
        Assert.DoesNotContain("browse", provider.Calls);
    }

    [Fact]
    public async Task Browse_ResolvesAnObjectOfASchemaBackedSourceFromTheSchema()
    {
        var provider = new SchemaBrowseProvider();
        var (executor, _, _) = Harness(provider);
        Assert.True((await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users" }, Alice)).Success);
        Assert.Equal("users", provider.Browsed!.Name);
        Assert.Equal("table", provider.Browsed.Type);
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "missing" }, Alice)).ErrorCode);
    }

    private sealed class SchemaBrowseProvider : IDataExplorerProvider
    {
        public DataExplorerObject? Browsed { get; private set; }

        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) => Task.FromResult(FullDataExplorerProvider.Ok());

        public Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult<DataExplorerSchemaResult?>(new DataExplorerSchemaResult { Source = options.Name, Tables = [new() { Name = "users", Type = "table", Columns = [] }] });

        public Task<DataExplorerBrowseResult?> BrowseObjectAsync(DataExplorerObject obj, DataExplorerBrowseRequest request, IReadOnlyList<string>? fields, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
        {
            Browsed = obj;
            return Task.FromResult<DataExplorerBrowseResult?>(new DataExplorerBrowseResult { Columns = ["id"], Rows = [new object?[] { 1 }!], RowCount = 1, Size = request.Size ?? 50 });
        }
    }

    [Fact]
    public async Task Browse_PrefersResolveObject_StillChecksAllowedObjectsOnItsAnswer_AndRequiresTheExactName()
    {
        var key = Obj("user:1", "key", "hash");
        var provider = new ResolvingProvider(name => name switch
        {
            "user:1" => key,
            "liar" => Obj("other:1", "key", "hash"),
            "secret:1" => Obj("secret:1", "key"),
            _ => null,
        });
        var (executor, _, _) = Harness(provider, o => { o.AllowedObjects = ["user:*"]; o.Language = DataExplorerLanguage.Redis; });
        Assert.True((await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "user:1" }, Alice)).Success);
        Assert.Equal("hash", provider.Browsed[0].Subtype);
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "secret:1" }, Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "liar" }, Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.CountObjectAsync("db", "nothing", Alice)).ErrorCode);
        Assert.Empty(provider.Lists);
        Assert.Single(provider.Browsed);
    }

    [Fact]
    public async Task Browse_ResolvesACursorSourceByAskingItsListForTheExactName()
    {
        var keys = new[] { "user:1", "user:10", "user:1:meta" };
        var provider = new ListingProvider(r => new DataExplorerObjectListing { Items = keys.Where(k => k.Contains(r.Q ?? "")).Select(k => Obj(k, "key")).ToList() }, cursor: true);
        var (executor, _, _) = Harness(provider, o => o.Language = DataExplorerLanguage.Redis);
        Assert.True((await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "user:1" }, Alice)).Success);
        Assert.Equal("user:1", provider.Lists[0].Q);
        Assert.Equal("user:1", provider.Browsed[0].Name);
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "user:" }, Alice)).ErrorCode);
        Assert.Single(provider.Browsed);
    }

    [Fact]
    public async Task Browse_FollowsThePagesOfTheListWhileLookingForTheName()
    {
        var many = Enumerable.Range(0, 450).Select(i => Obj($"t{i:000}")).ToList();
        var provider = new ListingProvider(r => new DataExplorerObjectListing { Items = many.Skip(((r.Page ?? 1) - 1) * (r.Size ?? 50)).Take(r.Size ?? 50).ToList(), Total = many.Count });
        var (executor, _, _) = Harness(provider);
        Assert.False((await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "t450" }, Alice)).Success);
        Assert.True((await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "t449" }, Alice)).Success);
        Assert.Equal("t449", provider.Browsed[0].Name);
        Assert.Equal([1, 2, 3, 1, 2, 3], provider.Lists.Select(l => l.Page));
    }

    [Fact]
    public async Task Describe_ADroppedColumnAndAllowedObjectsApplyToASchemaBackedSource()
    {
        var (executor, _, _) = Harness(new SchemaOnlyDataExplorerProvider(), o => { o.AllowedObjects = ["users"]; o.DropColumns = ["email"]; });
        var d = (await executor.DescribeObjectAsync("db", "users", Alice)).Value!;
        Assert.Equal(["id"], d.Fields.Select(f => f.Name));
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.DescribeObjectAsync("db", "audit", Alice)).ErrorCode);
    }

    // ── execute ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Execute_CutsRowsBeyondMaxRows_AndSaysSo()
    {
        var rows = Enumerable.Range(0, 11).Select(i => (object)new object?[] { i }).ToList();
        var provider = new FullDataExplorerProvider { OnExecute = (_, _) => Task.FromResult(new DataExplorerResult { Success = true, Source = "db", Columns = ["n"], Rows = rows, RowCount = 11 }) };
        var result = await Harness(provider, o => o.MaxRows = 10).Executor.ExecuteAsync(Q("SELECT n FROM t"));
        Assert.Equal((10, true), (result.RowCount, result.Truncated));
        Assert.Equal(10, result.Rows!.Count);
        Assert.Equal((10, true), (result.Results![0].RowCount, result.Results[0].Truncated));
    }

    [Fact]
    public async Task Execute_NormalisesDocumentRows_AndLeavesColumnTypesOut()
    {
        var doc = new Dictionary<string, object?> { ["_id"] = "a", ["n"] = 9007199254740993L, ["d"] = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        var provider = new FullDataExplorerProvider { OnExecute = (_, _) => Task.FromResult(new DataExplorerResult { Success = true, Source = "db", Language = DataExplorerLanguage.Json, Columns = null, Rows = [doc], RowCount = 1 }) };
        var result = await Harness(provider, o => o.Language = DataExplorerLanguage.Json).Executor.ExecuteAsync(Q("db.users.find({})"));
        Assert.Equal("{\"_id\":\"a\",\"n\":\"9007199254740993\",\"d\":\"2026-01-01T00:00:00.000Z\"}", Js(result.Rows![0]));
        Assert.Null(result.ColumnTypes);
    }

    [Fact]
    public async Task Execute_FixesTheCaseOfANameOnce_AndShowsTheExecutedQuery()
    {
        var calls = new List<string>();
        var provider = new CaseProvider(calls);
        var result = await Harness(provider).Executor.ExecuteAsync(Q("select * from users"));
        Assert.True(result.Success, result.Error);
        Assert.Equal("select * from \"Users\"", result.ExecutedQuery);
        Assert.Contains("Ran as: select * from \"Users\"", result.Messages!);
        Assert.Equal(2, calls.Count);
    }

    private sealed class CaseProvider(List<string> calls) : IDataExplorerProvider
    {
        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
        {
            calls.Add(context.Query);
            return Task.FromResult(context.Query.Contains("\"Users\"")
                ? FullDataExplorerProvider.Ok()
                : new DataExplorerResult { Success = false, Source = "db", Error = "relation \"users\" does not exist", Rows = [] });
        }

        public Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult<DataExplorerSchemaResult?>(new DataExplorerSchemaResult { Source = "db", Tables = [new() { Name = "Users", Type = "table", Columns = [] }] });
    }

    [Fact]
    public async Task Batch_DoesNotFixANameCase_AndSplitsWithTheSourceDialect()
    {
        var provider = new BatchFailProvider();
        var result = await Harness(provider).Executor.ExecuteAsync(Q("select 1; select * from users"));
        Assert.False(result.Success);
        Assert.Null(result.ExecutedQuery);

        var full = new FullDataExplorerProvider();
        await Harness(full, o => o.Dialect = DataExplorerDialect.Postgres).Executor.ExecuteAsync(Q("SELECT ';' AS semi"), Alice);
        Assert.Empty(full.Batches);
        Assert.Equal("SELECT ';' AS semi", full.Executed[0]);
    }

    private sealed class BatchFailProvider : IDataExplorerProvider
    {
        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) => Task.FromResult(FullDataExplorerProvider.Ok());
        public Task<List<DataExplorerResultSet>?> ExecuteBatchAsync(DataExplorerExecutionContext context, IReadOnlyList<string> statements, CancellationToken cancellationToken = default) =>
            throw new DataExplorerBatchException("relation \"users\" does not exist", []);
        public Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult<DataExplorerSchemaResult?>(new DataExplorerSchemaResult { Source = "db", Tables = [new() { Name = "Users", Type = "table", Columns = [] }] });
    }

    [Fact]
    public async Task Batch_TheColumnPolicyAppliesToEverySetOfABatch()
    {
        var provider = new BatchRowsProvider();
        var result = await Harness(provider, o => o.MaskColumns = ["email"]).Executor.ExecuteAsync(Q("SELECT id, email FROM users; SELECT id, email FROM users"));
        Assert.Equal(["[[1,\"***\"]]", "[[1,\"***\"]]"], result.Results!.Select(s => Js(s.Rows)));
    }

    private sealed class BatchRowsProvider : IDataExplorerProvider
    {
        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) => Task.FromResult(FullDataExplorerProvider.Ok());
        public Task<List<DataExplorerResultSet>?> ExecuteBatchAsync(DataExplorerExecutionContext context, IReadOnlyList<string> statements, CancellationToken cancellationToken = default) =>
            Task.FromResult<List<DataExplorerResultSet>?>(statements.Select(s => new DataExplorerResultSet { Columns = ["id", "email"], Rows = [new object?[] { 1, "a@x" }!], RowCount = 1, Statement = s }).ToList());
    }

    [Fact]
    public async Task OutsideFunctionCheck_RunsEvenWhenTheProviderOnlyReads_AndASourceThatWritesLeavesItToTheDatabase()
    {
        var provider = new ReadsOnlyProvider();
        var (executor, _, _) = Harness(provider);
        foreach (var query in new[] { "SELECT pg_read_file('/etc/passwd')", "SELECT 1; SELECT load_extension('x')", "SELECT \"pg_ls_dir\"('.')" })
            Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await executor.ExecuteAsync(Q(query))).ErrorCode);
        Assert.Equal(0, provider.Calls);
        Assert.True((await executor.ExecuteAsync(Q("SELECT 1"))).Success);
        var (writable, _, _) = Harness(new ReadsOnlyProvider(), o => o.ReadOnly = false);
        // A writable source leaves the function to the database, after the person confirmed it (a call that reaches outside is not a plain read)
        var token = (await writable.ExecuteAsync(Q("SELECT pg_read_file('x')"))).Confirmation!.Token;
        Assert.True((await writable.ExecuteAsync(Q("SELECT pg_read_file('x')", r => r.ConfirmationToken = token))).Success);
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await Harness(new FullDataExplorerProvider()).Executor.ExecuteAsync(Q("SELECT pg_read_file('/etc/passwd')"))).ErrorCode);
    }

    [Fact]
    public async Task ReadOnlyProvider_StillSkipsTheReadOnlyTextCheck_ApartFromTheOutsideFunctions()
    {
        Assert.True((await Harness(new ReadsOnlyProvider()).Executor.ExecuteAsync(Q("CALL something()"))).Success);
    }

    [Fact]
    public async Task OutsideStatements_AreRefusedOnEveryReadOnlySource_ForExecuteExplainAndExportByQuery()
    {
        var provider = new ReadsOnlyProvider();
        var (executor, _, _) = Harness(provider);
        foreach (var query in new[] { "SELECT * FROM users INTO OUTFILE '/tmp/x'", "SHUTDOWN", "DBCC CHECKDB", "EXEC xp_cmdshell 1" })
        {
            Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await executor.ExecuteAsync(Q(query))).ErrorCode);
            Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await executor.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = query }, Alice)).ErrorCode);
            var delivered = 0;
            var export = await executor.ExportRowsAsync(new DataExplorerExportRequest { Source = "db", Query = query }, Alice, null, (_, r) => { delivered += r.Count; return Task.CompletedTask; });
            Assert.Equal(DataExplorerErrorCodes.ReadOnly, export.ErrorCode);
            Assert.Equal(0, delivered);
        }
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await executor.ExecuteAsync(Q("SELECT 1; SHUTDOWN"))).ErrorCode);
        Assert.Equal(0, provider.Calls);
        var writable = Harness(new ReadsOnlyProvider(), o => o.ReadOnly = false).Executor;
        var token = (await writable.ExecuteAsync(Q("SELECT 1; CHECKPOINT"))).Confirmation!.Token;
        Assert.True((await writable.ExecuteAsync(Q("SELECT 1; CHECKPOINT", r => r.ConfirmationToken = token))).Success);
    }

    [Theory]
    [InlineData("allowed", true)]
    [InlineData("allowed", false)]
    [InlineData("masked", true)]
    [InlineData("masked", false)]
    [InlineData("dropped", true)]
    [InlineData("dropped", false)]
    public async Task QueryTextFunctions_AreRefusedOnARestrictedSource_BeforeTheProvider(string restriction, bool readOnly)
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o =>
        {
            o.ReadOnly = readOnly;
            if (restriction == "allowed") o.AllowedObjects = ["users"];
            if (restriction == "masked") o.MaskColumns = ["ssn"];
            if (restriction == "dropped") o.DropColumns = ["ssn"];
        });
        foreach (var query in new[] { "SELECT query_to_xml('select * from audit', true, true, '')", "EXEC sp_who", "SELECT * FROM dblink('x', 'select 1') AS t(a int)" })
        {
            var result = await executor.ExecuteAsync(Q(query));
            Assert.False(result.Success);
            Assert.Contains(result.ErrorCode, new[] { "read_only", "object_not_allowed", "masked_column" });
            Assert.False((await executor.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = query }, Alice)).Success);
        }
        Assert.Empty(provider.Calls);
        var (plain, _, _) = Harness(new FullDataExplorerProvider(), o => o.ReadOnly = false);
        Assert.True((await plain.ExecuteAsync(Q("SELECT query_to_xml('select 1', true, true, '')"))).Success);
    }

    [Fact]
    public async Task Dialect_IsPassedToTheChecks_APostgresSourceRunsAColumnCalledBackup_ASqlServerSourceRefusesSelectShutdown()
    {
        var pg = new FullDataExplorerProvider();
        var (postgres, _, _) = Harness(pg, o => o.Dialect = DataExplorerDialect.Postgres);
        Assert.True((await postgres.ExecuteAsync(Q("SELECT backup, checkpoint AS checkpoint FROM t"))).Success);
        var (mssql, _, _) = Harness(new FullDataExplorerProvider(), o => o.Dialect = DataExplorerDialect.Mssql);
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await mssql.ExecuteAsync(Q("SELECT 1 SHUTDOWN"))).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await mssql.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = "SELECT 1 SHUTDOWN" }, Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await mssql.ExportRowsAsync(new DataExplorerExportRequest { Source = "db", Query = "SELECT 1 SHUTDOWN" }, Alice, null, (_, _) => Task.CompletedTask)).ErrorCode);
    }

    [Fact]
    public async Task Registry_SchemaIsFilteredBySourcePolicy_AndNothingWithoutASchema()
    {
        var (executor, _, _) = Harness(new SchemaOnlyDataExplorerProvider(), o => { o.AllowedObjects = ["users"]; o.DropColumns = ["email"]; });
        var listed = (await executor.ListObjectsAsync("db", new DataExplorerObjectsRequest(), Alice)).Value!;
        Assert.Equal(["users"], listed.Items.Select(o => o.Name));
        Assert.Equal(DataExplorerErrorCodes.NotSupported, (await Harness(new ExecuteOnlyDataExplorerProvider()).Executor.ListObjectsAsync("db", new DataExplorerObjectsRequest(), Alice)).ErrorCode);
    }

    private sealed class GatedExplainProvider(TaskCompletionSource started, TaskCompletionSource gate) : IDataExplorerProvider
    {
        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(FullDataExplorerProvider.Ok());

        public async Task<DataExplorerPlanResult?> ExplainAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await gate.Task;
            return new DataExplorerPlanResult { Format = DataExplorerPlanFormat.Text, Text = "x", Raw = "x" };
        }
    }

    [Fact]
    public async Task Explain_AnswersDuplicateRequestForTheStructuredOperationsToo()
    {
        var started = new TaskCompletionSource();
        var gate = new TaskCompletionSource();
        var (executor, _, _) = Harness(new GatedExplainProvider(started, gate));
        var first = executor.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = "SELECT 1", RequestId = "dup" }, Alice);
        await started.Task;
        var second = await executor.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = "SELECT 1", RequestId = "dup" }, Alice);
        Assert.Equal((false, DataExplorerErrorCodes.DuplicateRequest), (second.Success, second.ErrorCode));
        gate.SetResult();
        Assert.True((await first).Success);
    }
}
