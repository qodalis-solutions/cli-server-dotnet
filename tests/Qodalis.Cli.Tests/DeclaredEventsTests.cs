using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Admin.Extensions;
using Qodalis.Cli.Plugin.Audit.Extensions;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugin.Docker;
using Qodalis.Cli.Plugin.Jobs;
using Qodalis.Cli.Plugin.Messaging;
using Qodalis.Cli.Plugin.Tasks;
using Qodalis.Cli.Plugin.Reports;
using Qodalis.Cli.Plugin.Users.Extensions;

namespace Qodalis.Cli.Tests;

/// <summary>The event types of the READMEs' tables are all in the catalog, with the same types and permissions as the Node server.</summary>
public sealed partial class DeclaredEventsTests
{
    [GeneratedRegex(@"^\|\s*((?:`[a-z]+:[a-z_-]+`(?:,\s*)?)+)\s*\|", RegexOptions.Multiline)]
    private static partial Regex EventRow();

    [GeneratedRegex("`([a-z]+:[a-z_-]+)`")]
    private static partial Regex EventType();

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !(File.Exists(Path.Combine(dir, "README.md")) && Directory.Exists(Path.Combine(dir, "plugins"))))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("the repository root was not found");
    }

    private static CliBuilder AllPlugins()
    {
        var cli = new CliBuilder(new ServiceCollection());
        cli.AddUsers();
        cli.AddAudit();
        cli.AddAdmin();
        cli.ConfigureJobs(_ => { });
        cli.AddDatabases(_ => { });
        cli.AddDocker();
        cli.AddMessaging();
        cli.AddReports();
        return cli;
    }

    [Fact]
    public void EveryTypeInTheReadmeEventTables_IsDeclared()
    {
        var root = Root();
        var types = new HashSet<string>();
        foreach (var file in new[] { "README.md", "plugins/jobs/README.md", "plugins/users/README.md" })
            foreach (Match row in EventRow().Matches(File.ReadAllText(Path.Combine(root, file))))
                foreach (Match type in EventType().Matches(row.Groups[1].Value))
                    types.Add(type.Groups[1].Value);
        // The permission tables (`jobs:read` ...) and other cells are not events: keep the namespaces events use
        string[] namespaces = ["job", "user", "group", "token", "session", "fs", "command", "audit", "log", "config"];
        var expected = types.Where(t => namespaces.Contains(t.Split(':')[0]) && !Regex.IsMatch(t, ":(read|write|manage|clear|execute)$")).ToList();
        Assert.True(expected.Count > 20, $"only {expected.Count} types found in the READMEs");

        var catalog = AllPlugins().EventCatalog;
        Assert.Empty(expected.Where(t => catalog.Find(t) == null));
        Assert.All(catalog.All(), e =>
        {
            Assert.NotEmpty(e.Description);
            Assert.NotEmpty(e.Group);
        });
        Assert.NotNull(catalog.Find("reports.schedules.changed"));
        Assert.NotNull(catalog.Find("session-kicked"));
    }

    [Fact]
    public void TheDeclaredEvents_HaveTheTypesAndPermissionsOfTheNodeServer()
    {
        var catalog = AllPlugins().EventCatalog;
        string[] shared =
        [
            "command:executed=audit:read", "fs:changed=files:read", "config:changed=config:read", "notification:changed=", "server:restart-required=admin:access",
            "log:entry=logs:read", "console:extensions-changed=admin:access", "server:plugins-changed=admin:access", "audit:recorded=audit:read",
            "databases:migration-run=databases:read", "docker:operation=docker:read", "messaging:status=messaging:read",
            "reports:export-ready=reports:admin", "reports:export-failed=reports:admin", "reports:source-error=reports:admin",
            "job:started=jobs:read", "job:completed=jobs:read", "job:failed=jobs:read", "job:cancelled=jobs:read", "job:timed_out=jobs:read", "job:retrying=jobs:read",
            "job:paused=jobs:read", "job:resumed=jobs:read", "job:stopped=jobs:read", "job:triggered=jobs:read", "job:updated=jobs:read", "job:runs-deleted=jobs:read",
            "user:created=users:read", "user:updated=users:read", "user:deleted=users:read", "group:created=groups:read", "group:updated=groups:read", "group:deleted=groups:read",
            "token:created=tokens:read", "token:revoked=tokens:read", "session:opened=sessions:read", "session:closed=sessions:read",
        ];
        foreach (var item in shared)
        {
            var (type, permission) = (item.Split('=')[0], item.Split('=')[1]);
            var entry = catalog.Find(type);
            Assert.True(entry != null, $"{type} is not declared");
            Assert.Equal(permission.Length == 0 ? null : permission, entry.Audience.Permission);
        }
        // What .NET publishes and Node does not declare
        Assert.NotNull(catalog.Find("job:unregistered"));
        Assert.NotNull(catalog.Find("server:restarting"));
        Assert.NotNull(catalog.Find("dashboard:extensions-changed"));
    }

    [Fact]
    public void EachPluginsEvents_CarryThePluginsIdAsSource()
    {
        var catalog = AllPlugins().EventCatalog;
        Assert.Equal("core", catalog.Find("command:executed")!.Source);
        Assert.Equal("Qodalis.Cli.Plugin.Jobs", catalog.Find("job:started")!.Source);
        Assert.Equal("Qodalis.Cli.Plugin.Users", catalog.Find("user:created")!.Source);
        Assert.Equal("Qodalis.Cli.Plugin.Admin", catalog.Find("log:entry")!.Source);
        Assert.Equal("Qodalis.Cli.Plugin.Audit", catalog.Find("audit:recorded")!.Source);
    }
}

/// <summary>The catalog is complete and typed (contract 3A.1): a type published in code is declared, and every property of a schema has a JSON Schema type.</summary>
public sealed partial class DeclaredEventsCatalogTests
{
    [GeneratedRegex(@"Publish\w*\(\s*(?:[A-Za-z_.]+\s*,\s*)?""([a-z][a-z0-9-]*:[a-z0-9._-]+)""")]
    private static partial Regex PublishedLiteral();

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !(File.Exists(Path.Combine(dir, "README.md")) && Directory.Exists(Path.Combine(dir, "plugins"))))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("the repository root was not found");
    }

    private static CliBuilder Everything()
    {
        var cli = new CliBuilder(new ServiceCollection());
        cli.AddUsers();
        cli.AddAudit();
        cli.AddAdmin();
        cli.ConfigureJobs(_ => { });
        cli.AddDatabases(_ => { });
        cli.AddDocker();
        cli.AddMessaging();
        cli.AddReports();
        cli.AddFlows();
        cli.AddTasks();
        return cli;
    }

    [Fact]
    public void ATypePublishedByLiteralInTheCode_IsDeclared()
    {
        var root = Root();
        var catalog = Everything().EventCatalog;
        var undeclared = new SortedSet<string>();
        foreach (var dir in new[] { "src", "plugins" })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, dir), "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
                foreach (Match m in PublishedLiteral().Matches(File.ReadAllText(file)))
                    if (catalog.Find(m.Groups[1].Value) == null) undeclared.Add($"{m.Groups[1].Value} ({Path.GetFileName(file)})");
            }
        Assert.Empty(undeclared);
    }

    [Fact]
    public void EveryPropertyOfEveryDeclaredSchema_HasATypeAndEveryExternalTypeAnAudience()
    {
        var untyped = new List<string>();
        foreach (var entry in Everything().EventCatalog.All())
        {
            if (entry.Audience.Kind == CliEventAudienceKind.Internal) continue;
            Assert.NotNull(entry.Schema);
            if (entry.Schema!["properties"] is System.Text.Json.Nodes.JsonObject properties)
                foreach (var (name, spec) in properties)
                    if (spec is not System.Text.Json.Nodes.JsonObject o || o["type"] == null) untyped.Add($"{entry.Type}.{name}");
        }
        Assert.True(untyped.Count == 0, "untyped: " + string.Join(", ", untyped));
    }
}
