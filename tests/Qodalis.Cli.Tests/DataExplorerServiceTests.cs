using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.DataExplorer.Sql;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Tests;

// The data-explorer service plugins get from DI (spec: web-cli docs/superpowers/specs/2026-12-19-reports-plugin-design.md,
// section 15.1): sources with their dialect, the schema and a read-only execute through the API's executor.

/// <summary>A provider that never answers (until its token fires, when it listens).</summary>
internal sealed class HangingDataExplorerProvider(bool listens = false) : IDataExplorerProvider
{
    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) =>
        listens ? Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith<DataExplorerResult>(_ => throw new InvalidOperationException()) : new TaskCompletionSource<DataExplorerResult>().Task;
}

[Collection(DataExplorerTimingCollection.Name)]
public sealed class DataExplorerServiceTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qcli-de-service-{Guid.NewGuid():N}.db");

    public DataExplorerServiceTests()
    {
        using var connection = new SqliteConnection($"Data Source={_file}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"CREATE TABLE sales (id INTEGER PRIMARY KEY, region TEXT, amount REAL, sold_at TEXT);
            INSERT INTO sales (region, amount, sold_at) VALUES ('north', 10, '2026-12-01'), ('north', 20, '2026-12-02'),
              ('south', 30, '2026-12-03'), ('east', 40, '2026-12-04'), ('west', 50, '2026-12-05')";
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private (DataExplorerService Service, DataExplorerExecutorService Executor, ListAuditStore Audit) Setup(Action<DataExplorerProviderOptions>? configure = null, bool sqlite = true, IDataExplorerProvider? provider = null)
    {
        var options = new DataExplorerProviderOptions { Name = "shop", Description = "Shop", ReadOnly = false, Dialect = DataExplorerDialect.Sqlite };
        configure?.Invoke(options);
        var registry = new DataExplorerRegistry();
        if (sqlite || provider != null) registry.Register(provider ?? new SqlDataExplorerProvider($"Data Source={_file}"), options);
        var audit = new ListAuditStore();
        var services = new ServiceCollection().AddSingleton<IAuditStore>(audit).BuildServiceProvider();
        var executor = new DataExplorerExecutorService(registry, NullLogger<DataExplorerExecutorService>.Instance, services);
        return (new DataExplorerService(registry, executor), executor, audit);
    }

    [Fact]
    public async Task IsInDi_WithNoSourceAtAll_AndSeesSourcesAddedLater()
    {
        var services = new ServiceCollection().AddLogging();
        var mvc = services.AddControllers();
        mvc.AddCli(cli => cli.AddDataExplorerSql($"Data Source={_file}", o =>
        {
            o.Name = "shop";
            o.Description = "Shop";
        }));
        await using var provider = services.BuildServiceProvider();
        var service = provider.GetRequiredService<ICliDataExplorerService>();
        Assert.Same(service, provider.GetRequiredService<ICliDataExplorerService>());

        var source = Assert.Single(service.Sources());
        Assert.Equal("shop", source.Name);
        Assert.Equal(DataExplorerLanguage.Sql, source.Language);
        Assert.Equal(DataExplorerDialect.Sqlite, source.Dialect);
        Assert.True(source.ReadOnly);
        Assert.Equal("Shop", source.Description);

        var result = await service.ExecuteAsync(new CliDataExplorerRequest
        {
            Source = "shop",
            Query = "SELECT region, SUM(amount) AS total FROM sales WHERE region IN ('north', 'south') AND sold_at >= '2026-12-02' GROUP BY region ORDER BY region",
        });
        Assert.True(result.Success, result.Error);
        Assert.Equal(["region", "total"], result.Columns);
        Assert.Equal(["north", "south"], result.Rows!.Select(r => ((object[])r)[0]));
        Assert.Equal(["sales"], (await service.SchemaAsync("shop")).Tables.Select(t => t.Name));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SchemaAsync("nope"));
    }

    [Fact]
    public async Task ExistsOnAServerWithNoSource()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddControllers().AddCli(_ => { });
        await using var provider = services.BuildServiceProvider();
        var service = provider.GetRequiredService<ICliDataExplorerService>();
        Assert.Empty(service.Sources());
        var result = await service.ExecuteAsync(new CliDataExplorerRequest { Source = "x", Query = "SELECT 1" });
        Assert.False(result.Success);
        Assert.Equal("unknown_source", result.ErrorCode);
        Assert.False(service.CanQuery(new DataExplorerCaller(), "x"));
    }

    [Fact]
    public async Task RefusesWrites_EvenWhenTheSourceAllowsThem_ButTheApiPathStillWrites()
    {
        var (service, executor, _) = Setup();
        var write = await service.ExecuteAsync(new CliDataExplorerRequest { Source = "shop", Query = "INSERT INTO sales (region, amount) VALUES ('x', 1)" });
        Assert.False(write.Success);
        Assert.Equal("read_only", write.ErrorCode);

        // Through the API the write is previewed first and runs with the token of the preview
        var insert = "INSERT INTO sales (region, amount) VALUES ('x', 1)";
        var preview = await executor.ExecuteAsync(new DataExplorerExecuteRequest { Source = "shop", Query = insert });
        Assert.Equal("confirmation_required", preview.ErrorCode);
        var viaApi = await executor.ExecuteAsync(new DataExplorerExecuteRequest { Source = "shop", Query = insert, ConfirmationToken = preview.Confirmation!.Token });
        Assert.True(viaApi.Success, viaApi.Error);
        var count = await service.ExecuteAsync(new CliDataExplorerRequest { Source = "shop", Query = "SELECT COUNT(*) AS n FROM sales" });
        Assert.Equal(6L, ((object[])count.Rows![0])[0]);
    }

    [Fact]
    public async Task MaxRows_LowersTheCap_AndNeverRaisesIt()
    {
        var (service, _, _) = Setup(o => o.MaxRows = 3);
        var lower = await service.ExecuteAsync(new CliDataExplorerRequest { Source = "shop", Query = "SELECT id FROM sales ORDER BY id", MaxRows = 2 });
        Assert.Equal(2, lower.Rows!.Count);
        Assert.True(lower.Truncated);
        var higher = await service.ExecuteAsync(new CliDataExplorerRequest { Source = "shop", Query = "SELECT id FROM sales ORDER BY id", MaxRows = 100 });
        Assert.Equal(3, higher.Rows!.Count);
        Assert.True(higher.Truncated);
    }

    [Fact]
    public async Task WritesTheOriginAndTheCallerIntoTheAuditEntry()
    {
        var (service, _, audit) = Setup();
        await service.ExecuteAsync(new CliDataExplorerRequest
        {
            Source = "shop", Query = "SELECT 1", Origin = "reports", Caller = new DataExplorerCaller { UserId = "u1", UserName = "ann" },
        });
        await service.ExecuteAsync(new CliDataExplorerRequest { Source = "shop", Query = "DELETE FROM sales", Origin = "reports" });
        Assert.Equal(2, audit.Entries.Count);
        Assert.Equal("data_query", audit.Entries[0].Event);
        Assert.Equal("u1", audit.Entries[0].UserId);
        Assert.Equal("ann", audit.Entries[0].Username);
        Assert.Equal("shop", audit.Entries[0].Properties!["source"]);
        Assert.Equal("reports", audit.Entries[0].Properties!["origin"]);
        Assert.Equal(true, audit.Entries[0].Properties!["success"]);
        Assert.Equal("reports", audit.Entries[1].Properties!["origin"]);
        Assert.Equal(false, audit.Entries[1].Properties!["success"]);
    }

    [Fact]
    public async Task GivesUpAfterTimeoutMs_AndWhenTheTokenIsCancelled_EvenForADriverThatIgnoresIt()
    {
        var (service, _, _) = Setup(provider: new HangingDataExplorerProvider());
        var timedOut = await service.ExecuteAsync(new CliDataExplorerRequest { Source = "shop", Query = "SELECT 1", TimeoutMs = 30 });
        Assert.False(timedOut.Success);
        Assert.Contains("timed out after 30ms", timedOut.Error);

        using var cts = new CancellationTokenSource();
        var pending = service.ExecuteAsync(new CliDataExplorerRequest { Source = "shop", Query = "SELECT 1" }, cts.Token);
        cts.CancelAfter(20);
        Assert.Equal("Query cancelled", (await pending).Error);
        Assert.Equal("Query cancelled", (await service.ExecuteAsync(new CliDataExplorerRequest { Source = "shop", Query = "SELECT 1" }, new CancellationToken(true))).Error);
    }

    [Fact]
    public async Task DoesNotRateLimitACallWithoutACaller_ACallerKeepsItsBucket_AnonymousApiCallsStayLimited()
    {
        var (service, executor, _) = Setup(o => o.RateLimit = new DataExplorerRateLimit { MaxQueries = 2, WindowSeconds = 60 });
        for (var i = 0; i < 6; i++) Assert.True((await service.ExecuteAsync(new CliDataExplorerRequest { Source = "shop", Query = "SELECT 1" })).Success);
        var ann = new DataExplorerCaller { UserId = "ann", UserName = "ann" };
        Assert.True((await service.ExecuteAsync(new CliDataExplorerRequest { Source = "shop", Query = "SELECT 1", Caller = ann })).Success);
        Assert.True((await service.ExecuteAsync(new CliDataExplorerRequest { Source = "shop", Query = "SELECT 1", Caller = ann })).Success);
        Assert.Equal("rate_limited", (await service.ExecuteAsync(new CliDataExplorerRequest { Source = "shop", Query = "SELECT 1", Caller = ann })).ErrorCode);
        // The API path (no run options) with no caller: the anonymous bucket, still limited, untouched by the service
        var api = new DataExplorerExecuteRequest { Source = "shop", Query = "SELECT 1" };
        Assert.True((await executor.ExecuteAsync(api)).Success);
        Assert.True((await executor.ExecuteAsync(api)).Success);
        Assert.Equal("rate_limited", (await executor.ExecuteAsync(api)).ErrorCode);
    }

    [Fact]
    public void CanQuery_FollowsTheSourcePermissionsAndDataQuery()
    {
        var (service, _, _) = Setup(o => o.RequiredPermissions = ["reports:data"]);
        static DataExplorerCaller Holder(params string[] held) => new() { HasPermission = held.Contains };
        Assert.True(service.CanQuery(Holder("data:query", "reports:data"), "shop"));
        Assert.False(service.CanQuery(Holder("data:query"), "shop"));
        Assert.False(service.CanQuery(Holder("reports:data"), "shop"));
        Assert.True(service.CanQuery(new DataExplorerCaller(), "shop")); // an open server checks nothing
        Assert.False(service.CanQuery(new DataExplorerCaller(), "missing"));
    }

    [Fact]
    public async Task AnUnknownSourceOrNoSchemaSupport_ThrowsFromSchema()
    {
        var (service, _, _) = Setup(provider: new HangingDataExplorerProvider());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SchemaAsync("shop"));
        Assert.Contains("no schema support", error.Message);
    }
}
