using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Tests.Config;

namespace Qodalis.Cli.Tests;

/// <summary>Two test hosts of one process that were told no data directory must not see each other's connections, secrets or usage.</summary>
public sealed class TestHostIsolationTests
{
    [Fact]
    public async Task AHostThatSetsNoDataDirectory_DoesNotSeeTheConnectionsOfAnother()
    {
        await using var first = await ConfigTestHost.StartAsync();
        var connections = first.Service<CliConnections>();
        await connections.CreateAsync(new CliConnectionInput { Name = "leaked", Type = "sqlite", Settings = new JsonObject { ["file"] = "x.db" } });
        Assert.NotNull(connections.Get("leaked"));

        await using var second = await ConfigTestHost.StartAsync();
        Assert.Null(second.Service<CliConnections>().Get("leaked"));
        Assert.NotEqual(first.Service<Qodalis.Cli.Plugins.CliServerPlugins>().DataDir, second.Service<Qodalis.Cli.Plugins.CliServerPlugins>().DataDir);
    }

    /// <summary>
    /// The per-host folder comes from <see cref="TestEnvironment.AddCli"/>, which C# picks over the library's overload only when the file's usings sit outside its
    /// namespace and it does not call the library's method by name. A file that does either would silently share the process folder again.
    /// </summary>
    [Fact]
    public void EveryTestFileReachesAddCli_ThroughTheOverloadThatGivesTheHostItsOwnFolder()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Qodalis.Cli.Tests.csproj"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(dir!.FullName, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(dir.FullName, file);
            if (rel.StartsWith("obj" + Path.DirectorySeparatorChar) || rel.StartsWith("bin" + Path.DirectorySeparatorChar) || rel == "TestEnvironment.cs" || rel == "TestHostIsolationTests.cs") continue;
            var lines = File.ReadAllLines(file);
            var namespaceSeen = false;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimStart();
                if (line.StartsWith("namespace ")) namespaceSeen = true;
                if (namespaceSeen && line.StartsWith("using Qodalis.Cli.Extensions;")) offenders.Add($"{rel}:{i + 1} using inside the namespace");
                if (line.Contains("MvcBuilderExtensions.AddCli(")) offenders.Add($"{rel}:{i + 1} calls the library's AddCli by name");
            }
        }
        Assert.Empty(offenders);
    }
}
