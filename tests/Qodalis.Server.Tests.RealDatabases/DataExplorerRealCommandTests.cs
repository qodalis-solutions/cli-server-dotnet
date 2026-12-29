using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.DataExplorer.Postgres;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// The <c>data</c> server command against a real PostgreSQL, through <c>POST /api/v1/qd/execute</c>: <c>data query</c> (typed exact
/// parameters, the confirmation of a write), <c>data browse</c>, <c>data relations</c> and <c>data access</c>. Runs only when
/// <c>DX_IT_POSTGRES</c> holds a connection URL. Creates <c>it_cmdn_*</c> objects and drops them at the end. Port of Node's
/// <c>data-explorer-real-command.test.ts</c>.
/// </summary>
[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealCommandTests : IAsyncLifetime
{
    private const string Var = "DX_IT_POSTGRES";
    private NpgsqlConnection? _admin;
    private UsersTestHost? _host;
    private string _token = string.Empty;

    private static string Connection()
    {
        var (host, port, user, password, database) = RealExplorer.ParseUrl(Environment.GetEnvironmentVariable(Var)!);
        return new NpgsqlConnectionStringBuilder { Host = host, Port = port, Username = user, Password = password, Database = database }.ToString();
    }

    private async Task<List<object?[]>> Sql(string text)
    {
        await using var command = new NpgsqlCommand(text, _admin);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            reader.GetValues(row!);
            rows.Add(row.Select(v => v is DBNull ? null : v).ToArray());
        }
        return rows;
    }

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        _admin = new NpgsqlConnection(Connection());
        await _admin.OpenAsync();
        await Sql("DROP TABLE IF EXISTS public.it_cmdn_items; DROP TABLE IF EXISTS public.it_cmdn_owners");
        await Sql("CREATE TABLE public.it_cmdn_owners (id serial PRIMARY KEY, name text NOT NULL)");
        await Sql("CREATE TABLE public.it_cmdn_items (id serial PRIMARY KEY, owner_id int REFERENCES public.it_cmdn_owners(id), big bigint, price numeric(30,2))");
        await Sql("INSERT INTO public.it_cmdn_owners (name) VALUES ('ann'), ('bob')");
        await Sql("INSERT INTO public.it_cmdn_items (owner_id, big, price) VALUES (1, 9007199254740992, 12345678901234567890.12), (1, 9007199254740993, 12345678901234567890.13), (2, 9007199254740994, 1.50)");
        _host = await UsersTestHost.StartAsync(kestrel: true, configureQd: qd =>
            qd.AddDataExplorerProvider(new PostgresDataExplorerProvider(Connection()), o =>
            {
                o.Name = "pg";
                o.Description = "pg";
                o.Language = DataExplorerLanguage.Sql;
                o.Dialect = DataExplorerDialect.Postgres;
                o.DefaultOutputFormat = DataExplorerOutputFormat.Json;
                o.Timeout = 20000;
                o.MaxRows = 1000;
                o.ReadOnly = false;
            }));
        _token = await _host.RootTokenAsync();
    }

    public async Task DisposeAsync()
    {
        if (_host != null) await _host.DisposeAsync();
        if (_admin != null)
        {
            try
            {
                await Sql("DROP TABLE IF EXISTS public.it_cmdn_items; DROP TABLE IF EXISTS public.it_cmdn_owners");
            }
            finally
            {
                await _admin.DisposeAsync();
            }
        }
    }

    /// <summary>Runs a command line as the web terminal sends it (sub-commands become the chain, flags the args).</summary>
    private async Task<(int ExitCode, JsonNode Body)> Run(string line, bool v2 = true)
    {
        var registry = _host!.Service<ICliCommandRegistry>();
        var words = QdValueHelpers.SplitShellWords(line);
        var processor = registry.FindProcessor(words[0]);
        var chain = new List<string>();
        var args = new Dictionary<string, object>();
        var positionals = new List<string>();
        for (var i = 1; i < words.Count; i++)
        {
            var flag = Regex.Match(words[i], @"^--?([A-Za-z][\w-]*)$");
            if (flag.Success)
            {
                var next = i + 1 < words.Count ? words[i + 1] : null;
                if (next != null && !Regex.IsMatch(next, "^--?[A-Za-z]")) args[flag.Groups[1].Value] = words[++i];
                else args[flag.Groups[1].Value] = true;
                continue;
            }
            var sub = positionals.Count == 0 ? CliCommandNames.Find(processor?.Processors, words[i]) : null;
            if (sub != null)
            {
                chain.Add(words[i]);
                processor = sub;
            }
            else positionals.Add(words[i]);
        }
        var body = new JsonObject
        {
            ["command"] = words[0],
            ["chainCommands"] = JsonSerializer.SerializeToNode(chain),
            ["rawCommand"] = line,
            ["positionals"] = JsonSerializer.SerializeToNode(positionals),
            ["args"] = JsonSerializer.SerializeToNode(args),
        };
        if (v2) body["outputVersion"] = 2;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var response = await _host.Client.SendAsync(request);
        var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal(200, (int)response.StatusCode);
        return (answer["exitCode"]!.GetValue<int>(), answer);
    }

    private static string Text(JsonNode answer) => string.Join('\n', answer["outputs"]!.AsArray().Select(o => o?["value"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : o?.ToJsonString()));

    private async Task<JsonNode> Json(string line)
    {
        var (_, answer) = await Run(line, v2: false);
        return JsonNode.Parse(Text(answer))!;
    }

    private static JsonNode FirstTable(JsonNode answer) => answer["outputs"]!.AsArray().First(o => o?["type"]?.GetValue<string>() == "table")!;

    [DxRealFact(Var)]
    public async Task DataQuery_TypedParametersMatchOnlyTheExactRow()
    {
        var exact = await Json("data query pg \"SELECT big::text AS big, price::text AS price FROM public.it_cmdn_items WHERE big = @big AND price = @price\" --param big:integer=9007199254740993 --param price:decimal=12345678901234567890.13 --json");
        Assert.True(exact["success"]!.GetValue<bool>(), exact.ToJsonString());
        Assert.Equal("[[\"9007199254740993\",\"12345678901234567890.13\"]]", exact["rows"]!.ToJsonString());
        var neighbour = await Json("data query pg \"SELECT id FROM public.it_cmdn_items WHERE big = @big AND price = @price\" --param big:integer=9007199254740993 --param price:decimal=12345678901234567890.12 --json");
        Assert.Equal("[]", neighbour["rows"]!.ToJsonString());
        var (exit, table) = await Run("data query pg \"SELECT id, big FROM public.it_cmdn_items ORDER BY id\"");
        Assert.Equal(0, exit);
        Assert.StartsWith("id", FirstTable(table)["headers"]![0]!.GetValue<string>());
    }

    [DxRealFact(Var)]
    public async Task DataQuery_AWriteNeedsItsToken_ExitCode2_ThenRunsOnceWithConfirm()
    {
        const string Update = "UPDATE public.it_cmdn_items SET price = 2 WHERE owner_id = 2";
        var (firstExit, first) = await Run($"data query pg \"{Update}\" --json", v2: false);
        Assert.Equal(2, firstExit);
        var token = JsonNode.Parse(Text(first))!["confirmation"]!["token"]!.GetValue<string>();
        Assert.Equal("1.50", (await Sql("SELECT price::text FROM public.it_cmdn_items WHERE owner_id = 2"))[0][0]);
        var (ranExit, ran) = await Run($"data query pg \"{Update}\" --confirm {token}");
        Assert.Equal(0, ranExit);
        Assert.Contains("1 row affected", ran["outputs"]!.ToJsonString());
        Assert.Equal("2.00", (await Sql("SELECT price::text FROM public.it_cmdn_items WHERE owner_id = 2"))[0][0]);
        Assert.NotEqual(0, (await Run($"data query pg \"{Update}\" --confirm {token}")).ExitCode);
    }

    [DxRealFact(Var)]
    public async Task DataBrowse_APageSortedByAField_EqualToTheRestAnswer()
    {
        var (exit, shown) = await Run("data browse pg it_cmdn_items --sort id --desc --size 2");
        Assert.Equal(0, exit);
        Assert.Equal(["3", "2"], FirstTable(shown)["rows"]!.AsArray().Select(r => r![0]!.ToJsonString()));
        var asJson = await Json("data browse pg it_cmdn_items --sort id --size 2 --json");
        Assert.Equal(["1", "2"], asJson["rows"]!.AsArray().Select(r => r![0]!.ToJsonString()));
        Assert.Equal(2, asJson["size"]!.GetValue<int>());
        // The REST route's answer for the same request
        var response = await _host!.SendAsync(HttpMethod.Post, "/api/qd/data-explorer/objects/browse", _token, new { source = "pg", @object = "it_cmdn_items", size = 2, sort = new { field = "id" } });
        var rest = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        rest.AsObject().Remove("executionTime");
        asJson.AsObject().Remove("executionTime");
        Assert.True(JsonNode.DeepEquals(rest, asJson), $"{rest.ToJsonString()} <> {asJson.ToJsonString()}");
    }

    [DxRealFact(Var)]
    public async Task DataRelations_TheForeignKeyBetweenTheTwoObjects()
    {
        var body = await Json("data relations pg --search it_cmdn_ --json");
        Assert.Equal(["it_cmdn_items", "it_cmdn_owners"], body["objects"]!.AsArray().Select(o => o!["name"]!.GetValue<string>()).OrderBy(n => n, StringComparer.Ordinal));
        var relation = body["relations"]!.AsArray().Single(r => r!["from"]!["object"]!.GetValue<string>().Contains("it_cmdn_items"))!;
        Assert.Equal("[\"owner_id\"]", relation["from"]!["fields"]!.ToJsonString());
        Assert.Contains("it_cmdn_owners", relation["to"]!["object"]!.GetValue<string>());
        Assert.Equal("[\"id\"]", relation["to"]!["fields"]!.ToJsonString());
        var (exit, shown) = await Run("data relations pg --search it_cmdn_");
        Assert.Equal(0, exit);
        Assert.Contains("Relations", shown["outputs"]!.ToJsonString());
    }

    [DxRealFact(Var)]
    public async Task DataAccess_WhoTheSourceConnectsAsAndWhatItMayDo()
    {
        var body = await Json("data access pg --search it_cmdn_ --json");
        Assert.False(string.IsNullOrEmpty(body["account"]!["name"]!.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(body["summary"]!["read"]!.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(body["summary"]!["write"]!.GetValue<string>()));
        Assert.DoesNotContain("postgres://", body.ToJsonString());
        var (exit, shown) = await Run("data access pg --search it_cmdn_");
        Assert.Equal(0, exit);
        Assert.Contains("Account", shown["outputs"]!.ToJsonString());
    }
}
