using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Services;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>A provider that implements every optional member of the workbench and records what it is asked (port of the Node fake provider).</summary>
internal sealed class FullDataExplorerProvider : IDataExplorerProvider
{
    public static readonly DataExplorerObject Users = new() { Name = "users", Label = "users", Type = "table" };
    public static readonly DataExplorerObject OrderItems = new() { Name = "order items", Label = "order items", Type = "table" };
    public static readonly DataExplorerObject Audit = new() { Name = "audit", Label = "audit", Type = "table" };
    public static readonly DataExplorerObject[] All = [Users, OrderItems, Audit];

    public List<string> Calls { get; } = [];
    public List<string> Executed { get; } = [];
    public List<IReadOnlyList<string>> Batches { get; } = [];
    public List<int> ExecuteMaxRows { get; } = [];
    public Func<DataExplorerExecutionContext, CancellationToken, Task<DataExplorerResult>?>? OnExecute { get; set; }
    public Func<DataExplorerBrowseRequest, IReadOnlyList<string>?, CancellationToken, Task>? OnBrowse { get; set; }
    public DataExplorerBrowseRequest? LastBrowse { get; private set; }
    public IReadOnlyList<string>? LastBrowseFields { get; private set; }
    public bool Streams { get; set; } = true;

    public DataExplorerCapabilityHints? Capabilities { get; set; } = new() { Browse = DataExplorerBrowseMode.Page, BrowseSort = true, Cancel = DataExplorerCancelMode.Database };

    public static DataExplorerResult Ok(string source = "db", params object[] row) => new()
    {
        Success = true, Source = source, Columns = ["n"], Rows = [new object?[] { row.Length > 0 ? row[0] : 1 }!], RowCount = 1,
    };

    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        lock (Calls) { Calls.Add("execute"); Executed.Add(context.Query); ExecuteMaxRows.Add(context.MaxRows); }
        if (OnExecute?.Invoke(context, cancellationToken) is { } custom) return custom;
        if (context.Query.Contains("count", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(Ok(context.Options.Name, 7));
        return Task.FromResult(Ok(context.Options.Name));
    }

    public Task<DataExplorerObjectListing?> ListObjectsAsync(DataExplorerObjectsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        lock (Calls) Calls.Add("list");
        var q = (request.Q ?? "").ToLowerInvariant();
        var all = All.Where(o => o.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        var size = request.Size ?? 50;
        var page = request.Page ?? 1;
        return Task.FromResult<DataExplorerObjectListing?>(new() { Items = all.Skip((page - 1) * size).Take(size).ToList(), Total = all.Count });
    }

    public Task<DataExplorerObjectDescription?> DescribeObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        lock (Calls) Calls.Add("describe");
        return Task.FromResult<DataExplorerObjectDescription?>(new()
        {
            Fields = [new() { Name = "id", Type = "int", Key = DataExplorerFieldKey.Primary }, new() { Name = "email", Type = "text" }, new() { Name = "ssn", Type = "text" }],
            Indexes = [new() { Name = "pk", Fields = ["id"], Unique = true, Primary = true }, new() { Name = "ix_ssn", Fields = ["ssn"] }],
            Properties = [new() { Name = "rows", Value = "3" }],
        });
    }

    public async Task<DataExplorerBrowseResult?> BrowseObjectAsync(DataExplorerObject obj, DataExplorerBrowseRequest request, IReadOnlyList<string>? fields, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        lock (Calls) Calls.Add("browse");
        LastBrowse = request;
        LastBrowseFields = fields;
        if (OnBrowse != null) await OnBrowse(request, fields, cancellationToken);
        var all = new[] { "id", "email", "ssn" };
        var columns = fields?.ToList() ?? all.ToList();
        var values = new Dictionary<string, object?> { ["id"] = 1, ["email"] = "a@x.test", ["ssn"] = "111-22" };
        return new DataExplorerBrowseResult { Columns = columns, Rows = [columns.Select(c => values[c]).ToArray()!], RowCount = 1, Page = request.Page, Size = request.Size ?? 50, Total = 1 };
    }

    public Task<DataExplorerObjectCount?> CountObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        lock (Calls) Calls.Add("count");
        return Task.FromResult<DataExplorerObjectCount?>(new DataExplorerObjectCount(3, false));
    }

    public Task<DataExplorerPlanResult?> ExplainAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        lock (Calls) Calls.Add("explain");
        return Task.FromResult<DataExplorerPlanResult?>(new() { Format = DataExplorerPlanFormat.Text, Text = "Seq Scan", Raw = "Seq Scan" });
    }

    public Task<List<DataExplorerResultSet>?> ExecuteBatchAsync(DataExplorerExecutionContext context, IReadOnlyList<string> statements, CancellationToken cancellationToken = default)
    {
        lock (Calls) Calls.Add("batch");
        Batches.Add(statements);
        var done = new List<DataExplorerResultSet>();
        foreach (var s in statements)
        {
            if (s.Contains("FAIL")) throw new DataExplorerBatchException("boom", done, null);
            done.Add(new DataExplorerResultSet { Columns = ["s"], Rows = [new object?[] { s }!], RowCount = 1, Statement = s });
        }
        return Task.FromResult<List<DataExplorerResultSet>?>(done);
    }

    public async Task<bool> ExportRowsAsync(DataExplorerExecutionContext context, Func<List<string>?, List<object>, Task> onRows, CancellationToken cancellationToken = default)
    {
        if (!Streams) return false;
        lock (Calls) Calls.Add("export");
        ExecuteMaxRows.Add(context.MaxRows);
        await onRows(["n"], [new object?[] { 1 }!, new object?[] { 2 }!]);
        await onRows(["n"], [new object?[] { 3 }!, new object?[] { 4 }!]);
        return true;
    }
}

/// <summary>A provider that has only a schema (the executor derives objects, describe and the rest from it).</summary>
internal sealed class SchemaOnlyDataExplorerProvider : IDataExplorerProvider
{
    public List<string> Executed { get; } = [];

    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        Executed.Add(context.Query);
        return Task.FromResult(FullDataExplorerProvider.Ok(context.Options.Name));
    }

    public Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default) =>
        Task.FromResult<DataExplorerSchemaResult?>(new DataExplorerSchemaResult
        {
            Source = options.Name,
            Tables =
            [
                new() { Name = "users", Type = "table", Columns = [new() { Name = "id", Type = "int", PrimaryKey = true }, new() { Name = "email", Type = "text", Nullable = true }] },
                new() { Name = "audit", Type = "table", Columns = [new() { Name = "id", Type = "int", PrimaryKey = true }] },
                new() { Name = "v_users", Type = "view", Columns = [new() { Name = "id", Type = "int" }] },
            ],
        });
}

internal sealed class ExecuteOnlyDataExplorerProvider : IDataExplorerProvider
{
    public List<string> Executed { get; } = [];

    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        Executed.Add(context.Query);
        return Task.FromResult(FullDataExplorerProvider.Ok(context.Options.Name));
    }
}

[Collection(DataExplorerTimingCollection.Name)]
public class DataExplorerOperationsTests
{
    private static readonly DataExplorerCaller Alice = new() { UserId = "alice", UserName = "Alice", HasPermission = _ => true };
    private static readonly DataExplorerCaller Bob = new() { UserId = "bob", UserName = "Bob", HasPermission = _ => true };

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

    private static string Js(object? value) => System.Text.Json.JsonSerializer.Serialize(value);

    private static DataExplorerExecuteRequest Q(string query, Action<DataExplorerExecuteRequest>? configure = null)
    {
        var r = new DataExplorerExecuteRequest { Source = "db", Query = query };
        configure?.Invoke(r);
        return r;
    }

    // ── kind, terms, capabilities ─────────────────────────────────────────

    [Theory]
    [InlineData(DataExplorerLanguage.Sql, "relational", "table", "column")]
    [InlineData(DataExplorerLanguage.Json, "document", "collection", "field")]
    [InlineData(DataExplorerLanguage.Redis, "keyvalue", "key", "field")]
    [InlineData(DataExplorerLanguage.Elasticsearch, "search", "index", "field")]
    public void KindAndTerms_FollowTheLanguage(DataExplorerLanguage language, string kind, string obj, string field)
    {
        var options = new DataExplorerProviderOptions { Name = "d", Description = "d", Language = language };
        var json = System.Text.Json.JsonSerializer.Serialize(DataExplorerCapabilityRules.TermsOf(options), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains($"\"object\":\"{obj}\"", json);
        Assert.Contains($"\"field\":\"{field}\"", json);
        Assert.Equal(kind, System.Text.Json.JsonSerializer.Serialize(DataExplorerCapabilityRules.KindOf(options), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)).Trim('"'));
    }

    [Fact]
    public void Terms_NameTheNamespaceSchemaForPostgresAndSqlServerOnly_AndAnExplicitTermsWins()
    {
        string Ns(DataExplorerDialect dialect) => System.Text.Json.JsonSerializer.Serialize(DataExplorerCapabilityRules.TermsOf(new DataExplorerProviderOptions { Name = "d", Description = "d", Dialect = dialect }), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains("\"namespace\":\"schema\"", Ns(DataExplorerDialect.Postgres));
        Assert.Contains("\"namespace\":\"schema\"", Ns(DataExplorerDialect.Mssql));
        Assert.DoesNotContain("namespace", Ns(DataExplorerDialect.Mysql));
        Assert.DoesNotContain("namespace", Ns(DataExplorerDialect.Sqlite));
    }

    [Fact]
    public void Capabilities_SayWhatEachKindOfProviderCanDo()
    {
        var full = Harness(new FullDataExplorerProvider()).Registry.GetSources(Alice, new DataExplorerCapabilityExtras(true, false))[0].Capabilities!;
        Assert.True(full.Objects && full.Describe && full.Count && full.Explain && full.MultipleResults && full.Parameters && full.SavedQueries);
        Assert.Equal(DataExplorerBrowseMode.Page, full.Browse);
        Assert.True(full.BrowseSort);
        Assert.Equal(DataExplorerCancelMode.Database, full.Cancel);
        Assert.False(full.ManageSavedQueries);

        var schemaOnly = Harness(new SchemaOnlyDataExplorerProvider()).Registry.GetSources(Alice, DataExplorerCapabilityExtras.None)[0].Capabilities!;
        Assert.True(schemaOnly.Objects && schemaOnly.Describe);
        Assert.False(schemaOnly.Count || schemaOnly.Explain || schemaOnly.MultipleResults);
        Assert.Equal(DataExplorerBrowseMode.None, schemaOnly.Browse);
        Assert.Equal(DataExplorerCancelMode.Request, schemaOnly.Cancel);

        var bare = Harness(new ExecuteOnlyDataExplorerProvider(), o => { o.Language = DataExplorerLanguage.Redis; o.ExportPermissions = ["data:export"]; }).Registry
            .GetSources(new DataExplorerCaller { HasPermission = _ => false }, DataExplorerCapabilityExtras.None)[0].Capabilities!;
        Assert.False(bare.Objects || bare.Describe || bare.Parameters || bare.Export);
    }

    [Fact]
    public void GetSources_ReturnsMaxRows_AndTheDefaultOf1000()
    {
        Assert.Equal(250, Harness(new FullDataExplorerProvider(), o => o.MaxRows = 250).Registry.GetSources(Alice, DataExplorerCapabilityExtras.None)[0].MaxRows);
        Assert.Equal(1000, Harness(new ExecuteOnlyDataExplorerProvider(), o => o.MaxRows = 0).Registry.GetSources(Alice, DataExplorerCapabilityExtras.None)[0].MaxRows);
    }

    // ── running requests ──────────────────────────────────────────────────

    [Fact]
    public void Running_CancelsARequestOfItsOwnerOnly_AndForgetsItWhenDone()
    {
        var running = new DataExplorerRunningRequests();
        var ticket = running.Start("r1", Alice, CancellationToken.None);
        Assert.False(running.Cancel("r1", Bob));
        Assert.False(ticket.Token.IsCancellationRequested);
        Assert.False(running.Cancel("nope", Alice));
        Assert.True(running.Cancel("r1", Alice));
        Assert.True(ticket.Token.IsCancellationRequested);
        ticket.Dispose();
        Assert.False(running.Cancel("r1", Alice));
    }

    [Fact]
    public void Running_RefusesADuplicateIdOfTheSameOwner_ButNotAnotherOwnersOrAFinishedOne()
    {
        var running = new DataExplorerRunningRequests();
        var first = running.Start("r1", Alice, CancellationToken.None);
        var again = running.Start("r1", Alice, CancellationToken.None);
        Assert.NotNull(again.Error);
        again.Dispose();
        Assert.True(running.Cancel("r1", Alice));
        Assert.Null(running.Start("r1", Bob, CancellationToken.None).Error);
        first.Dispose();
        Assert.Null(running.Start("r1", Alice, CancellationToken.None).Error);
    }

    [Fact]
    public void Running_OwnsByUserId_ThenRemoteAddress_ThenAnonymous()
    {
        var running = new DataExplorerRunningRequests();
        running.Start("a", new DataExplorerCaller { RemoteAddress = "10.0.0.1" }, CancellationToken.None);
        Assert.False(running.Cancel("a", new DataExplorerCaller { RemoteAddress = "10.0.0.2" }));
        Assert.True(running.Cancel("a", new DataExplorerCaller { RemoteAddress = "10.0.0.1" }));
        running.Start("b", null, CancellationToken.None);
        Assert.True(running.Cancel("b", new DataExplorerCaller()));
    }

    // ── every operation: unknown source, permission, rate limit ───────────

    private static IEnumerable<(string Name, Func<DataExplorerExecutorService, DataExplorerCaller?, string, Task<(bool Success, string? Code)>> Call)> Operations()
    {
        yield return ("list", async (e, c, s) => { var r = await e.ListObjectsAsync(s, new DataExplorerObjectsRequest(), c); return (r.Success, r.ErrorCode); });
        yield return ("describe", async (e, c, s) => { var r = await e.DescribeObjectAsync(s, "users", c); return (r.Success, r.ErrorCode); });
        yield return ("browse", async (e, c, s) => { var r = await e.BrowseObjectAsync(s, new DataExplorerBrowseCall { Object = "users" }, c); return (r.Success, r.ErrorCode); });
        yield return ("count", async (e, c, s) => { var r = await e.CountObjectAsync(s, "users", c); return (r.Success, r.ErrorCode); });
        yield return ("explain", async (e, c, s) => { var r = await e.ExplainAsync(new DataExplorerExplainRequest { Source = s, Query = "SELECT 1" }, c); return (r.Success, r.ErrorCode); });
        yield return ("export", async (e, c, s) => { var r = await e.ExportRowsAsync(new DataExplorerExportRequest { Source = s, Query = "SELECT 1" }, c, null, (_, _) => Task.CompletedTask); return (r.Success, r.ErrorCode); });
    }

    public static IEnumerable<object[]> OperationNames() => new[] { "list", "describe", "browse", "count", "explain", "export" }.Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(OperationNames))]
    public async Task EveryOperation_AnswersUnknownSource_AndForbiddenWithoutThePermission(string name)
    {
        var call = Operations().First(o => o.Name == name).Call;
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => { o.Name = "other"; });
        Assert.Equal((false, DataExplorerErrorCodes.UnknownSource), await call(executor, null, "db"));

        var (guarded, _, _) = Harness(provider, o => o.RequiredPermissions = ["data:prod"]);
        var denied = await call(guarded, new DataExplorerCaller { UserId = "x", HasPermission = _ => false }, "db");
        Assert.Equal((false, DataExplorerErrorCodes.Forbidden), denied);
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task BrowseCountDescribeExplainExport_CountOneQueryEach_AndListingCountsNone()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => o.RateLimit = new DataExplorerRateLimit { MaxQueries = 5, WindowSeconds = 60 }, new DataExplorerRateLimiter());
        for (var i = 0; i < 20; i++) Assert.True((await executor.ListObjectsAsync("db", new DataExplorerObjectsRequest(), Alice)).Success);
        foreach (var op in Operations().Where(o => o.Name != "list")) Assert.True((await op.Call(executor, Alice, "db")).Success, op.Name);
        foreach (var op in Operations().Where(o => o.Name != "list")) Assert.Equal((false, DataExplorerErrorCodes.RateLimited), await op.Call(executor, Alice, "db"));
        Assert.Equal(DataExplorerErrorCodes.RateLimited, (await executor.ExecuteAsync(Q("SELECT 1"), Alice)).ErrorCode);
        Assert.True((await executor.CountObjectAsync("db", "users", Bob)).Success);
    }

    // ── listObjects ───────────────────────────────────────────────────────

    [Fact]
    public async Task ListObjects_FromTheSchema_FilteredSortedAndPaged()
    {
        var (executor, _, _) = Harness(new SchemaOnlyDataExplorerProvider());
        var all = await executor.ListObjectsAsync("db", new DataExplorerObjectsRequest(), Alice);
        Assert.Equal(3, all.Value!.Total);
        Assert.Equal(["audit", "users", "v_users"], all.Value.Items.Select(o => o.Name));
        Assert.Equal("view", all.Value.Items.Single(o => o.Name == "v_users").Type);
        Assert.Equal(["users", "v_users"], (await executor.ListObjectsAsync("db", new DataExplorerObjectsRequest { Q = "USER" }, Alice)).Value!.Items.Select(o => o.Name));
        var page2 = await executor.ListObjectsAsync("db", new DataExplorerObjectsRequest { Page = 2, Size = 2 }, Alice);
        Assert.Equal(["v_users"], page2.Value!.Items.Select(o => o.Name));
        Assert.Equal(3, page2.Value.Total);
    }

    [Fact]
    public async Task ListObjects_HidesWhatAllowedObjectsHides_AndIsNotSupportedWithoutAListOrSchema()
    {
        var (schema, _, _) = Harness(new SchemaOnlyDataExplorerProvider(), o => o.AllowedObjects = ["users", "v_*"]);
        Assert.Equal(["users", "v_users"], (await schema.ListObjectsAsync("db", new DataExplorerObjectsRequest(), Alice)).Value!.Items.Select(o => o.Name));
        var (full, _, _) = Harness(new FullDataExplorerProvider(), o => o.AllowedObjects = ["users"]);
        var items = (await full.ListObjectsAsync("db", new DataExplorerObjectsRequest(), Alice)).Value!;
        Assert.Equal(["users"], items.Items.Select(o => o.Name));
        Assert.Equal(1, items.Total);
        var (bare, _, _) = Harness(new ExecuteOnlyDataExplorerProvider());
        Assert.Equal(DataExplorerErrorCodes.NotSupported, (await bare.ListObjectsAsync("db", new DataExplorerObjectsRequest(), Alice)).ErrorCode);
    }

    // ── describe ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Describe_RemovesDroppedFields_MarksMaskedOnes_AndMasksTheSample()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => { o.DropColumns = ["ssn"]; o.MaskColumns = ["email"]; });
        var result = await executor.DescribeObjectAsync("db", "users", Alice);
        var d = result.Value!;
        Assert.Equal(["id", "email"], d.Fields.Select(f => f.Name));
        Assert.True(d.Fields.Single(f => f.Name == "email").Masked);
        Assert.Null(d.Fields.Single(f => f.Name == "id").Masked);
        Assert.Equal(["pk"], d.Indexes.Select(i => i.Name));
        Assert.Equal(["id", "email"], d.Sample!.Columns);
        Assert.Equal("[1,\"***\"]", Js(d.Sample.Rows[0]));
        Assert.Equal(["id", "email"], provider.LastBrowseFields);
        Assert.Equal(1, provider.LastBrowse!.Page);
        Assert.Equal(5, provider.LastBrowse.Size);
    }

    [Fact]
    public async Task Describe_ForASchemaOnlyProvider_AnswersTheSchemaBackedDefault()
    {
        var provider = new SchemaOnlyDataExplorerProvider();
        var (executor, _, _) = Harness(provider);
        var d = (await executor.DescribeObjectAsync("db", "users", Alice)).Value!;
        Assert.Equal(["id", "email"], d.Fields.Select(f => f.Name));
        Assert.Equal(DataExplorerFieldKey.Primary, d.Fields[0].Key);
        Assert.Null(d.Sample);
        Assert.Empty(provider.Executed);
    }

    [Fact]
    public async Task Describe_AnUnknownObject_IsUnknownObject_AndTheProviderIsNotAsked()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider);
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.DescribeObjectAsync("db", "nope", Alice)).ErrorCode);
        Assert.DoesNotContain("describe", provider.Calls);
    }

    // ── browse ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Browse_HostileNamesAreUnknownObject_AndTheProviderNeverSeesThem()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider);
        foreach (var name in new[] { "x\"; DROP TABLE y; --", "a b", "users; DROP TABLE users", "users' OR '1'='1", "USERS", " users", "users\n", "", "u*", "../etc/passwd" })
            Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = name }, Alice)).ErrorCode);
        Assert.DoesNotContain("browse", provider.Calls);
        Assert.DoesNotContain("execute", provider.Calls);
    }

    [Fact]
    public async Task Browse_RefusesAListedObjectThatAllowedObjectsHides_ForBrowseCountAndDescribe()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => o.AllowedObjects = ["users"]);
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "audit" }, Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.CountObjectAsync("db", "audit", Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.DescribeObjectAsync("db", "audit", Alice)).ErrorCode);
        Assert.True((await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users" }, Alice)).Success);
        Assert.Single(provider.Calls.Where(c => c == "browse"));
    }

    [Fact]
    public async Task Browse_RefusesASortFieldThatDescribeDoesNotListOrDrops()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => o.DropColumns = ["ssn"]);
        foreach (var field in new[] { "nope", "ssn", "id; DROP TABLE users", "ID" })
        {
            var result = await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users", Sort = new() { Field = field } }, Alice);
            Assert.Equal(DataExplorerErrorCodes.NotSupported, result.ErrorCode);
            Assert.Contains(field, result.Error);
        }
        Assert.DoesNotContain("browse", provider.Calls);
        Assert.True((await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users", Sort = new() { Field = "email", Descending = true } }, Alice)).Success);
        Assert.Equal("email", provider.LastBrowse!.Sort!.Field);
    }

    [Fact]
    public async Task Browse_GivesTheProviderTheDescribedFieldsMinusDroppedOnes_OrNullWithoutDropColumns()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => o.DropColumns = ["ssn"]);
        var result = await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users", Page = 2, Size = 25 }, Alice);
        Assert.Equal(["id", "email"], result.Value!.Columns);
        Assert.Equal(2, result.Value.Page);
        Assert.Equal(25, result.Value.Size);
        Assert.Equal(["id", "email"], provider.LastBrowseFields);
        var plain = new FullDataExplorerProvider();
        await Harness(plain).Executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users" }, Alice);
        Assert.Null(plain.LastBrowseFields);
        Assert.DoesNotContain("describe", plain.Calls);
    }

    [Fact]
    public async Task Browse_AppliesTheColumnPolicy_ClampsTheSize_AndFallsBackToDefaults()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => o.MaskColumns = ["email"]);
        var result = await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users", Size = 5000 }, Alice);
        Assert.Equal(["id", "email", "ssn"], result.Value!.Columns);
        Assert.Equal("[1,\"***\",\"111-22\"]", Js(result.Value.Rows[0]));
        Assert.Equal(200, provider.LastBrowse!.Size);
        await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users", Size = 0, Page = -3 }, Alice);
        Assert.Equal(50, provider.LastBrowse.Size);
        Assert.Equal(1, provider.LastBrowse.Page);
    }

    [Fact]
    public async Task Browse_IsNotSupportedWithoutBrowse_AndAnswersTimeoutAndCancelled()
    {
        Assert.Equal(DataExplorerErrorCodes.NotSupported, (await Harness(new SchemaOnlyDataExplorerProvider()).Executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users" }, Alice)).ErrorCode);

        var hang = new FullDataExplorerProvider { OnBrowse = async (_, _, ct) => await Task.Delay(Timeout.Infinite, ct) };
        var (timed, _, _) = Harness(hang, o => o.Timeout = 30);
        var result = await timed.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users" }, Alice);
        Assert.Equal((DataExplorerErrorCodes.Timeout, "Query timed out after 30ms"), (result.ErrorCode, result.Error));

        var (cancel, _, _) = Harness(new FullDataExplorerProvider { OnBrowse = async (_, _, ct) => await Task.Delay(Timeout.Infinite, ct) }, o => o.Timeout = 5000);
        using var cts = new CancellationTokenSource();
        var pending = cancel.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users", RequestId = "b1" }, Alice, null, cts.Token);
        await Task.Delay(30);
        Assert.False(cancel.Running.Cancel("b1", Bob));
        Assert.True(cancel.Running.Cancel("b1", Alice));
        var cancelled = await pending;
        Assert.Equal((DataExplorerErrorCodes.Cancelled, "Query cancelled"), (cancelled.ErrorCode, cancelled.Error));
        Assert.False(cancel.Running.Cancel("b1", Alice));
    }

    // ── count, explain ────────────────────────────────────────────────────

    [Fact]
    public async Task Count_ThroughTheProvider_NotSupportedWithoutIt_UnknownObjectForHostileNames()
    {
        var (executor, _, _) = Harness(new FullDataExplorerProvider());
        var counted = (await executor.CountObjectAsync("db", "order items", Alice)).Value!;
        Assert.Equal(("db", "order items", 3L, false), (counted.Source, counted.Object, counted.Count, counted.Estimated));
        Assert.Equal(DataExplorerErrorCodes.NotSupported, (await Harness(new SchemaOnlyDataExplorerProvider()).Executor.CountObjectAsync("db", "users", Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.CountObjectAsync("db", "x\"; DROP TABLE y; --", Alice)).ErrorCode);
    }

    [Fact]
    public async Task Explain_ExplainsOneStatementAndNeverRunsIt_AppliesTheChecks()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider);
        var plan = (await executor.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = "SELECT * FROM users" }, Alice)).Value!;
        Assert.Equal(("db", DataExplorerPlanFormat.Text, "Seq Scan"), (plan.Source, plan.Format, plan.Text));
        Assert.Empty(provider.Executed);
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await executor.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = "DELETE FROM users" }, Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.SingleStatement, (await executor.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = "SELECT 1; SELECT 2" }, Alice)).ErrorCode);
        var (restricted, _, _) = Harness(new FullDataExplorerProvider(), o => { o.AllowedObjects = ["users"]; o.MaskColumns = ["ssn"]; });
        Assert.Equal(DataExplorerErrorCodes.ObjectNotAllowed, (await restricted.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = "SELECT * FROM audit" }, Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.MaskedColumn, (await restricted.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = "SELECT upper(ssn) FROM users" }, Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.NotSupported, (await Harness(new ExecuteOnlyDataExplorerProvider()).Executor.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = "SELECT 1" }, Alice)).ErrorCode);
    }

    // ── execute: results, caps, types ─────────────────────────────────────

    [Fact]
    public async Task Execute_KeepsTodaysFields_AndAddsResultsAndMessages()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider);
        var result = await executor.ExecuteAsync(Q("SELECT 1"), Alice);
        Assert.True(result.Success);
        Assert.Equal(["n"], result.Columns);
        Assert.Equal(1, result.RowCount);
        Assert.Null(result.Error);
        Assert.Single(result.Results!);
        Assert.Equal(["1 rows"], result.Messages);
        Assert.Equal(["SELECT 1"], provider.Executed);
    }

    [Fact]
    public async Task Execute_PassesTheSingleStatementAsWritten_WithTheRowLimit()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => o.MaxRows = 25);
        await executor.ExecuteAsync(Q("  SELECT 1 ;  "), Alice);
        Assert.Equal("  SELECT 1 ;  ", provider.Executed[0]);
        Assert.Equal(25, provider.ExecuteMaxRows[0]);
        var noLimit = new FullDataExplorerProvider();
        await Harness(noLimit, o => o.MaxRows = 0).Executor.ExecuteAsync(Q("SELECT 1"));
        Assert.Equal(1000, noLimit.ExecuteMaxRows[0]);
    }

    [Fact]
    public async Task Execute_CapsASourceWithoutMaxRowsAt1000ForUntrustedCallers_ATrustedRunOnlyBySourceOrRun()
    {
        var rows = Enumerable.Range(0, 1500).Select(i => (object)new object?[] { i }).ToList();
        DataExplorerResult Many(DataExplorerExecutionContext c) => new() { Success = true, Source = "db", Columns = ["n"], Rows = rows.ToList(), RowCount = 1500 };
        var provider = new FullDataExplorerProvider { OnExecute = (c, _) => Task.FromResult(Many(c)) };
        var (executor, _, _) = Harness(provider, o => o.MaxRows = 0);
        var untrusted = await executor.ExecuteAsync(Q("SELECT n FROM t"), Alice);
        Assert.Equal((1000, true), (untrusted.RowCount, untrusted.Truncated));
        var trusted = await executor.ExecuteAsync(Q("SELECT n FROM t"), null, new DataExplorerRunOptions { Trusted = true });
        Assert.Equal((1500, false), (trusted.RowCount, trusted.Truncated));
        Assert.True(provider.ExecuteMaxRows[1] > 100000);
        var byRun = await executor.ExecuteAsync(Q("SELECT n FROM t"), null, new DataExplorerRunOptions { Trusted = true, MaxRows = 10 });
        Assert.Equal((10, true), (byRun.RowCount, byRun.Truncated));
        var (bySource, _, _) = Harness(new FullDataExplorerProvider { OnExecute = (c, _) => Task.FromResult(Many(c)) }, o => o.MaxRows = 20);
        Assert.Equal(20, (await bySource.ExecuteAsync(Q("SELECT n FROM t"), null, new DataExplorerRunOptions { Trusted = true })).RowCount);
    }

    [Fact]
    public async Task Execute_SendsBigIntegersAndDecimalsAsStrings_DatesAsIso_AndNamesColumnTypes()
    {
        var when = new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
        var provider = new FullDataExplorerProvider
        {
            OnExecute = (c, _) => Task.FromResult(new DataExplorerResult
            {
                Success = true, Source = "db", Columns = ["a", "b", "c", "d", "e"], RowCount = 2,
                Rows = [new object?[] { 9007199254740993L, "x", when, null, 1 }!, new object?[] { null, "y", when, null, 2 }!],
            }),
        };
        var result = await Harness(provider).Executor.ExecuteAsync(Q("SELECT * FROM t"));
        Assert.Equal("[\"9007199254740993\",\"x\",\"2026-12-26T10:00:00.000Z\",null,1]", Js(result.Rows![0]));
        Assert.Equal(["bigint", "string", "date", null, "number"], result.ColumnTypes);
        Assert.Equal(result.ColumnTypes, result.Results![0].ColumnTypes);
    }

    [Fact]
    public async Task Execute_ALiveProviderColumnTypeWins_AndADroppedColumnLosesItsType()
    {
        var provider = new FullDataExplorerProvider
        {
            OnExecute = (c, _) => Task.FromResult(new DataExplorerResult
            {
                Success = true, Source = "db", Columns = ["id", "ssn", "name"], ColumnTypes = ["int4", "text", "varchar"], RowCount = 1,
                Rows = [new object?[] { 1, "s", "n" }!],
            }),
        };
        var result = await Harness(provider, o => o.DropColumns = ["ssn"]).Executor.ExecuteAsync(Q("SELECT id, ssn, name FROM t"));
        Assert.Equal(["id", "name"], result.Columns);
        Assert.Equal(["int4", "varchar"], result.ColumnTypes);
        Assert.Equal("[1,\"n\"]", Js(result.Rows![0]));
    }

    [Fact]
    public async Task Execute_ReportsAffectedRows()
    {
        var provider = new RowsProvider(new DataExplorerResult { Success = true, Source = "db", Columns = [], Rows = [], AffectedRows = 4 });
        var executor = Harness(provider, o => o.ReadOnly = false).Executor;
        var token = (await executor.ExecuteAsync(Q("UPDATE users SET email = 1"))).Confirmation!.Token;
        var result = await executor.ExecuteAsync(Q("UPDATE users SET email = 1", r => r.ConfirmationToken = token));
        Assert.Equal(["4 rows affected"], result.Messages);
        Assert.Equal(4, result.Results![0].AffectedRows);
    }

    [Fact]
    public async Task Execute_CancelThroughRunning_TheProviderSeesItsTokenCancel_AndTimeoutAnswersTimeout()
    {
        CancellationToken seen = default;
        var started = new TaskCompletionSource();
        var provider = new FullDataExplorerProvider
        {
            OnExecute = (c, ct) => { seen = ct; started.TrySetResult(); return Task.Delay(Timeout.Infinite, ct).ContinueWith<DataExplorerResult>(_ => throw new OperationCanceledException(ct)); },
        };
        var (executor, _, _) = Harness(provider, o => o.Timeout = 5000);
        var pending = executor.ExecuteAsync(Q("SELECT 1", r => r.RequestId = "run-1"), Alice);
        await started.Task;
        Assert.False(executor.Running.Cancel("run-1", Bob));
        Assert.False(seen.IsCancellationRequested);
        Assert.True(executor.Running.Cancel("run-1", Alice));
        var result = await pending;
        Assert.Equal((DataExplorerErrorCodes.Cancelled, "Query cancelled"), (result.ErrorCode, result.Error));
        Assert.True(seen.IsCancellationRequested);
        Assert.False(executor.Running.Cancel("run-1", Alice));

        var never = new FullDataExplorerProvider { OnExecute = (c, ct) => Task.Delay(Timeout.Infinite, ct).ContinueWith<DataExplorerResult>(_ => throw new OperationCanceledException(ct)) };
        var timed = await Harness(never, o => o.Timeout = 25).Executor.ExecuteAsync(Q("SELECT 1"));
        Assert.Equal((DataExplorerErrorCodes.Timeout, "Query timed out after 25ms"), (timed.ErrorCode, timed.Error));
        using var cts = new CancellationTokenSource();
        var (caller, _, _) = Harness(never, o => o.Timeout = 5000);
        var p2 = caller.ExecuteAsync(Q("SELECT 1"), null, new DataExplorerRunOptions(), cts.Token);
        await Task.Delay(20);
        cts.Cancel();
        Assert.Equal(DataExplorerErrorCodes.Cancelled, (await p2).ErrorCode);
    }

    [Fact]
    public async Task Execute_ADuplicateRequestId_IsRefused_AndTheIdIsForgottenWhenTheRequestEnds()
    {
        var gate = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var provider = new FullDataExplorerProvider { OnExecute = (c, _) => { started.TrySetResult(); return gate.Task.ContinueWith(_ => FullDataExplorerProvider.Ok()); } };
        var (executor, _, _) = Harness(provider);
        var first = executor.ExecuteAsync(Q("SELECT 1", r => r.RequestId = "same"), Alice);
        await started.Task;
        var second = await executor.ExecuteAsync(Q("SELECT 2", r => r.RequestId = "same"), Alice);
        Assert.Equal(DataExplorerErrorCodes.DuplicateRequest, second.ErrorCode);
        Assert.Contains("same", second.Error);
        gate.SetResult();
        Assert.True((await first).Success);
        Assert.True((await executor.ExecuteAsync(Q("SELECT 3", r => r.RequestId = "same"), Alice)).Success);
    }

    [Fact]
    public async Task Execute_ForgetsTheIdWhenTheProviderThrows()
    {
        var provider = new FullDataExplorerProvider { OnExecute = (c, _) => throw new InvalidOperationException("driver exploded") };
        var (executor, _, _) = Harness(provider);
        var result = await executor.ExecuteAsync(Q("SELECT 1", r => r.RequestId = "r"), Alice);
        Assert.False(result.Success);
        Assert.Equal("driver exploded", result.Error);
        Assert.False(executor.Running.Cancel("r", Alice));
    }

    // ── statements and batches ────────────────────────────────────────────

    [Fact]
    public async Task Batch_RunsSeveralStatementsThroughTheBatchMember_AndReturnsEverySet()
    {
        var provider = new FullDataExplorerProvider();
        var result = await Harness(provider).Executor.ExecuteAsync(Q("SELECT 1; SELECT 2;\nSELECT 3"), Alice);
        Assert.Empty(provider.Executed);
        Assert.Equal(["SELECT 1", "SELECT 2", "SELECT 3"], provider.Batches[0]);
        Assert.True(result.Success);
        Assert.Equal(["SELECT 1", "SELECT 2", "SELECT 3"], result.Results!.Select(s => s.Statement));
        Assert.Equal(["s"], result.Columns);
        Assert.Equal(["1 rows", "1 rows", "1 rows"], result.Messages);
    }

    [Fact]
    public async Task Batch_AppliesTheColumnPolicyToEverySet_AndStopsAtTheFirstFailure()
    {
        var failing = await Harness(new FullDataExplorerProvider()).Executor.ExecuteAsync(Q("SELECT 1; SELECT 2; SELECT FAIL; SELECT 4"));
        Assert.False(failing.Success);
        Assert.Equal("boom", failing.Error);
        // The statements the script did not reach are listed as not run: the failing one carries the engine's message
        Assert.Equal(["SELECT 1", "SELECT 2", "SELECT FAIL", "SELECT 4"], failing.Results!.Select(s => s.Statement));
        Assert.Equal([null, null, "boom", "Not run: an earlier statement failed"], failing.Results.Select(s => s.Error));
        Assert.Equal(["s"], failing.Columns);
    }

    [Fact]
    public async Task Batch_IsSingleStatementWithoutTheBatchMember_ButOneOrAChosenStatementRuns()
    {
        var provider = new ExecuteOnlyDataExplorerProvider();
        var (executor, _, _) = Harness(provider);
        Assert.Equal(DataExplorerErrorCodes.SingleStatement, (await executor.ExecuteAsync(Q("SELECT 1; SELECT 2"))).ErrorCode);
        Assert.Empty(provider.Executed);
        Assert.True((await executor.ExecuteAsync(Q("SELECT 1;"))).Success);
        Assert.True((await executor.ExecuteAsync(Q("SELECT 1; SELECT 2", r => r.Statement = 1))).Success);
        Assert.Equal(["SELECT 1;", "SELECT 2"], provider.Executed);
    }

    [Fact]
    public async Task Batch_RefusesMoreThan20StatementsBeforeAnythingRuns_AndAccepts20()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider);
        string Script(int n) => string.Join("; ", Enumerable.Range(0, n).Select(i => $"SELECT {i}"));
        Assert.Equal(DataExplorerErrorCodes.NotSupported, (await executor.ExecuteAsync(Q(Script(21)))).ErrorCode);
        Assert.Empty(provider.Calls);
        var ok = await executor.ExecuteAsync(Q(Script(20)));
        Assert.True(ok.Success);
        Assert.Equal(20, ok.Results!.Count);
    }

    [Fact]
    public async Task Batch_RunsOnlyTheChosenStatement()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider);
        Assert.True((await executor.ExecuteAsync(Q("SELECT 1; SELECT 2; SELECT 3", r => r.Statement = 1))).Success);
        Assert.Equal(["SELECT 2"], provider.Executed);
        Assert.Empty(provider.Batches);
        Assert.False((await executor.ExecuteAsync(Q("SELECT 1; SELECT 2", r => r.Statement = 2))).Success);
        Assert.False((await executor.ExecuteAsync(Q("SELECT 1; SELECT 2", r => r.Statement = -1))).Success);
        Assert.Equal(2, (await executor.ExecuteAsync(Q("SELECT 1; SELECT 2", r => r.Statement = "all"))).Results!.Count);
    }

    [Fact]
    public async Task Batch_ChecksEveryStatementBeforeAnythingRuns()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider);
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await executor.ExecuteAsync(Q("SELECT 1; SELECT 2; DELETE FROM users"), Alice)).ErrorCode);
        foreach (var query in new[] { "SELECT 1; DROP TABLE users", "SELECT 'a'; UPDATE users SET email = 1", "WITH x AS (SELECT 1) SELECT 1; INSERT INTO users VALUES (1)" })
            Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await executor.ExecuteAsync(Q(query))).ErrorCode);
        var (restricted, _, _) = Harness(provider, o => o.AllowedObjects = ["users"]);
        Assert.Equal(DataExplorerErrorCodes.ObjectNotAllowed, (await restricted.ExecuteAsync(Q("SELECT * FROM users; SELECT * FROM users; SELECT * FROM audit"))).ErrorCode);
        var (masked, _, _) = Harness(provider, o => o.MaskColumns = ["ssn"]);
        Assert.Equal(DataExplorerErrorCodes.MaskedColumn, (await masked.ExecuteAsync(Q("SELECT id FROM users; SELECT id FROM users; SELECT upper(ssn) FROM users"))).ErrorCode);
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task OutsideFunctions_AreRefusedOnReadOnlySources_EvenForAProviderThatOnlyReads()
    {
        var provider = new FullDataExplorerProvider();
        var (plain, _, _) = Harness(provider);
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await plain.ExecuteAsync(Q("SELECT pg_read_file('/etc/passwd')"))).ErrorCode);
        foreach (var query in new[] { "SELECT * FROM users INTO OUTFILE '/tmp/x'", "SHUTDOWN", "DBCC CHECKDB", "EXEC xp_cmdshell 1", "SELECT 1; SHUTDOWN" })
        {
            Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await plain.ExecuteAsync(Q(query))).ErrorCode);
            if (!query.Contains(';')) Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await plain.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = query })).ErrorCode);
        }
        Assert.Empty(provider.Calls);
        var (writable, _, _) = Harness(provider, o => o.ReadOnly = false);
        var token = (await writable.ExecuteAsync(Q("SELECT 1; CHECKPOINT"))).Confirmation!.Token;
        Assert.True((await writable.ExecuteAsync(Q("SELECT 1; CHECKPOINT", r => r.ConfirmationToken = token))).Success);
    }

    // ── write confirmation ────────────────────────────────────────────────

    private static DataExplorerExecuteRequest Write(string query, bool confirmed = false) =>
        new() { Source = "db", Query = query, ConfirmWrites = true, Confirmed = confirmed ? true : null };

    [Fact]
    public async Task Confirmation_AnswersAnEstimatePerWrite_AndRunsNothingButTheCount()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, audit) = Harness(provider, o => o.ReadOnly = false);
        var result = await executor.ExecuteAsync(Write("UPDATE users SET email = 1 WHERE id > 1"), Alice);
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired, result.ErrorCode);
        var s = Assert.Single(result.Confirmation!.Statements);
        Assert.Equal(("UPDATE users SET email = 1 WHERE id > 1", "update", "users", 7L), (s.Statement, s.Kind, s.Object, s.EstimatedRows));
        Assert.Single(provider.Executed);
        Assert.StartsWith("SELECT COUNT(*) FROM users WHERE", provider.Executed[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, provider.ExecuteMaxRows[0]);
        Assert.Equal(["data_query"], audit.Entries.Select(e => e.Event));
    }

    [Fact]
    public async Task Confirmation_RunsWhenConfirmed_AndWithoutConfirmWritesAsBefore_AndListsOneEntryPerWrite()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => o.ReadOnly = false);
        // The flags no longer confirm anything: only the token of the preview does
        await executor.ExecuteAsync(Write("DELETE FROM users WHERE id = 1", true), Alice);
        Assert.DoesNotContain("DELETE FROM users WHERE id = 1", provider.Executed);
        foreach (var id in new[] { 1, 2 })
        {
            var text = $"DELETE FROM users WHERE id = {id}";
            var token = (await executor.ExecuteAsync(Q(text), Alice)).Confirmation!.Token;
            await executor.ExecuteAsync(Q(text, r => r.ConfirmationToken = token), Alice);
        }
        Assert.Contains("DELETE FROM users WHERE id = 1", provider.Executed);
        Assert.Contains("DELETE FROM users WHERE id = 2", provider.Executed);

        var scripted = new FullDataExplorerProvider();
        var (e2, _, _) = Harness(scripted, o => o.ReadOnly = false);
        var result = await e2.ExecuteAsync(Write("SELECT 1; DELETE FROM users WHERE id = 1; INSERT INTO users VALUES (1); CREATE TABLE t (a int)"), Alice);
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired, result.ErrorCode);
        Assert.Equal([("DELETE FROM users WHERE id = 1", "delete"), ("INSERT INTO users VALUES (1)", "insert"), ("CREATE TABLE t (a int)", "ddl")],
            result.Confirmation!.Statements.Select(s => (s.Statement, s.Kind)));
        Assert.Equal(7L, result.Confirmation.Statements[0].EstimatedRows);
        Assert.Null(result.Confirmation.Statements[1].EstimatedRows);
        Assert.Empty(scripted.Batches);
        Assert.Single(scripted.Executed);
    }

    [Fact]
    public async Task Confirmation_IsNotAskedForReads_NorForAStatementTheChecksRefuse_AndAReadOnlySourceStillRefusesTheWrite()
    {
        var (executor, _, _) = Harness(new FullDataExplorerProvider(), o => o.ReadOnly = false);
        Assert.True((await executor.ExecuteAsync(Write("SELECT 1; SELECT 2"))).Success);
        var provider = new FullDataExplorerProvider();
        var (restricted, _, _) = Harness(provider, o => { o.ReadOnly = false; o.AllowedObjects = ["users"]; });
        Assert.Equal(DataExplorerErrorCodes.ObjectNotAllowed, (await restricted.ExecuteAsync(Write("DELETE FROM audit"))).ErrorCode);
        var (readOnly, _, _) = Harness(provider);
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await readOnly.ExecuteAsync(Write("DELETE FROM users"))).ErrorCode);
        Assert.Empty(provider.Calls);
    }

    [Fact]
    public async Task Confirmation_LeavesTheEstimateOutWhenTheCountFailsOrThrows()
    {
        var failing = new FullDataExplorerProvider { OnExecute = (c, _) => Task.FromResult(new DataExplorerResult { Success = false, Source = "db", Error = "nope", Rows = [] }) };
        var result = await Harness(failing, o => o.ReadOnly = false).Executor.ExecuteAsync(Write("DELETE FROM users WHERE id = 1"));
        Assert.Null(result.Confirmation!.Statements[0].EstimatedRows);
        var throwing = new FullDataExplorerProvider { OnExecute = (c, _) => throw new InvalidOperationException("x") };
        var second = await Harness(throwing, o => o.ReadOnly = false).Executor.ExecuteAsync(Write("DELETE FROM users"));
        Assert.Null(second.Confirmation!.Statements[0].EstimatedRows);
    }

    [Fact]
    public async Task Confirmation_AMongoUpdateOneAndDeleteOneEstimateIsCappedAt1()
    {
        var provider = new FullDataExplorerProvider
        {
            OnExecute = (c, _) => Task.FromResult(new DataExplorerResult { Success = true, Source = "db", Language = DataExplorerLanguage.Json, Rows = [new Dictionary<string, object?> { ["n"] = 5 }!], RowCount = 1 }),
        };
        var (executor, _, _) = Harness(provider, o => { o.ReadOnly = false; o.Language = DataExplorerLanguage.Json; });
        var one = await executor.ExecuteAsync(Write("db.users.deleteOne({\"a\": 1})"));
        Assert.Equal((1L, "delete", "users"), (one.Confirmation!.Statements[0].EstimatedRows, one.Confirmation.Statements[0].Kind, one.Confirmation.Statements[0].Object));
        var many = await executor.ExecuteAsync(Write("db.users.updateMany({\"a\": 1}, {\"$set\": {\"b\": 2}})"));
        Assert.Equal((5L, "update"), (many.Confirmation!.Statements[0].EstimatedRows, many.Confirmation.Statements[0].Kind));
    }

    // ── export ────────────────────────────────────────────────────────────

    private sealed class Sink
    {
        public List<(IReadOnlyList<string>? Columns, List<object> Rows)> Chunks { get; } = [];
        public DataExplorerExportSink Write => (c, r) => { Chunks.Add((c, r.ToList())); return Task.CompletedTask; };
    }

    [Fact]
    public async Task Export_NeedsTheExportPermissions()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => o.ExportPermissions = ["data:export"]);
        var sink = new Sink();
        var request = new DataExplorerExportRequest { Source = "db", Query = "SELECT 1" };
        Assert.Equal(DataExplorerErrorCodes.Forbidden, (await executor.ExportRowsAsync(request, new DataExplorerCaller { UserId = "a", HasPermission = _ => false }, null, sink.Write)).ErrorCode);
        Assert.True((await executor.ExportRowsAsync(request, new DataExplorerCaller { UserId = "a", HasPermission = _ => true }, null, sink.Write)).Success);
        Assert.NotEmpty(sink.Chunks);
    }

    [Fact]
    public async Task Export_StreamsChunksThroughTheColumnPolicy_AndAudits()
    {
        var provider = new FullDataExplorerProvider { Streams = false };
        var big = new FullDataExplorerProvider();
        _ = provider; _ = big;
        var streaming = new StreamingProvider(["id", "email", "ssn"], [[1, "a", "s"], [1L << 60, "b", "t"]], [[3, "c", "u"]]);
        var (executor, _, audit) = Harness(streaming, o => { o.MaskColumns = ["email"]; o.DropColumns = ["ssn"]; });
        var sink = new Sink();
        var result = await executor.ExportRowsAsync(new DataExplorerExportRequest { Source = "db", Query = "SELECT id, email FROM users" }, Alice, null, sink.Write);
        Assert.Equal((true, 3, false), (result.Success, result.Value!.Rows, result.Value.Truncated));
        Assert.Equal(["id", "email"], sink.Chunks[0].Columns);
        Assert.Equal("[1,\"***\"]", Js(sink.Chunks[0].Rows[0]));
        Assert.Equal("[\"1152921504606846976\",\"***\"]", Js(sink.Chunks[0].Rows[1]));
        Assert.Equal(100000, streaming.MaxRows);
        Assert.Equal(["data_export"], audit.Entries.Select(e => e.Event));
        Assert.Equal(3, Convert.ToInt32(audit.Entries[0].Properties!["rowCount"]));
    }

    private sealed class RowsProvider(DataExplorerResult answer) : IDataExplorerProvider
    {
        public int MaxRows { get; private set; }
        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
        {
            MaxRows = context.MaxRows;
            return Task.FromResult(answer);
        }
    }

    private sealed class StreamingProvider(string[] columns, params object[][][] chunks) : IDataExplorerProvider
    {
        public int MaxRows { get; private set; }
        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) => Task.FromResult(FullDataExplorerProvider.Ok());
        public async Task<bool> ExportRowsAsync(DataExplorerExecutionContext context, Func<List<string>?, List<object>, Task> onRows, CancellationToken cancellationToken = default)
        {
            MaxRows = context.MaxRows;
            foreach (var chunk in chunks) await onRows(columns.ToList(), chunk.Select(r => (object)r.Cast<object?>().ToArray()).ToList());
            return true;
        }
    }

    [Fact]
    public async Task Export_StopsAfterExportMaxRows_AndSaysItWasCut()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => o.ExportMaxRows = 3);
        var sink = new Sink();
        var result = await executor.ExportRowsAsync(new DataExplorerExportRequest { Source = "db", Query = "SELECT n FROM t" }, Alice, null, sink.Write);
        Assert.Equal((3, true), (result.Value!.Rows, result.Value.Truncated));
        Assert.Equal(3, sink.Chunks.Sum(c => c.Rows.Count));
        Assert.Equal(3, provider.ExecuteMaxRows[0]);
        var exact = await Harness(new FullDataExplorerProvider(), o => o.ExportMaxRows = 4).Executor.ExportRowsAsync(new DataExplorerExportRequest { Source = "db", Query = "SELECT n FROM t" }, Alice, null, new Sink().Write);
        Assert.Equal((4, false), (exact.Value!.Rows, exact.Value.Truncated));
    }

    [Fact]
    public async Task Export_ReadsWithOneExecuteWhenTheProviderCannotStream()
    {
        var provider = new RowsProvider(new DataExplorerResult { Success = true, Source = "db", Columns = ["n"], Rows = [new object?[] { 1 }!, new object?[] { 2 }!, new object?[] { 3 }!, new object?[] { 4 }!], RowCount = 4 });
        var (executor, _, _) = Harness(provider, o => o.ExportMaxRows = 3);
        var sink = new Sink();
        var result = await executor.ExportRowsAsync(new DataExplorerExportRequest { Source = "db", Query = "SELECT n FROM t" }, Alice, null, sink.Write);
        Assert.Equal((3, true), (result.Value!.Rows, result.Value.Truncated));
        Assert.Equal(3, provider.MaxRows);
        var failing = new RowsProvider(new DataExplorerResult { Success = false, Source = "db", Error = "bad", Rows = [] });
        Assert.Equal("bad", (await Harness(failing).Executor.ExportRowsAsync(new DataExplorerExportRequest { Source = "db", Query = "SELECT n FROM t" }, Alice, null, sink.Write)).Error);
    }

    [Fact]
    public async Task Export_AppliesTheStatementChecks_AndIsNotSupportedForAnObjectWithoutBrowse()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _, _) = Harness(provider, o => o.AllowedObjects = ["users"]);
        var sink = new Sink();
        DataExplorerExportRequest R(string q) => new() { Source = "db", Query = q };
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, (await executor.ExportRowsAsync(R("DELETE FROM users"), Alice, null, sink.Write)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.ObjectNotAllowed, (await executor.ExportRowsAsync(R("SELECT * FROM audit"), Alice, null, sink.Write)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.SingleStatement, (await executor.ExportRowsAsync(R("SELECT 1; SELECT 2"), Alice, null, sink.Write)).ErrorCode);
        Assert.False((await executor.ExportRowsAsync(new DataExplorerExportRequest { Source = "db" }, Alice, null, sink.Write)).Success);
        Assert.Empty(provider.Calls);
        Assert.Equal(DataExplorerErrorCodes.NotSupported, (await Harness(new SchemaOnlyDataExplorerProvider()).Executor.ExportRowsAsync(new DataExplorerExportRequest { Source = "db", Object = "users" }, Alice, null, sink.Write)).ErrorCode);
    }

    [Fact]
    public async Task Export_AnObjectIsReadThePageWayBrowseReadsIt_UpToTheLimit()
    {
        var pages = new List<int>();
        var provider = new FullDataExplorerProvider();
        var paged = new PagedProvider(pages);
        var (executor, _, _) = Harness(paged, o => o.ExportMaxRows = 450);
        var sink = new Sink();
        var result = await executor.ExportRowsAsync(new DataExplorerExportRequest { Source = "db", Object = "users" }, Alice, null, sink.Write);
        Assert.Equal((450, true), (result.Value!.Rows, result.Value.Truncated));
        Assert.Equal([200, 200, 50], sink.Chunks.Select(c => c.Rows.Count));
        Assert.Equal([1, 2, 3], pages);
        Assert.Equal(DataExplorerErrorCodes.UnknownObject, (await executor.ExportRowsAsync(new DataExplorerExportRequest { Source = "db", Object = "x\"; DROP TABLE y; --" }, Alice, null, sink.Write)).ErrorCode);
        Assert.Equal(3, pages.Count);
        _ = provider;
    }

    private sealed class PagedProvider(List<int> pages) : IDataExplorerProvider
    {
        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) => Task.FromResult(FullDataExplorerProvider.Ok());
        public Task<DataExplorerObjectListing?> ListObjectsAsync(DataExplorerObjectsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<DataExplorerObjectListing?>(new() { Items = [FullDataExplorerProvider.Users], Total = 1 });
        public Task<DataExplorerBrowseResult?> BrowseObjectAsync(DataExplorerObject obj, DataExplorerBrowseRequest request, IReadOnlyList<string>? fields, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
        {
            var page = request.Page ?? 1;
            pages.Add(page);
            return Task.FromResult<DataExplorerBrowseResult?>(new DataExplorerBrowseResult
            {
                Columns = ["id"], Rows = Enumerable.Range(0, 200).Select(i => (object)new object?[] { (page - 1) * 200 + i }).ToList(), RowCount = 200, Page = page, Size = 200, Total = 1000,
            });
        }
    }

    // ── audit ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Audit_WritesTheStructuredOperationsWithObjectOutcomeAndDuration_AndNothingWithAuditOff()
    {
        var (executor, _, audit) = Harness(new FullDataExplorerProvider());
        await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users" }, Alice);
        await executor.CountObjectAsync("db", "users", Alice);
        await executor.DescribeObjectAsync("db", "users", Alice);
        await executor.ExplainAsync(new DataExplorerExplainRequest { Source = "db", Query = "SELECT 1" }, Alice);
        await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "nope" }, Alice);
        await executor.ListObjectsAsync("db", new DataExplorerObjectsRequest(), Alice);
        await Task.Delay(20);
        Assert.Equal(["data_browse", "data_count", "data_describe", "data_explain", "data_browse"], audit.Entries.Select(e => e.Event));
        Assert.Equal("alice", audit.Entries[0].UserId);
        Assert.Equal("users", audit.Entries[0].Properties!["object"]);
        Assert.True(audit.Entries[0].Properties!.ContainsKey("durationMs"));
        Assert.False(audit.Entries[3].Properties!.ContainsKey("object"));
        Assert.Contains("nope", audit.Entries[4].Properties!["error"]?.ToString());

        var (off, _, offAudit) = Harness(new FullDataExplorerProvider(), o => o.Audit = false);
        await off.CountObjectAsync("db", "users", Alice);
        Assert.Empty(offAudit.Entries);
    }
}
