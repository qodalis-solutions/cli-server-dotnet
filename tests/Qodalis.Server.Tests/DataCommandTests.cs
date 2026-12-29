using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.DataExplorer.Sql;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// A provider for the <c>data</c> command tests: a query with the word <c>slow</c> waits for its token to be cancelled (the token the
/// provider was given is what the test looks at), a query with <c>pause</c> waits 400 ms and answers, access answers a fixed account
/// with roles and grants. <c>boom</c> fails with a message that holds a connection string.
/// </summary>
internal sealed class CommandFakeProvider : IDataExplorerProvider
{
    private readonly object _gate = new();
    private TaskCompletionSource<CancellationToken>? _slow;

    /// <summary>Armed by a test before a slow request: completes with the token the provider was given.</summary>
    public Task<CancellationToken> ArmSlow()
    {
        lock (_gate) return (_slow = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    /// <summary>The token of the last <c>pause</c> query and whether it was cancelled when the query answered.</summary>
    public bool? PausedCancelled { get; private set; }

    public DataExplorerCapabilityHints? Capabilities => new() { Cancel = DataExplorerCancelMode.Database };

    public async Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        if (context.Query.Contains("boom")) throw new InvalidOperationException("connect failed: postgres://app:hunter2@db.internal:5432/main password=hunter2");
        if (context.Query.Contains("slow"))
        {
            lock (_gate) _slow?.TrySetResult(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        if (context.Query.Contains("pause"))
        {
            // What the /execute route hands a command that awaits a real database for a while
            await Task.Delay(400, cancellationToken);
            PausedCancelled = cancellationToken.IsCancellationRequested;
        }
        return new DataExplorerResult { Success = true, Source = context.Options.Name, Columns = ["n"], Rows = [new object?[] { 1 }!], RowCount = 1 };
    }

    public Task<DataExplorerAccessResult?> DescribeAccessAsync(DataExplorerAccessRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult<DataExplorerAccessResult?>(new DataExplorerAccessResult
        {
            Account = new DataExplorerAccessAccount { Name = "app", Host = "h", Database = "d", Superuser = false },
            Roles = ["reader"],
            Server = new DataExplorerAccessServer { Product = "Fake", Version = "1" },
            Summary = new DataExplorerAccessSummary { Read = DataExplorerAccessLevel.All, Write = DataExplorerAccessLevel.None },
            Objects = [new DataExplorerAccessObject { Object = "notes", Privileges = ["select"] }],
            Grants = ["GRANT SELECT ON notes TO app"],
            Notes = ["a note"],
        });
}

/// <summary>The server of the <c>data</c> command tests: protected by the users plugin, the real SQLite provider and a fake one.</summary>
public sealed class DataCommandFixture : IAsyncLifetime
{
    public const string Big = "9007199254740993";
    public const string Decimal = "12345678901234567890.25";
    public static readonly string Esc = ((char)27).ToString();

    public string File { get; } = Path.Combine(Path.GetTempPath(), $"qd-dx-cmd-{Guid.NewGuid():N}.db");
    public UsersTestHost Host { get; private set; } = null!;
    internal CommandFakeProvider Fake { get; } = new();
    public Dictionary<string, string> Tokens { get; } = [];
    public ICliCommandRegistry Registry => Host.Service<ICliCommandRegistry>();

    /// <summary>Runs SQL on the database file directly (a test resets what it changes).</summary>
    public void Sql(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={File}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public async Task InitializeAsync()
    {
        Sql($@"CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT, owner TEXT);
            INSERT INTO notes (body, owner) VALUES ('a', 'x'), ('b', 'y'), ('c', 'z');
            INSERT INTO notes (body, owner) VALUES ('{Esc}[31mred{Esc}[0m', 'esc');
            CREATE TABLE other (id INTEGER);
            CREATE TABLE refs (id INTEGER PRIMARY KEY, note_id INTEGER REFERENCES notes(id));
            CREATE TABLE big (n INTEGER);
            INSERT INTO big VALUES ({Big});");
        Host = await UsersTestHost.StartAsync(kestrel: true, configureQd: qd =>
        {
            qd.Services.AddSingleton<IDataExplorerSavedQueryStore>(new MemoryDataExplorerSavedQueryStore());
            qd.AddDataExplorerSql($"Data Source={File}", o => { o.Name = "lite"; o.Description = "SQLite"; o.ReadOnly = false; });
            qd.AddDataExplorerSql($"Data Source={File}", o => { o.Name = "ro"; o.Description = "Read-only SQLite"; });
            qd.AddDataExplorerSql($"Data Source={File}", o => { o.Name = "masked"; o.Description = "Masked"; o.MaskColumns = ["body"]; });
            qd.AddDataExplorerSql($"Data Source={File}", o => { o.Name = "restricted"; o.Description = "Restricted"; o.AllowedObjects = ["notes"]; });
            qd.AddDataExplorerProvider(Fake, o => { o.Name = "fake"; o.Description = "Fake"; });
            qd.AddDataExplorerProvider(new FailingCommandProvider(), o => { o.Name = "broken"; o.Description = "Broken"; });
        });
        var root = await Host.RootTokenAsync();
        Tokens["querier"] = await Host.UserWithPermissionsAsync(root, "querier", "data:query", "commands:execute");
        Tokens["other"] = await Host.UserWithPermissionsAsync(root, "other", "data:query", "commands:execute");
        Tokens["manager"] = await Host.UserWithPermissionsAsync(root, "manager", "data:query", "data:manage", "commands:execute");
        Tokens["nodata"] = await Host.UserWithPermissionsAsync(root, "nodata", "commands:execute");
    }

    public async Task DisposeAsync()
    {
        await Host.DisposeAsync();
        SqliteConnection.ClearAllPools();
        System.IO.File.Delete(File);
    }
}

/// <summary>A provider whose every query fails with a message that holds a connection string.</summary>
internal sealed class FailingCommandProvider : IDataExplorerProvider
{
    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("connect failed: postgres://app:hunter2@db.internal:5432/main password=hunter2");
}

/// <summary>What a command line answered through <c>POST /api/v1/qd/execute</c>.</summary>
internal sealed record CommandRun(int Status, JsonNode? Body)
{
    public int ExitCode => Body?["exitCode"]?.GetValue<int>() ?? -1;

    public JsonArray Outputs => Body?["outputs"] as JsonArray ?? [];

    /// <summary>The text blocks joined by new lines (the other blocks as JSON).</summary>
    public string Text => string.Join('\n', Outputs.Select(o => o?["value"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : o?.ToJsonString()));

    /// <summary>Every block as JSON text.</summary>
    public string All => Outputs.ToJsonString();

    public List<JsonNode> Tables => [.. Outputs.Where(o => o?["type"]?.GetValue<string>() == "table").Select(o => o!)];

    public JsonNode? JsonText => JsonNode.Parse(Text);

    public JsonNode? KeyValue(string key) =>
        (Outputs.First(o => o?["type"]?.GetValue<string>() == "key-value")!["entries"] as JsonArray)!.First(e => e?["key"]?.GetValue<string>() == key)!["value"];

    public string Plain => CliOutputDowngrade.RenderText(Outputs.Deserialize<List<CliServerOutput>>(OutputV2VectorTests.Json)!);
}

/// <summary>
/// The <c>data</c> server command: every sub-command through the real <c>POST /api/v1/qd/execute</c> route, on a protected server (the
/// users plugin) with the real SQLite provider and a fake one. Held to the REST routes (<c>--json</c> equals the REST answer; the same
/// refusals), to the confirmation flow, to exact numeric parameters and to the MCP tool list (<c>mcp-data-tools.json</c>: every tool
/// has a sub-command and every sub-command a tool). Port of Node's <c>data-command.test.ts</c>.
/// </summary>
[Collection(DataExplorerTimingCollection.Name)]
public sealed class DataCommandTests(DataCommandFixture f) : IClassFixture<DataCommandFixture>
{
    private const string De = "/api/qd/data-explorer";

    // ── helpers ──────────────────────────────────────────────────────────

    private async Task<CommandRun> Execute(string line, string? token, CancellationToken ct = default)
    {
        var body = JsonSerializer.SerializeToNode(ConfigCommands.Body(line, f.Registry))!.AsObject();
        body["outputVersion"] = 2;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await f.Host.Client.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        return new CommandRun((int)response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    private Task<CommandRun> Run(string line, string who = "querier") => Execute(line, f.Tokens[who]);

    /// <summary>The line parsed by the server's parser (which ends the options at <c>--</c>, as the web CLI does), then sent as a request.</summary>
    private async Task<CommandRun> RunParsed(string line, string who = "querier")
    {
        var parsed = CliPluginCommandExecutor.Parse(f.Registry, line);
        var body = JsonSerializer.SerializeToNode(new { command = parsed.Command, chainCommands = parsed.ChainCommands, positionals = parsed.Positionals, value = parsed.Value, args = parsed.Args, rawCommand = line, outputVersion = 2 })!;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", f.Tokens[who]);
        using var response = await f.Host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new CommandRun((int)response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    private async Task<(int Status, JsonNode? Body)> Rest(HttpMethod method, string url, object? body = null, string who = "querier")
    {
        var res = await f.Host.SendAsync(method, De + url, f.Tokens[who], body);
        var text = await res.Content.ReadAsStringAsync();
        return ((int)res.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    /// <summary>The volatile timing left out.</summary>
    private static JsonNode? Stable(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                var copy = new JsonObject();
                foreach (var (key, value) in o) if (key != "executionTime") copy[key] = Stable(value);
                return copy;
            case JsonArray a:
                return new JsonArray(a.Select(Stable).ToArray());
            default:
                return node?.DeepClone();
        }
    }

    private async Task Same(string line, Task<(int Status, JsonNode? Body)> response, int exitCode = 0)
    {
        var run = await Run(line);
        Assert.Equal(exitCode, run.ExitCode);
        var expected = Stable((await response).Body);
        var actual = Stable(run.JsonText);
        Assert.True(JsonNode.DeepEquals(expected, actual), $"{line}\nREST:    {expected?.ToJsonString()}\ncommand: {actual?.ToJsonString()}");
    }

    private static List<JsonNode?> Col(JsonNode table, int index) => [.. (table["rows"] as JsonArray)!.Select(r => (r as JsonArray)![index]?.DeepClone())];

    private static string[] Names(JsonNode table, int index) => [.. Col(table, index).Select(c => c!.GetValue<string>())];

    // ── The tree and its help ────────────────────────────────────────────

    [Fact]
    public void IsRegisteredByTheDataExplorerAsData_WithASubCommandForEveryOperationAndHelpWithExamples()
    {
        var data = f.Registry.FindProcessor("data")!;
        Assert.NotNull(data);
        Assert.Equal(["data:query"], data.RequiredPermissions);
        Assert.Equal(["sources", "schema", "objects", "describe", "count", "browse", "query", "explain", "cancel", "export", "relations", "access", "saved"], data.Processors!.Select(p => p.Command));
        Assert.Equal(["list", "show", "create", "update", "delete", "run"], data.Processors!.First(p => p.Command == "saved").Processors!.Select(p => p.Command));
        Assert.Contains("--json", data.Documentation);
        Assert.NotEmpty(data.Examples!);
        foreach (var (path, tool) in DataCommandProcessor.Tools)
        {
            var words = path.Split(' ');
            var leaf = f.Registry.FindProcessor("data", words)!;
            Assert.True(leaf != null, tool);
            Assert.True(leaf!.Description.Length > 10, path);
            Assert.NotEmpty(leaf.Examples!);
            Assert.Contains($"data {path}", leaf.Documentation);
            Assert.Contains(leaf.Parameters!, p => p.Name == "json");
        }
        Assert.Null(f.Registry.FindProcessor("data-explorer"));
    }

    [Fact]
    public void CoversEveryMcpDataToolAndNoMore_McpDataToolsJson()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "data-explorer-fixtures", "mcp-data-tools.json");
        var tools = ((JsonArray)JsonNode.Parse(File.ReadAllText(path))!["tools"]!).Select(t => t!["name"]!.GetValue<string>()).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Assert.Equal(18, tools.Count);
        Assert.Equal(tools, DataCommandProcessor.Tools.Values.OrderBy(n => n, StringComparer.Ordinal).ToList());
        // every tool's name is a sub-command path ("data_saved_get" is `data saved get`, an alias of `show`), and every sub-command a tool
        foreach (var tool in tools)
        {
            var processor = f.Registry.FindProcessor("data")!;
            foreach (var word in tool["data_".Length..].Split('_'))
            {
                var next = CliCommandNames.Find(processor.Processors, word);
                Assert.True(next != null, $"{tool}: {word}");
                processor = next!;
            }
        }
        foreach (var path2 in DataCommandProcessor.Tools.Keys) Assert.NotNull(f.Registry.FindProcessor("data", path2.Split(' ')));
    }

    [Fact]
    public async Task DataAloneListsTheSubCommands()
    {
        var r = await Run("data");
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("sources", r.Text);
        Assert.Contains("saved", r.Text);
    }

    // ── Every sub-command ────────────────────────────────────────────────

    [Fact]
    public async Task Sources_ATableOfTheSourcesTheCallerMayUse()
    {
        var r = await Run("data sources");
        Assert.Equal(0, r.ExitCode);
        var table = r.Tables[0];
        Assert.Equal(["broken", "fake", "lite", "masked", "restricted", "ro"], Names(table, 0).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Contains("Capabilities", table["headers"]!.AsArray().Select(h => h!.GetValue<string>()));
    }

    [Fact]
    public async Task SchemaObjectsDescribeAndCount_AnswerTablesAndKeyValueBlocks()
    {
        Assert.Subset(new HashSet<string>(Names((await Run("data schema lite")).Tables[0], 0)), new HashSet<string> { "notes", "other" });
        var objects = await Run("data objects lite --search not --size 5");
        Assert.Equal(0, objects.ExitCode);
        Assert.Equal(["notes"], Names(objects.Tables[0], 0));
        var kind = await Run("data objects lite --kind view");
        Assert.Empty((kind.Tables[0]["rows"] as JsonArray)!);
        var described = await Run("data describe lite notes");
        Assert.Equal(0, described.ExitCode);
        Assert.Equal(["id", "body", "owner"], Names(described.Tables[0], 0));
        var counted = await Run("data count lite notes");
        Assert.Equal(0, counted.ExitCode);
        Assert.Equal(4, counted.KeyValue("Count")!.GetValue<int>());
    }

    [Fact]
    public async Task Browse_APageOfRows_Sorted_WithOnlySomeFields_FieldsWithJsonIsAUsageError()
    {
        var r = await Run("data browse lite notes --sort id --desc --size 2 --fields id,body");
        Assert.Equal(0, r.ExitCode);
        var table = r.Tables[0];
        Assert.Equal(["id", "body"], table["headers"]!.AsArray().Select(h => h!.GetValue<string>().Split(' ')[0]));
        Assert.Equal([4, 3], Col(table, 0).Select(c => c!.GetValue<int>()));
        Assert.Equal(2, (await Run("data browse lite notes --fields nope")).ExitCode);
        Assert.Equal(2, (await Run("data browse lite notes --fields id --json")).ExitCode);
    }

    [Fact]
    public async Task RelationsListsTheObjectsAndTheForeignKeys_AccessAnswersTheAccount()
    {
        var rel = await Run("data relations lite");
        Assert.Equal(0, rel.ExitCode);
        Assert.Contains("refs", rel.All);
        var acc = await Run("data access fake");
        Assert.Equal(0, acc.ExitCode);
        Assert.Contains("app", acc.All);
    }

    [Fact]
    public async Task AMissingArgumentIsAUsageError_ExitCode2()
    {
        foreach (var line in new[] { "data schema", "data describe lite", "data count lite", "data query lite", "data cancel" })
            Assert.Equal(2, (await Run(line)).ExitCode);
    }

    [Fact]
    public async Task Query_TheResultSetAsATableWithTheColumnTypesAndTheRowCount()
    {
        var r = await Run("data query lite \"select id, body from notes where id <= 2 order by id\"");
        Assert.Equal(0, r.ExitCode);
        var table = r.Tables[0];
        Assert.Equal(2, table["headers"]!.AsArray().Count);
        Assert.Equal(["number", "text"], table["columns"]!.AsArray().Select(c => c!["type"]!.GetValue<string>()));
        Assert.Equal("[[1,\"a\"],[2,\"b\"]]", table["rows"]!.ToJsonString());
        Assert.Contains("2 rows", r.All);
    }

    [Fact]
    public async Task Query_TheTextMayBeSeveralWords_AndSeveralStatementsGiveSeveralResultSets()
    {
        Assert.Equal(0, (await Run("data query lite select 1 as n")).ExitCode);
        var script = await Run("data query lite \"select 1 as a; select 2 as b\"");
        Assert.Equal(0, script.ExitCode);
        Assert.Equal(2, script.Tables.Count);
        Assert.Contains("Result 1 of 2", script.All);
    }

    [Fact]
    public async Task Query_MaxRowsLowersTheCap_AndTheAnswerSaysItWasTruncated()
    {
        var r = await Run("data query lite \"select id from notes order by id\" --max-rows 2");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(2, r.Tables[0]["rows"]!.AsArray().Count);
        Assert.Contains("Truncated", r.All);
    }

    [Fact]
    public async Task Explain_AnswersThePlan()
    {
        var r = await Run("data explain lite \"select * from notes where id = 1\"");
        Assert.Equal(0, r.ExitCode);
        Assert.Contains(r.Outputs, o => o?["type"]?.GetValue<string>() is "tree" or "code" or "json");
    }

    [Fact]
    public async Task Export_Csv_Json_Ndjson_AsTheOutput_CutAtMaxRows_AndSaidSo()
    {
        var csv = await Run("data export lite \"select id, owner from notes order by id\" --format csv --max-rows 2");
        Assert.True(csv.ExitCode == 0, csv.All);
        var code = csv.Outputs.First(o => o?["type"]?.GetValue<string>() == "code")!;
        Assert.Equal(["id,owner", "1,x", "2,y"], code["value"]!.GetValue<string>().Trim().Split('\n').Select(l => l.TrimEnd('\r')));
        Assert.Contains("Cut", csv.All);
        var asObject = await Run("data export lite --object other --format json");
        Assert.True(asObject.ExitCode == 0, asObject.All);
        var nd = await Run("data export lite \"select id from notes order by id limit 2\" --format ndjson");
        Assert.Equal(0, nd.ExitCode);
        var lines = nd.Outputs.First(o => o?["type"]?.GetValue<string>() == "code")!["value"]!.GetValue<string>().Trim().Split('\n').Select(l => JsonNode.Parse(l)!.ToJsonString());
        Assert.Equal(["{\"id\":1}", "{\"id\":2}"], lines);
        Assert.Equal(2, (await Run("data export lite \"select 1\" --format xml")).ExitCode);
        Assert.Equal(2, (await Run("data export lite")).ExitCode);
    }

    // ── --json equals the REST answer ────────────────────────────────────

    [Fact]
    public async Task Json_SourcesSchemaObjectsDescribeRelationsAccess()
    {
        await Same("data sources --json", Rest(HttpMethod.Get, "/sources"));
        await Same("data schema lite --json", Rest(HttpMethod.Get, "/schema?source=lite"));
        await Same("data objects lite --json", Rest(HttpMethod.Get, "/objects?source=lite"));
        await Same("data objects lite --search not --size 1 --json", Rest(HttpMethod.Get, "/objects?source=lite&q=not&size=1"));
        await Same("data describe lite notes --json", Rest(HttpMethod.Get, "/objects/describe?source=lite&object=notes"));
        await Same("data relations lite --json", Rest(HttpMethod.Get, "/relations?source=lite"));
        await Same("data access fake --json", Rest(HttpMethod.Get, "/access?source=fake"));
    }

    [Fact]
    public async Task Json_CountBrowseQuery_ABigIntegerStaysItsDigits_Explain()
    {
        await Same("data count lite notes --json", Rest(HttpMethod.Post, "/objects/count", new { source = "lite", @object = "notes" }));
        await Same("data browse lite notes --sort id --size 2 --json", Rest(HttpMethod.Post, "/objects/browse", new { source = "lite", @object = "notes", size = 2, sort = new { field = "id" } }));
        await Same("data query lite \"select n from big\" --json", Rest(HttpMethod.Post, "/execute", new { source = "lite", query = "select n from big" }));
        var big = (await Run("data query lite \"select n from big\" --json")).JsonText!;
        Assert.Equal($"[[\"{DataCommandFixture.Big}\"]]", big["rows"]!.ToJsonString());
        await Same("data explain lite \"select 1\" --json", Rest(HttpMethod.Post, "/explain", new { source = "lite", query = "select 1" }));
    }

    [Fact]
    public async Task Json_Failures_TheRestBodyAndTheExitCode1()
    {
        await Same("data describe lite nope --json", Rest(HttpMethod.Get, "/objects/describe?source=lite&object=nope"), 1);
        await Same("data schema zzz --json", Rest(HttpMethod.Get, "/schema?source=zzz"), 1);
        await Same("data query ro \"delete from notes\" --json", Rest(HttpMethod.Post, "/execute", new { source = "ro", query = "delete from notes" }), 1);
    }

    [Fact]
    public async Task Json_SavedQueries_ListAndShow()
    {
        var (status, created) = await Rest(HttpMethod.Post, "/saved-queries", new { name = "json compare", source = "lite", query = "select 1" });
        Assert.Equal(201, status);
        var id = created!["id"]!.GetValue<string>();
        await Same("data saved list --scope mine --json", Rest(HttpMethod.Get, "/saved-queries?scope=mine"));
        await Same($"data saved show {id} --json", Rest(HttpMethod.Get, $"/saved-queries/{id}"));
        Assert.Equal(204, (await Rest(HttpMethod.Delete, $"/saved-queries/{id}")).Status);
    }

    [Fact]
    public async Task Json_Export_TheContentIsWhatPostExportSends()
    {
        var r = await Run("data export lite \"select id from notes order by id limit 3\" --format csv --json");
        var res = await f.Host.SendAsync(HttpMethod.Post, De + "/export", f.Tokens["querier"], new { source = "lite", query = "select id from notes order by id limit 3", format = "csv" });
        Assert.Equal(200, (int)res.StatusCode);
        var exported = (await res.Content.ReadAsStringAsync()).TrimStart('\uFEFF');
        var json = r.JsonText!;
        Assert.Equal(exported, json["content"]!.GetValue<string>());
        Assert.Equal((3, false, "csv"), (json["rows"]!.GetValue<int>(), json["truncated"]!.GetValue<bool>(), json["format"]!.GetValue<string>()));
    }

    // ── Permissions ──────────────────────────────────────────────────────

    [Fact]
    public async Task WithoutDataQueryTheCommandIsRefusedAsTheRestRoutesRefuse()
    {
        var viaCommand = await Run("data sources", "nodata");
        var viaRest = await Rest(HttpMethod.Get, "/sources", null, "nodata");
        Assert.Equal(403, viaRest.Status);
        Assert.Equal(403, viaCommand.Status);
        Assert.True(JsonNode.DeepEquals(viaRest.Body, viaCommand.Body), $"{viaRest.Body} <> {viaCommand.Body}");
    }

    [Fact]
    public async Task GrantsAndRolesAreInDataAccessJson_OnlyForACallerWithDataManage()
    {
        var querier = (await Run("data access fake --json")).JsonText!;
        var manager = (await Run("data access fake --json", "manager")).JsonText!;
        Assert.Null(querier["grants"]);
        Assert.Null(querier["roles"]);
        Assert.Equal("[\"GRANT SELECT ON notes TO app\"]", manager["grants"]!.ToJsonString());
        Assert.Equal("[\"reader\"]", manager["roles"]!.ToJsonString());
        Assert.DoesNotContain("GRANT SELECT", (await Run("data access fake")).All);
        Assert.Contains("GRANT SELECT", (await Run("data access fake", "manager")).All);
    }

    [Fact]
    public async Task AnUnprotectedServerLetsTheCommandRun_NoCallerNoPermissionToCheck()
    {
        await using var open = await ConfigTestHost.StartAsync(qd => qd.AddDataExplorerProvider(new CommandFakeProvider(), o => { o.Name = "fake"; o.Description = "Fake"; }));
        var body = JsonSerializer.SerializeToNode(ConfigCommands.Body("data sources", open.Service<ICliCommandRegistry>()))!.AsObject();
        body["outputVersion"] = 2;
        var res = await open.Client.PostAsync("/api/v1/qd/execute", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        var run = new CommandRun((int)res.StatusCode, JsonNode.Parse(await res.Content.ReadAsStringAsync()));
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("fake", run.All);
    }

    // ── Writes and confirmation ──────────────────────────────────────────

    [Fact]
    public async Task AWriteIsNotRun_ExitCode2WithTheStatementsAndAToken_ConfirmWithTheSameTextRunsItOnce()
    {
        f.Sql("DROP TABLE IF EXISTS wipe; CREATE TABLE wipe (id INTEGER); INSERT INTO wipe VALUES (1), (2);");
        const string Delete = "delete from wipe where id = 2";
        var first = await Run($"data query lite \"{Delete}\" --json");
        Assert.Equal(2, first.ExitCode);
        var body = first.JsonText!;
        Assert.Equal("confirmation_required", body["errorCode"]!.GetValue<string>());
        var statement = body["confirmation"]!["statements"]![0]!;
        Assert.Equal(("delete", "wipe"), (statement["kind"]!.GetValue<string>(), statement["object"]!.GetValue<string>()));
        var token = body["confirmation"]!["token"]!.GetValue<string>();
        // As a person reads it: the statements, the token and the command line that confirms
        var shown = await Run($"data query lite \"{Delete}\"");
        Assert.Equal(2, shown.ExitCode);
        Assert.Contains("Not executed", shown.All);
        Assert.Contains("--confirm", shown.All);
        async Task<int> Count() => (await Run("data count lite wipe")).KeyValue("Count")!.GetValue<int>();
        Assert.Equal(2, await Count());
        // Other text: refused
        var other = await Run($"data query lite \"delete from wipe\" --confirm {token}");
        Assert.NotEqual(0, other.ExitCode);
        Assert.Equal(2, await Count());
        // The same text, with a fresh token
        var second = (await Run($"data query lite \"{Delete}\" --json")).JsonText!;
        var secondToken = second["confirmation"]!["token"]!.GetValue<string>();
        var ran = await Run($"data query lite \"{Delete}\" --confirm {secondToken}");
        Assert.Equal(0, ran.ExitCode);
        Assert.Contains("1 row affected", ran.All);
        Assert.Equal(1, await Count());
        // Reuse: refused
        Assert.NotEqual(0, (await Run($"data query lite \"{Delete}\" --confirm {secondToken}")).ExitCode);
        f.Sql("DROP TABLE wipe;");
    }

    [Fact]
    public async Task YesDoesNotExistOnTheServer()
    {
        var r = await Run("data query lite \"delete from other\" --yes");
        Assert.Equal(2, r.ExitCode);
        Assert.Contains("--confirm", r.All);
        Assert.Equal(2, (await Run("data query lite \"select 1\" -y")).ExitCode);
    }

    [Fact]
    public async Task AReadOnlySourceRefusesAWrite_ExitCode1_ReadOnly()
    {
        var r = await Run("data query ro \"delete from notes\"");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("read_only", r.All);
    }

    [Fact]
    public async Task AMaskedColumnIsRefusedInStrictMode_AnObjectOutsideAllowedObjectsToo()
    {
        var masked = await Run("data query masked \"select body as b from notes\"");
        Assert.Equal(1, masked.ExitCode);
        Assert.Contains("masked_column", masked.All);
        var plain = await Run("data query masked \"select id, body from notes where id = 1\"");
        Assert.Equal(0, plain.ExitCode);
        Assert.Equal("[[1,\"***\"]]", plain.Tables[0]["rows"]!.ToJsonString());
        Assert.Equal(1, (await Run("data describe restricted other")).ExitCode);
        Assert.Equal(1, (await Run("data query restricted \"select * from other\"")).ExitCode);
    }

    // ── Parameters ───────────────────────────────────────────────────────

    [Fact]
    public async Task ATypedIntegerBeyond2Pow53AndA20DigitDecimalAreExact()
    {
        var big = await Run($"data query lite \"select n from big where n = @n\" --param n:integer={DataCommandFixture.Big} --json");
        Assert.Equal(0, big.ExitCode);
        Assert.Equal($"[[\"{DataCommandFixture.Big}\"]]", big.JsonText!["rows"]!.ToJsonString());
        var dec = await Run($"data query lite \"select @d as d\" --param d:decimal={DataCommandFixture.Decimal} --json");
        Assert.Equal(0, dec.ExitCode);
        Assert.Equal($"[[\"{DataCommandFixture.Decimal}\"]]", dec.JsonText!["rows"]!.ToJsonString());
        // untyped: text
        var text = await Run("data query lite \"select @t as t\" --param t=hello --param u=1 --json");
        Assert.Equal("[[\"hello\"]]", text.JsonText!["rows"]!.ToJsonString());
    }

    [Fact]
    public async Task InvalidParameter_AValueThatIsNotOfItsType_ExitCode1_AMalformedParamIs2()
    {
        var invalid = await Run("data query lite \"select @n as n\" --param n:integer=abc");
        Assert.Equal(1, invalid.ExitCode);
        Assert.Contains("invalid_parameter", invalid.All);
        Assert.Equal(2, (await Run("data query lite \"select 1\" --param oops")).ExitCode);
        Assert.Equal(2, (await Run("data query lite \"select 1\" --param n:nope=1")).ExitCode);
        Assert.Equal(2, (await Run("data query lite \"select 1\" --param n=1 --param n=2")).ExitCode);
        Assert.Equal(1, (await Run("data query lite \"select @missing as m\"")).ExitCode);
    }

    [Fact]
    public void ParseParameters_TypesBecomeValues_SeveralParamAreAllKept()
    {
        const string line = "data query s \"q\" --param a=1 --param b:boolean=true --param c:null= --param d:json=[1,2] --param e:integer=7";
        var words = QdValueHelpers.SplitShellWords(line);
        var command = new CliProcessCommand { Command = "data", ChainCommands = ["query"], RawCommand = line, Args = new Dictionary<string, object> { ["param"] = "e:integer=7" }, Positionals = [.. words.Skip(1)] };
        var (parameters, types) = DataCommandArgs.ParseParameters(command);
        Assert.Equal("{\"a\":\"1\",\"b\":true,\"c\":null,\"d\":[1,2],\"e\":\"7\"}", parameters!.ToJsonString());
        Assert.Equal("{\"b\":\"boolean\",\"c\":\"null\",\"d\":\"json\",\"e\":\"integer\"}", types!.ToJsonString());
    }

    // ── Saved queries ────────────────────────────────────────────────────

    [Fact]
    public async Task Saved_CreateShowUpdateRunByIdAndByNameAndDelete_AsTheOwner()
    {
        var created = await Run("data saved create \"count notes\" \"select count(*) as n from notes where id >= @min\" --source lite --param min=1");
        Assert.Equal(0, created.ExitCode);
        var listed = (await Run("data saved list --scope mine --json")).JsonText!;
        var mine = listed["items"]!.AsArray().First(q => q!["name"]!.GetValue<string>() == "count notes")!;
        Assert.Equal("{\"min\":\"1\"}", mine["parameters"]!.ToJsonString());
        Assert.Equal(("lite", false, 1), (mine["source"]!.GetValue<string>(), mine["shared"]!.GetValue<bool>(), mine["version"]!.GetValue<int>()));
        var id = mine["id"]!.GetValue<string>();
        var shown = await Run($"data saved show {id}");
        Assert.Equal(0, shown.ExitCode);
        Assert.Contains("select count(*)", shown.All);
        Assert.Equal(0, (await Run($"data saved get {id} --json")).ExitCode);

        var byId = await Run($"data saved run {id}");
        Assert.Equal(0, byId.ExitCode);
        Assert.Equal("[[4]]", byId.Tables[0]["rows"]!.ToJsonString());
        var byName = await Run("data saved run --name \"count notes\" --param min=3");
        Assert.Equal(0, byName.ExitCode);
        Assert.Equal("[[2]]", byName.Tables[0]["rows"]!.ToJsonString());
        Assert.Equal(2, (await Run("data saved run")).ExitCode);

        var updated = await Run($"data saved update {id} --description \"now described\" --version 1");
        Assert.Equal(0, updated.ExitCode);
        var stale = await Run($"data saved update {id} --description \"x\" --expected-version 1");
        Assert.Equal(1, stale.ExitCode);
        Assert.Contains("version_conflict", stale.All);

        Assert.Equal(0, (await Run($"data saved delete {id}")).ExitCode);
        var gone = await Run($"data saved show {id}");
        Assert.Equal(1, gone.ExitCode);
        // Every failure carries the REST errorCode: an unknown saved query is not_found
        Assert.Contains("not_found", gone.All);
    }

    [Fact]
    public async Task Saved_AWriteIsAskedAboutToo_OwnershipSharingAndDataManageAreTheRoutes()
    {
        var made = (await Run("data saved create \"wipe all\" \"delete from other\" --source lite --json")).JsonText!;
        var madeId = made["id"]!.GetValue<string>();
        var first = await Run($"data saved run {madeId} --json");
        Assert.Equal(2, first.ExitCode);
        Assert.False(string.IsNullOrEmpty(first.JsonText!["confirmation"]!["token"]!.GetValue<string>()));
        // Another user does not see it; only a manager may share
        Assert.Equal(1, (await Run($"data saved show {madeId}", "other")).ExitCode);
        var shared = await Run("data saved create \"shared one\" \"select 1\" --source lite --shared");
        Assert.Equal(1, shared.ExitCode);
        Assert.Contains("data:manage", shared.All);
        var managed = (await Run("data saved create \"shared one\" \"select 1\" --source lite --shared --json", "manager")).JsonText!;
        Assert.True(managed["shared"]!.GetValue<bool>());
        var sharedList = (await Run("data saved list --scope shared --json", "other")).JsonText!;
        Assert.Contains(managed["id"]!.GetValue<string>(), sharedList["items"]!.AsArray().Select(q => q!["id"]!.GetValue<string>()));
        // A shared query is changed and deleted only with data:manage
        var managedId = managed["id"]!.GetValue<string>();
        Assert.Equal(1, (await Run($"data saved delete {managedId}", "other")).ExitCode);
        Assert.Equal(0, (await Run($"data saved delete {managedId}", "manager")).ExitCode);
        Assert.Equal(0, (await Run($"data saved delete {madeId}")).ExitCode);
    }

    // ── Terminal safety and secrets ──────────────────────────────────────

    [Fact]
    public void SafeText_SpellsOutControlSequencesAndKeepsOrdinaryText()
    {
        var esc = DataCommandFixture.Esc;
        Assert.Equal("a\\x1b[31mb\\x9b2J\\u202ex", DataCommandText.Safe($"a{esc}[31mb\u009b2J\u202ex"));
        Assert.Equal("tab\there\nline", DataCommandText.Safe("tab\there\nline"));
        var json = DataCommandText.Json(new JsonObject { ["v"] = "\u009bx\u2028" });
        Assert.Equal("{\n  \"v\": \"\\u009bx\\u2028\"\n}", json, ignoreCase: true);
        Assert.False(json.Contains('\u009b') || json.Contains('\u2028'));
        Assert.Equal("\u009bx\u2028", JsonNode.Parse(json)!["v"]!.GetValue<string>());
    }

    [Fact]
    public async Task ACellWithAnEscapeSequenceNeverReachesTheOutputAsOne_TablesJson()
    {
        var esc = DataCommandFixture.Esc;
        var table = await Run("data query lite \"select id, body from notes where owner = 'esc'\"");
        Assert.Equal(0, table.ExitCode);
        var cell = table.Tables[0]["rows"]![0]![1]!.GetValue<string>();
        Assert.False(cell.Contains(esc, StringComparison.Ordinal));
        Assert.Equal("\\x1b[31mred\\x1b[0m", cell);
        var asJson = await Run("data query lite \"select body from notes where owner = 'esc'\" --json");
        Assert.False(asJson.Text.Contains(esc, StringComparison.Ordinal));
        Assert.Equal($"{esc}[31mred{esc}[0m", asJson.JsonText!["rows"]![0]![0]!.GetValue<string>());
        Assert.False((await Run("data query lite \"select body from notes where owner = 'esc'\"")).Plain.Contains(esc, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnErrorNeverCarriesAConnectionString()
    {
        foreach (var line in new[] { "data query broken \"select 1\"", "data query broken \"select 1\" --json" })
        {
            var r = await Run(line);
            Assert.Equal(1, r.ExitCode);
            Assert.DoesNotContain("hunter2", r.All);
        }
    }

    // ── Cancel and abort ─────────────────────────────────────────────────

    [Fact]
    public async Task DataCancelStopsTheRunningRequestWithThatRequestId()
    {
        var seen = f.Fake.ArmSlow();
        var running = Run("data query fake \"select slow\" --request-id job-1");
        var token = await seen.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(token.IsCancellationRequested);
        var cancelled = await Run("data cancel job-1");
        Assert.Equal(0, cancelled.ExitCode);
        var result = await running;
        Assert.Equal(1, result.ExitCode);
        Assert.True(token.IsCancellationRequested);
        // Nothing left to cancel
        Assert.Equal(1, (await Run("data cancel job-1")).ExitCode);
    }

    [Fact]
    public async Task AnotherUserCannotCancelIt()
    {
        var seen = f.Fake.ArmSlow();
        var running = Run("data query fake \"select slow\" --request-id job-2");
        var token = await seen.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, (await Run("data cancel job-2", "other")).ExitCode);
        Assert.False(token.IsCancellationRequested);
        Assert.Equal(0, (await Run("data cancel job-2")).ExitCode);
        await running;
    }

    [Fact]
    public async Task TheRequestsCancellationToken_AClientThatGoesAway_CancelsTheRunningDataRequest()
    {
        var data = f.Registry.FindProcessor("data", ["query"])!;
        var output = new CliCollectingOutput(2);
        using var source = new CancellationTokenSource();
        var seen = f.Fake.ArmSlow();
        var command = new CliProcessCommand
        {
            Command = "data",
            ChainCommands = ["query"],
            RawCommand = "data query fake \"select slow\"",
            Positionals = ["fake", "select slow"],
            Args = [],
            OutputVersion = 2,
        };
        var running = ((ICliOutputCommandProcessor)data).HandleOutputAsync(command, output, source.Token);
        var token = await seen.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(token.IsCancellationRequested);
        await source.CancelAsync();
        Assert.Equal(1, await running);
        Assert.True(token.IsCancellationRequested);
    }

    // ── The execute route's token ────────────────────────────────────────

    [Fact]
    public async Task TheExecuteRoute_DoesNotCancelACommandThatAwaitsADatabase_OnceTheBodyHasBeenRead()
    {
        // Node's bug: the abort signal fired as soon as the body was read, so a command that awaited a real database was cancelled at once
        var r = await Run("data query fake \"select pause\"");
        Assert.Equal(0, r.ExitCode);
        Assert.False(f.Fake.PausedCancelled);
    }

    [Fact]
    public async Task TheExecuteRoute_CancelsTheCommandWhenTheClientGoesAway()
    {
        var seen = f.Fake.ArmSlow();
        using var client = new CancellationTokenSource();
        var request = Execute("data query fake \"select slow\"", f.Tokens["querier"], client.Token);
        var token = await seen.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(token.IsCancellationRequested);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!token.IsCancellationRequested && DateTime.UtcNow < deadline) await Task.Delay(25);
        Assert.True(token.IsCancellationRequested);
    }

    // ── Unknown options are a usage error (exit 2), nothing runs ─────────

    public static TheoryData<string> LinesWithAnOptionNoSubCommandKnows => new()
    {
        { "data sources --bogus" },
        { "data schema lite --bogus" },
        { "data objects lite --bogus" },
        { "data describe lite notes --bogus" },
        { "data count lite notes --bogus" },
        { "data browse lite notes --bogus" },
        { "data query lite \"select 1\" --bogus" },
        { "data explain lite \"select 1\" --bogus" },
        { "data cancel some-id --bogus" },
        { "data export lite \"select 1\" --bogus" },
        { "data relations lite --bogus" },
        { "data access lite --bogus" },
        { "data saved list --bogus" },
        { "data saved show some-id --bogus" },
        { "data saved create \"x\" \"select 1\" --source lite --bogus" },
        { "data saved update some-id --bogus" },
        { "data saved delete some-id --bogus" },
        { "data saved run some-id --bogus" },
    };

    [Theory]
    [MemberData(nameof(LinesWithAnOptionNoSubCommandKnows))]
    public async Task AnOptionTheSubCommandDoesNotDeclare_IsAUsageError_ExitCode2_AndNothingRuns(string line)
    {
        var r = await Run(line);
        Assert.Equal(2, r.ExitCode);
        Assert.Contains("unknown option --bogus", r.Text);
        Assert.Empty(r.Tables);
        var json = await Run(line + " --json");
        Assert.Equal(2, json.ExitCode);
        var body = json.JsonText!;
        Assert.Equal("unknown option --bogus", body["error"]!.GetValue<string>());
        Assert.Equal("usage", body["errorCode"]!.GetValue<string>());
    }

    [Fact]
    public async Task AMistypedMaxRows_FailsAndTheQueryDoesNotRun_WhileTheRightSpellingWorks()
    {
        var typo = await Run("data query lite \"select id from notes order by id\" --max-row 2");
        Assert.Equal(2, typo.ExitCode);
        Assert.Contains("unknown option --max-row", typo.Text);
        Assert.Empty(typo.Tables);
        var typoExport = await Run("data export lite \"select id from notes\" --max-row 2");
        Assert.Equal(2, typoExport.ExitCode);
        Assert.Contains("unknown option --max-row", typoExport.Text);
        var right = await Run("data query lite \"select id from notes order by id\" --max-rows 2");
        Assert.Equal(0, right.ExitCode);
        Assert.Equal(2, right.Tables[0]["rows"]!.AsArray().Count);
    }

    [Fact]
    public async Task AWriteWithAnUnknownOption_IsNeitherRunNorListedForConfirmation()
    {
        var r = await Run("data query lite \"delete from other\" --confirmm abc");
        Assert.Equal(2, r.ExitCode);
        Assert.Contains("unknown option --confirmm", r.Text);
        Assert.Empty(r.Tables);
    }

    [Fact]
    public async Task EveryDeclaredOptionAndAliasIsKnown_AndDoubleDashEndsTheOptions()
    {
        Assert.Equal(0, (await Run("data objects lite --search note --namespace main --kind table --page 1 --size 5")).ExitCode);
        Assert.Equal(0, (await Run("data objects lite -q note")).ExitCode);
        Assert.Equal(0, (await Run("data browse lite notes --sort id --desc --fields id,body --page 1 --size 2 --request-id r1")).ExitCode);
        Assert.Equal(0, (await Run("data query lite \"select :a as a\" --param a=1 --statement 0 --max-rows 5 --request-id r2")).ExitCode);
        Assert.Equal(0, (await Run("data access lite --refresh --search note --page 1 --size 5")).ExitCode);
        Assert.Equal(0, (await Run("data relations lite --limit 5 --namespace main -q note")).ExitCode);
        Assert.Equal(0, (await Run("data saved list --scope mine --source lite --search x --page 1 --size 5")).ExitCode);
        // after `--` an option-looking word is text (here a SQL comment): the line as the server's own parser reads it (flows, MCP and plugins run commands through it)
        var rest = await RunParsed("data query lite \"select 1 as n\" -- --max-row 5");
        Assert.True(rest.ExitCode == 0, rest.Text);
        Assert.DoesNotContain("unknown option", rest.Text);
    }

    // ── The options of the data command, the same on the three servers ──

    private static readonly Dictionary<string, string> DeclaredOptions = new()
    {
        ["sources"] = "json",
        ["schema"] = "json",
        ["objects"] = "cursor,json,kind,namespace,page,search(q),size",
        ["describe"] = "json",
        ["count"] = "json",
        ["browse"] = "cursor,desc,fields,json,page,request-id,size,sort",
        ["query"] = "confirm,json,max-rows,param,query,request-id,statement",
        ["explain"] = "json,param,query,request-id",
        ["cancel"] = "json",
        ["export"] = "format,json,max-rows,object,param,query,request-id",
        ["relations"] = "json,limit,namespace,search(q)",
        ["access"] = "json,page,refresh,search(q),size",
        ["saved list"] = "json,page,scope,search(q),size,source",
        ["saved show"] = "json",
        ["saved create"] = "description,json,language,param,query,shared,source",
        ["saved update"] = "clear-source,description,expected-version(version),json,language,name,param,query,shared,source",
        ["saved delete"] = "json",
        ["saved run"] = "confirm,json,max-rows,name,param,request-id,source,statement",
    };

    [Fact]
    public void TheDeclaredOptionsOfThe18SubCommands_AreTheSameListOnEveryServer()
    {
        var declared = new Dictionary<string, string>();
        foreach (var path in DeclaredOptions.Keys)
        {
            var leaf = f.Registry.FindProcessor("data", path.Split(' '))!;
            declared[path] = string.Join(',', leaf.Parameters!.Select(p => p.Aliases?.Any() == true ? $"{p.Name}({string.Join('|', p.Aliases.OrderBy(a => a, StringComparer.Ordinal))})" : p.Name).OrderBy(n => n, StringComparer.Ordinal));
        }
        Assert.Equal(DeclaredOptions, declared);
    }

    [Theory]
    [InlineData("data", "Usage: data <sub-command>")]
    [InlineData("data saved", "Usage: data saved <sub-command>")]
    public async Task TheGroupCommands_RefuseAnUnknownOption_AndKnowOnlyJson(string group, string usage)
    {
        var r = await Run($"{group} --bogus");
        Assert.Equal(2, r.ExitCode);
        Assert.Contains("unknown option --bogus", r.Plain);
        Assert.Contains(usage, r.Plain);
        Assert.Equal(0, (await Run($"{group} --json")).ExitCode);
        Assert.Equal(0, (await Run(group)).ExitCode);
        foreach (var other in new[] { "--yes", "--query x", "--max-rows 2", "-z" })
            Assert.Equal(2, (await Run($"{group} {other}")).ExitCode);
        var json = await Run($"{group} --bogus --json");
        Assert.Equal(2, json.ExitCode);
        Assert.Equal("unknown option --bogus", json.JsonText!["error"]!.GetValue<string>());
        Assert.Equal("usage", json.JsonText!["errorCode"]!.GetValue<string>());
        Assert.Contains("unknown option --aa, --bb", (await Run($"{group} --aa --bb")).Plain);
    }

    [Fact]
    public async Task Query_IsReadDeclaredAndNotRefused()
    {
        Assert.Equal(1, (await Run("data query lite --query \"select 1 as n\"")).Tables[0]["rows"]![0]![0]!.GetValue<int>());
        Assert.Equal(0, (await Run("data explain lite --query \"select 1 as n\"")).ExitCode);
        var exported = await Run("data export lite --query \"select id from notes order by id\" --format csv");
        Assert.Equal(0, exported.ExitCode);
        Assert.Contains("id", exported.Plain);
        var created = await Run("data saved create q-opt --query \"select 2 as n\" --source lite");
        Assert.Equal(0, created.ExitCode);
        Assert.DoesNotContain("unknown option", created.Plain);
        var twice = await Run("data query lite \"select 1\" --query \"select 2\"");
        Assert.Equal(2, twice.ExitCode);
        Assert.Contains("Give the text as arguments or with --query, not both.", twice.Plain);
        var bare = await Run("data query lite --query");
        Assert.Equal(2, bare.ExitCode);
        Assert.Contains("--query needs a value.", bare.Plain);
        foreach (var line in new[] { "data sources --query x", "data schema lite --query x", "data count lite notes --query x" })
        {
            var r = await Run(line);
            Assert.Equal(2, r.ExitCode);
            Assert.Contains("unknown option --query", r.Plain);
        }
    }

    [Fact]
    public async Task AnUnknownOption_IsPrintedTheWayItWasTyped()
    {
        Assert.Contains("unknown option -z", (await Run("data sources -z")).Plain);
        Assert.Contains("unknown option --zz", (await Run("data sources --zz")).Plain);
        Assert.Contains("unknown option --zz, -z", (await Run("data sources --zz -z --zz")).Plain);
        Assert.Equal("unknown option -z", (await Run("data sources -z --json")).JsonText!["error"]!.GetValue<string>());
        Assert.Contains("unknown option --Bad-Name", (await Run("data sources --Bad-Name")).Plain);
        Assert.Contains("unknown option -q", (await Run("data sources -q note")).Plain);
    }

    [Fact]
    public async Task NamesAreComparedWithoutCaseAndDashes_AndReadTheSameWay()
    {
        foreach (var spelling in new[] { "--max-rows", "--maxRows", "--MAX-ROWS", "--maxrows", "--Max-Rows" })
        {
            var r = await Run($"data query lite \"select id from notes order by id\" {spelling} 1");
            Assert.True(r.ExitCode == 0, $"{spelling}: {r.Plain}");
            Assert.Single(r.Tables[0]["rows"]!.AsArray());
        }
        Assert.Contains("unknown option --max_rows", (await Run("data query lite \"select id from notes\" --max_rows 1")).Plain);
        Assert.Equal(0, (await Run("data query lite \"select 1\" --requestId r1")).ExitCode);
        var desc = await Run("data browse lite notes --sort id --Desc");
        Assert.Equal(0, desc.ExitCode);
        Assert.True(Col(desc.Tables[0], 0)[0]!.GetValue<long>() > 1, "descending: the highest id first");
        Assert.Empty((await Run("data objects lite --SEARCH nothing-like-it")).Tables[0]["rows"]!.AsArray());
    }

    [Fact]
    public async Task ParamAndValue_AreOptionsOnlyWhereTheyAreDeclared()
    {
        foreach (var line in new[] { "data sources", "data schema lite", "data objects lite", "data describe lite notes", "data count lite notes", "data browse lite notes", "data cancel x", "data relations lite", "data access lite", "data saved list", "data saved show x", "data saved delete x" })
        {
            var r = await Run($"{line} --param a=1");
            Assert.True(r.ExitCode == 2 && r.Plain.Contains("unknown option --param"), line);
        }
        Assert.Equal(0, (await Run("data query lite \"select :a as a\" --param a=1")).ExitCode);
        Assert.Contains("unknown option --value", (await Run("data sources --value x")).Plain);
        Assert.Contains("unknown option --value", (await Run("data query lite \"select 1\" --value x")).Plain);
        Assert.Equal(0, (await Run("data query lite \"select 1\"")).ExitCode);
    }

    [Fact]
    public async Task Yes_IsAnsweredBeforeAnUnknownOption_AndAMistypedConfirmRunsAndListsNothing()
    {
        foreach (var line in new[] { "data query lite \"select 1\" --yes --bogus", "data query lite \"select 1\" --bogus --yes", "data query lite \"select 1\" -y --bogus", "data query lite \"select 1\" --Yes --bogus" })
        {
            var r = await Run(line);
            Assert.True(r.ExitCode == 2 && r.Plain.Contains("--yes does not exist on the server") && !r.Plain.Contains("unknown option"), line);
        }
        foreach (var line in new[] { "data query lite \"delete from notes where id = 1\" --confirmm abc", "data query lite \"delete from notes where id = 1\" --Confirm=abc --bogus", "data query lite \"delete from notes where id = 1\" --confirmm abc --json" })
        {
            var r = await Run(line);
            Assert.True(r.ExitCode == 2 && (r.Plain + r.Text).Contains("unknown option"), line);
            foreach (var word in new[] { "Token", "confirmation", "Statement" }) Assert.DoesNotContain(word, r.Plain + r.Text);
            Assert.Empty(r.Tables);
        }
        Assert.Single((await Run("data query lite \"select id from notes where id = 1\"")).Tables[0]["rows"]!.AsArray());
    }

    [Fact]
    public async Task WordsAfterADoubleDashAreNotOptions_EvenForAClientThatParsedThem_AndNameEqualsValueIsFoundOnTheRawLine()
    {
        var r = await Run("data schema lite --before -- --after");
        Assert.Contains("unknown option --before", r.Plain);
        Assert.DoesNotContain("--after", r.Plain);
        Assert.DoesNotContain("unknown option", (await Run("data schema lite -- --not-an-option")).Plain);
        var several = await Run("data schema lite --foo --bar=1 --foo");
        Assert.Equal(2, several.ExitCode);
        Assert.Contains("unknown option --foo, --bar", several.Plain);
    }
}
