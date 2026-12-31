using System.Reflection;
using Qodalis.Server.Abstractions.Plugins;
using Qodalis.Server.Models;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Tests;

/// <summary>
/// The official plugins' dependency declarations: the load order of today's official set is the order before
/// dependencies existed (by order, then as added), whatever order they are added in; nothing is blocked when all of
/// them are there; users-efcore needs the users plugin.
/// </summary>
public class OfficialPluginDependenciesTests
{
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "plugins")) && Directory.Exists(Path.Combine(dir.FullName, "src", "Qodalis.Server"))) return dir.FullName;
        throw new InvalidOperationException("repository root not found");
    }

    /// <summary>Every official plugin with an entry (the server's own and each plugins/* package's): its id, order, version and declarations.</summary>
    private static List<QdPluginGraphNode> OfficialSet()
    {
        var attributes = typeof(QdServerPlugins).Assembly.GetTypes()
            .Select(t => t.GetCustomAttribute<QdPluginAttribute>())
            .OfType<QdPluginAttribute>()
            .Where(a => a.Id != null)
            .ToList();
        foreach (var project in Directory.GetDirectories(Path.Combine(RepoRoot(), "plugins")).Order(StringComparer.Ordinal)
                     .SelectMany(d => Directory.GetFiles(d, "*.csproj")))
        {
            var sources = Directory.GetFiles(Path.GetDirectoryName(project)!, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
            if (!sources.Any(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"^\[assembly: (Qodalis\.Server\.Plugins\.)?QdPlugin\(",
                    System.Text.RegularExpressions.RegexOptions.Multiline))) continue;
            // Every package with an entry is built with the tests: a new one must be added to the test project
            var assembly = Load(project);
            attributes.Add(assembly.GetCustomAttribute<QdPluginAttribute>()!);
        }
        return attributes.Select(a =>
        {
            var entry = (IQdPluginEntry)Activator.CreateInstance(a.EntryType)!;
            return new QdPluginGraphNode
            {
                Id = a.Id ?? a.EntryType.Assembly.GetName().Name!,
                Version = QdInstalledPlugin.FromAssembly(a.EntryType.Assembly).Version,
                Order = a.Order,
                Source = "code",
                Dependencies = QdServerPlugins.DeclarationOf(entry),
            };
        }).ToList();
    }

    /// <summary>
    /// A plugin's assembly: the tests' reference, else (a database driver, built but kept out of the host) its build
    /// output loaded in a plugin load context, as an installed copy is.
    /// </summary>
    private static Assembly Load(string project)
    {
        var name = Path.GetFileNameWithoutExtension(project);
        try
        {
            return Assembly.Load(name);
        }
        catch (FileNotFoundException)
        {
            // The build output MSBuild reported for the project reference (see BuiltPluginLocations in the test project), not a guessed path
            var built = typeof(OfficialPluginDependenciesTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(m => m.Key == $"BuiltPlugin:{name}")?.Value
                ?? throw new InvalidOperationException($"{name} is not a built plugin of the test project: add it with OutputItemType=\"BuiltPlugin\"");
            var dir = Path.GetDirectoryName(built)!;
            return new QdPluginLoadContext(name, dir).LoadFromAssemblyPath(built);
        }
    }

    /// <summary>The order before dependencies: by order, stable.</summary>
    private static List<string> Legacy(IEnumerable<QdPluginGraphNode> nodes) =>
        nodes.Select((n, i) => (n, i)).OrderBy(x => x.n.Order).ThenBy(x => x.i).Select(x => x.n.Id).ToList();

    [Fact]
    public void TheOfficialSet_IsComplete()
    {
        var ids = OfficialSet().Select(n => n.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        foreach (var id in new[]
                 {
                     "filesystem", "data-explorer", "users", "users-efcore", "public-api", "portal", "docs", "database-postgres", "database-mssql",
                     "data-explorer-sql", "data-explorer-mongo", "config-efcore", "audit-efcore", "jobs-efcore",
                 })
            Assert.Contains(id, ids);
    }

    [Fact]
    public void DeclareOnlyWhatWasVerifiedInTheirCode()
    {
        var declared = OfficialSet()
            .Select(n => (n.Id, Deps: QdPluginDependencyResolver.Normalize(n.Dependencies)))
            .Where(x => QdPluginDependencyResolver.HasDependencies(x.Deps))
            .OrderBy(x => x.Id, StringComparer.Ordinal)
            .Select(x => $"{x.Id}: requires {string.Join(",", x.Deps.Requires.Select(kv => $"{kv.Key}={kv.Value}"))}; optional {string.Join(",", x.Deps.Optional.Select(kv => $"{kv.Key}={kv.Value}"))}; capabilities {string.Join(",", x.Deps.RequiresCapability)}; provides {string.Join(",", x.Deps.Provides)}")
            .ToList();
        const string source = "requires ; optional data-explorer=*; capabilities ; provides ";
        Assert.Equal(
        [
            "ai: requires ; optional databases=*,users=*; capabilities ; provides ai",
            "ai-anthropic: requires ai=*; optional ; capabilities ; provides ",
            "ai-ollama: requires ai=*; optional ; capabilities ; provides ",
            "ai-openai: requires ai=*; optional ; capabilities ; provides ",
            $"data-explorer-elasticsearch: {source}",
            $"data-explorer-mongo: {source}",
            $"data-explorer-mssql: {source}",
            $"data-explorer-mysql: {source}",
            $"data-explorer-postgres: {source}",
            $"data-explorer-redis: {source}",
            $"data-explorer-sql: {source}",
            "flows: requires ; optional jobs=*,messaging=*; capabilities ; provides flows",
            "identity: requires users=*; optional ; capabilities ; provides identity",
            "identity-github: requires identity=*; optional ; capabilities ; provides ",
            "portal: requires ; optional docs=*,public-api=*; capabilities ; provides ",
            "public-api: requires ; optional users=*; capabilities ; provides ",
            "reports: requires ; optional jobs=*,messaging=*,audit=*; capabilities ; provides reports",
            "reports-pdf: requires reports=*; optional ; capabilities ; provides ",
            "reports-xlsx: requires reports=*; optional ; capabilities ; provides ",
            "site: requires filesystem=*; optional ; capabilities ; provides ",
            "tasks: requires users=*; optional jobs=*; capabilities ; provides tasks",
            "users-efcore: requires users=before:*; optional ; capabilities ; provides ",
            "weather: requires ; optional site=*; capabilities ; provides ",
        ], declared);
    }

    [Fact]
    public void LoadInTheSameOrderAsBefore_InAnyOrderAdded_NothingBlocked()
    {
        var nodes = OfficialSet();
        foreach (var set in new[] { nodes, Enumerable.Reverse(nodes).ToList() })
        {
            var resolution = QdPluginDependencyResolver.Resolve(set);
            Assert.Empty(resolution.Blocked);
            Assert.Equal(Legacy(set), resolution.Order);
            // The effective orders are the plugins' own
            foreach (var n in set) Assert.Equal(n.Order, resolution.EffectiveOrder[n.Id]);
        }
    }

    [Fact]
    public void AtTheRepositoryVersion_EveryDeclaredRangeAcceptsEveryOfficialPlugin_AndNoneIsRefusedAsIncompatible()
    {
        var nodes = OfficialSet();
        var root = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(RepoRoot(), "src", "Qodalis.Server", "Qodalis.Server.csproj")), @"<Version>([^<]+)</Version>").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(root));
        foreach (var n in nodes) Assert.True(root == n.Version, $"{n.Id}: version {n.Version} is not the repository version {root}");
        var ranges = new List<(string Label, string Range)>();
        foreach (var n in nodes)
        {
            var deps = QdPluginDependencyResolver.Normalize(n.Dependencies);
            foreach (var (dep, range) in deps.Requires.Concat(deps.Optional))
                ranges.Add(($"{n.Id} -> {dep}", range.Replace("before:", "", StringComparison.Ordinal)));
        }
        Assert.True(ranges.Count > 10, $"only {ranges.Count} declared ranges found");
        foreach (var (label, range) in ranges) Assert.True(QdPluginDependencyResolver.Satisfies(root, range), $"{label}: {range} does not accept {root}");
        var resolution = QdPluginDependencyResolver.Resolve(nodes);
        Assert.Empty(resolution.Blocked.Values.SelectMany(d => d).Where(d => d.Status == QdPluginDependencyStatuses.Incompatible));
        Assert.Empty(resolution.Blocked);
    }

    [Fact]
    public void UsersEfCore_WithoutTheUsersPlugin_NeedsIt_WithUsersAsAHostPackage_ItLoads()
    {
        var nodes = OfficialSet().Where(n => n.Id != "users").ToList();
        var without = QdPluginDependencyResolver.Resolve(nodes);
        var missing = Assert.Single(without.Blocked["users-efcore"]);
        Assert.Equal(("users", "missing", "before"), (missing.Id, missing.Status, missing.Order));
        var host = QdPluginDependencyResolver.Resolve(nodes, [new QdPluginGraphHost("users", "1.0.0-beta.35")]);
        Assert.Empty(host.Blocked);
    }
}
