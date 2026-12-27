using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.DataExplorer.EfCore;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Services;
using Xunit;

namespace Qodalis.Cli.Tests;

/// <summary>
/// Saved queries on a server with no users plugin (an open server), without a store, and the data explorer entry's
/// choice of store (<c>auto</c>, <c>memory</c>, <c>json</c>, <c>database</c>, <c>off</c>) with and without the EF Core
/// package. Port of the "an open server", "without a store" and "the data-explorer plugin entry chooses the store"
/// parts of Node's <c>data-explorer-saved-queries.test.ts</c>.
/// </summary>
public sealed class DataExplorerSavedQueriesHostTests : IDisposable
{
    private const string De = "/api/qcli/data-explorer";
    private const string Sq = De + "/saved-queries";

    private readonly List<IHost> _hosts = [];
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var host in _hosts)
        {
            try { host.StopAsync().GetAwaiter().GetResult(); } catch (Exception) { }
            host.Dispose();
        }
        SqliteConnection.ClearAllPools();
        foreach (var dir in _dirs) { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    private string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "qcli-dx-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private static void AddSources(CliBuilder cli)
    {
        cli.AddDataExplorerProvider(new PlainDataExplorerProvider(), o => { o.Name = "main"; o.Description = "main"; });
        cli.AddDataExplorerProvider(new PlainDataExplorerProvider(), o => { o.Name = "secret"; o.Description = "secret"; o.RequiredPermissions = ["data:secret"]; });
        cli.AddDataExplorerProvider(new PlainDataExplorerProvider(), o => { o.Name = "docs"; o.Description = "docs"; o.Language = DataExplorerLanguage.Json; o.RequiredPermissions = ["data:docs"]; });
    }

    private async Task<(IHost Host, HttpClient Client)> Start(string dir, Action<CliBuilder> configure)
    {
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddCli(cli =>
            {
                cli.ConfigureServerPlugins(o => o.DataDir = dir);
                configure(cli);
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseCli();
            });
        }).StartAsync();
        _hosts.Add(host);
        await host.Services.GetRequiredService<Qodalis.Cli.Config.CliConfigRegistry>().ReadyAsync();
        return (host, host.GetTestClient());
    }

    private static Task<HttpResponseMessage> Make(HttpClient client, string name = "kept") =>
        client.PostAsJsonAsync(Sq, new { name, source = "main", query = "SELECT 1" });

    private static async Task<JsonElement> Json(HttpResponseMessage res) => JsonSerializer.Deserialize<JsonElement>(await res.Content.ReadAsStringAsync());

    private static async Task<string> Caps(HttpClient client)
    {
        var sources = await Json(await client.GetAsync(De + "/sources"));
        return string.Join(";", sources.EnumerateArray().Select(s =>
            $"{s.GetProperty("name").GetString()},{s.GetProperty("capabilities").GetProperty("savedQueries").GetBoolean()},{s.GetProperty("capabilities").GetProperty("manageSavedQueries").GetBoolean()}"));
    }

    // ── an open server ────────────────────────────────────────────────────

    [Fact]
    public async Task AnOpenServer_AllowsEverything_UsesTheOwnerAnonymous_TheSourceSaysItMayManage()
    {
        var (_, client) = await Start(TempDir(), cli =>
        {
            AddSources(cli);
            cli.Services.AddSingleton<IDataExplorerSavedQueryStore>(new MemoryDataExplorerSavedQueryStore());
        });
        Assert.Equal("main,True,True;secret,True,True;docs,True,True", await Caps(client));
        var created = await Make(client);
        var shared = await (await client.PostAsJsonAsync(Sq, new { name = "open one", source = "secret", query = "SELECT 1", shared = true })).Content.ReadAsStringAsync();
        var record = JsonSerializer.Deserialize<JsonElement>(shared);
        Assert.Equal(201, (int)created.StatusCode);
        Assert.Equal(("anonymous", "", true, "sql"), (record.GetProperty("ownerId").GetString(), record.GetProperty("ownerName").GetString(), record.GetProperty("shared").GetBoolean(), record.GetProperty("language").GetString()));
        var id = record.GetProperty("id").GetString();
        var edit = await client.PutAsJsonAsync($"{Sq}/{id}", new { name = "open two", source = "secret", query = "SELECT 2", shared = false, version = 1 });
        Assert.Equal(200, (int)edit.StatusCode);
        var edited = await Json(edit);
        Assert.Equal((false, 2, "anonymous"), (edited.GetProperty("shared").GetBoolean(), edited.GetProperty("version").GetInt32(), edited.GetProperty("ownerId").GetString()));
        Assert.Equal(2, (await Json(await client.GetAsync($"{Sq}?scope=mine"))).GetProperty("total").GetInt32());
        Assert.Equal(204, (int)(await client.DeleteAsync($"{Sq}/{id}")).StatusCode);
    }

    // ── without a store ───────────────────────────────────────────────────

    [Fact]
    public async Task WithoutAStore_TheEngineWithoutThePluginEntry_CapabilityFalseAndEverySavedQueryRoute404()
    {
        var (_, client) = await Start(TempDir(), AddSources);
        Assert.Equal("main,False,False;secret,False,False;docs,False,False", await Caps(client));
        Assert.Equal(404, (int)(await client.GetAsync(Sq)).StatusCode);
        Assert.Equal(404, (int)(await Make(client)).StatusCode);
        Assert.Equal(404, (int)(await client.GetAsync($"{Sq}/x")).StatusCode);
        Assert.Equal(404, (int)(await client.PutAsJsonAsync($"{Sq}/x", new { })).StatusCode);
        Assert.Equal(404, (int)(await client.DeleteAsync($"{Sq}/x")).StatusCode);
        // GET by id on a server with no store is a 404 with an error body as well
        Assert.Equal(JsonValueKind.String, (await Json(await client.GetAsync($"{Sq}/x"))).GetProperty("error").ValueKind);
    }

    // ── the data explorer entry chooses the store ─────────────────────────

    private static string[] Files(string dir, string name) =>
        Directory.GetFiles(dir, name, SearchOption.AllDirectories);

    [Fact]
    public async Task TheEntry_AutoWithoutADatabase_AJsonFileInThePluginDataDirectory_ReadAgainAfterARestart()
    {
        var dir = TempDir();
        var (first, client) = await Start(dir, cli => { AddSources(cli); cli.AddPlugin<DataExplorerPluginEntry>(); });
        Assert.Equal("json", first.Services.GetRequiredService<DataExplorerSavedQueryHost>().Store!.Kind);
        var created = await Make(client);
        Assert.Equal(201, (int)created.StatusCode);
        var id = (await Json(created)).GetProperty("id").GetString();
        var file = Assert.Single(Files(dir, "saved-queries.json"));
        Assert.Single(JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file)).GetProperty("items").EnumerateArray());
        Assert.StartsWith("main,True,True", await Caps(client));
        await first.StopAsync();
        var (_, second) = await Start(dir, cli => { AddSources(cli); cli.AddPlugin<DataExplorerPluginEntry>(); });
        Assert.Equal("kept", (await Json(await second.GetAsync($"{Sq}/{id}"))).GetProperty("name").GetString());
    }

    [Fact]
    public async Task TheEntry_Memory_KeptInMemoryOnly()
    {
        var dir = TempDir();
        var (host, client) = await Start(dir, cli => { AddSources(cli); cli.AddPlugin<DataExplorerPluginEntry>(new { savedQueries = "memory" }); });
        Assert.Equal("memory", host.Services.GetRequiredService<DataExplorerSavedQueryHost>().Store!.Kind);
        Assert.Equal(201, (int)(await Make(client)).StatusCode);
        Assert.Empty(Files(dir, "saved-queries.json"));
    }

    [Fact]
    public async Task TheEntry_Off_NoRoutes404_AndCapabilitiesSavedQueriesIsFalse()
    {
        var (host, client) = await Start(TempDir(), cli => { AddSources(cli); cli.AddPlugin<DataExplorerPluginEntry>(new { savedQueries = "off" }); });
        Assert.Null(host.Services.GetRequiredService<DataExplorerSavedQueryHost>().Store);
        Assert.Equal("main,False,False;secret,False,False;docs,False,False", await Caps(client));
        Assert.Equal(404, (int)(await client.GetAsync(Sq)).StatusCode);
        Assert.Equal(404, (int)(await Make(client)).StatusCode);
    }

    private static string DbFile(string dir) => Path.Combine(dir, "sq-entry.db");

    private static void AddEfCore(CliBuilder cli, string dir) => cli.AddDataExplorerEfCore(o => o.UseSqlite($"Data Source={DbFile(dir)}"));

    private static List<string> Rows(string dir)
    {
        using var connection = new SqliteConnection($"Data Source={DbFile(dir)};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE '%DataExplorerSavedQueries'";
        var table = (string?)command.ExecuteScalar() ?? throw new InvalidOperationException("no saved queries table");
        command.CommandText = $"SELECT Name FROM \"{table}\"";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    [Fact]
    public async Task TheEntry_Auto_PicksTheEfCoreStoreWhenItIsRegistered_RowsKeptAcrossARestart()
    {
        var dir = TempDir();
        void Setup(CliBuilder cli) { AddSources(cli); AddEfCore(cli, dir); cli.AddPlugin<DataExplorerPluginEntry>(); }
        var (first, client) = await Start(dir, Setup);
        Assert.Equal("database", first.Services.GetRequiredService<DataExplorerSavedQueryHost>().Store!.Kind);
        var created = await Make(client, "in the database");
        Assert.Equal(201, (int)created.StatusCode);
        var id = (await Json(created)).GetProperty("id").GetString();
        Assert.Empty(Files(dir, "saved-queries.json"));
        await first.StopAsync();
        SqliteConnection.ClearAllPools();
        var (_, second) = await Start(dir, Setup);
        Assert.Equal("in the database", (await Json(await second.GetAsync($"{Sq}/{id}"))).GetProperty("name").GetString());
        SqliteConnection.ClearAllPools();
        Assert.Equal(["in the database"], Rows(dir));
    }

    [Fact]
    public async Task TheEntry_DatabaseWithTheEfCorePackageRegistered_UsesIt()
    {
        var dir = TempDir();
        var (host, client) = await Start(dir, cli => { AddSources(cli); AddEfCore(cli, dir); cli.AddPlugin<DataExplorerPluginEntry>(new { savedQueries = "database" }); });
        Assert.Equal("database", host.Services.GetRequiredService<DataExplorerSavedQueryHost>().Store!.Kind);
        Assert.Equal(201, (int)(await Make(client, "db one")).StatusCode);
        SqliteConnection.ClearAllPools();
        Assert.Equal(["db one"], Rows(dir));
    }

    [Fact]
    public async Task TheEntry_DatabaseWithoutTheEfCorePackage_FailsAtStartupWithAClearErrorNamingThePackage()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Start(TempDir(), cli => { AddSources(cli); cli.AddPlugin<DataExplorerPluginEntry>(new { savedQueries = "database" }); }));
        Assert.Contains("savedQueries", error.Message);
        Assert.Contains("\"database\"", error.Message);
        Assert.Contains("Qodalis.Cli.Plugin.DataExplorer.EfCore", error.Message);
        Assert.Equal(DataExplorerSavedQueryHost.NoDatabaseStore, error.Message);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("json")]
    [InlineData("memory")]
    [InlineData("off")]
    public async Task TheEntry_AnyOtherChoiceStartsWithoutTheEfCorePackage(string mode)
    {
        var (host, _) = await Start(TempDir(), cli => { AddSources(cli); cli.AddPlugin<DataExplorerPluginEntry>(new { savedQueries = mode }); });
        var store = host.Services.GetRequiredService<DataExplorerSavedQueryHost>().Store;
        Assert.Equal(mode == "auto" ? "json" : mode == "off" ? null : mode, store?.Kind);
    }

    [Fact]
    public async Task TheEntry_AnExplicitJsonOrMemoryChoiceBeatsARegisteredEfCoreStore_OffTurnsItOff()
    {
        var dir = TempDir();
        var (json, _) = await Start(dir, cli => { AddSources(cli); AddEfCore(cli, dir); cli.AddPlugin<DataExplorerPluginEntry>(new { savedQueries = "json" }); });
        Assert.Equal("json", json.Services.GetRequiredService<DataExplorerSavedQueryHost>().Store!.Kind);
        var (off, _) = await Start(dir, cli => { AddSources(cli); AddEfCore(cli, dir); cli.AddPlugin<DataExplorerPluginEntry>(new { savedQueries = "off" }); });
        Assert.Null(off.Services.GetRequiredService<DataExplorerSavedQueryHost>().Store);
    }
}
