using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Connections;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Tasks.EfCore;
using Qodalis.Server.Plugins;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests.Connections;

/// <summary>A database the host adds in code (<c>AddDatabases</c>) keeps the EF Core stores of plugins: it is listed before the plugins register, gives them its connection string and is the default SQL connection while nothing else is.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class CodeDatabaseConnectionsTests
{
    private static readonly EfStoreProbe Tasks = EfStoreProbe.Of<TasksEfCorePluginEntry, TasksDbContext>("tasks-efcore", "tasks.db");

    private static void SeedSettings(string dir, JsonObject values) =>
        File.WriteAllText(Path.Combine(dir, "plugin-settings.json"), new JsonObject { [Tasks.Id] = new JsonObject { ["settings"] = new JsonObject { ["version"] = 1, ["values"] = values } } }.ToJsonString());

    private static void SeedConnections(string dir, string? defaultName, string name, string file)
    {
        var now = DateTime.UtcNow.ToString("o");
        var item = new JsonObject
        {
            ["name"] = name, ["type"] = "sqlite", ["kind"] = "sql", ["settings"] = new JsonObject { ["file"] = file },
            ["secrets"] = new JsonObject(), ["version"] = 1, ["createdAt"] = now, ["updatedAt"] = now,
        };
        File.WriteAllText(Path.Combine(dir, "connections.json"), new JsonObject
        {
            ["format"] = 1, ["items"] = new JsonArray(item),
            ["defaults"] = defaultName == null ? new JsonObject() : new JsonObject { ["sql"] = defaultName }, ["upgraded"] = new JsonArray(),
        }.ToJsonString());
    }

    private sealed class Run(UsersTestHost host, QdBuilder builder) : IAsyncDisposable
    {
        public QdBuilder Builder => builder;
        public UsersTestHost Host => host;
        public QdConnections Connections => builder.Connections!;
        public QdServerPluginState State => host.Service<QdServerPlugins>().States().Single(s => s.Name == Tasks.Id);

        public async ValueTask DisposeAsync()
        {
            builder.Connections?.Stop();
            host.Service<QdSecrets>().Stop();
            await host.DisposeAsync();
            SqliteConnection.ClearAllPools();
        }
    }

    private static async Task<Run> StartAsync(string dir, string appFile, string[]? more = null)
    {
        QdBuilder builder = null!;
        var host = await UsersTestHost.StartAsync(configureQd: qd =>
        {
            builder = qd;
            qd.ConfigureServerPlugins(o => o.DataDir = dir);
            qd.AddDatabases(d =>
            {
                d.AddDatabase("app", db => db.UseConnection(_ => new SqliteConnection($"Data Source={appFile}")));
                foreach (var name in more ?? []) d.AddDatabase(name, db => db.UseConnection(_ => new SqliteConnection($"Data Source={appFile}.{name}")));
            });
            Tasks.Add(qd, null);
        });
        await host.Service<QdServerPlugins>().CheckSettingsAsync();
        return new Run(host, builder);
    }

    private static async Task AssertWritesInAsync(Run run, string file)
    {
        var factory = run.Host.Host.Services.GetRequiredService<IDbContextFactory<TasksDbContext>>();
        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal($"Data Source={file}", db.Database.GetConnectionString());
            await db.Database.EnsureCreatedAsync();
        }
        SqliteConnection.ClearAllPools();
        using var raw = new SqliteConnection($"Data Source={file}");
        raw.Open();
        using var command = raw.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table'";
        Assert.True(Convert.ToInt32(command.ExecuteScalar()) > 0);
    }

    [Fact]
    public async Task ANamedCodeDatabase_KeepsTheStore()
    {
        using var dir = new SecretsTempDir();
        SeedSettings(dir.Path, new JsonObject { ["connection"] = "app" });
        await using var run = await StartAsync(dir.Path, dir.File("app.db"));
        Assert.Equal(QdServerPluginStatuses.Loaded, run.State.Status);
        await AssertWritesInAsync(run, dir.File("app.db"));
    }

    [Fact]
    public async Task WithoutASetting_TheFirstCodeDatabase_IsTheDefault_AndListedAsDefault()
    {
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path, dir.File("app.db"), ["other"]);
        Assert.Equal(QdServerPluginStatuses.Loaded, run.State.Status);
        await AssertWritesInAsync(run, dir.File("app.db"));
        Assert.True(run.Connections.Get("app")!.IsDefault);
        Assert.False(run.Connections.Get("other")!.IsDefault);
        Assert.False(run.Connections.DefaultInCode("sql"));
        Assert.True(run.Connections.List(kind: "sql").Items.Single(r => r.Name == "app").IsDefault);
    }

    [Fact]
    public async Task AStoredDefault_WinsOverTheFallback_AndTheDefaultCanBeSetWhileOnlyAFallbackExists()
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "stored", "stored", dir.File("stored.db"));
        await using var run = await StartAsync(dir.Path, dir.File("app.db"));
        Assert.Equal("stored", run.Connections.DefaultOf("sql")!.Name);
        Assert.False(run.Connections.Get("app")!.IsDefault);
        await AssertWritesInAsync(run, dir.File("stored.db"));

        await run.Connections.SetDefaultAsync("app");
        Assert.Equal("app", run.Connections.DefaultOf("sql")!.Name);
    }

    [Fact]
    public async Task SettingTheDefault_IsAllowedWhileOnlyAFallbackExists()
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, null, "stored", dir.File("stored.db"));
        await using var run = await StartAsync(dir.Path, dir.File("app.db"));
        await run.Connections.SetDefaultAsync("stored");
        Assert.Equal("stored", run.Connections.DefaultOf("sql")!.Name);
        Assert.False(run.Connections.Get("app")!.IsDefault);
    }

    [Fact]
    public async Task ACodeDatabase_ResolvesWithoutAConnectionString_ButGivesItAsALiveOne_NeverInTheRecords()
    {
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path, dir.File("app.db"));
        var resolved = run.Connections.Resolve("app")!;
        Assert.True(resolved.Opaque);
        Assert.Null(resolved.ConnectionString);
        Assert.Equal($"Data Source={dir.File("app.db")}", run.Connections.LiveConnectionString("app"));
        Assert.Null(run.Connections.LiveConnectionString("ghost"));
        Assert.DoesNotContain("app.db", run.Connections.Get("app")!.ToJson().ToJsonString());
        Assert.DoesNotContain("app.db", string.Concat(run.Connections.List().Items.Select(r => r.ToJson().ToJsonString())));
    }

    [Fact]
    public async Task ANamedConnectionThatExistsNowhere_IsStillRefused()
    {
        using var dir = new SecretsTempDir();
        SeedSettings(dir.Path, new JsonObject { ["connection"] = "ghost" });
        await using var run = await StartAsync(dir.Path, dir.File("app.db"));
        Assert.Equal(QdServerPluginStatuses.NeedsConfiguration, run.State.Status);
        Assert.Contains(run.State.Missing!, m => m.Contains("there is no connection ghost", StringComparison.Ordinal));
    }
}
