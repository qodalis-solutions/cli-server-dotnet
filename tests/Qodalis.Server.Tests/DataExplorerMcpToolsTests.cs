using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.DataExplorer.Sql;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// The <c>data_*</c> MCP tools: one test per tool for the happy path, the input schema, an error code, the permission check and
/// (for the tools that can change data) the confirmation flow, plus a test that compares the listed tools with the shared
/// definition <c>mcp-data-tools.json</c> (the Node and Python servers are held to the same file). Port of Python's
/// <c>test_data_explorer_mcp_tools.py</c>; the server is a real one with the users plugin, so the permissions are the ones of
/// the callers' groups.
/// </summary>
[Collection(DataExplorerTimingCollection.Name)]
public sealed class DataExplorerMcpToolsTests : IAsyncLifetime
{
    private static readonly string[] AllTools =
    [
        "data_sources", "data_schema", "data_query", "data_objects", "data_describe", "data_browse", "data_count", "data_explain",
        "data_relations", "data_access", "data_cancel", "data_export",
        "data_saved_list", "data_saved_get", "data_saved_create", "data_saved_update", "data_saved_delete", "data_saved_run",
    ];

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-dx-mcp-{Guid.NewGuid():N}.db");
    private UsersTestHost _h = null!;
    private RoutesFakeProvider _full = null!;
    private readonly Dictionary<string, string> _tokens = [];

    public async Task InitializeAsync()
    {
        using (var connection = new SqliteConnection($"Data Source={_file}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT); INSERT INTO notes (body) VALUES ('a'), ('b'), ('c');";
            command.ExecuteNonQuery();
        }
        _full = new RoutesFakeProvider();
        _h = await UsersTestHost.StartAsync(kestrel: true, configureQd: qd =>
        {
            qd.AddMcp();
            qd.Services.AddSingleton<IDataExplorerSavedQueryStore>(new MemoryDataExplorerSavedQueryStore());
            qd.AddDataExplorerProvider(_full, o => { o.Name = "full"; o.Description = "Test db"; o.ExportPermissions = ["data:export"]; });
            qd.AddDataExplorerProvider(new RoutesFakeProvider(), o => { o.Name = "capped"; o.Description = "c"; o.ExportMaxRows = 5; });
            qd.AddDataExplorerProvider(new RoutesFakeProvider(), o => { o.Name = "restricted"; o.Description = "r"; o.AllowedObjects = ["users"]; });
            qd.AddDataExplorerProvider(new RoutesFakeProvider(), o => { o.Name = "billing"; o.Description = "b"; o.RequiredPermissions = ["data:billing"]; });
            qd.AddDataExplorerSql($"Data Source={_file}", o => { o.Name = "lite"; o.Description = "SQLite"; o.ReadOnly = false; });
        });
        var root = await _h.RootTokenAsync();
        _tokens["querier"] = await _h.UserWithPermissionsAsync(root, "querier", "data:query", "commands:execute");
        _tokens["other"] = await _h.UserWithPermissionsAsync(root, "other", "data:query", "commands:execute");
        _tokens["manager"] = await _h.UserWithPermissionsAsync(root, "manager", "data:query", "data:manage", "commands:execute");
        _tokens["exporter"] = await _h.UserWithPermissionsAsync(root, "exporter", "data:query", "data:export", "commands:execute");
        _tokens["nodata"] = await _h.UserWithPermissionsAsync(root, "nodata", "data:billing", "commands:execute");
    }

    public async Task DisposeAsync()
    {
        await _h.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private Task<JsonElement> Call(string name, object args, string who = "querier") => Mcp.CallAsync(_h.Client, name, args, _tokens[who]);

    private async Task<List<JsonElement>> Listed(string who = "manager") => (await Mcp.ToolsAsync(_h.Client, _tokens[who])).Where(t => t.GetProperty("name").GetString()!.StartsWith("data_")).ToList();

    private static JsonElement ErrorOf(JsonElement result)
    {
        Assert.True(result.GetProperty("isError").GetBoolean(), result.ToString());
        return result.GetProperty("structuredContent");
    }

    private static JsonElement Structured(JsonElement result) => result.GetProperty("structuredContent");

    private static string Code(JsonElement error) => error.GetProperty("errorCode").GetString()!;

    private async Task<int> ProtocolCodeAsync(string name, object args, string who = "querier") =>
        (await Mcp.ErrorAsync(_h.Client, "tools/call", new { name, arguments = args }, _tokens[who])).Code;

    private static string[] Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!).ToArray();

    // ── The list ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ListsEveryToolForACallerWithDataQuery()
    {
        Assert.Equal(AllTools, (await Listed()).Select(t => t.GetProperty("name").GetString()).ToArray());
    }

    [Fact]
    public async Task TheDataCommandIsServedByTheDedicatedToolsOnly_ByExposeToMcpFalse_NoDuplicateNamesAndNoToolOfTheCommandTree()
    {
        var data = _h.Service<ICliCommandRegistry>().FindProcessor("data")!;
        // the general mechanism (the todo command's), not a special case by type
        Assert.False(data.ExposeToMcp ?? true);
        var names = (await Mcp.ToolsAsync(_h.Client, _tokens["manager"])).Select(t => t.GetProperty("name").GetString()!).ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(AllTools.Length, names.Count(n => n.StartsWith("data_", StringComparison.Ordinal)));
        Assert.Equal(18, AllTools.Length);
        // `data saved show` would have been `data_saved_show`: the dedicated tool is `data_saved_get`
        Assert.DoesNotContain("data_saved_show", names);
        // the command provider makes no tool out of the data tree
        var generated = new Qodalis.Server.Mcp.CommandsMcpToolProvider(_h.Service<ICliCommandRegistry>(), _h.Service<ICliCommandExecutorService>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance).AllTools();
        Assert.NotEmpty(generated);
        Assert.DoesNotContain(generated, t => t.Name == "data" || t.Name.StartsWith("data_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HidesEveryToolFromACallerWithoutDataQueryAndRefusesTheCall()
    {
        Assert.Empty(await Listed("nodata"));
        foreach (var name in AllTools)
        {
            Assert.Equal(-32602, await ProtocolCodeAsync(name, new { source = "full", query = "SELECT 1", @object = "users", id = "x", requestId = "r", name = "n", version = 1 }, "nodata"));
        }
    }

    [Fact]
    public async Task AnnotationsMarkTheReadsAndTheToolsThatCanChangeData()
    {
        var byName = (await Listed()).ToDictionary(t => t.GetProperty("name").GetString()!);
        foreach (var name in new[] { "data_sources", "data_schema", "data_objects", "data_describe", "data_browse", "data_count", "data_explain", "data_relations", "data_access", "data_export", "data_saved_list", "data_saved_get" })
            Assert.Equal("""{"readOnlyHint":true}""", byName[name].GetProperty("annotations").GetRawText().Replace(" ", ""));
        foreach (var name in new[] { "data_query", "data_saved_run", "data_saved_update", "data_saved_delete" })
            Assert.Equal("""{"destructiveHint":true}""", byName[name].GetProperty("annotations").GetRawText().Replace(" ", ""));
        Assert.Equal("""{"readOnlyHint":false,"destructiveHint":false}""", byName["data_cancel"].GetProperty("annotations").GetRawText().Replace(" ", ""));
    }

    [Fact]
    public async Task EveryDescriptionSaysWhatTheToolDoesAndEveryPropertyIsDescribed()
    {
        foreach (var tool in await Listed())
        {
            var name = tool.GetProperty("name").GetString();
            Assert.True(tool.GetProperty("description").GetString()!.Length > 40, name);
            var schema = tool.GetProperty("inputSchema");
            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
            foreach (var prop in schema.GetProperty("properties").EnumerateObject())
            {
                var described = prop.Value.TryGetProperty("description", out var d) && d.GetString()!.Length > 20;
                Assert.True(described || prop.Name is "field" or "descending", $"{name}.{prop.Name}");
            }
        }
    }

    [Fact]
    public async Task MatchesTheSharedDefinitionMcpDataToolsJson()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "data-explorer-fixtures", "mcp-data-tools.json");
        var expected = ((JsonArray)JsonNode.Parse(File.ReadAllText(path))!["tools"]!).Select(t => (JsonObject)t!).ToList();
        var listed = (await Listed()).Select(t => JsonNode.Parse(t.GetRawText())!.AsObject()).ToList();
        Assert.Equal(expected.Select(t => t["name"]!.GetValue<string>()), listed.Select(t => t["name"]!.GetValue<string>()));
        for (var i = 0; i < expected.Count; i++)
        {
            foreach (var key in new[] { "name", "description", "annotations", "inputSchema" })
            {
                Assert.True(JsonNode.DeepEquals(expected[i][key], listed[i][key]), $"{expected[i]["name"]}.{key}: {expected[i][key]?.ToJsonString()} <> {listed[i][key]?.ToJsonString()}");
            }
        }
    }

    [Fact]
    public void TheSharedDefinitionCopyEqualsTheSpecFileWhenItIsReachable()
    {
        var copy = Path.Combine(AppContext.BaseDirectory, "data-explorer-fixtures", "mcp-data-tools.json");
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            foreach (var web in new[] { "wt-dx-web-cli", "web-cli" })
            {
                var candidate = Path.Combine(dir.FullName, web, "docs", "superpowers", "specs", "mcp-data-tools.json");
                if (File.Exists(candidate))
                {
                    Assert.Equal(File.ReadAllBytes(candidate), File.ReadAllBytes(copy));
                    return;
                }
            }
        }
    }

    // ── Sources and schema ───────────────────────────────────────────────

    [Fact]
    public async Task DataSources_ListsKindTermsAndCapabilitiesOfTheSourcesTheCallerMayUse()
    {
        var sources = Structured(await Call("data_sources", new { })).GetProperty("sources").EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!);
        Assert.Contains("full", sources.Keys);
        Assert.Contains("lite", sources.Keys);
        Assert.DoesNotContain("billing", sources.Keys);
        Assert.Equal("relational", sources["full"].GetProperty("kind").GetString());
        Assert.False(string.IsNullOrEmpty(sources["full"].GetProperty("terms").GetProperty("object").GetString()));
        Assert.Equal("page", sources["full"].GetProperty("capabilities").GetProperty("browse").GetString());
        Assert.True(sources["full"].GetProperty("capabilities").GetProperty("savedQueries").GetBoolean());
        Assert.False(sources["lite"].GetProperty("readOnly").GetBoolean());
        Assert.True(sources["full"].GetProperty("readOnly").GetBoolean());
    }

    [Fact]
    public async Task DataSources_MarksManageSavedQueriesOnlyForAManager()
    {
        foreach (var (who, expected) in new[] { ("querier", false), ("manager", true) })
        {
            var sources = Structured(await Call("data_sources", new { }, who)).GetProperty("sources").EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!);
            Assert.Equal(expected, sources["full"].GetProperty("capabilities").GetProperty("manageSavedQueries").GetBoolean());
        }
    }

    [Fact]
    public async Task DataSchema_ListsTheTablesAndRefusesAnUnknownSourceWithACode()
    {
        var schema = Structured(await Call("data_schema", new { source = "restricted" }));
        Assert.Equal(["users"], schema.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        var failed = ErrorOf(await Call("data_schema", new { source = "zzz" }));
        Assert.Equal("unknown_source", Code(failed));
        Assert.Contains("zzz", failed.GetProperty("error").GetString());
        Assert.Equal("forbidden", Code(ErrorOf(await Call("data_schema", new { source = "billing" }))));
    }

    // ── data_query and the confirmation flow ─────────────────────────────

    [Fact]
    public async Task Query_RunsAReadAndAnswersTheRestAnswerAsStructuredContent()
    {
        var result = await Call("data_query", new { source = "lite", query = "SELECT id, body FROM notes ORDER BY id", parameters = new { } });
        Assert.False(result.GetProperty("isError").GetBoolean());
        var data = Structured(result);
        Assert.True(data.GetProperty("success").GetBoolean());
        Assert.Equal("lite", data.GetProperty("source").GetString());
        Assert.Equal(["id", "body"], Strings(data.GetProperty("columns")));
        Assert.Equal(3, data.GetProperty("rowCount").GetInt32());
        Assert.False(data.GetProperty("truncated").GetBoolean());
        Assert.Equal("[1,\"a\"]", data.GetProperty("rows")[0].GetRawText());
        var text = Mcp.Text(result);
        Assert.Contains("id | body", text);
        Assert.Contains("(3 rows)", text);
    }

    [Fact]
    public async Task Query_BindsNamedParameters()
    {
        var data = Structured(await Call("data_query", new { source = "lite", query = "SELECT body FROM notes WHERE id = @id", parameters = new { id = 2 } }));
        Assert.Equal("[[\"b\"]]", data.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Query_AFailureIsAToolErrorWithTheCode()
    {
        var failed = ErrorOf(await Call("data_query", new { source = "zzz", query = "SELECT 1" }));
        Assert.Equal("unknown_source", Code(failed));
        Assert.False(failed.GetProperty("success").GetBoolean());
        Assert.Equal("forbidden", Code(ErrorOf(await Call("data_query", new { source = "billing", query = "SELECT 1" }))));
        Assert.Equal("read_only", Code(ErrorOf(await Call("data_query", new { source = "full", query = "DELETE FROM users" }))));
        Assert.Equal("missing_parameter", Code(ErrorOf(await Call("data_query", new { source = "lite", query = "SELECT @nope", parameters = new { other = 1 } }))));
    }

    [Fact]
    public async Task Query_AWriteIsNotRunWithoutConfirmedTrueAndTheFirstCallSaysWhatItWouldChange()
    {
        var first = await Call("data_query", new { source = "lite", query = "DELETE FROM notes WHERE id = 3" });
        Assert.False(first.GetProperty("isError").GetBoolean());
        var data = Structured(first);
        Assert.False(data.GetProperty("success").GetBoolean());
        Assert.Equal("confirmation_required", Code(data));
        var statement = data.GetProperty("confirmation").GetProperty("statements")[0];
        Assert.Equal("notes", statement.GetProperty("object").GetString());
        Assert.Equal(1, statement.GetProperty("estimatedRows").GetInt32());
        Assert.StartsWith("NOT EXECUTED", Mcp.Text(first));
        // nothing ran
        Assert.Equal("[[3]]", Structured(await Call("data_query", new { source = "lite", query = "SELECT count(*) FROM notes" })).GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Query_TheTokenOfThePreviewRunsItOnce_ConfirmedTrueIsIgnored_AndANonBooleanIsRefused()
    {
        const string insert = "INSERT INTO notes (body) VALUES ('d')";
        Assert.Equal(-32602, await ProtocolCodeAsync("data_query", new { source = "lite", query = insert, confirmed = "yes" }));
        // confirmed: true alone runs nothing
        var ignored = await Call("data_query", new { source = "lite", query = insert, confirmed = true });
        Assert.Equal("confirmation_required", Code(Structured(ignored)));
        var token = Structured(ignored).GetProperty("confirmation").GetProperty("token").GetString();
        Assert.Contains(token!, Mcp.Text(ignored));
        var done = await Call("data_query", new { source = "lite", query = insert, confirmationToken = token });
        Assert.False(done.GetProperty("isError").GetBoolean());
        Assert.True(Structured(done).GetProperty("success").GetBoolean());
        Assert.Equal(1, Structured(done).GetProperty("affectedRows").GetInt32());
        // single use
        Assert.Equal("confirmation_required", Code(Structured(await Call("data_query", new { source = "lite", query = insert, confirmationToken = token }))));
        const string delete = "DELETE FROM notes WHERE body = 'd'";
        var deleteToken = Structured(await Call("data_query", new { source = "lite", query = delete })).GetProperty("confirmation").GetProperty("token").GetString();
        var removed = await Call("data_query", new { source = "lite", query = delete, confirmationToken = deleteToken });
        Assert.Equal(1, Structured(removed).GetProperty("affectedRows").GetInt32());
    }

    // ── parameterTypes on the tools that run a statement (follow-up 2 of the Node fixes) ──

    private const string BigInteger = "9007199254740993";
    private const string BigDecimal = "12345678901234567890.12";

    [Fact]
    public async Task ParameterTypes_DataQueryBindsAnExactNumber_AndWithoutTheTypesItStaysText()
    {
        // SQLite names the storage class it was given: an integer for the typed number, text for the untyped one (and the digits stay exact)
        var parameters = new { n = BigInteger, d = BigDecimal };
        var typed = Structured(await Call("data_query", new { source = "lite", query = "SELECT typeof(@n) AS t, @n AS n, @d AS d", parameters, parameterTypes = new { n = "integer", d = "decimal" } }));
        Assert.Equal($"[[\"integer\",\"{BigInteger}\",\"{BigDecimal}\"]]", typed.GetProperty("rows").GetRawText());
        var plain = Structured(await Call("data_query", new { source = "lite", query = "SELECT typeof(@n) AS t, @n AS n, @d AS d", parameters }));
        Assert.Equal($"[[\"text\",\"{BigInteger}\",\"{BigDecimal}\"]]", plain.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task ParameterTypes_DataExplainAndDataExportTakeThemToo()
    {
        var parameters = new { n = BigInteger };
        var explain = await Call("data_explain", new { source = "lite", query = "SELECT @n AS n", parameters, parameterTypes = new { n = "integer" } });
        Assert.False(explain.GetProperty("isError").GetBoolean(), explain.ToString());
        var typed = await Call("data_export", new { source = "lite", query = "SELECT typeof(@n) AS t", parameters, parameterTypes = new { n = "integer" }, format = "json" });
        Assert.Contains("\"t\":\"integer\"", Mcp.Text(typed));
        var plain = await Call("data_export", new { source = "lite", query = "SELECT typeof(@n) AS t", parameters, format = "json" });
        Assert.Contains("\"t\":\"text\"", Mcp.Text(plain));
        Assert.Equal("invalid_parameter", Code(ErrorOf(await Call("data_explain", new { source = "lite", query = "SELECT @n AS n", parameters = new { n = "1e5" }, parameterTypes = new { n = "integer" } }))));
        Assert.Equal("invalid_parameter", Code(ErrorOf(await Call("data_export", new { source = "lite", query = "SELECT @n AS n", parameters = new { n = "abc" }, parameterTypes = new { n = "decimal" } }))));
    }

    [Fact]
    public async Task ParameterTypes_DataSavedRunTypesTheMergedParameters()
    {
        var made = await Create(name: "exact", query: "SELECT typeof(@n) AS t, typeof(@m) AS m", parameters: new { n = BigInteger });
        var typed = Structured(await Call("data_saved_run", new { id = IdOf(made), parameters = new { m = BigInteger }, parameterTypes = new { n = "integer", m = "integer" } }));
        Assert.Equal("[[\"integer\",\"integer\"]]", typed.GetProperty("rows").GetRawText());
        var plain = Structured(await Call("data_saved_run", new { id = IdOf(made), parameters = new { m = BigInteger } }));
        Assert.Equal("[[\"text\",\"text\"]]", plain.GetProperty("rows").GetRawText());
        await Call("data_saved_delete", new { id = IdOf(made) });
    }

    [Fact]
    public async Task ParameterTypes_ABadLiteralIsInvalidParameter_AnUnknownTypeIsAnInvalidArgument_ANonObjectIsRefusedBySchema()
    {
        Assert.Equal("invalid_parameter", Code(ErrorOf(await Call("data_query", new { source = "lite", query = "SELECT @n AS n", parameters = new { n = "1e5" }, parameterTypes = new { n = "integer" } }))));
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_query", new { source = "lite", query = "SELECT @n AS n", parameters = new { n = "1" }, parameterTypes = new { n = "bignum" } }))));
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_query", new { source = "lite", query = "SELECT @n AS n", parameters = new { n = "1" }, parameterTypes = new { n = 5 } }))));
        Assert.Equal(-32602, await ProtocolCodeAsync("data_query", new { source = "lite", query = "SELECT 1", parameterTypes = "integer" }));
        Assert.Equal(-32602, await ProtocolCodeAsync("data_explain", new { source = "lite", query = "SELECT 1", parameterTypes = new[] { "x" } }));
    }

    [Fact]
    public async Task ParameterTypes_AWriteStillNeedsItsTokenAndTheTokenCoversTheTypes()
    {
        const string query = "UPDATE notes SET body = body WHERE id = @id";
        var first = Structured(await Call("data_query", new { source = "lite", query, parameters = new { id = "2" }, parameterTypes = new { id = "integer" } }));
        var token = first.GetProperty("confirmation").GetProperty("token").GetString();
        // Another type is another statement: the token of the first does not cover it
        Assert.Equal("confirmation_required", Code(Structured(await Call("data_query", new { source = "lite", query, parameters = new { id = "2" }, parameterTypes = new { id = "decimal" }, confirmationToken = token }))));
    }

    [Fact]
    public async Task Query_AScriptRunsOneStatementOrAllWithSeveralResultSets()
    {
        const string script = "SELECT 1 AS a; SELECT 2 AS b";
        var both = Structured(await Call("data_query", new { source = "lite", query = script }));
        Assert.Equal([["a"], ["b"]], both.GetProperty("results").EnumerateArray().Select(r => Strings(r.GetProperty("columns"))).ToArray());
        var second = Structured(await Call("data_query", new { source = "lite", query = script, statement = 1 }));
        Assert.Equal(["b"], Strings(second.GetProperty("columns")));
        Assert.Equal("not_supported", Code(ErrorOf(await Call("data_query", new { source = "lite", query = script, statement = 5 }))));
    }

    [Fact]
    public async Task Query_TheRowCapMarksTheAnswerTruncated()
    {
        var capped = Structured(await Call("data_query", new { source = "lite", query = "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < 5000) SELECT x FROM n" }));
        Assert.True(capped.GetProperty("truncated").GetBoolean());
        Assert.Equal(capped.GetProperty("rowCount").GetInt32(), capped.GetProperty("rows").GetArrayLength());
        Assert.True(capped.GetProperty("rowCount").GetInt32() <= 1000);
    }

    [Fact]
    public async Task Query_RejectsABadInputBeforeItRuns()
    {
        foreach (var args in new object[] { new { source = "lite" }, new { query = "SELECT 1" }, new { source = "lite", query = "SELECT 1", extra = 1 }, new { source = 3, query = "SELECT 1" } })
            Assert.Equal(-32602, await ProtocolCodeAsync("data_query", args));
        Assert.Equal(-32602, await ProtocolCodeAsync("data_query", new { source = "lite", query = "SELECT 1", confirmed = "yes" }));
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_query", new { source = "lite", query = "SELECT 1", requestId = new string('x', 129) }))));
    }

    // ── Objects, describe, browse, count, explain ────────────────────────

    [Fact]
    public async Task ObjectsDescribeBrowseCountAndExplain_AnswerTheRestAnswers()
    {
        var objects = Structured(await Call("data_objects", new { source = "full", size = 2 }));
        Assert.Equal(("full", 3), (objects.GetProperty("source").GetString(), objects.GetProperty("total").GetInt32()));
        Assert.Equal(2, objects.GetProperty("items").GetArrayLength());
        Assert.Equal(["audit"], Structured(await Call("data_objects", new { source = "full", q = "aud" })).GetProperty("items").EnumerateArray().Select(o => o.GetProperty("name").GetString()));
        Assert.Equal(2, Structured(await Call("data_describe", new { source = "full", @object = "users" })).GetProperty("fields").GetArrayLength());
        Assert.Equal(2, Structured(await Call("data_browse", new { source = "full", @object = "users", sort = new { field = "id", descending = true }, page = 1, size = 10 })).GetProperty("rowCount").GetInt32());
        Assert.Equal("{\"source\":\"full\",\"object\":\"users\",\"count\":2,\"estimated\":false}", Structured(await Call("data_count", new { source = "full", @object = "users" })).GetRawText().Replace(" ", ""));
        var explain = Structured(await Call("data_explain", new { source = "full", query = "SELECT 1" }));
        Assert.Equal(("tree", "Seq Scan"), (explain.GetProperty("format").GetString(), explain.GetProperty("plan").GetProperty("label").GetString()));
    }

    [Fact]
    public async Task Structured_EachFailureCarriesItsCode()
    {
        Assert.Equal("unknown_source", Code(ErrorOf(await Call("data_objects", new { source = "zzz" }))));
        Assert.Equal("forbidden", Code(ErrorOf(await Call("data_objects", new { source = "billing" }))));
        Assert.Contains(Code(ErrorOf(await Call("data_describe", new { source = "restricted", @object = "audit" }))), new[] { "unknown_object", "not_found", "forbidden" });
        Assert.Contains(Code(ErrorOf(await Call("data_browse", new { source = "full", @object = "nope" }))), new[] { "unknown_object", "not_found" });
        Assert.False(string.IsNullOrEmpty(ErrorOf(await Call("data_count", new { source = "full", @object = "a b" })).GetProperty("error").GetString()));
        Assert.Equal("read_only", Code(ErrorOf(await Call("data_explain", new { source = "full", query = "DELETE FROM users" }))));
    }

    [Fact]
    public async Task Structured_PageAndSizeOutsideTheRangeAreRefused()
    {
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_objects", new { source = "full", size = 1000 }))));
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_browse", new { source = "full", @object = "users", page = 0 }))));
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_browse", new { source = "full", @object = "users", sort = new { field = "" } }))));
    }

    // ── Relations and access ─────────────────────────────────────────────

    [Fact]
    public async Task Relations_OfASqliteSourceAnswersTheTablesAndTheirForeignKeys()
    {
        var data = Structured(await Call("data_relations", new { source = "lite", q = "notes", limit = 10 }));
        Assert.Equal("lite", data.GetProperty("source").GetString());
        Assert.False(data.GetProperty("truncated").GetBoolean());
        Assert.Equal(0, data.GetProperty("relations").GetArrayLength());
        Assert.Equal(["notes"], data.GetProperty("objects").EnumerateArray().Select(o => o.GetProperty("name").GetString()));
        Assert.Equal(1, data.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task RelationsAndAccess_FailWithACodeWhereTheSourceCannot()
    {
        Assert.Equal("not_supported", Code(ErrorOf(await Call("data_relations", new { source = "full" }))));
        Assert.Equal("not_supported", Code(ErrorOf(await Call("data_access", new { source = "full" }))));
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_relations", new { source = "lite", limit = 501 }))));
        Assert.Equal("forbidden", Code(ErrorOf(await Call("data_relations", new { source = "billing" }))));
    }

    [Fact]
    public async Task Access_ShowsGrantsAndRolesOnlyToACallerWithDataManage()
    {
        var plain = Structured(await Call("data_access", new { source = "lite", refresh = true }));
        Assert.Equal("lite", plain.GetProperty("source").GetString());
        Assert.False(plain.TryGetProperty("grants", out _));
        Assert.False(plain.TryGetProperty("roles", out _));
        var manager = Structured(await Call("data_access", new { source = "lite", refresh = true }, "manager"));
        Assert.True(manager.GetProperty("objects").GetProperty("total").GetInt32() >= 1);
    }

    // ── Cancel ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Cancel_StopsARunningRequestByItsId()
    {
        _full.Slow = new TaskCompletionSource<CancellationToken>();
        var running = Call("data_query", new { source = "full", query = "SELECT 'slow'", requestId = "mcp-run-1" });
        await _full.Slow.Task;
        var stopped = await Call("data_cancel", new { requestId = "mcp-run-1" });
        Assert.False(stopped.GetProperty("isError").GetBoolean());
        Assert.Equal("{\"cancelled\":true,\"requestId\":\"mcp-run-1\"}", Structured(stopped).GetRawText().Replace(" ", ""));
        var finished = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("cancelled", Code(ErrorOf(finished)));
    }

    [Fact]
    public async Task Cancel_AnUnknownIdAndAnotherCallersIdAreNotFound()
    {
        Assert.Equal("not_found", Code(ErrorOf(await Call("data_cancel", new { requestId = "nothing" }))));
        _full.Slow = new TaskCompletionSource<CancellationToken>();
        var running = Call("data_query", new { source = "full", query = "SELECT 'slow'", requestId = "mcp-run-2" }, "other");
        var signal = await _full.Slow.Task;
        Assert.Equal("not_found", Code(ErrorOf(await Call("data_cancel", new { requestId = "mcp-run-2" }))));
        Assert.False((await Call("data_cancel", new { requestId = "mcp-run-2" }, "other")).GetProperty("isError").GetBoolean());
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(signal.IsCancellationRequested);
    }

    // ── Export ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Export_ReturnsTheRowsAsTextInEachFormat()
    {
        var csv = await Call("data_export", new { source = "lite", query = "SELECT id, body FROM notes ORDER BY id" }, "exporter");
        Assert.Equal("id,body\r\n1,a\r\n2,b\r\n3,c\r\n", Mcp.Text(csv));
        var s = Structured(csv);
        Assert.Equal(("lite", "csv", 3, false, 1000), (s.GetProperty("source").GetString(), s.GetProperty("format").GetString(), s.GetProperty("rows").GetInt32(), s.GetProperty("truncated").GetBoolean(), s.GetProperty("maxRows").GetInt32()));
        var asJson = await Call("data_export", new { source = "lite", query = "SELECT id FROM notes ORDER BY id", format = "json" });
        Assert.Equal("[{\"id\":1},{\"id\":2},{\"id\":3}]", JsonNode.Parse(Mcp.Text(asJson))!.ToJsonString());
        var nd = await Call("data_export", new { source = "lite", @object = "notes", format = "ndjson" });
        Assert.Equal(["a", "b", "c"], Mcp.Text(nd).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!["body"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Export_StopsAtMaxRowsAndSaysSo()
    {
        var cut = await Call("data_export", new { source = "lite", query = "SELECT id FROM notes ORDER BY id", maxRows = 2, format = "ndjson" });
        Assert.Equal("{\"id\":1}\n{\"id\":2}\n", Mcp.Text(cut));
        Assert.Equal((2, true, 2), (Structured(cut).GetProperty("rows").GetInt32(), Structured(cut).GetProperty("truncated").GetBoolean(), Structured(cut).GetProperty("maxRows").GetInt32()));
        var exact = await Call("data_export", new { source = "lite", query = "SELECT id FROM notes", maxRows = 3 });
        Assert.False(Structured(exact).GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Export_TheSourceExportLimitApplies()
    {
        var capped = Structured(await Call("data_export", new { source = "capped", query = "SELECT 'many'", format = "ndjson" }));
        Assert.Equal(5, capped.GetProperty("rows").GetInt32());
        Assert.True(capped.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Export_NeedsTheSourceExportPermissionAndAQueryThatReads()
    {
        Assert.Equal("forbidden", Code(ErrorOf(await Call("data_export", new { source = "full", query = "SELECT 1" }))));
        Assert.False((await Call("data_export", new { source = "full", query = "SELECT 1" }, "exporter")).GetProperty("isError").GetBoolean());
        Assert.Equal("not_supported", Code(ErrorOf(await Call("data_export", new { source = "lite", query = "DELETE FROM notes" }))));
    }

    [Fact]
    public async Task Export_RefusesABadInputWithACode()
    {
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_export", new { source = "lite" }))));
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_export", new { source = "lite", query = "SELECT 1", @object = "notes" }))));
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_export", new { source = "lite", query = "SELECT 1", maxRows = 0 }))));
        Assert.Equal(-32602, await ProtocolCodeAsync("data_export", new { source = "lite", query = "SELECT 1", format = "xml" }));
        Assert.Equal("unknown_source", Code(ErrorOf(await Call("data_export", new { source = "zzz", query = "SELECT 1" }))));
    }

    // ── Saved queries ────────────────────────────────────────────────────

    private async Task<JsonElement> Create(string who = "querier", string name = "all notes", string source = "lite", string query = "SELECT body FROM notes WHERE id > @min ORDER BY id", object? parameters = null, bool? shared = null)
    {
        var body = new Dictionary<string, object?> { ["name"] = name, ["source"] = source, ["query"] = query, ["parameters"] = parameters ?? new { min = 1 } };
        if (shared != null) body["shared"] = shared;
        var result = await Call("data_saved_create", body, who);
        Assert.False(result.GetProperty("isError").GetBoolean(), result.ToString());
        return Structured(result).Clone();
    }

    private static string IdOf(JsonElement saved) => saved.GetProperty("id").GetString()!;

    [Fact]
    public async Task Saved_CreatesGetsListsAndDeletesAQuery()
    {
        var made = await Create();
        Assert.Equal(("all notes", "lite", "sql", false, 1), (made.GetProperty("name").GetString(), made.GetProperty("source").GetString(), made.GetProperty("language").GetString(), made.GetProperty("shared").GetBoolean(), made.GetProperty("version").GetInt32()));
        Assert.Equal(made.GetRawText(), Structured(await Call("data_saved_get", new { id = IdOf(made) })).GetRawText());
        var listed = Structured(await Call("data_saved_list", new { scope = "mine", q = "notes" }));
        Assert.True(listed.GetProperty("total").GetInt32() >= 1);
        Assert.Contains(IdOf(made), listed.GetProperty("items").EnumerateArray().Select(IdOf));
        Assert.Equal($"{{\"deleted\":true,\"id\":\"{IdOf(made)}\"}}", Structured(await Call("data_saved_delete", new { id = IdOf(made) })).GetRawText().Replace(" ", ""));
        Assert.Equal(404, ErrorOf(await Call("data_saved_get", new { id = IdOf(made) })).GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task Saved_APrivateQueryIsNotSeenByAnotherCallerAndASharedOneNeedsDataManage()
    {
        var priv = await Create(name: "mine only");
        Assert.Equal("Unknown saved query.", ErrorOf(await Call("data_saved_get", new { id = IdOf(priv) }, "other")).GetProperty("error").GetString());
        Assert.DoesNotContain(IdOf(priv), Structured(await Call("data_saved_list", new { }, "other")).GetProperty("items").EnumerateArray().Select(IdOf));
        Assert.Equal("forbidden", Code(ErrorOf(await Call("data_saved_create", new { name = "team", source = "lite", query = "SELECT 1", shared = true }))));
        var shared = await Create("manager", name: "team", shared: true);
        Assert.True(shared.GetProperty("shared").GetBoolean());
        Assert.False((await Call("data_saved_get", new { id = IdOf(shared) }, "other")).GetProperty("isError").GetBoolean());
        Assert.Equal("forbidden", Code(ErrorOf(await Call("data_saved_delete", new { id = IdOf(shared) }, "other"))));
        Assert.Equal("forbidden", Code(ErrorOf(await Call("data_saved_update", new { id = IdOf(shared), version = 1, name = "x", query = "SELECT 1", source = "lite" }, "other"))));
        await Call("data_saved_delete", new { id = IdOf(shared) }, "manager");
        await Call("data_saved_delete", new { id = IdOf(priv) });
    }

    [Fact]
    public async Task Saved_UpdateChecksTheVersionAndAnswersTheCurrentQueryOnAConflict()
    {
        var made = await Create(name: "versioned");
        var updated = Structured(await Call("data_saved_update", new { id = IdOf(made), name = "versioned", query = made.GetProperty("query").GetString(), source = "lite", version = 1, description = "now with a description" }));
        Assert.Equal((2, "now with a description"), (updated.GetProperty("version").GetInt32(), updated.GetProperty("description").GetString()));
        var conflict = ErrorOf(await Call("data_saved_update", new { id = IdOf(made), version = 1, name = "stale", query = "SELECT 1", source = "lite" }));
        Assert.Equal("version_conflict", Code(conflict));
        Assert.Equal(2, conflict.GetProperty("current").GetProperty("version").GetInt32());
        await Call("data_saved_delete", new { id = IdOf(made) });
    }

    [Fact]
    public async Task Saved_RefusesABadInputAndASourceTheCallerMayNotUse()
    {
        Assert.Equal(400, ErrorOf(await Call("data_saved_create", new { name = "x", query = "SELECT 1", source = "billing" })).GetProperty("status").GetInt32());
        Assert.Equal(400, ErrorOf(await Call("data_saved_create", new Dictionary<string, object?> { ["name"] = "x", ["query"] = "SELECT 1", ["source"] = null })).GetProperty("status").GetInt32());
        Assert.Equal(-32602, await ProtocolCodeAsync("data_saved_list", new { scope = "everything" }));
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_saved_list", new { size = 500 }))));
    }

    [Fact]
    public async Task Saved_RunsAQueryByIdOrByNameWithParameterValues()
    {
        var made = await Create(name: "run me");
        Assert.Equal("[[\"b\"],[\"c\"]]", Structured(await Call("data_saved_run", new { id = IdOf(made) })).GetProperty("rows").GetRawText());
        Assert.Equal("[[\"c\"]]", Structured(await Call("data_saved_run", new { name = "RUN ME", parameters = new { min = 2 } })).GetProperty("rows").GetRawText());
        Assert.Equal(404, ErrorOf(await Call("data_saved_run", new { name = "no such query" })).GetProperty("status").GetInt32());
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_saved_run", new { }))));
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_saved_run", new { id = IdOf(made), name = "run me" }))));
        await Call("data_saved_delete", new { id = IdOf(made) });
    }

    [Fact]
    public async Task Saved_ANameTwoQueriesShareIsAmbiguousUnlessOneIsYours()
    {
        var mine = await Create("other", name: "twin");
        var theirs = await Create("manager", name: "twin", shared: true, query: "SELECT 'shared'", parameters: new { });
        // the caller's own query wins over a shared one with the same name; a caller with no own one runs the shared one
        Assert.Equal("[[\"b\"],[\"c\"]]", Structured(await Call("data_saved_run", new { name = "twin" }, "other")).GetProperty("rows").GetRawText());
        Assert.Equal("[[\"shared\"]]", Structured(await Call("data_saved_run", new { name = "twin" })).GetProperty("rows").GetRawText());
        var again = await Create("other", name: "twin");
        Assert.Equal("ambiguous_name", Code(ErrorOf(await Call("data_saved_run", new { name = "twin" }, "other"))));
        foreach (var (made, who) in new[] { (mine, "other"), (again, "other"), (theirs, "manager") })
            await Call("data_saved_delete", new { id = IdOf(made) }, who);
    }

    [Fact]
    public async Task Saved_AWriteIsNotRunWithoutConfirmedTrue()
    {
        var made = await Create(name: "remove one", query: "DELETE FROM notes WHERE id = @id", parameters: new { id = 3 });
        var first = await Call("data_saved_run", new { id = IdOf(made) });
        Assert.False(first.GetProperty("isError").GetBoolean());
        Assert.Equal("confirmation_required", Code(Structured(first)));
        Assert.Equal("[[3]]", Structured(await Call("data_query", new { source = "lite", query = "SELECT count(*) FROM notes" })).GetProperty("rows").GetRawText());
        await Call("data_saved_delete", new { id = IdOf(made) });
    }

    [Fact]
    public async Task Saved_AQueryWithNoSourceNeedsOneToRunAndRunsUnderTheCallersPermissions()
    {
        var anywhere = Structured(await Call("data_saved_create", new Dictionary<string, object?> { ["name"] = "anywhere", ["source"] = null, ["language"] = "sql", ["query"] = "SELECT 1 AS one" })).Clone();
        Assert.Equal("invalid_argument", Code(ErrorOf(await Call("data_saved_run", new { id = IdOf(anywhere) }))));
        Assert.Equal("[[1]]", Structured(await Call("data_saved_run", new { id = IdOf(anywhere), source = "lite" })).GetProperty("rows").GetRawText());
        Assert.Equal("forbidden", Code(ErrorOf(await Call("data_saved_run", new { id = IdOf(anywhere), source = "billing" }))));
        await Call("data_saved_delete", new { id = IdOf(anywhere) });
    }
}
