using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Elasticsearch;
using Qodalis.Server.Plugin.DataExplorer.Mongo;
using Qodalis.Server.Plugin.DataExplorer.Mssql;
using Qodalis.Server.Plugin.DataExplorer.Mysql;
using Qodalis.Server.Plugin.DataExplorer.Postgres;
using Qodalis.Server.Plugin.DataExplorer.Redis;
using Qodalis.Server.Plugin.DataExplorer.Sql;
using Qodalis.Server.Plugins;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Connections;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;
using Xunit;
using static Qodalis.Server.Tests.Connections.PluginConnectionsSupport;

namespace Qodalis.Server.Tests.DataSources;

/// <summary>
/// Port of server-node <c>data-explorer-provider-plugins.test.ts</c>: the provider plugins as source types. Each registers a source type and a connection tester and has no settings; the one
/// source of the old settings becomes a connection plus a stored source of the same name (once); code options become a code connection and a code source. (The Node case "a host without the connections
/// service" does not apply: every .NET host has the connections service.)
/// </summary>
public sealed class DataExplorerProviderPluginsTests
{
    private const string De = "/api/qd/data-explorer";

    public static IEnumerable<object[]> Plugins() =>
    [
        ["sql", "sqlite", typeof(SqlPluginEntry)],
        ["postgres", "postgres", typeof(PostgresPluginEntry)],
        ["mysql", "mysql", typeof(MysqlPluginEntry)],
        ["mssql", "mssql", typeof(MssqlPluginEntry)],
        ["mongo", "mongodb", typeof(MongoPluginEntry)],
        ["redis", "redis", typeof(RedisPluginEntry)],
        ["elasticsearch", "elasticsearch", typeof(ElasticsearchPluginEntry)],
    ];

    private static (IReadOnlyList<QdConfigSettingDefinition> Settings, DataExplorerSourceType Type) Entry(Type entry) =>
        ((IReadOnlyList<QdConfigSettingDefinition>)entry.GetProperty("Settings")!.GetValue(null)!, (DataExplorerSourceType)entry.GetProperty("SourceType")!.GetValue(null)!);

    private static void AddEntry(QdBuilder qd, Type entry, JsonObject? code = null, string? id = null) =>
        qd.AddPlugin((IQdPluginEntry)Activator.CreateInstance(entry)!, code, id ?? "data-explorer-" + entry.Name.Replace("PluginEntry", "").ToLowerInvariant());

    private static string MakeDb(string dir, string name)
    {
        var file = Path.Combine(dir, name);
        using var c = new SqliteConnection($"Data Source={file}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "create table t(a integer); insert into t values (1),(2),(3)";
        cmd.ExecuteNonQuery();
        return file;
    }

    [Theory]
    [MemberData(nameof(Plugins))]
    public async Task APlugin_RegistersASourceTypeAndATester_AndHasNoSettings(string id, string connectionType, Type entry)
    {
        var (settings, type) = Entry(entry);
        Assert.Empty(settings);
        Assert.Contains(connectionType, type.ConnectionTypes);
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path, "data-explorer-" + id, qd =>
        {
            qd.AddPlugin(new DataExplorerPluginEntry(), null, "data-explorer");
            AddEntry(qd, entry, null, "data-explorer-" + id);
        });
        Assert.Contains(type.Type, run.Builder.DataExplorerSourceTypes.Select(t => t.Type));
        Assert.True(run.Builder.Connections!.Testable(connectionType));
        var token = await run.Host.RootTokenAsync();
        var res = await run.Host.GetAsync($"{De}/source-types", token);
        var types = (await UsersTestHost.ReadJsonAsync(res)).EnumerateArray().Select(t => t.GetProperty("type").GetString()).ToList();
        Assert.Contains(type.Type, types);
    }

    [Fact]
    public async Task ASqlStoredInstall_BecomesAConnectionAndAStoredSource_AndASecondStartChangesNothing()
    {
        using var dir = new SecretsTempDir();
        var file = MakeDb(dir.Path, "old.db");
        SeedSettings(dir.Path, "data-explorer-sql", new JsonObject { ["name"] = "lite", ["type"] = "sqlite", ["filename"] = file, ["readOnly"] = false, ["maxRows"] = 500 });
        int connectionsBefore;
        await using (var first = await StartAsync(dir.Path, "data-explorer-sql", qd =>
        {
            qd.AddPlugin(new DataExplorerPluginEntry(), null, "data-explorer");
            AddEntry(qd, typeof(SqlPluginEntry), null, "data-explorer-sql");
        }))
        {
            var token = await first.Host.RootTokenAsync();
            var items = (await UsersTestHost.ReadJsonAsync(await first.Host.GetAsync($"{De}/admin/sources", token))).GetProperty("items");
            var source = Assert.Single(items.EnumerateArray());
            Assert.Equal(("lite", "sqlite", "stored", false, 500, "ready"),
                (source.GetProperty("name").GetString(), source.GetProperty("type").GetString(), source.GetProperty("origin").GetString(), source.GetProperty("readOnly").GetBoolean(), source.GetProperty("maxRows").GetInt32(), source.GetProperty("state").GetString()));
            var connection = first.Builder.Connections!.Get(source.GetProperty("connection").GetString()!)!;
            Assert.Equal(("sqlite", file), (connection.Type, connection.Settings["file"]!.GetValue<string>()));
            var executed = await UsersTestHost.ReadJsonAsync(await first.Host.PostAsync($"{De}/execute", token, new { source = "lite", query = "select count(*) as n from t" }));
            Assert.True(executed.GetProperty("success").GetBoolean());
            connectionsBefore = first.Builder.Connections.List().Total;
            // The old values are gone from the plugin's settings
            Assert.Empty(StoredValues(dir.Path, "data-explorer-sql").Where(kv => kv.Key is "name" or "filename" or "readOnly" or "maxRows" or "type"));
        }
        await using var second = await StartAsync(dir.Path, "data-explorer-sql", qd =>
        {
            qd.AddPlugin(new DataExplorerPluginEntry(), null, "data-explorer");
            AddEntry(qd, typeof(SqlPluginEntry), null, "data-explorer-sql");
        });
        var secondToken = await second.Host.RootTokenAsync();
        var again = (await UsersTestHost.ReadJsonAsync(await second.Host.GetAsync($"{De}/admin/sources", secondToken))).GetProperty("items").EnumerateArray().Select(s => s.GetProperty("name").GetString()).ToList();
        Assert.Equal(["lite"], again);
        Assert.Equal(connectionsBefore, second.Builder.Connections!.List().Total);
    }

    [Fact]
    public async Task ACodeOptionsInstall_BecomesACodeConnectionAndACodeSource_ReadOnlyInTheAdminApi()
    {
        using var dir = new SecretsTempDir();
        var file = MakeDb(dir.Path, "code.db");
        await using var run = await StartAsync(dir.Path, "data-explorer-sql", qd =>
        {
            qd.AddPlugin(new DataExplorerPluginEntry(), null, "data-explorer");
            AddEntry(qd, typeof(SqlPluginEntry), new JsonObject { ["filename"] = file, ["name"] = "fromcode", ["readOnly"] = true }, "data-explorer-sql");
        });
        var token = await run.Host.RootTokenAsync();
        var list = (await UsersTestHost.ReadJsonAsync(await run.Host.GetAsync($"{De}/sources", token))).EnumerateArray().ToList();
        Assert.Equal("code", list.Single(s => s.GetProperty("name").GetString() == "fromcode").GetProperty("origin").GetString());
        var del = await run.Host.DeleteAsync($"{De}/admin/sources/fromcode", token);
        Assert.Equal(409, (int)del.StatusCode);
        Assert.Equal("read_only_origin", (await UsersTestHost.ReadJsonAsync(del)).GetProperty("code").GetString());
        var executed = await UsersTestHost.ReadJsonAsync(await run.Host.PostAsync($"{De}/execute", token, new { source = "fromcode", query = "select count(*) as n from t" }));
        Assert.True(executed.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task ASqlInstallThatNamedAnotherEngine_IsNotConverted_AndItsOldKeysStay()
    {
        using var dir = new SecretsTempDir();
        SeedSettings(dir.Path, "data-explorer-sql", new JsonObject { ["name"] = "pg", ["type"] = "postgres", ["connectionString"] = "Host=x;Database=y" });
        await using var run = await StartAsync(dir.Path, "data-explorer-sql", qd =>
        {
            qd.AddPlugin(new DataExplorerPluginEntry(), null, "data-explorer");
            AddEntry(qd, typeof(SqlPluginEntry), null, "data-explorer-sql");
        });
        var token = await run.Host.RootTokenAsync();
        var items = (await UsersTestHost.ReadJsonAsync(await run.Host.GetAsync($"{De}/admin/sources", token))).GetProperty("items");
        Assert.Empty(items.EnumerateArray());
        Assert.Equal("pg", StoredValues(dir.Path, "data-explorer-sql")["name"]?.GetValue<string>());
    }
}
