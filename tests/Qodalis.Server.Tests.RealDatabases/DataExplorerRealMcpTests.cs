using System.Text;
using System.Text.Json;
using Npgsql;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.DataExplorer.Postgres;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// <c>parameterTypes</c> through the MCP tools against a real PostgreSQL (<c>DX_IT_POSTGRES</c>): the exact bigint and numeric(30,2) row
/// matches and its neighbours do not. The table is <c>it_netf_numbers</c>, dropped at the end.
/// </summary>
[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealMcpTests : IAsyncLifetime
{
    private const string Var = "DX_IT_POSTGRES";
    private const string Big = "9007199254740993";
    private const string Dec = "12345678901234567890.12";
    private UsersTestHost? _host;
    private string _token = string.Empty;
    private NpgsqlConnection? _admin;

    private static string Connection()
    {
        var (host, port, user, password, database) = RealExplorer.ParseUrl(Environment.GetEnvironmentVariable(Var)!);
        return new NpgsqlConnectionStringBuilder { Host = host, Port = port, Username = user, Password = password, Database = database }.ToString();
    }

    private async Task Sql(string text)
    {
        await using var command = new NpgsqlCommand(text, _admin);
        await command.ExecuteNonQueryAsync();
    }

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        _admin = new NpgsqlConnection(Connection());
        await _admin.OpenAsync();
        await Sql("DROP TABLE IF EXISTS public.it_netf_numbers");
        await Sql("CREATE TABLE public.it_netf_numbers (id int PRIMARY KEY, big bigint, dec numeric(30,2))");
        await Sql($"INSERT INTO public.it_netf_numbers VALUES (1, {Big}, {Dec}), (2, 9007199254740992, 12345678901234567890.13), (3, 9007199254740994, 12345678901234567890.11)");
        _host = await UsersTestHost.StartAsync(kestrel: true, configureQd: qd =>
        {
            qd.AddMcp();
            qd.AddDataExplorerProvider(new PostgresDataExplorerProvider(Connection()), o =>
            {
                o.Name = "pg";
                o.Description = "pg";
                o.Language = DataExplorerLanguage.Sql;
                o.Dialect = DataExplorerDialect.Postgres;
                o.Timeout = 20000;
            });
        });
        _token = await _host.RootTokenAsync();
    }

    public async Task DisposeAsync()
    {
        if (_host != null) await _host.DisposeAsync();
        if (_admin != null)
        {
            try { await Sql("DROP TABLE IF EXISTS public.it_netf_numbers"); } catch (Exception) { }
            await _admin.DisposeAsync();
        }
        NpgsqlConnection.ClearAllPools();
    }

    private async Task<JsonElement> Call(string tool, object arguments)
    {
        var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } }, JsonSerializerOptions.Web);
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/qd/mcp") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _token);
        var response = await _host!.Client.SendAsync(request);
        var json = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        Assert.True(json.TryGetProperty("result", out var result), json.ToString());
        return result;
    }

    private static string Ids(JsonElement result) => string.Join(",", result.GetProperty("structuredContent").GetProperty("rows").EnumerateArray().Select(r => r[0].GetRawText()));

    [DxRealFact(Var)]
    public async Task DataQuery_TheExactBigintAndNumericMatchOnlyTheirOwnRow()
    {
        var query = "SELECT id FROM public.it_netf_numbers WHERE big = @b AND dec = @d ORDER BY id";
        var typed = await Call("data_query", new { source = "pg", query, parameters = new { b = Big, d = Dec }, parameterTypes = new { b = "integer", d = "decimal" } });
        Assert.False(typed.GetProperty("isError").GetBoolean(), typed.ToString());
        Assert.Equal("1", Ids(typed));
        // The neighbours of both values match their own rows and no other
        var next = await Call("data_query", new { source = "pg", query, parameters = new { b = "9007199254740994", d = "12345678901234567890.11" }, parameterTypes = new { b = "integer", d = "decimal" } });
        Assert.Equal("3", Ids(next));
        var wrong = await Call("data_query", new { source = "pg", query, parameters = new { b = Big, d = "12345678901234567890.13" }, parameterTypes = new { b = "integer", d = "decimal" } });
        Assert.Equal(string.Empty, Ids(wrong));
    }

    [DxRealFact(Var)]
    public async Task DataExport_TakesTheTypesToo_AndDataExplainAcceptsThem()
    {
        var export = await Call("data_export", new { source = "pg", query = "SELECT id FROM public.it_netf_numbers WHERE big = @b ORDER BY id", parameters = new { b = Big }, parameterTypes = new { b = "integer" }, format = "ndjson" });
        Assert.False(export.GetProperty("isError").GetBoolean(), export.ToString());
        Assert.Equal("{\"id\":1}", export.GetProperty("content")[0].GetProperty("text").GetString()!.Trim());
        var explain = await Call("data_explain", new { source = "pg", query = "SELECT id FROM public.it_netf_numbers WHERE big = @b AND dec = @d", parameters = new { b = Big, d = Dec }, parameterTypes = new { b = "integer", d = "decimal" } });
        Assert.False(explain.GetProperty("isError").GetBoolean(), explain.ToString());
    }

    [DxRealFact(Var)]
    public async Task ABadLiteralIsInvalidParameter_AndNothingRuns()
    {
        var bad = await Call("data_query", new { source = "pg", query = "SELECT id FROM public.it_netf_numbers WHERE big = @b", parameters = new { b = "12abc" }, parameterTypes = new { b = "integer" } });
        Assert.True(bad.GetProperty("isError").GetBoolean());
        Assert.Equal("invalid_parameter", bad.GetProperty("structuredContent").GetProperty("errorCode").GetString());
    }
}
