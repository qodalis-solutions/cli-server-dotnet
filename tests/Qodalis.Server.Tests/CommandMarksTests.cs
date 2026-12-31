using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Services;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Tests;

/// <summary><c>ReadOnly</c> and <c>Destructive</c> on a command processor: the commands tool's annotations, inheritance, validation, and the blocks of a result.</summary>
public class CommandMarksTests
{
    private sealed class Leaf : CliCommandProcessor
    {
        public Leaf(string command, bool? readOnly = null, bool? destructive = null, params ICliCommandProcessor[] children)
        {
            Command = command;
            ReadOnly = readOnly;
            Destructive = destructive;
            if (children.Length > 0) Processors = children;
        }

        public override string Command { get; set; }
        public override string Description { get; set; } = "a leaf";
        public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) => Task.FromResult("ok");
    }

    private static async Task<Dictionary<string, McpToolAnnotations?>> AnnotationsOf(ICliCommandProcessor root)
    {
        await using var h = await McpPlainHost.StartAsync(qd => qd.AddProcessor(root));
        var tools = await h.Host.Services.GetRequiredService<IQdTools>().ListAsync(null);
        return tools.Where(t => t.Name.StartsWith(root.Command)).ToDictionary(t => t.Name, t => t.Annotations);
    }

    [Fact]
    public async Task ReadOnly_becomes_readOnlyHint_and_Destructive_destructiveHint_and_unmarked_has_none()
    {
        var got = await AnnotationsOf(new Leaf("mk1", children:
            [new Leaf("look", readOnly: true), new Leaf("wipe", destructive: true), new Leaf("edit")]));
        Assert.Equal(3, got.Count);
        Assert.True(got["mk1_look"]!.ReadOnlyHint);
        Assert.Null(got["mk1_look"]!.DestructiveHint);
        Assert.True(got["mk1_wipe"]!.DestructiveHint);
        Assert.Null(got["mk1_wipe"]!.ReadOnlyHint);
        Assert.Null(got["mk1_edit"]);
    }

    [Fact]
    public async Task A_sub_command_inherits_its_parents_mark_and_overrides_it_with_its_own()
    {
        var got = await AnnotationsOf(new Leaf("mk2", readOnly: true, children:
        [
            new Leaf("a"),
            new Leaf("b", destructive: true, children: [new Leaf("c"), new Leaf("d", readOnly: true)]),
        ]));
        Assert.True(got["mk2_a"]!.ReadOnlyHint);
        Assert.True(got["mk2_b_c"]!.DestructiveHint);
        Assert.True(got["mk2_b_d"]!.ReadOnlyHint);
        Assert.Null(got["mk2_b_d"]!.DestructiveHint);
    }

    public static IEnumerable<object[]> MarkCases() =>
        AiVectors.Root["commandMarks"]!["cases"]!.AsArray().Select(c => new object[] { c!["name"]!.GetValue<string>() });

    private static Leaf LeafOf(string command, JsonNode? marks, params ICliCommandProcessor[] children) =>
        new(command, marks?["readOnly"]?.GetValue<bool>(), marks?["destructive"]?.GetValue<bool>(), children);

    [Theory]
    [MemberData(nameof(MarkCases))]
    public async Task The_shared_vectors_decide_the_annotations_of_a_sub_command(string name)
    {
        var c = AiVectors.Root["commandMarks"]!["cases"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == name)!;
        var got = await AnnotationsOf(LeafOf("mkv", c["parent"], LeafOf("sub", c["child"])));
        var annotations = got["mkv_sub"];
        var expected = c["expected"];
        if (expected is null) { Assert.Null(annotations); return; }
        Assert.NotNull(annotations);
        Assert.Equal(expected["readOnlyHint"]?.GetValue<bool>(), annotations!.ReadOnlyHint);
        Assert.Equal(expected["destructiveHint"]?.GetValue<bool>(), annotations.DestructiveHint);
    }

    [Fact]
    public void A_processor_that_is_both_read_only_and_destructive_is_refused_with_its_path()
    {
        var registry = new CliCommandRegistry(NullLogger<CliCommandRegistry>.Instance);
        var nested = Assert.Throws<InvalidOperationException>(() =>
            registry.Register(new Leaf("mk3", children: [new Leaf("both", readOnly: true, destructive: true)])));
        Assert.Equal("a command cannot be both ReadOnly and Destructive: mk3 both", nested.Message);
        var root = Assert.Throws<InvalidOperationException>(() => registry.Register(new Leaf("mk4", readOnly: true, destructive: true)));
        Assert.Equal("a command cannot be both ReadOnly and Destructive: mk4", root.Message);
        Assert.Empty(registry.Processors);
    }

    private sealed class Tabled : CliCommandProcessor, ICliCommandProcessor
    {
        public override string Command { get; set; } = "mk5";
        public override string Description { get; set; } = "prints a table";
        public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) => Task.FromResult("");

        Task<ICliStructuredResponse?> ICliCommandProcessor.HandleStructuredAsync(CliProcessCommand command, CancellationToken cancellationToken) =>
            Task.FromResult<ICliStructuredResponse?>(new CliServerResponse
            {
                Outputs = [new TableOutput { Headers = ["A", "B"], Rows = [["1", "2"]] }],
            });
    }

    [Fact]
    public async Task The_result_of_a_command_has_the_blocks_next_to_the_same_text()
    {
        await using var h = await McpPlainHost.StartAsync(qd => qd.AddProcessor(new Tabled()));
        var result = await h.Host.Services.GetRequiredService<IQdTools>().CallAsync(null, "mk5", new JsonObject());
        Assert.False(result.IsError);
        Assert.Equal("A | B\n1 | 2", result.Text);
        var block = Assert.Single(result.Blocks!);
        Assert.Equal(["A", "B"], Assert.IsType<TableOutput>(block).Headers);
    }
}
