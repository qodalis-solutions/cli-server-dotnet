using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Site;
using Qodalis.Server.Extensions;

namespace Qodalis.Server.Tests;

/// <summary>A data source for the site tests: rows in a list, counted calls, a gate that holds a fetch, and a switch that makes it fail.</summary>
public class FakeSiteSource(string id = "fake", string collection = "items") : ISiteDataSource
{
    private int _rowsCalls;
    private int _collectionCalls;
    private int _lastLimit;

    public string Id => id;

    public string Label => "Fake";

    /// <summary>What the source offers; the default is one collection with a key and five fields.</summary>
    public List<SiteCollection> Offered { get; set; } =
    [
        new(collection, "Items", "slug",
        [
            new("title", "Title", SiteFieldType.Text), new("slug", "Slug", SiteFieldType.Text), new("n", "N", SiteFieldType.Number), new("ok", "Ok", SiteFieldType.Boolean),
            new("tags", "Tags", SiteFieldType.List),
        ]),
    ];

    /// <summary>The raw rows the source hands out (values of any type: the site coerces them).</summary>
    public List<SiteRow> Rows { get; set; } = [];

    /// <summary>Fails the listing and the rows.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Fails the rows only.</summary>
    public Exception? RowsFailure { get; set; }

    /// <summary>When set, a fetch waits for it before it answers.</summary>
    public Task? Gate { get; set; }

    public int RowsCalls => Volatile.Read(ref _rowsCalls);
    public int CollectionCalls => Volatile.Read(ref _collectionCalls);
    public int LastLimit => Volatile.Read(ref _lastLimit);

    public static SiteRow Row(string slug, string? title = null, double n = 1) => new() { ["slug"] = slug, ["title"] = title ?? slug, ["n"] = n, ["ok"] = true, ["tags"] = new List<string> { "a" } };

    public Task<IReadOnlyList<SiteCollection>> CollectionsAsync(CancellationToken ct = default)
    {
        Interlocked.Increment(ref _collectionCalls);
        if (Failure != null) throw Failure;
        return Task.FromResult<IReadOnlyList<SiteCollection>>(Offered);
    }

    public async Task<IReadOnlyList<SiteRow>> RowsAsync(string collection, int limit, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _rowsCalls);
        Volatile.Write(ref _lastLimit, limit);
        // what the source holds when the fetch starts: a change while it waits is for the next fetch
        var snapshot = Rows.ToList();
        if (Gate != null) await Gate;
        if (Failure != null) throw Failure;
        if (RowsFailure != null) throw RowsFailure;
        return snapshot;
    }
}

/// <summary>A source that also finds a row by key.</summary>
public sealed class FakeLookupSource(string id = "fake", string collection = "items") : FakeSiteSource(id, collection), ISiteDataSourceLookup
{
    private int _getCalls;

    public int GetCalls => Volatile.Read(ref _getCalls);

    public Task<SiteRow?> GetAsync(string collection, string key, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _getCalls);
        if (Failure != null) throw Failure;
        return Task.FromResult(Rows.FirstOrDefault(r => r["slug"] as string == key));
    }
}

/// <summary>Collects the warnings of the site plugin's logger.</summary>
public sealed class WarningLog : ILogger
{
    public ConcurrentQueue<string> Warnings { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (logLevel == LogLevel.Warning) Warnings.Enqueue(formatter(state, exception));
    }
}

/// <summary>What the data explorer's fake source saw, and what it answers.</summary>
public sealed class SiteTestExplorer
{
    public ConcurrentQueue<(string Source, string Query, int MaxRows)> Executions { get; } = new();

    /// <summary>The answer; the default is two rows of <c>a</c> and <c>b</c>.</summary>
    public Func<DataExplorerExecutionContext, DataExplorerResult> Respond { get; set; } = context => new DataExplorerResult {
        Source = "db", Success = true, Columns = ["a", "b"], Rows = [new object?[] { "x", 1L }, new object?[] { "y", 2L }], RowCount = 2,
    };
}

/// <summary>The data explorer's source <c>db</c> of the site tests (a provider the real service reads, so the real permissions and executor apply).</summary>
public class SiteTestExplorerProvider(SiteTestExplorer explorer) : IDataExplorerProvider
{
    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        explorer.Executions.Enqueue((context.Options.Name, context.Query, context.MaxRows));
        return Task.FromResult(explorer.Respond(context));
    }
}

/// <summary>The source <c>secret</c>, which needs a permission of its own.</summary>
public sealed class SiteTestSecretProvider(SiteTestExplorer explorer) : SiteTestExplorerProvider(explorer);

public static class SiteDataHost
{
    /// <summary>Shares a source as <c>site.sources:&lt;id&gt;</c> and, with an explorer, the sources <c>db</c> and <c>secret</c> (the latter needs <c>secret:read</c>).</summary>
    public static Action<QdBuilder> With(SiteTestExplorer? explorer = null, params ISiteDataSource[] sources) => With(explorer, null, sources);

    /// <summary>As above, with a rate limit on the source <c>db</c> (executes per caller in a minute): only a query that carries its caller counts against it.</summary>
    public static Action<QdBuilder> With(SiteTestExplorer? explorer, int? rateLimitPerMinute, params ISiteDataSource[] sources) => c =>
    {
        foreach (var source in sources) c.PluginServices.Set(SiteDataConstants.SourceService(source.Id), source);
        if (explorer == null) return;
        c.Services.AddSingleton(explorer);
        c.AddDataExplorerProvider<SiteTestExplorerProvider>(o =>
        {
            o.Name = "db";
            o.Description = "The test database";
            if (rateLimitPerMinute is { } limit) o.RateLimit = new DataExplorerRateLimit { MaxQueries = limit, WindowSeconds = 60 };
        });
        c.AddDataExplorerProvider<SiteTestSecretProvider>(o =>
        {
            o.Name = "secret";
            o.Description = "A source with a permission of its own";
            o.RequiredPermissions = ["secret:read"];
        });
    };
}
