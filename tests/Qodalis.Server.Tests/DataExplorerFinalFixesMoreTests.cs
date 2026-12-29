using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Elasticsearch;
using Qodalis.Server.Plugin.DataExplorer.Redis;
using Qodalis.Server.Services;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>A logger that keeps what it is told.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
    }
}

/// <summary>The items of the final fixes that the first test file left: Elasticsearch exports and marks, listings, describe, logs, disposal.</summary>
public class DataExplorerFinalFixesMoreTests
{
    private static readonly DataExplorerCaller Alice = new() { UserId = "alice", UserName = "Alice", HasPermission = _ => true };

    // ── Elasticsearch ───────────────────────────────────────────────────

    private sealed class Cluster(Func<HttpRequestMessage, string?, (int Status, string Body)> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Calls) Calls.Add((request.Method, request.RequestUri!.ToString(), body));
            var (status, text) = answer(request, body);
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    private static DataExplorerExecutionContext EsContext(string query, int maxRows = 100) => new()
    {
        Query = query,
        MaxRows = maxRows,
        Options = new DataExplorerProviderOptions { Name = "es", Description = "es", Language = DataExplorerLanguage.Elasticsearch, Timeout = 5000, MaxRows = maxRows },
    };

    [Theory]
    [InlineData("POST /i/_search?scroll=1m\n{\"query\":{\"match_all\":{}},\"aggs\":{\"a\":{\"terms\":{\"field\":\"x\"}}}}")]
    [InlineData("POST /i/_search?scroll=1m\n{\"query\":{\"match_all\":{}},\"aggregations\":{\"a\":{\"terms\":{\"field\":\"x\"}}}}")]
    [InlineData("POST /i/_search\n{\"aggs\":{\"a\":{\"terms\":{\"field\":\"x\"}}}}")]
    public async Task AnExportReadsTheHitsOnly_NoAggregationsAndNoScrollGoToTheCluster(string query)
    {
        var cluster = new Cluster((request, _) => request.RequestUri!.ToString().Contains("_pit") && request.Method == HttpMethod.Post
            ? (200, "{\"id\":\"p1\"}")
            : request.Method == HttpMethod.Delete ? (200, "{\"succeeded\":true}") : (200, "{\"pit_id\":\"p1\",\"hits\":{\"hits\":[]}}"));
        var rows = 0;
        await new ElasticsearchDataExplorerProvider("http://es:9200", cluster).ExportRowsAsync(EsContext(query), (_, r) => { rows += r.Count; return Task.CompletedTask; });
        Assert.NotEmpty(cluster.Calls);
        foreach (var call in cluster.Calls)
        {
            Assert.DoesNotContain("scroll", call.Url);
            Assert.DoesNotContain("aggs", call.Body ?? string.Empty);
            Assert.DoesNotContain("aggregations", call.Body ?? string.Empty);
        }
    }

    [Fact]
    public void AStoredTextThatLooksLikeAMarkIsOnlyText_AndABigIntegerIsExact()
    {
        var parsed = ElasticsearchSupport.ParseJsonKeepingBigIntegers("{\"a\":\"\\u0001bigint:12\",\"b\":9007199254740993,\"c\":\"\\u0001bigint0123456789ab:7\"}", marked: true);
        var plain = (IDictionary<string, object?>)ElasticsearchSupport.ToPlain(parsed)!;
        Assert.Equal("\u0001bigint:12", plain["a"]);
        Assert.Equal(BigInteger.Parse("9007199254740993"), Assert.IsType<BigInteger>(plain["b"]));
        // Even the shape of a mark does not turn a stored text into a number: the mark is random for each answer
        Assert.Equal("\u0001bigint0123456789ab:7", plain["c"]);
    }

    [Fact]
    public void TheMarkIsDifferentForEveryAnswer()
    {
        var one = ElasticsearchSupport.QuoteBigIntegers("[9007199254740993]", marked: true);
        var two = ElasticsearchSupport.QuoteBigIntegers("[9007199254740993]", marked: true);
        Assert.NotEqual(one, two);
        Assert.Matches(@"^\[""\\u0001bigint[0-9a-f]{12}:9007199254740993""\]$", one);
    }

    // ── Listings and describe ───────────────────────────────────────────

    private sealed class Lister : IDataExplorerProvider
    {
        private static readonly string[] Names = "abcdefghijklmnopqrstuvwxyz".Select(c => c.ToString()).ToArray();

        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DataExplorerResult { Success = true, Source = "db", Rows = [] });

        public Task<DataExplorerObjectListing?> ListObjectsAsync(DataExplorerObjectsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
        {
            var size = request.Size ?? 50;
            var page = request.Page ?? 1;
            var all = Names.Select(n => new DataExplorerObject { Name = n, Label = n, Type = "table" }).ToList();
            return Task.FromResult<DataExplorerObjectListing?>(new DataExplorerObjectListing { Items = all.Skip((page - 1) * size).Take(size).ToList(), Total = all.Count });
        }

        public Task<DataExplorerObjectDescription?> DescribeObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<DataExplorerObjectDescription?>(new DataExplorerObjectDescription
            {
                Fields = [new DataExplorerField { Name = "id", Type = "int" }, new DataExplorerField { Name = "ssn", Type = "text" }],
                Properties = [new DataExplorerProperty { Name = "sql", Value = "CREATE TABLE t (id int, ssn text)" }, new DataExplorerProperty { Name = "definition", Value = "SELECT ssn" }, new DataExplorerProperty { Name = "rows", Value = "3" }],
            });
    }

    private static DataExplorerExecutorService Executor(IDataExplorerProvider provider, Action<DataExplorerProviderOptions> configure, ILogger<DataExplorerExecutorService>? logger = null)
    {
        var options = new DataExplorerProviderOptions { Name = "db", Description = "db", ReadOnly = true };
        configure(options);
        var registry = new DataExplorerRegistry();
        registry.Register(provider, options);
        return new DataExplorerExecutorService(registry, logger ?? new CapturingLogger<DataExplorerExecutorService>(), new ServiceCollection().BuildServiceProvider());
    }

    [Fact]
    public async Task WithAllowedObjectsTheTotalDoesNotCountWhatIsHiddenOnOtherPages_AndEveryPageAgrees()
    {
        var executor = Executor(new Lister(), o => o.AllowedObjects = "abcdefghijklmnopqrstuvwxy".Select(c => c.ToString()).ToList());
        var first = await executor.ListObjectsAsync("db", new DataExplorerObjectsRequest { Size = 10, Page = 1 }, Alice);
        var third = await executor.ListObjectsAsync("db", new DataExplorerObjectsRequest { Size = 10, Page = 3 }, Alice);
        Assert.Equal(25, first.Value!.Total);
        Assert.Equal(25, third.Value!.Total);
        Assert.Equal(["u", "v", "w", "x", "y"], third.Value.Items.Select(i => i.Name));
    }

    [Fact]
    public async Task ATableDefinitionAndAViewDefinitionAreLeftOutOfDescribeWhenColumnsAreDroppedOrMasked()
    {
        foreach (var configure in new Action<DataExplorerProviderOptions>[] { o => o.DropColumns = ["ssn"], o => o.MaskColumns = ["ssn"] })
        {
            var hidden = (await Executor(new Lister(), configure).DescribeObjectAsync("db", "a", Alice)).Value!;
            Assert.Equal(["rows"], hidden.Properties.Select(p => p.Name));
            Assert.DoesNotContain("CREATE TABLE", System.Text.Json.JsonSerializer.Serialize(hidden));
        }
        var plain = (await Executor(new Lister(), _ => { }).DescribeObjectAsync("db", "a", Alice)).Value!;
        Assert.Equal(["sql", "definition", "rows"], plain.Properties.Select(p => p.Name));
    }

    // ── Logs ────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheQueryTextIsNeverLoggedAtInformationOrAbove_AndParameterValuesNever()
    {
        var logger = new CapturingLogger<DataExplorerExecutorService>();
        var executor = Executor(new FullDataExplorerProvider(), o => o.ReadOnly = false, logger);
        const string text = "SELECT secretcolumn FROM hidden_table WHERE who = @who";
        var request = new DataExplorerExecuteRequest { Source = "db", Query = text, Parameters = new() { ["who"] = "needle-param-value" } };
        await executor.ExecuteAsync(request, Alice);
        var write = new DataExplorerExecuteRequest { Source = "db", Query = "DELETE FROM hidden_table WHERE who = 'needle-literal'" };
        var preview = await executor.ExecuteAsync(write, Alice);
        write.ConfirmationToken = preview.Confirmation!.Token;
        await executor.ExecuteAsync(write, Alice);
        Assert.NotEmpty(logger.Entries);
        foreach (var (level, message) in logger.Entries)
        {
            Assert.DoesNotContain("needle-param-value", message);
            if (level >= LogLevel.Information)
            {
                Assert.DoesNotContain("secretcolumn", message);
                Assert.DoesNotContain("hidden_table", message);
                Assert.DoesNotContain("needle-literal", message);
            }
        }
        // What is logged at Information is the kind and the length
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains(text.Length.ToString()));
    }

    // ── A connect that is cancelled ─────────────────────────────────────

    private sealed class Closable : IDisposable
    {
        public int Disposed;

        public void Dispose() => Interlocked.Increment(ref Disposed);
    }

    [Fact]
    public async Task AConnectionThatFinishesAfterTheWaitWasCancelledIsDisposed()
    {
        var connecting = new TaskCompletionSource<Closable>();
        using var cancel = new CancellationTokenSource();
        var waiting = RedisDataExplorerProvider.WaitOrDisposeAsync(connecting.Task, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var late = new Closable();
        connecting.SetResult(late);
        await Task.Run(async () => { for (var i = 0; i < 100 && late.Disposed == 0; i++) await Task.Delay(10); });
        Assert.Equal(1, late.Disposed);
    }

    [Fact]
    public async Task AConnectionThatIsReadyInTimeIsReturnedAndNotDisposed()
    {
        var ready = new Closable();
        var got = await RedisDataExplorerProvider.WaitOrDisposeAsync(Task.FromResult(ready), CancellationToken.None);
        Assert.Same(ready, got);
        Assert.Equal(0, ready.Disposed);
    }
}
