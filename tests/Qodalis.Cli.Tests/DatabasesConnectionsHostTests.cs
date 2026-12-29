using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Helpers;
using Qodalis.Cli.Tests.Secrets;

namespace Qodalis.Cli.Tests;

/// <summary>The databases plugin on a server with connections: the old three settings, the migrations folder on the chosen connection, databases added in code.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class DatabasesConnectionsHostTests
{
    private static async Task<(UsersTestHost Host, CliBuilder Builder)> StartAsync(string dir, Action<CliBuilder>? configure = null)
    {
        CliBuilder builder = null!;
        var host = await UsersTestHost.StartAsync(configureCli: cli =>
        {
            builder = cli;
            cli.ConfigureServerPlugins(o => o.DataDir = dir);
            configure?.Invoke(cli);
        });
        return (host, builder);
    }

    private static async Task StopAsync(UsersTestHost host, CliBuilder builder)
    {
        builder.Connections?.Stop();
        host.Service<CliSecrets>().Stop();
        await host.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    private static async Task<List<Dictionary<string, object?>>> RowsAsync(CliMigrationRunner runner, string sql) =>
        await runner.WithSessionAsync(s => s.QueryAsync(sql));

    private static void SeedSettings(string dir, JsonObject values) =>
        File.WriteAllText(Path.Combine(dir, "plugin-settings.json"),
            new JsonObject { ["databases"] = new JsonObject { ["settings"] = new JsonObject { ["version"] = 1, ["values"] = values } } }.ToJsonString());

    private static JsonObject StoredValues(string dir) =>
        (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "plugin-settings.json")))!["databases"]!["settings"]!["values"]!;

    [Fact]
    public async Task AnInstallWithTheOldSettings_EndsWithTheConnectionMain_TheSettingMain_AndTheSameFileOpened_AndASecondStartOpensItThroughTheConnection()
    {
        using var dir = new SecretsTempDir();
        var pluginData = Path.Combine(dir.Path, "plugin-data", "databases");
        Directory.CreateDirectory(pluginData);
        var file = Path.Combine(pluginData, "app.db");
        using (var old = new SqliteConnection($"Data Source={file}"))
        {
            old.Open();
            using var cmd = old.CreateCommand();
            cmd.CommandText = "CREATE TABLE notes (id INTEGER); INSERT INTO notes VALUES (42)";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        SeedSettings(dir.Path, new JsonObject { ["name"] = "main", ["dialect"] = "sqlite", ["connectionString"] = "app.db", ["migrationsFolder"] = "" });

        var (host, builder) = await StartAsync(dir.Path, cli => cli.AddPlugin<DatabasesPluginEntry>());
        try
        {
            var connections = builder.Connections!;
            var record = connections.Get("main")!;
            // Made without a default; the settle step after the last plugin of the start makes it the default of its kind
            Assert.Equal(("sqlite", CliConnectionOrigins.Stored, true), (record.Type, record.Origin, record.IsDefault));
            Assert.Equal($"Data Source={file}", connections.Resolve("main")!.ConnectionString);
            Assert.Contains("databases", connections.Upgraded());
            var stored = StoredValues(dir.Path);
            Assert.Equal("main", stored["connection"]!.GetValue<string>());
            Assert.False(stored.ContainsKey("dialect") || stored.ContainsKey("connectionString") || stored.ContainsKey("name"));
            // For this run the old single database is open on the old storage
            var databases = host.Service<CliDatabases>();
            Assert.Equal(42L, Convert.ToInt64((await RowsAsync(databases.Database("main")!, "SELECT id FROM notes"))[0]["id"]));
            Assert.Equal(42L, Convert.ToInt64((await RowsAsync(databases.Database()!, "SELECT id FROM notes"))[0]["id"]));
        }
        finally
        {
            await StopAsync(host, builder);
        }

        // The second start reads the connection: nothing is open until it is asked for, then the same file answers
        var (again, builder2) = await StartAsync(dir.Path, cli => cli.AddPlugin<DatabasesPluginEntry>());
        try
        {
            var databases = again.Service<CliDatabases>();
            Assert.Empty(databases.Databases);
            var runner = databases.Database("main")!;
            Assert.Equal("sqlite", runner.Dialect);
            Assert.Equal(42L, Convert.ToInt64((await RowsAsync(runner, "SELECT id FROM notes"))[0]["id"]));
            Assert.Same(runner, databases.Database());
            Assert.Equal(1, builder2.Connections!.List().Total);
        }
        finally
        {
            await StopAsync(again, builder2);
        }
    }

    [Fact]
    public async Task MigrationsFolderAndApplyOnStartup_ApplyToTheChosenConnectionOnly()
    {
        using var dir = new SecretsTempDir();
        var folder = Path.Combine(dir.Path, "migrations");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "0001_notes.up.sql"), "CREATE TABLE \"Notes\" (\"Id\" INTEGER PRIMARY KEY);");
        File.WriteAllText(Path.Combine(folder, "0001_notes.down.sql"), "DROP TABLE \"Notes\";");
        var now = DateTime.UtcNow.ToString("o");
        JsonObject Item(string name) => new()
        {
            ["name"] = name, ["type"] = "sqlite", ["kind"] = "sql", ["settings"] = new JsonObject { ["file"] = Path.Combine(dir.Path, $"{name}.db") },
            ["secrets"] = new JsonObject(), ["version"] = 1, ["createdAt"] = now, ["updatedAt"] = now,
        };
        File.WriteAllText(Path.Combine(dir.Path, "connections.json"),
            new JsonObject { ["format"] = 1, ["items"] = new JsonArray(Item("a"), Item("b")), ["defaults"] = new JsonObject { ["sql"] = "a" }, ["upgraded"] = new JsonArray() }.ToJsonString());

        var (host, builder) = await StartAsync(dir.Path, cli => cli.AddPlugin<DatabasesPluginEntry>(new { migrationsFolder = folder, applyOnStartup = true, connection = "b" }));
        try
        {
            var databases = host.Service<CliDatabases>();
            Assert.Equal(["app"], databases.Database("b")!.SourceNames);
            Assert.Empty(databases.Database("a")!.SourceNames);
            Assert.Single(await RowsAsync(databases.Database("b")!, "SELECT name FROM sqlite_master WHERE name = 'Notes'"));
            Assert.Empty(await RowsAsync(databases.Database("a")!, "SELECT name FROM sqlite_master WHERE name = 'Notes'"));
        }
        finally
        {
            await StopAsync(host, builder);
        }
    }

    [Fact]
    public async Task ADatabaseAddedInCode_IsListedAsAnOpaqueConnection_AndDatabaseNameReturnsTheSameRunner()
    {
        using var dir = new SecretsTempDir();
        var file = Path.Combine(dir.Path, "code.db");
        var (host, builder) = await StartAsync(dir.Path, cli =>
        {
            cli.AddDatabases(d => d.AddDatabase("app", db => db.UseConnection(_ => new SqliteConnection($"Data Source={file}"))));
        });
        try
        {
            var record = builder.Connections!.Get("app")!;
            Assert.Equal(("sqlite", "sql", CliConnectionOrigins.Code, true), (record.Type, record.Kind, record.Origin, record.Opaque));
            Assert.Empty(record.Settings);
            var databases = host.Service<CliDatabases>();
            var runner = databases.Database("app")!;
            Assert.Same(runner, databases.Database("app"));
            Assert.Same(runner, databases.Databases.Single());
            Assert.Equal(["app"], databases.SqlConnections().Select(c => c.Name));
            Assert.True(databases.SqlConnections()[0].Opaque);
        }
        finally
        {
            await StopAsync(host, builder);
        }
    }

    [Fact]
    public async Task ADatabaseInCodeWithTheNameOfAStoredConnection_IsNotRegisteredAsAConnection()
    {
        using var dir = new SecretsTempDir();
        var now = DateTime.UtcNow.ToString("o");
        File.WriteAllText(Path.Combine(dir.Path, "connections.json"), new JsonObject
        {
            ["format"] = 1,
            ["items"] = new JsonArray(new JsonObject
            {
                ["name"] = "app", ["type"] = "sqlite", ["kind"] = "sql", ["settings"] = new JsonObject { ["file"] = Path.Combine(dir.Path, "stored.db") },
                ["secrets"] = new JsonObject(), ["version"] = 1, ["createdAt"] = now, ["updatedAt"] = now,
            }),
            ["defaults"] = new JsonObject { ["sql"] = "app" }, ["upgraded"] = new JsonArray(),
        }.ToJsonString());
        var (host, builder) = await StartAsync(dir.Path, cli =>
            cli.AddDatabases(d => d.AddDatabase("app", db => db.UseConnection(_ => new SqliteConnection($"Data Source={Path.Combine(dir.Path, "code.db")}")))));
        try
        {
            var record = builder.Connections!.Get("app")!;
            Assert.Equal(CliConnectionOrigins.Stored, record.Origin);
            Assert.False(record.Opaque);
        }
        finally
        {
            await StopAsync(host, builder);
        }
    }

    [Fact]
    public async Task AHostWithDatabasesInCodeAndNoConnection_StartsAndWorks_WithoutNeedingConfiguration()
    {
        using var dir = new SecretsTempDir();
        var (host, builder) = await StartAsync(dir.Path, cli =>
        {
            cli.AddPlugin<DatabasesPluginEntry>();
            cli.AddDatabases(d => d.AddDatabase("app", db => db.UseConnection(_ => new SqliteConnection($"Data Source={Path.Combine(dir.Path, "code.db")}"))));
        });
        try
        {
            var state = host.Service<CliServerPlugins>().States().Single(s => s.Name == "databases");
            Assert.Equal(CliServerPluginStatuses.Loaded, state.Status);
            Assert.Equal("app", host.Service<CliDatabases>().Database()!.Name);
        }
        finally
        {
            await StopAsync(host, builder);
        }
    }

    [Fact]
    public async Task TestersAreRegisteredForTheFourDialects_SoTheCoreDoesNotFallBackToAReachabilityCheck()
    {
        using var dir = new SecretsTempDir();
        var (host, builder) = await StartAsync(dir.Path, cli => cli.AddPlugin<DatabasesPluginEntry>());
        try
        {
            foreach (var type in new[] { "postgres", "mysql", "mssql", "sqlite" })
            {
                var settings = type == "sqlite"
                    ? new JsonObject { ["file"] = Path.Combine(dir.Path, "x.db") }
                    : new JsonObject { ["host"] = "127.0.0.1", ["port"] = 1, ["database"] = "d" };
                var created = await builder.Connections!.CreateAsync(new CliConnectionInput { Name = $"t-{type}", Type = type, Settings = settings });
                var test = await builder.Connections.TestAsync(created.Name);
                Assert.Null(test.Level);
                Assert.Equal(type == "sqlite", test.Ok);
            }
        }
        finally
        {
            await StopAsync(host, builder);
        }
    }

    [Fact]
    public async Task OldCodeOptions_KeepWorking_ForTheRun_AndTheDatabaseIsTheConnectionMainAfterwards()
    {
        using var dir = new SecretsTempDir();
        var (host, builder) = await StartAsync(dir.Path, cli => cli.AddPlugin<DatabasesPluginEntry>(new { dialect = "sqlite", connectionString = "code.db" }));
        try
        {
            var databases = host.Service<CliDatabases>();
            Assert.Equal("main", databases.Database()!.Name);
            await databases.Database("main")!.WithSessionAsync(s => s.ExecuteAsync("CREATE TABLE t (id INTEGER)"));
            Assert.True(File.Exists(Path.Combine(dir.Path, "plugin-data", "databases", "code.db")));
            Assert.Equal(CliConnectionOrigins.Code, builder.Connections!.Get("main")!.Origin);
        }
        finally
        {
            await StopAsync(host, builder);
        }
    }
}
