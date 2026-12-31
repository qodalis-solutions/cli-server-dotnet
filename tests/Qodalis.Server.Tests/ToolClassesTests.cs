using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Services;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Tests;

/// <summary>
/// Every tool of the full server against the shared vectors (<c>toolClasses</c>): the class of each tool both servers have
/// must be the same on every server. A difference is a bug in a server, never an edit of the vectors.
/// </summary>
public class ToolClassesTests
{
    /// <summary>
    /// Names in the vectors that this server does not have: the bare groups <c>admin maintenance</c> and <c>admin error-pages</c> (in Node a bare group that runs its
    /// <c>status</c> / <c>show</c> is a tool; here a parent command is a tool only when it has parameters or takes a value; their sub-commands are tools and in the vectors).
    /// </summary>
    private static readonly string[] VectorsNotInDotnet = ["admin_error-pages", "admin_maintenance"];

    /// <summary>
    /// Tools of this server that are not in the vectors: the site plugin's <c>site_block_set</c>, <c>site_menu_item_set</c> and <c>site_submission_values_set</c> (MCP tools) and the
    /// commands <c>site</c> (the root), <c>site menus item [add|set|rm]</c>, <c>site pages|parts blocks [set]</c> and <c>site forms submission values</c>, which only this server has.
    /// A parent command is a tool here only when it has parameters or takes a value.
    /// </summary>
    private static readonly string[] DotnetNotInVectors =
    [
        "site", "site_block_set", "site_forms_submission_values", "site_menu_item_set", "site_menus_item", "site_menus_item_add", "site_menus_item_rm", "site_menus_item_set",
        "site_pages_blocks", "site_pages_blocks_set", "site_parts_blocks", "site_parts_blocks_set", "site_submission_values_set",
    ];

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
    public async Task OnTheSitePageTheSiteToolsAreListedUpFrontAndNoFlowsTool()
    {
        // the full server has well over 40 tools, so the list is cut to the page's plugin (provider "site") plus server_info
        await using var s = await ToolClassesServer.StartAsync();
        var visible = await s.Tools.ListAsync(ToolClassesServer.Administrator);
        Assert.True(visible.Count > 40);
        var siteTools = visible.Where(t => t.Provider == "site").Select(t => t.Name).Order().ToList();
        Assert.Contains("site_pages_list", siteTools);
        Assert.Contains("site_publish", siteTools);
        var chosen = Qodalis.Server.Plugin.Ai.AiToolList.Select(visible, Qodalis.Server.Plugin.Ai.AiBuiltinTools.Tools, "site").Select(t => t.Name).ToHashSet();
        Assert.All(siteTools, n => Assert.Contains(n, chosen));
        Assert.Contains("server_info", chosen);
        Assert.DoesNotContain(chosen, n => n.StartsWith("flows_", StringComparison.Ordinal));
        var onFlows = Qodalis.Server.Plugin.Ai.AiToolList.Select(visible, Qodalis.Server.Plugin.Ai.AiBuiltinTools.Tools, "flows").Select(t => t.Name);
        Assert.DoesNotContain(onFlows, n => n is "site_publish" or "site_pages_list");
    }

    [Fact]
    public async Task TheDescriptionsThatSteerAModelSayWhatToUse()
    {
        await using var s = await ToolClassesServer.StartAsync();
        var d = (await s.Tools.ListAsync(ToolClassesServer.Administrator)).ToDictionary(t => t.Name, t => t.Description);
        Assert.StartsWith("Creates flows from YAML text (the usual way to create a flow): imports them as drafts, all or none", d["flows_import"]);
        Assert.StartsWith("A custom action is a reusable step, not a flow (to create a flow use flows_import). ", d["flows_action_save"]);
        Assert.EndsWith("The plugins built into this server's code are not listed here: server_info names every loaded plugin.", d["plugins_installed"]);
        Assert.Contains(" Read the guide topic reports and the columns of the data source (data tools) before you write the definition.", d["reports_create"]);
        Assert.Contains("loaded plugins", d["server_info"]);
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
        var wrong = Violations(registry.Processors, vectors);
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// Every command of the trees whose effective class (by the production rule: <see cref="CommandsMcpToolProvider.CommandAnnotations"/> and
    /// <see cref="QdTools.ClassOf"/>) is read where the vectors say it changes something. The names are the tool names of the path.
    /// </summary>
    internal static List<string> Violations(IEnumerable<ICliCommandProcessor> roots, IReadOnlyDictionary<string, string> vectors)
    {
        var wrong = new List<string>();

        void Walk(ICliCommandProcessor p, List<string> path, McpToolAnnotations? inherited)
        {
            var annotations = CommandsMcpToolProvider.CommandAnnotations(p, inherited);
            var name = CommandsMcpToolProvider.ToolName(path);
            if (QdTools.ClassOf(annotations) == QdToolClass.Read && vectors.TryGetValue(name, out var want) && want != "read")
                wrong.Add($"{name}: read-only, the vectors say {want}");
            foreach (var c in p.Processors ?? [])
                if (!string.IsNullOrWhiteSpace(c.Command)) Walk(c, [.. path, c.Command], annotations);
        }
        foreach (var r in roots) Walk(r, [r.Command], null);
        return wrong;
    }

    private sealed class Fake : CliCommandProcessor
    {
        public Fake(string command, bool? readOnly = null, bool? destructive = null, params ICliCommandProcessor[] children)
        {
            Command = command;
            ReadOnly = readOnly;
            Destructive = destructive;
            if (children.Length > 0) Processors = children;
        }

        public override string Command { get; set; }
        public override string Description { get; set; } = "fake";
        public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) => Task.FromResult("ok");
    }

    private static readonly Dictionary<string, string> FakeVectors = new() { ["fk_look"] = "read", ["fk_edit"] = "change", ["fk_wipe"] = "destructive" };

    [Fact]
    public void The_guard_flags_a_changing_sub_command_that_inherits_a_read_only_mark()
    {
        var broken = new Fake("fk", readOnly: true, children: [new Fake("look"), new Fake("edit"), new Fake("wipe")]);
        Assert.Equal(["fk_edit: read-only, the vectors say change", "fk_wipe: read-only, the vectors say destructive"], Violations([broken], FakeVectors));
    }

    [Fact]
    public void A_sub_command_that_says_it_is_not_read_only_is_not_read_only_and_the_guard_agrees()
    {
        var tree = new Fake("fk", readOnly: true, children: [new Fake("look"), new Fake("edit", readOnly: false), new Fake("wipe", readOnly: false, destructive: true)]);
        Assert.Empty(Violations([tree], FakeVectors));
        Assert.Equal(QdToolClass.Change, QdTools.ClassOf(CommandsMcpToolProvider.CommandAnnotations(tree.Processors!.First(c => c.Command == "edit"), CommandsMcpToolProvider.CommandAnnotations(tree, null))));
    }

    [Fact]
    public void A_read_only_sub_command_of_a_destructive_parent_is_checked_by_the_production_rule()
    {
        var tree = new Fake("fk", destructive: true, children: [new Fake("look", readOnly: true), new Fake("edit", readOnly: true)]);
        // edit is read-only by its own mark although the vectors say change: the guard reports it
        Assert.Equal(["fk_edit: read-only, the vectors say change"], Violations([tree], FakeVectors));
    }
}
