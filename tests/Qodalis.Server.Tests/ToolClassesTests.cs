using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Services;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Tests;

/// <summary>
/// Every tool of the full server against the shared vectors (<c>toolClasses</c>): the class of each tool both servers have
/// must be the same on every server. A difference is a bug in a server, never an edit of the vectors.
/// </summary>
public class ToolClassesTests
{
    /// <summary>Names in the vectors that this server does not have yet: the plugin-management tools (<c>plugins_*</c>) are a later task.</summary>
    private static readonly string[] VectorsNotInDotnet =
    [
        "plugins_info", "plugins_install", "plugins_installed", "plugins_plan", "plugins_remove", "plugins_search",
        "plugins_settings_get", "plugins_settings_set", "plugins_update",
    ];

    /// <summary>Tools of this server that are not in the vectors. None: a parent command is a tool here only when it has parameters or takes a value, and each of those 14 is in the vectors.</summary>
    private static readonly string[] DotnetNotInVectors = [];

    private static string Name(QdToolClass c) => c.ToString().ToLowerInvariant();

    [Fact]
    public async Task TheToolNamesAreThoseOfTheVectorsExceptTheTwoPinnedLists()
    {
        await using var s = await ToolClassesServer.StartAsync();
        var vectors = AiVectors.ToolClasses();
        var names = (await s.Tools.ListAsync(ToolClassesServer.Administrator)).Select(t => t.Name).ToHashSet();
        Assert.Equal(VectorsNotInDotnet.Order(), vectors.Keys.Except(names).Order());
        Assert.Equal(DotnetNotInVectors.Order(), names.Except(vectors.Keys).Order());
    }

    [Fact]
    public async Task EveryToolHasTheClassOfTheVectors()
    {
        await using var s = await ToolClassesServer.StartAsync();
        var vectors = AiVectors.ToolClasses();
        var wrong = new List<string>();
        foreach (var t in await s.Tools.ListAsync(ToolClassesServer.Administrator))
        {
            if (!vectors.TryGetValue(t.Name, out var want)) continue;
            var got = Name(await s.Tools.ClassifyAsync(ToolClassesServer.Administrator, t.Name, new()));
            if (got != want) wrong.Add($"{t.Name}: {got}, the vectors say {want}");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public async Task ImportingFlowsIsADestructiveCallOnlyWhenItOverwrites()
    {
        await using var s = await ToolClassesServer.StartAsync();
        var admin = ToolClassesServer.Administrator;
        Assert.Equal(QdToolClass.Change, await s.Tools.ClassifyAsync(admin, "flows_import", new() { ["yaml"] = "x" }));
        Assert.Equal(QdToolClass.Change, await s.Tools.ClassifyAsync(admin, "flows_import", new() { ["yaml"] = "x", ["overwrite"] = false }));
        Assert.Equal(QdToolClass.Destructive, await s.Tools.ClassifyAsync(admin, "flows_import", new() { ["yaml"] = "x", ["overwrite"] = true }));
    }

    [Fact]
    public async Task NoCommandIsReadOnlyWhereTheVectorsSayItChangesSomething()
    {
        // Walks every command, also the ones a dedicated tool shadows (content sources...): a mark on a parent
        // must never make a changing sub-command callable in read-only mode.
        await using var s = await ToolClassesServer.StartAsync();
        var vectors = AiVectors.ToolClasses();
        var registry = s.Services.GetRequiredService<ICliCommandRegistry>();
        var wrong = new List<string>();

        void Walk(ICliCommandProcessor p, string path, bool? readOnly, bool? destructive)
        {
            var name = path.ToLowerInvariant();
            var ro = p.ReadOnly ?? readOnly;
            var de = p.Destructive ?? destructive;
            var effective = de == true ? "destructive" : ro == true ? "read" : "change";
            if (effective == "read" && vectors.TryGetValue(name, out var want) && want != "read")
                wrong.Add($"{name}: read-only, the vectors say {want}");
            foreach (var c in p.Processors ?? [])
                if (!string.IsNullOrWhiteSpace(c.Command)) Walk(c, path + "_" + c.Command, p.Destructive == true ? null : ro, de);
        }
        foreach (var r in registry.Processors) Walk(r, r.Command, null, null);
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }
}
