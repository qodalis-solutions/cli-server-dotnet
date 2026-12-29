using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests;

/// <summary>
/// The shared vectors of the names a statement declares or assigns itself (a copy of web-cli
/// <c>docs/superpowers/specs/2026-12-27-sql-declared-names-vectors.json</c>): every vector runs here, plus the executor messages.
/// </summary>
public partial class DataExplorerDeclaredNamesTests
{
    private const string FileName = "2026-12-27-sql-declared-names-vectors.json";
    private static readonly string CopyPath = Path.Combine(AppContext.BaseDirectory, "data-explorer-fixtures", FileName);

    private static readonly Lazy<JsonObject> Vectors = new(() => (JsonObject)JsonNode.Parse(File.ReadAllText(CopyPath))!);

    /// <summary>The spec file in the workspace, when the tests run inside it.</summary>
    private static string? SpecPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "wt-dx-web-cli", "docs", "superpowers", "specs", FileName);
            if (File.Exists(candidate)) return candidate;
            candidate = Path.Combine(dir.FullName, "web-cli", "docs", "superpowers", "specs", FileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>The Python-only styles map to the ones this binder has.</summary>
    private static SqlParameterStyle StyleOf(string name) => name switch
    {
        "named" or "pyformat" => SqlParameterStyle.Named,
        "question" or "format" => SqlParameterStyle.Question,
        "dollar" => SqlParameterStyle.Dollar,
        _ => throw new InvalidOperationException($"unknown style {name}"),
    };

    public static IEnumerable<object[]> DeclaredCases() => ((JsonArray)Vectors.Value["declared"]!).Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });

    public static IEnumerable<object[]> BindCases() => ((JsonArray)Vectors.Value["bind"]!).Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });

    [Fact]
    public void TheVectorsFileHasTheExpectedCases()
    {
        Assert.Equal(38, ((JsonArray)Vectors.Value["declared"]!).Count);
        Assert.Equal(10, ((JsonArray)Vectors.Value["bind"]!).Count);
    }

    [Fact]
    public void TheCopyEqualsTheSpecFileWhenItIsReachable()
    {
        var spec = SpecPath();
        if (spec == null) return;
        Assert.Equal(File.ReadAllBytes(spec), File.ReadAllBytes(CopyPath));
    }

    [Theory]
    [MemberData(nameof(DeclaredCases))]
    public void Declared(int index, string name)
    {
        var c = (JsonObject)((JsonArray)Vectors.Value["declared"]!)[index]!;
        var expected = c["declared"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal(expected, DataExplorerParameterBinder.DeclaredNames(c["query"]!.GetValue<string>(), StyleOf(c["style"]!.GetValue<string>())).ToList());
        Assert.NotNull(name);
    }

    [GeneratedRegex(@"%\((\w+)\)s")]
    private static partial Regex PyFormat();

    private static string Normalise(string sql, string style) => style switch
    {
        "pyformat" => PyFormat().Replace(sql, "@$1"),
        "format" => sql.Replace("%s", "?"),
        _ => sql,
    };

    private static Dictionary<string, object?> ParametersOf(JsonObject c) =>
        c["parameters"]!.AsObject().ToDictionary(kv => kv.Key, kv => (object?)(kv.Value == null ? null : JsonSerializer.Deserialize<JsonElement>(kv.Value.ToJsonString())));

    [Theory]
    [MemberData(nameof(BindCases))]
    public void Bind(int index, string name)
    {
        var c = (JsonObject)((JsonArray)Vectors.Value["bind"]!)[index]!;
        var styleName = c["style"]!.GetValue<string>();
        var style = StyleOf(styleName);
        var query = c["query"]!.GetValue<string>();
        var parameters = ParametersOf(c);
        var scriptDeclared = c["scriptDeclared"]?.AsArray().Select(n => n!.GetValue<string>()).ToList();
        if (c["error"] is JsonObject error)
        {
            var thrown = Assert.Throws<MissingParameterException>(() => DataExplorerParameterBinder.Bind(query, parameters, style, scriptDeclared));
            Assert.Equal(error["code"]!.GetValue<string>(), thrown.Code);
            Assert.Contains($"@{error["parameter"]!.GetValue<string>()}", thrown.Message);
            return;
        }
        var bound = DataExplorerParameterBinder.Bind(query, parameters, style, scriptDeclared);
        Assert.Equal(Normalise(c["sql"]!.GetValue<string>(), styleName), bound.Sql);
        var values = c["values"]!;
        if (values is JsonArray list)
        {
            Assert.Equal(list.Select(v => v!.ToJsonString()).ToList(), bound.Values.Select(v => JsonSerializer.Serialize(v)).ToList());
        }
        else
        {
            var wanted = values.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value!.ToJsonString());
            Assert.Equal(wanted, bound.NamedValues.ToDictionary(kv => kv.Key, kv => JsonSerializer.Serialize(kv.Value)));
        }
        Assert.Equal(c["declared"]!.AsArray().Select(n => n!.GetValue<string>()).ToList(), bound.Declared.ToList());
        Assert.Equal(c["ignored"]!.AsArray().Select(n => n!.GetValue<string>()).ToList(), bound.Ignored.ToList());
        Assert.NotNull(name);
    }

    [Fact]
    public void IgnoredMessages_NameTheSuppliedAndTheWrittenSpelling_OnePerName_InTheOrderTheStatementWritesThem()
    {
        var messages = DataExplorerParameterBinder.IgnoredParameterMessages(
            "DECLARE @Total int; SET @n = 1; SELECT @total, @n",
            new Dictionary<string, object?> { ["n"] = 1, ["total"] = 2, ["p"] = 3 },
            SqlParameterStyle.Named);
        Assert.Equal(
        [
            "The value given for @total is not used: the statement declares or assigns @Total itself.",
            "The value given for @n is not used: the statement declares or assigns @n itself.",
        ], messages.ToList());
        Assert.Empty(DataExplorerParameterBinder.IgnoredParameterMessages("SELECT 1", new Dictionary<string, object?> { ["n"] = 1 }, SqlParameterStyle.Named));
        Assert.Empty(DataExplorerParameterBinder.IgnoredParameterMessages("DECLARE @n int", null, SqlParameterStyle.Named));
        Assert.Empty(DataExplorerParameterBinder.IgnoredParameterMessages("DECLARE @n int", new Dictionary<string, object?> { ["n"] = 1 }, SqlParameterStyle.Dollar));
    }

    [Fact]
    public void SystemVariables_AreNeverParameters()
    {
        var bound = DataExplorerParameterBinder.Bind("SELECT @@ROWCOUNT, @p", new Dictionary<string, object?> { ["p"] = 1 }, SqlParameterStyle.Named);
        Assert.Equal("SELECT @@ROWCOUNT, @p", bound.Sql);
        Assert.Equal(["p"], bound.NamedValues.Keys.ToList());
    }

    [Fact]
    public void UnusedParameterMessages_FollowTheDialect()
    {
        var parameters = new Dictionary<string, object> { ["x"] = 1 };
        IReadOnlyList<string> Of(DataExplorerDialect dialect, string query) => DataExplorerSets.UnusedParameterMessages(new DataExplorerProviderOptions { Name = "d", Description = "d", Dialect = dialect }, query, parameters);
        Assert.Single(Of(DataExplorerDialect.Mssql, "DECLARE @x int"));
        Assert.Single(Of(DataExplorerDialect.Sqlite, "SET @x = 1"));
        Assert.Single(Of(DataExplorerDialect.Mysql, "SELECT @x := 1"));
        Assert.Empty(Of(DataExplorerDialect.Postgres, "SELECT @x := 1"));
    }
}
