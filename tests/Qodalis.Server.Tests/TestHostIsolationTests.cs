using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Connections;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>Two test hosts of one process that were told no data directory must not see each other's connections, secrets or usage.</summary>
public sealed class TestHostIsolationTests
{
    [Fact]
    public async Task AHostThatSetsNoDataDirectory_DoesNotSeeTheConnectionsOfAnother()
    {
        await using var first = await ConfigTestHost.StartAsync();
        var connections = first.Service<QdConnections>();
        await connections.CreateAsync(new QdConnectionInput { Name = "leaked", Type = "sqlite", Settings = new JsonObject { ["file"] = "x.db" } });
        Assert.NotNull(connections.Get("leaked"));

        await using var second = await ConfigTestHost.StartAsync();
        Assert.Null(second.Service<QdConnections>().Get("leaked"));
        Assert.NotEqual(first.Service<Qodalis.Server.Plugins.QdServerPlugins>().DataDir, second.Service<Qodalis.Server.Plugins.QdServerPlugins>().DataDir);
    }

    /// <summary>
    /// The per-host folder comes from <see cref="TestEnvironment.AddQd"/>, which C# picks over the library's overload only when the file's usings sit outside its
    /// namespace and it does not call the library's method by name. A file that does either would silently share the process folder again.
    /// </summary>
    [Fact]
    public void EveryTestFileReachesAddQd_ThroughTheOverloadThatGivesTheHostItsOwnFolder()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Qodalis.Server.Tests.csproj"))) dir = dir.Parent;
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
                if (namespaceSeen && line.StartsWith("using Qodalis.Server.Extensions;")) offenders.Add($"{rel}:{i + 1} using inside the namespace");
                if (line.Contains("MvcBuilderExtensions.AddQd(")) offenders.Add($"{rel}:{i + 1} calls the library's AddQd by name");
            }
        }
        Assert.Empty(offenders);
    }
}
