using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugin.Reports.EfCore;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Tests;

/// <summary>
/// A host that adds the databases plugin (and the reports tables as its source) from code, next to a plugin installed at
/// runtime through the real loader: the databases set is published by the code registration itself, installed plugins
/// load after the host's own plugins, and the reports tables are created in the database the host registered.
/// (The Node server's reports plugin looks the shared service up by a <c>database</c> setting; the .NET reports store
/// has no such setting, it is wired in code with <c>AddReportsSchema</c>.)
/// </summary>
[Collection("ServerPlugins")]
public class DatabasesFromCodeWithInstalledPluginTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"qcli-dbsvc-{Guid.NewGuid():N}");
    private IHost? _host;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task DatabasesAddedFromCode_AreSharedWithAnInstalledPlugin_AndTheReportsTablesExist()
    {
        var file = Path.Combine(_dir, "marketplace.db");
        ServerPluginsTests.InstallFixture(_dir);
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddCli(cli =>
            {
                cli.ConfigureServerPlugins(o => o.DataDir = _dir);
                cli.AddReportsEfCore(o => o.UseSqlite($"Data Source={file}"), o => o.EnsureCreated = false);
                cli.AddDatabases(d => d.AddReportsSchema("marketplace", db => db.ApplyMigrationsOnStartup()));
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseCli();
            });
        }).StartAsync();
        var plugins = _host.Services.GetRequiredService<CliServerPlugins>();
        await plugins.StartupCheck.WaitAsync(TimeSpan.FromSeconds(10));

        // the installed plugin loaded, after the host's own
        Assert.NotNull(_host.Services.GetRequiredService<ICliCommandRegistry>().FindProcessor("fixture-hello"));

        // the shared service is there and lists the reports source
        var databases = _host.Services.GetRequiredService<CliDatabases>();
        var status = await databases.Require("marketplace").StatusAsync();
        Assert.Contains(status, s => s.Source == "qcli-reports");

        using var connection = new SqliteConnection($"Data Source={file}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE 'QcliReport%'";
        var tables = new List<string>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) tables.Add(reader.GetString(0));
        Assert.Contains("QcliReports", tables);
    }
}
