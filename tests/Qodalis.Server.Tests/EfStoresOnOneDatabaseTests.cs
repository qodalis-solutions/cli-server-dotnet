using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.DataExplorer.EfCore;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.EfCore;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Plugin.Tasks.EfCore;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The data explorer's saved query table, the flows tables and the tasks tables on one SQLite file (as a host with one database does):
/// every store makes its own tables whichever comes first, and none of them takes the tables of another.
/// </summary>
public sealed class EfStoresOnOneDatabaseTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qd-ef-one-" + Guid.NewGuid().ToString("N"));

    public EfStoresOnOneDatabaseTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static List<string> Tables(string file)
    {
        using var connection = new SqliteConnection($"Data Source={file};Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    [Theory]
    [InlineData("dx,flows,tasks")]
    [InlineData("tasks,flows,dx")]
    [InlineData("flows,dx,tasks")]
    public async Task EveryStoreMakesItsOwnTables_WhateverTheOrderTheyStartIn_AndTheRowsSurviveARestart(string order)
    {
        var file = Path.Combine(_dir, "one.db");
        void Configure(QdBuilder qd)
        {
            foreach (var part in order.Split(','))
            {
                if (part == "dx") qd.AddDataExplorerEfCore(o => o.UseSqlite($"Data Source={file}"));
                else if (part == "flows") qd.AddFlowsEfCore(o => o.UseSqlite($"Data Source={file}"));
                else qd.AddTasksEfCore(o => o.UseSqlite($"Data Source={file}"));
            }
        }

        string queryId;
        await using (var h = await UsersTestHost.StartAsync(configureQd: Configure))
        {
            var sp = h.Host.Services;
            // Readiness in parallel: three stores creating their tables in one file at once
            await Task.WhenAll(
                sp.GetRequiredService<IDataExplorerSavedQueryStore>().Ready,
                sp.GetRequiredService<IFlowsStore>().ReadyAsync(),
                sp.GetRequiredService<ITasksStore>().ReadyAsync());
            var created = await sp.GetRequiredService<IDataExplorerSavedQueryStore>().CreateAsync(
                new DataExplorerSavedQueryInput { Name = "kept", Source = "main", Language = "sql", Query = "select 1" },
                new DataExplorerSavedQueryOwner("u1", "u1"));
            queryId = created.Id;
        }
        SqliteConnection.ClearAllPools();

        var tables = Tables(file);
        Assert.Contains(tables, t => t.Contains("SavedQuer", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tables, t => t.Contains("Flow", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(tables, t => t.Contains("Task", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(tables.Count, tables.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        await using var again = await UsersTestHost.StartAsync(configureQd: Configure);
        Assert.NotNull(await again.Host.Services.GetRequiredService<IDataExplorerSavedQueryStore>().GetAsync(queryId));
    }
}
