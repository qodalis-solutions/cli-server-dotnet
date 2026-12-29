using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugins;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests.Connections;

/// <summary>The driver plugins (database-postgres, database-mssql) keep their connection as a <c>connection</c> setting (Task A9).</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class DatabaseDriverConnectionsTests
{
    private const string Id = "database-postgres";

    private static JsonObject PgItem(string name)
    {
        var now = DateTime.UtcNow.ToString("o");
        return new JsonObject
        {
            ["name"] = name, ["type"] = "postgres", ["kind"] = "sql", ["settings"] = new JsonObject { ["host"] = "pg.example.com", ["database"] = "app", ["username"] = "u" },
            ["secrets"] = new JsonObject(), ["version"] = 1, ["createdAt"] = now, ["updatedAt"] = now,
        };
    }

    private static JsonObject SqliteItem(string name, string file)
    {
        var now = DateTime.UtcNow.ToString("o");
        return new JsonObject { ["name"] = name, ["type"] = "sqlite", ["kind"] = "sql", ["settings"] = new JsonObject { ["file"] = file }, ["secrets"] = new JsonObject(), ["version"] = 1, ["createdAt"] = now, ["updatedAt"] = now };
    }

    private static void SeedConnections(string dir, string? defaultName, params JsonObject[] items) =>
        File.WriteAllText(Path.Combine(dir, "connections.json"), new JsonObject
        {
            ["format"] = 1, ["items"] = new JsonArray(items.Select(i => (JsonNode)i.DeepClone()).ToArray()),
            ["defaults"] = defaultName == null ? new JsonObject() : new JsonObject { ["sql"] = defaultName }, ["upgraded"] = new JsonArray(),
        }.ToJsonString());

    private static void SeedSettings(string dir, JsonObject values) =>
        File.WriteAllText(Path.Combine(dir, "plugin-settings.json"), new JsonObject { [Id] = new JsonObject { ["settings"] = new JsonObject { ["version"] = 1, ["values"] = values } } }.ToJsonString());

    private static JsonObject StoredValues(string dir) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "plugin-settings.json")))?[Id]?["settings"]?["values"] as JsonObject ?? [];

    private static async Task<(UsersTestHost Host, QdBuilder Builder)> StartAsync(string dir, JsonObject? options = null)
    {
        QdBuilder builder = null!;
        var host = await UsersTestHost.StartAsync(configureQd: qd =>
        {
            builder = qd;
            qd.ConfigureServerPlugins(o => o.DataDir = dir);
            qd.AddPlugin(new FakePostgresDriverEntry(), options, Id);
        });
        await host.Service<QdServerPlugins>().CheckSettingsAsync();
        return (host, builder);
    }

    private static async Task StopAsync(UsersTestHost host, QdBuilder builder)
    {
        builder.Connections?.Stop();
        host.Service<QdSecrets>().Stop();
        await host.DisposeAsync();
    }

    private static QdServerPluginState State(UsersTestHost host) => host.Service<QdServerPlugins>().States().Single(s => s.Name == Id);

    [Fact]
    public void TheSetting_IsAConnectionOfThePostgresTypeWithTheOldConnectionStringAsItsLegacy_NotRequired()
    {
        var setting = Assert.Single(new FakePostgresDriverEntry().Settings);
        Assert.Equal(("connection", QdConfigEntryTypes.Connection, true, false), (setting.Key, setting.Type, setting.RequiresRestart, setting.Required));
        Assert.Equal("sql", setting.Connection!.Kind);
        Assert.Equal(["postgres"], setting.Connection.Types);
        Assert.Equal(("connectionString", "postgres", null), (setting.Connection.Legacy!.From, setting.Connection.Legacy.Type, setting.Connection.Legacy.NameFrom));
    }

    [Fact]
    public async Task TheOldConnectionString_IsTheDriversConnectionForTheRun_ThenTheConnectionNamedAfterThePlugin_TheDefaultOfSqlOnlyOnceEveryPluginWasUpgraded()
    {
        using var dir = new SecretsTempDir();
        SeedSettings(dir.Path, new JsonObject { ["connectionString"] = "Host=old.example.com;Database=app" });
        var (host, builder) = await StartAsync(dir.Path);
        try
        {
            Assert.Equal(QdServerPluginStatuses.Loaded, State(host).Status);
            Assert.Equal("Host=old.example.com;Database=app", builder.DatabaseDrivers.Find("postgres")!.ConnectionString);
            // Made without a default; the settle step after the last plugin of the start gives the kind its first created connection (no plugin that held an empty value is left to capture it)
            Assert.Equal(("postgres", true), (builder.Connections!.Get(Id)!.Type, builder.Connections.Get(Id)!.IsDefault));
            var stored = StoredValues(dir.Path);
            Assert.Equal(Id, stored["connection"]!.GetValue<string>());
            Assert.False(stored.ContainsKey("connectionString"));
        }
        finally
        {
            await StopAsync(host, builder);
        }

        var (again, builder2) = await StartAsync(dir.Path);
        try
        {
            Assert.Equal("Host=old.example.com;Database=app", builder2.DatabaseDrivers.Find("postgres")!.ConnectionString);
            Assert.Equal(QdServerPluginStatuses.Loaded, State(again).Status);
        }
        finally
        {
            await StopAsync(again, builder2);
        }
    }

    [Fact]
    public async Task ANamedConnection_IsTheDriversConnection()
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, null, PgItem("pg"));
        SeedSettings(dir.Path, new JsonObject { ["connection"] = "pg" });
        var (host, builder) = await StartAsync(dir.Path);
        try
        {
            Assert.Equal("Host=pg.example.com;Port=5432;Database=app;Username=u;SSL Mode=Disable", builder.DatabaseDrivers.Find("postgres")!.ConnectionString);
            Assert.Equal(QdServerPluginStatuses.Loaded, State(host).Status);
        }
        finally
        {
            await StopAsync(host, builder);
        }
    }

    [Fact]
    public async Task TheDefaultSqlConnection_WhenItIsOfThePostgresType_IsTheDriversConnection()
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "pg", PgItem("pg"));
        var (host, builder) = await StartAsync(dir.Path);
        try
        {
            Assert.Equal("Host=pg.example.com;Port=5432;Database=app;Username=u;SSL Mode=Disable", builder.DatabaseDrivers.Find("postgres")!.ConnectionString);
            Assert.Equal(QdServerPluginStatuses.Loaded, State(host).Status);
        }
        finally
        {
            await StopAsync(host, builder);
        }
    }

    [Fact]
    public async Task WithoutAConnection_OrWithADefaultOfAnotherType_ItNeedsConfiguration_NamingTheConnectionSetting_ItsDialectStillRegistered()
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "lite", SqliteItem("lite", Path.Combine(dir.Path, "lite.db")));
        var (host, builder) = await StartAsync(dir.Path);
        try
        {
            var state = State(host);
            Assert.Equal((QdServerPluginStatuses.NeedsConfiguration, Id), (state.Status, state.Settings));
            Assert.Equal(["settings.connection"], state.Missing);
            var driver = builder.DatabaseDrivers.Find("postgres")!;
            Assert.Equal((Id, null), (driver.Plugin, driver.ConnectionString));
        }
        finally
        {
            await StopAsync(host, builder);
        }
    }

    [Fact]
    public async Task None_MeansNoConnection()
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "pg", PgItem("pg"));
        SeedSettings(dir.Path, new JsonObject { ["connection"] = "none" });
        var (host, builder) = await StartAsync(dir.Path);
        try
        {
            Assert.Null(builder.DatabaseDrivers.Find("postgres")!.ConnectionString);
            Assert.Equal(QdServerPluginStatuses.NeedsConfiguration, State(host).Status);
        }
        finally
        {
            await StopAsync(host, builder);
        }
    }
}
