using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Services;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Tests;

/// <summary>
/// The class of <c>data_query</c> and <c>data_saved_run</c> by the statement (spec 5.1): <c>read</c> for what only reads, <c>change</c> for one statement that
/// writes, <c>destructive</c> for what cannot be undone or cannot be told. The statement is read by the data explorer's own lexer and policy, with the source's
/// dialect, not by patterns. Driven by every case of the shared vectors (<c>dataQueryClasses</c>).
/// </summary>
public sealed class DataQueryClassesTests : IAsyncLifetime
{
    private McpPlainHost _h = null!;
    private IQdTools _tools = null!;

    private static string Language(string name) => name switch
    {
        "sql" => "Sql", "shell" => "Shell", "json" => "Json", "redis" => "Redis", "elasticsearch" => "Elasticsearch", _ => "Graphql",
    };

    private static string SourceOf(string language, string? dialect, bool readOnly) => $"v-{language}-{dialect ?? "none"}-{(readOnly ? "ro" : "rw")}";

    private static IEnumerable<(string Name, DataExplorerLanguage Language, DataExplorerDialect? Dialect, bool ReadOnly)> Sources()
    {
        yield return ("ro", DataExplorerLanguage.Sql, null, true);
        yield return ("rw", DataExplorerLanguage.Sql, null, false);
        yield return ("pg", DataExplorerLanguage.Sql, DataExplorerDialect.Postgres, false);
        yield return ("mongo", DataExplorerLanguage.Shell, null, false);
        yield return ("redis", DataExplorerLanguage.Redis, null, false);
        yield return ("mongoro", DataExplorerLanguage.Shell, null, true);
        foreach (var c in AiVectors.Root["dataQueryClasses"]!["cases"]!.AsArray())
        {
            var language = c!["language"]!.GetValue<string>();
            var dialect = c["dialect"]?.GetValue<string>();
            var readOnly = c["readOnly"]!.GetValue<bool>();
            yield return (SourceOf(language, dialect, readOnly), Enum.Parse<DataExplorerLanguage>(Language(language)),
                dialect == null ? null : Enum.Parse<DataExplorerDialect>(dialect, true), readOnly);
        }
    }

    public async Task InitializeAsync()
    {
        _h = await ToolTestKit.OpenAsync(qd =>
        {
            qd.Services.AddSingleton<IDataExplorerSavedQueryStore>(new MemoryDataExplorerSavedQueryStore());
            foreach (var s in Sources().DistinctBy(s => s.Name))
                qd.AddDataExplorerProvider(new FakeDataExplorerProvider(), o =>
                {
                    o.Name = s.Name;
                    o.Description = s.Name;
                    o.Language = s.Language;
                    o.Dialect = s.Dialect;
                    o.ReadOnly = s.ReadOnly;
                });
        });
        _tools = _h.Host.Services.GetRequiredService<IQdTools>();
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task<string> ClassOf(string source, object? query) =>
        (await _tools.ClassifyAsync(null, "data_query", new JsonObject { ["source"] = source, ["query"] = query is string s ? s : null })).ToString().ToLowerInvariant();

    [Fact]
    public async Task Select_1_is_read_an_insert_or_update_is_change()
    {
        Assert.Equal("read", await ClassOf("rw", "select 1"));
        Assert.Equal("change", await ClassOf("rw", "update t set a = 1 where id = 2"));
        Assert.Equal("change", await ClassOf("rw", "insert into t (a) values (1)"));
    }

    [Fact]
    public async Task Any_statement_on_a_source_that_enforces_read_only_is_read_because_the_source_refuses_what_writes()
    {
        Assert.Equal("read", await ClassOf("ro", "update t set a = 1"));
        Assert.Equal("read", await ClassOf("ro", "drop table t"));
        Assert.Equal("read", await ClassOf("mongoro", "db.c.insertOne({a: 1})"));
    }

    [Fact]
    public async Task Several_statements_or_a_text_that_cannot_be_told_take_the_most_dangerous_class()
    {
        foreach (var text in new[]
                 {
                     "select 1; drop table t", "select 1;drop table t", "select 1 ; /* hi */ delete from t", "WITH x AS (DELETE FROM t RETURNING *) SELECT * FROM x",
                     "select * into copy from t", "exec sp_who", "call do_it()", "SeLeCt 1; DrOp TaBlE t", "/* select */ drop table t", "", "select 1 --\n; drop table t",
                 })
            Assert.NotEqual("read", await ClassOf("rw", text));
        Assert.Equal("destructive", await ClassOf("rw", "select 1; drop table t"));
        Assert.Equal("destructive", await ClassOf("rw", "exec sp_who"));
        Assert.Equal("destructive", await ClassOf("pg", "select 1; delete from t"));
    }

    [Fact]
    public async Task A_read_with_comments_or_casing_is_still_read_a_write_hidden_by_them_is_not()
    {
        Assert.Equal("read", await ClassOf("rw", "/* note */ SeLeCt 1 -- trailing"));
        Assert.Equal("read", await ClassOf("rw", "select 1 as \"drop table t\""));
    }

    [Fact]
    public async Task Mongo_and_redis_writes_are_not_read_and_a_mongo_text_that_does_not_parse_is_destructive()
    {
        Assert.Equal("read", await ClassOf("mongo", "db.c.find({})"));
        Assert.Equal("change", await ClassOf("mongo", "db.c.insertOne({a: 1})"));
        Assert.Equal("destructive", await ClassOf("mongo", "db.c.updateMany({}, {$set: {a: 1}})"));
        Assert.Equal("destructive", await ClassOf("mongo", "db.c.deleteMany({})"));
        Assert.Equal("change", await ClassOf("mongo", "db.c.deleteMany({a: 1})"));
        Assert.NotEqual("read", await ClassOf("mongo", "db.c.drop()"));
        Assert.NotEqual("read", await ClassOf("mongo", "db.c.aggregate([{$out: \"x\"}])"));
        Assert.Equal("destructive", await ClassOf("mongo", "not json at all"));
        Assert.Equal("read", await ClassOf("redis", "GET key"));
        Assert.NotEqual("read", await ClassOf("redis", "FLUSHALL"));
        Assert.NotEqual("read", await ClassOf("redis", "SET a 1"));
    }

    [Fact]
    public async Task Every_case_of_the_shared_vectors_gets_its_class()
    {
        var cases = AiVectors.Root["dataQueryClasses"]!["cases"]!.AsArray();
        Assert.True(cases.Count > 20);
        var wrong = new List<string>();
        foreach (var c in cases)
        {
            var source = SourceOf(c!["language"]!.GetValue<string>(), c["dialect"]?.GetValue<string>(), c["readOnly"]!.GetValue<bool>());
            var query = c["query"]!.GetValue<string>();
            var got = await ClassOf(source, query);
            if (got != c["class"]!.GetValue<string>()) wrong.Add($"{source}: {query} -> {got}, the vectors say {c["class"]}");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public async Task Arguments_that_are_not_a_source_and_a_text_or_an_unknown_source_are_destructive()
    {
        Assert.Equal(QdToolClass.Destructive, await _tools.ClassifyAsync(null, "data_query", new JsonObject()));
        Assert.Equal("destructive", await ClassOf("nope", "select 1"));
        Assert.Equal(QdToolClass.Destructive, await _tools.ClassifyAsync(null, "data_query", new JsonObject { ["source"] = "rw", ["query"] = 42 }));
    }

    [Fact]
    public async Task Data_saved_run_is_classed_from_the_saved_statement()
    {
        async Task<string> Create(string name, string text)
        {
            var r = await _tools.CallAsync(null, "data_saved_create", new JsonObject { ["name"] = name, ["source"] = "rw", ["language"] = "sql", ["query"] = text });
            Assert.False(r.IsError, r.Text);
            return r.Structured!["id"]!.GetValue<string>();
        }
        var reader = await Create("reader", "select 1");
        var writer = await Create("writer", "update t set a = 1 where id = 2");
        var multi = await Create("multi", "select 1; drop table t");
        async Task<QdToolClass> Run(JsonObject args) => await _tools.ClassifyAsync(null, "data_saved_run", args);
        Assert.Equal(QdToolClass.Read, await Run(new JsonObject { ["id"] = reader }));
        Assert.Equal(QdToolClass.Change, await Run(new JsonObject { ["id"] = writer }));
        Assert.Equal(QdToolClass.Destructive, await Run(new JsonObject { ["id"] = multi }));
        Assert.Equal(QdToolClass.Change, await Run(new JsonObject { ["name"] = "writer" }));
        Assert.Equal(QdToolClass.Destructive, await Run(new JsonObject { ["id"] = "missing" }));
        Assert.Equal(QdToolClass.Destructive, await Run(new JsonObject()));
    }

    [Fact]
    public async Task The_tools_own_class_without_arguments_stays_destructive_for_the_vectors_of_tool_classes()
    {
        Assert.Equal(QdToolClass.Destructive, await _tools.ClassifyAsync(null, "data_query", new JsonObject()));
        Assert.Equal(QdToolClass.Destructive, await _tools.ClassifyAsync(null, "data_saved_run", new JsonObject()));
    }
}
