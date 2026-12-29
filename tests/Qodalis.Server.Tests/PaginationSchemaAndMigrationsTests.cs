using System.Text.Json;
using Microsoft.Data.Sqlite;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

internal sealed class ManyTablesProvider : IDataExplorerProvider
{
    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(new DataExplorerResult { Success = true, Source = "db" });

    public Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default) =>
        Task.FromResult<DataExplorerSchemaResult?>(new DataExplorerSchemaResult
        {
            Source = options.Name,
            Tables = [.. new[] { "zeta", "Alpha", "orders", "order_items", "users" }.Select(n => new DataExplorerSchemaTable
            {
                Name = n, Type = "table", Columns = [new() { Name = "Id", Type = "int" }],
            })],
        });
}

public sealed class PaginationSchemaAndMigrationsTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-paging-{Guid.NewGuid():N}.db");
    private UsersTestHost _h = null!;
    private string _root = "";

    public async Task InitializeAsync()
    {
        var migrations = Enumerable.Range(1, 5).Select(i => new QdMigration
        {
            Id = $"{i:00}", Name = i % 2 == 0 ? $"create tags {i}" : $"create notes {i}", Up = $"CREATE TABLE \"T{i}\" (\"Id\" INTEGER PRIMARY KEY)", Down = QdMigrationStep.FromSql($"DROP TABLE \"T{i}\""),
        }).ToList();
        _h = await UsersTestHost.StartAsync(configureQd: qd => qd
            .AddDataExplorerProvider(new ManyTablesProvider(), o => { o.Name = "db"; o.Description = "Test"; })
            .AddDatabases(d => d
                .AddDatabase("main", db => db.UseConnection(_ => new SqliteConnection($"Data Source={_file}")))
                .AddMigrations("main", "app", migrations)));
        _root = await _h.RootTokenAsync();
    }

    public async Task DisposeAsync()
    {
        await _h.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private async Task<(int, JsonElement)> Get(string path)
    {
        var res = await _h.GetAsync(path, _root);
        return ((int)res.StatusCode, await UsersTestHost.ReadJsonAsync(res));
    }

    [Fact]
    public async Task TheSchema_IsPagedByTableName_WithQ_AndKeepsTheOldAnswerWithoutPage()
    {
        var url = "/api/qd/data-explorer/schema?source=db";
        // the data explorer API lives at its own prefix, not under /api/v1/qd
        async Task<(int, JsonElement)> GetRaw(string path)
        {
            var res = await _h.Client.SendAsync(new HttpRequestMessage(HttpMethod.Get, path) { Headers = { Authorization = new("Bearer", _root) } });
            return ((int)res.StatusCode, await UsersTestHost.ReadJsonAsync(res));
        }
        await PagingChecks.CheckAsync(GetRaw, url, 5);
        var (_, all) = await GetRaw($"{url}&page=1&size=100");
        Assert.Equal(["Alpha", "order_items", "orders", "users", "zeta"], all.GetProperty("items").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList());
        Assert.Equal(1, all.GetProperty("items")[0].GetProperty("columns").GetArrayLength());
        Assert.Equal(2, (await GetRaw($"{url}&page=1&q=ORDER")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(5, (await GetRaw(url)).Item2.GetProperty("tables").GetArrayLength());
    }

    [Fact]
    public async Task Migrations_ArePaged_ById_WithStatusAndQ_AndKeepTheOldAnswerWithoutPage()
    {
        await PagingChecks.CheckAsync(Get, "databases/main/migrations", 5);
        var (_, ids) = await Get("databases/main/migrations?page=1&size=100");
        Assert.Equal(["01", "02", "03", "04", "05"], ids.GetProperty("items").EnumerateArray().Select(m => m.GetProperty("id").GetString()).ToList());
        Assert.Equal("main", ids.GetProperty("name").GetString());
        Assert.Equal(5, (await Get("databases/main/migrations?page=1&status=pending")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(0, (await Get("databases/main/migrations?page=1&status=applied")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(2, (await Get("databases/main/migrations?page=1&q=TAGS")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(400, (await Get("databases/main/migrations?page=1&status=bogus")).Item1);
        Assert.Equal(5, (await Get("databases/main/migrations")).Item2.GetProperty("migrations").GetArrayLength());
    }
}
