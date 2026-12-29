using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Sql;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests;

// Named @parameter binding (spec: web-cli docs/superpowers/specs/2026-12-19-reports-plugin-design.md, section 15.2), checked
// against the vectors the three servers share (fixtures/reports-param-binding-vectors.json, 67 cases).

public class DataExplorerParameterBindingVectorsTests
{
    private static readonly JsonArray Vectors = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "reports-param-binding-vectors.json")))!.AsArray();

    public static IEnumerable<object[]> Cases() => Enumerable.Range(0, Vectors.Count).Select(i => new object[] { i });

    private static string Json(JsonNode? node) => node?.ToJsonString() ?? "null";

    private static Dictionary<string, object?> Parameters(JsonNode vector) =>
        vector["parameters"]!.AsObject().ToDictionary(p => p.Key, p => (object?)(p.Value == null ? null : JsonSerializer.Deserialize<JsonElement>(p.Value.ToJsonString())));

    private static SqlParameterStyle Style(string style) => style switch
    {
        "dollar" => SqlParameterStyle.Dollar,
        "question" => SqlParameterStyle.Question,
        _ => SqlParameterStyle.Named,
    };

    [Fact]
    public void HasAllSixtySevenCases() => Assert.Equal(67, Vectors.Count);

    [Theory]
    [MemberData(nameof(Cases))]
    public void Vector(int index)
    {
        var vector = Vectors[index]!;
        var query = vector["query"]!.GetValue<string>();
        var style = Style(vector["style"]!.GetValue<string>());
        var parameters = Parameters(vector);
        var name = vector["name"]!.GetValue<string>();

        if (vector["error"] is { } error)
        {
            var thrown = Assert.Throws<MissingParameterException>(() => DataExplorerParameterBinder.Bind(query, parameters, style));
            Assert.Equal(error["code"]!.GetValue<string>(), thrown.Code);
            Assert.Equal(error["parameter"]!.GetValue<string>(), thrown.Parameter);
            Assert.Contains($"@{thrown.Parameter}", thrown.Message);
            return;
        }

        var bound = DataExplorerParameterBinder.Bind(query, parameters, style);
        Assert.Equal(vector["sql"]!.GetValue<string>(), bound.Sql);
        var actual = style == SqlParameterStyle.Named
            ? JsonSerializer.Serialize(bound.NamedValues.OrderBy(v => v.Key, StringComparer.Ordinal).ToDictionary(v => v.Key, v => v.Value))
            : JsonSerializer.Serialize(bound.Values);
        var expected = vector["values"]!;
        var expectedJson = style == SqlParameterStyle.Named
            ? JsonSerializer.Serialize(expected.AsObject().OrderBy(v => v.Key, StringComparer.Ordinal).ToDictionary(v => v.Key, v => JsonSerializer.Deserialize<JsonElement>(Json(v.Value))))
            : Json(expected);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedJson), JsonNode.Parse(actual)), $"{name}: expected {expectedJson} but got {actual}");
    }
}

public class DataExplorerParameterBindingValueTests
{
    [Fact]
    public void PassesDatesAndOtherValuesThroughUnchanged()
    {
        var d = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        var p = new Dictionary<string, object?> { ["d"] = d };
        Assert.Same(d.GetType(), DataExplorerParameterBinder.Bind("SELECT @d", p, SqlParameterStyle.Dollar).Values[0]!.GetType());
        Assert.Equal(d, DataExplorerParameterBinder.Bind("SELECT @d", p, SqlParameterStyle.Dollar).Values[0]);
        Assert.Equal(d, DataExplorerParameterBinder.Bind("SELECT @d", p, SqlParameterStyle.Question).Values[0]);
        Assert.Equal(d, DataExplorerParameterBinder.Bind("SELECT @d", p, SqlParameterStyle.Named).NamedValues["d"]);
    }

    [Fact]
    public void ANullIsAValue_AMissingNameIsNot_AndNamesAreNotInherited()
    {
        Assert.Equal(new object?[] { null }, DataExplorerParameterBinder.Bind("SELECT @a", new Dictionary<string, object?> { ["a"] = null }, SqlParameterStyle.Dollar).Values);
        Assert.Throws<MissingParameterException>(() => DataExplorerParameterBinder.Bind("SELECT @a", new Dictionary<string, object?>(), SqlParameterStyle.Dollar));
        Assert.Throws<MissingParameterException>(() => DataExplorerParameterBinder.Bind("SELECT @a", null, SqlParameterStyle.Named));
        Assert.Throws<MissingParameterException>(() => DataExplorerParameterBinder.Bind("SELECT @ToString", new Dictionary<string, object?>(), SqlParameterStyle.Dollar));
    }

    [Fact]
    public void ArraysFromTypedListsAndJsonExpand()
    {
        var bound = DataExplorerParameterBinder.Bind("SELECT 1 WHERE a IN (@ids) AND b IN (@names)",
            new Dictionary<string, object?> { ["ids"] = new[] { 1, 2 }, ["names"] = JsonSerializer.Deserialize<JsonElement>("[\"x\",\"y\"]") }, SqlParameterStyle.Dollar);
        Assert.Equal("SELECT 1 WHERE a IN ($1, $2) AND b IN ($3, $4)", bound.Sql);
        Assert.Equal(new object?[] { 1, 2, "x", "y" }, bound.Values);
    }

    [Fact]
    public void HasParameters_IsFalseForNone()
    {
        Assert.False(DataExplorerParameterBinder.HasParameters(null));
        Assert.False(DataExplorerParameterBinder.HasParameters(new Dictionary<string, object?>()));
        Assert.True(DataExplorerParameterBinder.HasParameters(new Dictionary<string, object?> { ["a"] = 1 }));
    }

    [Fact]
    public void AnInjectionAttemptStaysAValue()
    {
        var bound = DataExplorerParameterBinder.Bind("SELECT * FROM t WHERE name = @name",
            new Dictionary<string, object?> { ["name"] = "x'; DROP TABLE t; --" }, SqlParameterStyle.Dollar);
        Assert.Equal("SELECT * FROM t WHERE name = $1", bound.Sql);
        Assert.Equal(["x'; DROP TABLE t; --"], bound.Values);
    }
}

/// <summary>The SQLite source binds through the helper: arrays, missing names (as a result's <c>missing_parameter</c>), dates, booleans.</summary>
public sealed class DataExplorerSqliteBindingTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-de-bind-{Guid.NewGuid():N}.db");
    private readonly DataExplorerExecutorService _executor;

    public DataExplorerSqliteBindingTests()
    {
        using (var connection = new SqliteConnection($"Data Source={_file}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"CREATE TABLE sales (id INTEGER PRIMARY KEY, region TEXT, amount REAL, sold_at TEXT, paid INTEGER);
                INSERT INTO sales (region, amount, sold_at, paid) VALUES ('north', 10, '2026-12-01', 1), ('north', 20, '2026-12-02', 0),
                  ('south', 30, '2026-12-03', 1), ('east', 40, '2026-12-04', 0), ('west', 50, '2026-12-05', 1)";
            command.ExecuteNonQuery();
        }
        var registry = new DataExplorerRegistry();
        registry.Register(new SqlDataExplorerProvider($"Data Source={_file}"), new DataExplorerProviderOptions { Name = "shop", Description = "", ReadOnly = false });
        _executor = new DataExplorerExecutorService(registry, NullLogger<DataExplorerExecutorService>.Instance,
            new ServiceCollection().AddSingleton<IAuditStore>(new ListAuditStore()).BuildServiceProvider());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private Task<DataExplorerResult> Run(string query, Dictionary<string, object>? parameters) =>
        _executor.ExecuteAsync(new DataExplorerExecuteRequest { Source = "shop", Query = query, Parameters = parameters });

    private static object J(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static List<object?> Column(DataExplorerResult result, int index) => result.Rows!.Select(r => ((object[])r)[index]).ToList();

    [Fact]
    public async Task BindsAnArrayToAnInList_FromJson()
    {
        var result = await Run("SELECT id FROM sales WHERE region IN (@regions) AND sold_at >= @from ORDER BY id",
            new() { ["regions"] = J("[\"north\",\"south\"]"), ["from"] = "2026-12-02" });
        Assert.True(result.Success, result.Error);
        Assert.Equal([2L, 3L], Column(result, 0));
    }

    [Fact]
    public async Task AnEmptyArrayMatchesNothing()
    {
        var result = await Run("SELECT id FROM sales WHERE region IN (@regions)", new() { ["regions"] = J("[]") });
        Assert.True(result.Success, result.Error);
        Assert.Empty(result.Rows!);
    }

    [Fact]
    public async Task AMissingParameterIsAResultWithTheCode()
    {
        var result = await Run("SELECT id FROM sales WHERE region = @region AND id > @min", new() { ["region"] = "north" });
        Assert.False(result.Success);
        Assert.Equal("missing_parameter", result.ErrorCode);
        Assert.Equal("Missing parameter: @min", result.Error);
    }

    [Fact]
    public async Task ColonAndDollarNamesKeepWorking_AndAtNamesInStringsAndCommentsAreIgnored()
    {
        var colon = await Run("SELECT id FROM sales WHERE id >= :lo AND id <= $hi ORDER BY id", new() { ["lo"] = 2L, ["hi"] = J("3") });
        Assert.True(colon.Success, colon.Error);
        Assert.Equal([2L, 3L], Column(colon, 0));
        var literal = await Run("SELECT '@nope' AS t, id FROM sales WHERE id = @id -- @ignored\n", new() { ["id"] = 1 });
        Assert.True(literal.Success, literal.Error);
        Assert.Equal("@nope", ((object[])literal.Rows![0])[0]);
    }

    [Fact]
    public async Task BindsDatesAsIsoText_BooleansAsIntegers_AndDecimalsAsNumbers()
    {
        var byDate = await Run("SELECT id FROM sales WHERE sold_at < @until ORDER BY id", new() { ["until"] = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc) });
        Assert.True(byDate.Success, byDate.Error);
        Assert.Equal([1L, 2L], Column(byDate, 0));
        Assert.Equal([1L, 3L, 5L], Column(await Run("SELECT id FROM sales WHERE paid = @paid ORDER BY id", new() { ["paid"] = true }), 0));
        Assert.Equal([4L, 5L], Column(await Run("SELECT id FROM sales WHERE amount > @min + 0 ORDER BY id", new() { ["min"] = J("30.5") }), 0));
    }

    [Fact]
    public async Task AnInjectionAttemptStaysAValue()
    {
        var result = await Run("SELECT id FROM sales WHERE region = @region", new() { ["region"] = "north' OR '1'='1" });
        Assert.True(result.Success, result.Error);
        Assert.Empty(result.Rows!);
    }

    [Fact]
    public async Task AQueryWithoutParametersRunsAsWritten()
    {
        var result = await Run("SELECT '@x' AS a, count(*) AS n FROM sales", null);
        Assert.True(result.Success, result.Error);
        Assert.Equal("@x", ((object[])result.Rows![0])[0]);
    }
}
