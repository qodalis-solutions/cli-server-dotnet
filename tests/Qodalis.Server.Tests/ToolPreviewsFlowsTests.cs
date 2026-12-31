using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Tests;

/// <summary>
/// The previews of <c>flows_save_draft</c>, <c>flows_publish</c> and <c>flows_action_save</c> (spec 9): the check of the definition and a diff, nothing saved, and
/// the same refusals as the call (the preview and the call run one check function). The person sees the preview; the model does not.
/// </summary>
public sealed class ToolPreviewsFlowsTests
{
    private static readonly string[] Editor = ["flows:read", "flows:edit"];
    private static readonly string[] Publisher = ["flows:read", "flows:publish"];

    private static IEnumerable<IMcpToolProvider> Providers(FlowsApiHost h) => h.Host.Services.GetServices<IMcpToolProvider>().OfType<FlowsMcpToolProvider>();

    private static async Task<McpToolDefinition> ToolAsync(FlowsApiHost h, string name, string[] permissions) =>
        (await Providers(h).Single().GetToolsAsync(new McpToolContext(new QdPrincipal("u", "mcp-user", permissions), h.Host.Services), default)).Single(t => t.Name == name);

    private static async Task<IReadOnlyList<CliServerOutput>> PreviewAsync(FlowsApiHost h, string tool, object args, params string[] permissions)
    {
        var definition = await ToolAsync(h, tool, permissions);
        Assert.NotNull(definition.PreviewAsync);
        var context = new McpToolContext(new QdPrincipal("u", "mcp-user", permissions), h.Host.Services);
        return (await definition.PreviewAsync!(JsonSerializer.SerializeToNode(args)!.AsObject(), context, default)).Blocks;
    }

    private static async Task<McpToolResult> CallAsync(FlowsApiHost h, string tool, object args, params string[] permissions)
    {
        var definition = await ToolAsync(h, tool, permissions);
        return await definition.CallAsync(JsonSerializer.SerializeToNode(args)!.AsObject(), new McpToolContext(new QdPrincipal("u", "mcp-user", permissions), h.Host.Services), default);
    }

    private static JsonNode Hello => JsonNode.Parse(FlowsApiHost.Hello)!;

    private static string Diff(IEnumerable<CliServerOutput> blocks) => blocks.OfType<DiffOutput>().Single().Value;

    private static CalloutOutput Check(IEnumerable<CliServerOutput> blocks) => blocks.OfType<CalloutOutput>().First();

    [Fact]
    public async Task Save_draft_of_a_new_flow_shows_the_check_and_the_yaml_against_empty_and_saves_nothing()
    {
        await using var h = await FlowsApiHost.StartAsync(qd: c => c.AddMcp());
        var blocks = await PreviewAsync(h, "flows_save_draft", new { name = "hello", title = "Hello", definition = Hello }, Editor);
        Assert.Equal("success", Check(blocks).Tone);
        Assert.Contains("valid", Check(blocks).Value);
        var diff = blocks.OfType<DiffOutput>().Single();
        Assert.Equal("yaml", diff.Title);
        Assert.All(diff.Value.Split('\n'), line => Assert.StartsWith("+", line));
        Assert.Equal(0, (await h.Get("")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task Save_draft_of_an_existing_flow_diffs_against_the_current_draft_and_saves_nothing()
    {
        await using var h = await FlowsApiHost.StartAsync(qd: c => c.AddMcp());
        await h.MakeAsync("hello");
        var changed = JsonNode.Parse(FlowsApiHost.Hello.Replace("Hello,", "Goodbye,"))!;
        var blocks = await PreviewAsync(h, "flows_save_draft", new { name = "hello", definition = changed, expectedRevision = 1 }, Editor);
        var lines = Diff(blocks).Split('\n');
        Assert.Contains(lines, l => l.StartsWith('-') && l.Contains("Hello,"));
        Assert.Contains(lines, l => l.StartsWith('+') && l.Contains("Goodbye,"));
        Assert.Equal(1, (await h.Get("/hello")).Body!["draftRevision"]!.GetValue<int>());
    }

    [Fact]
    public async Task Save_draft_preview_refuses_what_the_call_refuses()
    {
        await using var h = await FlowsApiHost.StartAsync(qd: c => c.AddMcp());
        await h.MakeAsync("hello");
        // no expectedRevision, a stale one, an invalid name, a flow of code: the call refuses, the preview says the same in a danger callout
        foreach (var args in new object[]
                 {
                     new { name = "hello", definition = Hello },
                     new { name = "hello", definition = Hello, expectedRevision = 9 },
                     new { name = "Not A Name", definition = Hello },
                 })
        {
            var call = await CallAsync(h, "flows_save_draft", args, Editor);
            var preview = await PreviewAsync(h, "flows_save_draft", args, Editor);
            Assert.True(call.IsError, JsonSerializer.Serialize(args));
            Assert.Equal("danger", Check(preview).Tone);
            Assert.Empty(preview.OfType<DiffOutput>());
        }
        Assert.Equal(1, (await h.Get("/hello")).Body!["draftRevision"]!.GetValue<int>());
    }

    [Fact]
    public async Task Publish_preview_diffs_the_draft_against_the_published_version_and_publishes_nothing()
    {
        await using var h = await FlowsApiHost.StartAsync(qd: c => c.AddMcp());
        await h.MakeAsync("hello");
        var first = await PreviewAsync(h, "flows_publish", new { name = "hello" }, Publisher);
        Assert.Equal("success", Check(first).Tone);
        Assert.All(Diff(first).Split('\n'), line => Assert.StartsWith("+", line));
        Assert.Null((await h.Get("/hello")).Body!["publishedVersion"]);
        Assert.Equal(200, (await h.Post("/hello/publish")).Code);
        // nothing changed since: the call refuses, so does the preview
        Assert.True((await CallAsync(h, "flows_publish", new { name = "hello" }, Publisher)).IsError);
        Assert.Equal("danger", Check(await PreviewAsync(h, "flows_publish", new { name = "hello" }, Publisher)).Tone);
        var version = (await h.Get("/hello")).Body!["publishedVersion"]!.GetValue<int>();
        await h.Put("/hello", """{"expectedRevision":1,"definition":""" + FlowsApiHost.Hello.Replace("Hello,", "Goodbye,") + "}");
        var second = await PreviewAsync(h, "flows_publish", new { name = "hello" }, Publisher);
        Assert.Contains(Diff(second).Split('\n'), l => l.StartsWith('+') && l.Contains("Goodbye,"));
        Assert.Contains(Diff(second).Split('\n'), l => l.StartsWith('-') && l.Contains("Hello,"));
        Assert.Equal(version, (await h.Get("/hello")).Body!["publishedVersion"]!.GetValue<int>());
    }

    [Fact]
    public async Task Publish_preview_refuses_a_permission_the_publisher_lacks_like_the_call()
    {
        await using var h = await FlowsApiHost.StartAsync(qd: c => c.AddMcp());
        var draft = JsonNode.Parse(FlowsApiHost.Hello)!.AsObject();
        draft["permissions"] = new JsonArray("secrets:reveal");
        await h.MakeAsync("hello", draft.ToJsonString());
        var call = await CallAsync(h, "flows_publish", new { name = "hello" }, Publisher);
        Assert.True(call.IsError);
        var preview = await PreviewAsync(h, "flows_publish", new { name = "hello" }, Publisher);
        Assert.Equal("danger", Check(preview).Tone);
        Assert.Contains("secrets:reveal", Check(preview).Value);
        Assert.Null((await h.Get("/hello")).Body!["publishedVersion"]);
    }

    private static JsonObject Greet => (JsonObject)JsonNode.Parse("""
        {"name":"greet","title":"Greet","permissions":["commands:execute"],"inputs":[{"name":"name","type":"string","required":true,"default":"world"}],"run":{"type":"command","commands":["echo Hello, {{ input.name }}"]}}
        """)!;

    [Fact]
    public async Task Action_save_preview_shows_the_check_and_a_json_diff_and_saves_nothing_and_refuses_a_permission_the_saver_lacks()
    {
        await using var h = await FlowsApiHost.StartAsync(qd: c => c.AddMcp());
        var actions = h.Service<FlowActionsService>();
        var blocks = await PreviewAsync(h, "flows_action_save", new { definition = Greet }, Editor.Append("commands:execute").ToArray());
        Assert.Equal("success", Check(blocks).Tone);
        Assert.Equal("json", blocks.OfType<DiffOutput>().Single().Title);
        Assert.All(Diff(blocks).Split('\n'), line => Assert.StartsWith("+", line));
        Assert.Empty((await actions.ListAsync(FlowsService.SystemCaller)).Items.Where(a => a.Origin == "ui"));

        // a permission the saver does not hold: the call refuses, the preview says so
        var withOut = await PreviewAsync(h, "flows_action_save", new { definition = Greet }, Editor);
        Assert.Equal("danger", Check(withOut).Tone);
        Assert.True((await CallAsync(h, "flows_action_save", new { definition = Greet }, Editor)).IsError);
        Assert.Empty((await actions.ListAsync(FlowsService.SystemCaller)).Items.Where(a => a.Origin == "ui"));
    }
}
