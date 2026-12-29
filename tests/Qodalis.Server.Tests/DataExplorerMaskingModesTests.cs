using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.DataExplorer.Sql;
using Qodalis.Server.Services;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The database file the masking mode tests read: the same rows as Node's <c>data-explorer-masking-modes.test.ts</c>.</summary>
public sealed class MaskingModesSeed : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), $"qd-masking-{Guid.NewGuid():N}");
    public string File { get; }

    public MaskingModesSeed()
    {
        Directory.CreateDirectory(Dir);
        File = Path.Combine(Dir, "m.sqlite");
        using var connection = new SqliteConnection($"Data Source={File};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"CREATE TABLE people (id integer, name text, email text, ssn text);
            INSERT INTO people VALUES (1, 'alice', 'alice@x.io', '111'), (2, 'bob', 'bob@y.io', '222');
            CREATE TABLE other (id integer)";
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}

/// <summary>
/// The masking mode of a source (<c>Masking</c>: <c>Off</c>, <c>Results</c>, <c>Strict</c>), on a real SQLite file, through the executor, on execute, browse,
/// export, describe and the source list (REST and the MCP <c>data_sources</c> tool). <c>Strict</c> (the default) refuses what the text checks cannot follow and
/// masks result columns; <c>Results</c> never refuses text for a mask and masks result columns by name only (an alias returns the real value: a convenience, not
/// protection); <c>Off</c> ignores the rules. <c>AllowedObjects</c> is unaffected by the mode. Port of Node's test.
/// </summary>
public sealed class DataExplorerMaskingModesTests(MaskingModesSeed seed) : IClassFixture<MaskingModesSeed>
{
    private const string Real = "alice@x.io";

    private static readonly DataExplorerCaller Alice = new() { UserId = "alice", UserName = "Alice", HasPermission = _ => true };

    private (DataExplorerExecutorService Executor, DataExplorerRegistry Registry) Build(DataExplorerMaskingMode? masking, Action<DataExplorerProviderOptions>? extra = null)
    {
        var options = new DataExplorerProviderOptions
        {
            Name = "s",
            Description = "s",
            Language = DataExplorerLanguage.Sql,
            Dialect = DataExplorerDialect.Sqlite,
            DefaultOutputFormat = DataExplorerOutputFormat.Json,
            MaskColumns = ["email"],
            DropColumns = ["ssn"],
        };
        if (masking is not null) options.Masking = masking.Value;
        extra?.Invoke(options);
        var registry = new DataExplorerRegistry();
        registry.Register(new SqlDataExplorerProvider($"Data Source={seed.File}"), options);
        return (new DataExplorerExecutorService(registry, NullLogger<DataExplorerExecutorService>.Instance, new ServiceCollection().BuildServiceProvider()), registry);
    }

    private static string Text(object? value) => JsonSerializer.Serialize(value);

    private static Task<DataExplorerResult> Run(DataExplorerExecutorService executor, string query) =>
        executor.ExecuteAsync(new DataExplorerExecuteRequest { Source = "s", Query = query }, Alice);

    [Theory]
    [InlineData(null)]
    [InlineData(DataExplorerMaskingMode.Strict)]
    public async Task Strict_TheDefault_APlainMentionIsMasked_TheDroppedColumnIsGone_AnAliasOrAFilterIsRefused(DataExplorerMaskingMode? masking)
    {
        var (executor, _) = Build(masking);
        var plain = await Run(executor, "SELECT id, email, ssn FROM people ORDER BY id");
        Assert.True(plain.Success);
        Assert.Equal(["id", "email"], plain.Columns);
        Assert.Equal("[[1,\"***\"],[2,\"***\"]]", Text(plain.Rows));
        foreach (var query in new[] { "SELECT email AS e FROM people", "SELECT email 'x', * FROM people", "SELECT id FROM people WHERE email = 'bob@y.io'", "SELECT * FROM people ORDER BY email" })
        {
            var refused = await Run(executor, query);
            Assert.False(refused.Success);
            Assert.Equal(DataExplorerErrorCodes.MaskedColumn, refused.ErrorCode);
        }
    }

    [Fact]
    public async Task Results_TheTextIsNeverRefusedForAMask_AColumnIsMaskedOrDroppedByItsName()
    {
        var (executor, _) = Build(DataExplorerMaskingMode.Results);
        var plain = await Run(executor, "SELECT id, email, ssn FROM people ORDER BY id");
        Assert.Equal(["id", "email"], plain.Columns);
        Assert.Equal("[[1,\"***\"],[2,\"***\"]]", Text(plain.Rows));
        var filtered = await Run(executor, "SELECT email FROM people WHERE email = 'bob@y.io'");
        Assert.True(filtered.Success);
        Assert.Equal("[[\"***\"]]", Text(filtered.Rows));
        var star = await Run(executor, "SELECT * FROM people ORDER BY email");
        Assert.Equal(["id", "name", "email"], star.Columns);
        Assert.DoesNotContain(Real, Text(star.Rows));
        // The honest cost: an alias is another name
        var alias = await Run(executor, "SELECT email AS e FROM people ORDER BY id");
        Assert.Equal("[[\"alice@x.io\"],[\"bob@y.io\"]]", Text(alias.Rows));
        var dropped = await Run(executor, "SELECT ssn AS s FROM people ORDER BY id");
        Assert.Equal("[[\"111\"],[\"222\"]]", Text(dropped.Rows));
    }

    [Fact]
    public async Task Off_TheRulesAreIgnored()
    {
        var (executor, _) = Build(DataExplorerMaskingMode.Off);
        var result = await Run(executor, "SELECT id, email, ssn FROM people ORDER BY id");
        Assert.Equal(["id", "email", "ssn"], result.Columns);
        Assert.Equal("[[1,\"alice@x.io\",\"111\"],[2,\"bob@y.io\",\"222\"]]", Text(result.Rows));
        var alias = await Run(executor, "SELECT email AS e FROM people WHERE email LIKE 'a%'");
        Assert.Equal("[[\"alice@x.io\"]]", Text(alias.Rows));
    }

    [Theory]
    [InlineData(DataExplorerMaskingMode.Off)]
    [InlineData(DataExplorerMaskingMode.Results)]
    [InlineData(DataExplorerMaskingMode.Strict)]
    public async Task AllowedObjects_IsUnaffectedByTheMode(DataExplorerMaskingMode masking)
    {
        var (executor, _) = Build(masking, o => o.AllowedObjects = ["people"]);
        var result = await Run(executor, "SELECT * FROM other");
        Assert.False(result.Success);
        Assert.Equal(DataExplorerErrorCodes.ObjectNotAllowed, result.ErrorCode);
    }

    [Fact]
    public async Task Browse_StrictRefusesASortByAMaskedColumn_ResultsAndOffSortByIt()
    {
        var strict = await Build(DataExplorerMaskingMode.Strict).Executor.BrowseObjectAsync("s", new DataExplorerBrowseCall { Object = "people", Sort = new DataExplorerBrowseSort { Field = "email" } }, Alice);
        Assert.False(strict.Success);
        Assert.Equal(DataExplorerErrorCodes.MaskedColumn, strict.ErrorCode);

        var results = await Build(DataExplorerMaskingMode.Results).Executor.BrowseObjectAsync("s", new DataExplorerBrowseCall { Object = "people", Sort = new DataExplorerBrowseSort { Field = "email", Descending = true } }, Alice);
        Assert.True(results.Success, results.Error);
        Assert.Equal(["id", "name", "email"], results.Value!.Columns);
        Assert.Equal("[[2,\"bob\",\"***\"],[1,\"alice\",\"***\"]]", Text(results.Value.Rows));

        var off = await Build(DataExplorerMaskingMode.Off).Executor.BrowseObjectAsync("s", new DataExplorerBrowseCall { Object = "people", Sort = new DataExplorerBrowseSort { Field = "email" } }, Alice);
        Assert.True(off.Success, off.Error);
        Assert.Equal(["id", "name", "email", "ssn"], off.Value!.Columns);
        Assert.Equal("[[1,\"alice\",\"alice@x.io\",\"111\"],[2,\"bob\",\"bob@y.io\",\"222\"]]", Text(off.Value.Rows));
    }

    [Theory]
    [InlineData(DataExplorerMaskingMode.Strict)]
    [InlineData(DataExplorerMaskingMode.Results)]
    public async Task Describe_MarksTheMaskedFieldAndHidesTheDroppedOne(DataExplorerMaskingMode masking)
    {
        var described = await Build(masking).Executor.DescribeObjectAsync("s", "people", Alice);
        Assert.True(described.Success, described.Error);
        Assert.Equal("id:False,name:False,email:True", string.Join(",", described.Value!.Fields.Select(f => $"{f.Name}:{f.Masked == true}")));
    }

    [Fact]
    public async Task Describe_OffShowsBothAsTheyAre()
    {
        var off = await Build(DataExplorerMaskingMode.Off).Executor.DescribeObjectAsync("s", "people", Alice);
        Assert.True(off.Success, off.Error);
        Assert.Equal("id:False,name:False,email:False,ssn:False", string.Join(",", off.Value!.Fields.Select(f => $"{f.Name}:{f.Masked == true}")));
    }

    private async Task<(List<string>? Columns, List<object> Rows)> Export(DataExplorerMaskingMode masking, DataExplorerExportRequest request)
    {
        var rows = new List<object>();
        List<string>? columns = null;
        var result = await Build(masking).Executor.ExportRowsAsync(request, Alice, null, (c, r) =>
        {
            if (c != null) columns = c.ToList();
            rows.AddRange(r);
            return Task.CompletedTask;
        });
        Assert.True(result.Success, result.Error);
        return (columns, rows);
    }

    [Fact]
    public async Task Export_MasksAndDropsByNameInStrictAndResults_NothingInOff_AQueryAndAnObject()
    {
        foreach (var request in new[] { new DataExplorerExportRequest { Source = "s", Query = "SELECT id, email, ssn FROM people ORDER BY id" }, new DataExplorerExportRequest { Source = "s", Object = "people" } })
        {
            foreach (var masking in new[] { DataExplorerMaskingMode.Strict, DataExplorerMaskingMode.Results })
            {
                var (columns, rows) = await Export(masking, request);
                Assert.DoesNotContain("ssn", columns!);
                Assert.DoesNotContain(Real, Text(rows));
                Assert.DoesNotContain("111", Text(rows));
            }
            var off = await Export(DataExplorerMaskingMode.Off, request);
            Assert.Contains("ssn", off.Columns!);
            Assert.Contains(Real, Text(off.Rows));
        }
    }

    [Fact]
    public async Task Export_AStrictSourceRefusesTextAResultsSourceTakes()
    {
        var strict = await Build(DataExplorerMaskingMode.Strict).Executor.ExportRowsAsync(new DataExplorerExportRequest { Source = "s", Query = "SELECT email AS e FROM people" }, Alice, null, (_, _) => Task.CompletedTask);
        Assert.False(strict.Success);
        Assert.Equal(DataExplorerErrorCodes.MaskedColumn, strict.ErrorCode);
    }

    [Fact]
    public void TheSourceList_ReportsTheEffectiveMode_OnlyForASourceThatHasRules()
    {
        Assert.Equal(DataExplorerMaskingMode.Strict, Build(null).Registry.GetSources()[0].Masking);
        foreach (var masking in new[] { DataExplorerMaskingMode.Off, DataExplorerMaskingMode.Results, DataExplorerMaskingMode.Strict })
        {
            Assert.Equal(masking, Build(masking).Registry.GetSources()[0].Masking);
        }
        void NoRules(DataExplorerProviderOptions o)
        {
            o.MaskColumns = [];
            o.DropColumns = [];
        }
        Assert.Null(Build(null, NoRules).Registry.GetSources()[0].Masking);
        Assert.Null(Build(DataExplorerMaskingMode.Off, NoRules).Registry.GetSources()[0].Masking);
        // On the wire the value is a lower-case word, and absent without rules
        var withRules = JsonNode.Parse(JsonSerializer.Serialize(Build(DataExplorerMaskingMode.Results).Registry.GetSources(), McpJson.Options))!;
        Assert.Equal("results", withRules[0]!["masking"]!.GetValue<string>());
        var withoutRules = JsonNode.Parse(JsonSerializer.Serialize(Build(DataExplorerMaskingMode.Off, NoRules).Registry.GetSources(), McpJson.Options))!;
        Assert.False(withoutRules[0]!.AsObject().ContainsKey("masking"));
    }

    [Fact]
    public async Task TheSourceList_IsInTheMcpDataSourcesTool()
    {
        var (executor, registry) = Build(DataExplorerMaskingMode.Results);
        var provider = new DataExplorerMcpToolProvider(registry, executor);
        var context = new McpToolContext(null, new ServiceCollection().BuildServiceProvider());
        var tool = (await provider.GetToolsAsync(context, CancellationToken.None)).First(t => t.Name == "data_sources");
        var answer = await tool.CallAsync(new JsonObject(), context, CancellationToken.None);
        Assert.Equal("results", answer.Structured!["sources"]![0]!["masking"]!.GetValue<string>());
    }

    [Fact]
    public void AnUndefinedModeIsAConfigurationError()
    {
        var error = Assert.Throws<ArgumentException>(() => Build((DataExplorerMaskingMode)7));
        Assert.Contains("masking must be one of off, results, strict", error.Message);
    }

    [Fact]
    public void TheModeIsWrittenInLowerCaseOnTheWire()
    {
        Assert.Equal("\"off\"", JsonSerializer.Serialize(DataExplorerMaskingMode.Off));
        Assert.Equal("\"results\"", JsonSerializer.Serialize(DataExplorerMaskingMode.Results));
        Assert.Equal("\"strict\"", JsonSerializer.Serialize(DataExplorerMaskingMode.Strict));
    }
}
