using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Aws;
using Qodalis.Server.Plugin.Content;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Plugin.Docs;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Identity;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Portal;
using Qodalis.Server.Plugin.PublicApi;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Plugin.Weather;
using Qodalis.Server.Processors;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Tests;

/// <summary>
/// A server with every plugin of this repository that loads without an outside system (the database is a SQLite file, Docker has no daemon: its tools are only
/// listed), the in-memory file store, the <c>http</c> command and the shell: the tools the tool classes test compares with the shared vectors.
/// </summary>
internal sealed class ToolClassesServer : IAsyncDisposable
{
    private readonly UsersTestHost _host;
    private readonly string _directory;

    private ToolClassesServer(UsersTestHost host, string directory)
    {
        _host = host;
        _directory = directory;
    }

    /// <summary>The administrator: every permission.</summary>
    public static QdPrincipal Administrator { get; } = new("root", "root", ["*"], "classes-session");

    public IQdTools Tools => _host.Service<IQdTools>();

    public IServiceProvider Services => _host.Host.Services;

    public static async Task<ToolClassesServer> StartAsync(Action<QdBuilder>? more = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "qd-tool-classes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var host = await UsersTestHost.StartAsync(configureQd: qd =>
        {
            qd.AddFileSystem(o => o.UseInMemory());
            qd.EnableShell(o => o.AllowAnonymous = true);
            qd.AddDatabases(d => d.AddDatabase("local", db => db.UseConnection(_ => new SqliteConnection($"Data Source={Path.Combine(directory, "classes.db")}"))));
            qd.ConfigureJobs(_ => { });
            qd.AddDataExplorerProvider(new FakeDataExplorerProvider(), o => { o.Name = "db"; o.Description = "Test"; });
            qd.AddPlugin<Qodalis.Server.Plugins.DataExplorerPluginEntry>();
            qd.AddMessaging(m => m.DevProvider = "capture");
            qd.AddContent();
            qd.AddFlows();
            qd.AddReports();
            qd.AddTasks();
            qd.AddSite();
            qd.AddIdentity();
            qd.AddDocs(o => o.Name = "classes");
            qd.AddPortal();
            qd.AddPublicApi();
            qd.AddWeather();
            qd.AddProcessor<CliHttpCommandProcessor>();
            qd.AddModule(new AwsModule());
            qd.AddDocker(o => o.Sampler = false);
            qd.AddAdmin();
            qd.AddMcp();
            more?.Invoke(qd);
        });
        return new ToolClassesServer(host, directory);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }
}
