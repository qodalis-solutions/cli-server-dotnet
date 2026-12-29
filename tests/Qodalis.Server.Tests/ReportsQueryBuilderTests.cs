using System.Text.Json;
using Qodalis.Server.Plugin.Reports;

namespace Qodalis.Server.Tests;

/// <summary>Beyond the shared vectors: what an injection attempt does, leniency, and the type of a parameter value.</summary>
public class ReportsQueryBuilderTests
{
    private static readonly SourceSchema Schema = new() { Tables = [new SourceTable { Name = "users", Columns = [new SourceColumn { Name = "id" }, new SourceColumn { Name = "name" }, new SourceColumn { Name = "created_at", Type = "timestamptz" }] }] };

    private static ReportQueryModel Model(string json) => JsonSerializer.Deserialize<ReportQueryModel>(json, ReportsJson.Options)!;

    [Fact]
    public void AnInjectionAttemptStaysAValue()
    {
        var model = Model("""{ "from": { "table": "users" }, "columns": [{ "column": "id" }], "where": [{ "column": "name", "op": "=", "value": "x'; DROP TABLE users; --" }] }""");
        var q = ReportsQueryBuilder.Compile(model, "postgres", Schema);
        Assert.Equal("SELECT \"users\".\"id\" AS \"id\" FROM \"users\" WHERE \"users\".\"name\" = @p0", q.Sql);
        Assert.Equal("x'; DROP TABLE users; --", q.Parameters["p0"]);
    }

    [Fact]
    public void AnIdentifierThatIsNotInTheSchemaIsRefused()
    {
        var model = Model("""{ "from": { "table": "users" }, "columns": [{ "column": "id\"; drop table users; --" }] }""");
        var e = Assert.Throws<ReportException>(() => ReportsQueryBuilder.Compile(model, "postgres", Schema));
        Assert.Equal("unknown_column", e.Code);
        Assert.Equal(400, e.Status);
    }

    [Fact]
    public void AMissingParameterBindsNullWhenLenient_AndFailsOtherwise()
    {
        var model = Model("""{ "from": { "table": "users" }, "columns": [{ "column": "id" }], "where": [{ "column": "created_at", "op": "inRange", "value": { "param": "range" } }] }""");
        var lenient = ReportsQueryBuilder.Compile(model, "postgres", Schema, null, new CompileOptions { Lenient = true });
        Assert.Null(lenient.Parameters["p0"]);
        Assert.Null(lenient.Parameters["p1"]);
        var e = Assert.Throws<ReportException>(() => ReportsQueryBuilder.Compile(model, "postgres", Schema));
        Assert.Equal("invalid_parameter", e.Code);
        Assert.Equal("range", e.Extra["parameter"]);
    }

    [Fact]
    public void ParameterValuesComeFromAResolvedRangeOrAMultiEnumList()
    {
        var model = Model("""{ "from": { "table": "users" }, "columns": [{ "column": "id" }], "where": [{ "column": "created_at", "op": "inRange", "value": { "param": "range" } }, { "column": "name", "op": "in", "value": { "param": "names" } }] }""");
        var values = new Dictionary<string, object?> { ["range"] = new ReportRange("2026-12-01T00:00:00.000Z", "2026-12-08T00:00:00.000Z"), ["names"] = new List<string> { "a", "b" } };
        var q = ReportsQueryBuilder.Compile(model, "mssql", Schema, values);
        Assert.EndsWith("WHERE [users].[created_at] >= @p0 AND [users].[created_at] < @p1 AND [users].[name] IN (@p2, @p3)", q.Sql);
        Assert.Equal(["p0", "p1", "p2", "p3"], q.Parameters.Keys.ToArray());
        Assert.Equal("2026-12-01T00:00:00.000Z", q.Parameters["p0"]);
        Assert.Equal("b", q.Parameters["p3"]);
    }

    [Fact]
    public void ALimitAboveMaxRowsIsRefused()
    {
        var model = Model("""{ "from": { "table": "users" }, "columns": [{ "column": "id" }], "limit": 500 }""");
        var e = Assert.Throws<ReportException>(() => ReportsQueryBuilder.Compile(model, "postgres", Schema, null, new CompileOptions { MaxRows = 100 }));
        Assert.Equal("invalid_definition", e.Code);
        Assert.Equal("model.limit", e.Extra["path"]);
    }
}
