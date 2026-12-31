using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Security;
using static Qodalis.Server.Tests.ReportsTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The previews of <c>reports_create</c> and <c>reports_update</c> (spec 9): the check of the definition and a JSON diff, no dataset run, nothing saved, the same refusals as the call.</summary>
public sealed class ToolPreviewsReportsTests
{
    private const string Writer = "reports:read,reports:run,reports:write,reports:admin";

    private static JsonObject Definition(string id = "orders", string title = "Orders", string source = "app.stats") => JsonNode.Parse($$"""
        {"id":"{{id}}","title":"{{title}}","category":"Sales","parameters":[],
         "datasets":[{"id":"d","source":{"provider":"code","source":"{{source}}"},"columns":[{"key":"day","type":"date"},{"key":"n","type":"integer"}]}],
         "blocks":[{"id":"t","type":"table","dataset":"d"}]}
        """)!.AsObject();

    private static async Task<McpToolDefinition> ToolAsync(ReportsTestHost h, string name, string permissions)
    {
        var provider = h.Inner.Host.Services.GetServices<IMcpToolProvider>().OfType<ReportsMcpToolProvider>().Single();
        return (await provider.GetToolsAsync(Context(h, permissions), default)).Single(t => t.Name == name);
    }

    private static McpToolContext Context(ReportsTestHost h, string permissions) => new(new QdPrincipal("u", "mcp-user", permissions.Split(',')), h.Inner.Host.Services);

    private static async Task<IReadOnlyList<CliServerOutput>> PreviewAsync(ReportsTestHost h, string tool, JsonObject args, string permissions = Writer)
    {
        var definition = await ToolAsync(h, tool, permissions);
        Assert.NotNull(definition.PreviewAsync);
        return (await definition.PreviewAsync!(args, Context(h, permissions), default)).Blocks;
    }

    private static async Task<McpToolResult> CallAsync(ReportsTestHost h, string tool, JsonObject args, string permissions = Writer) =>
        await (await ToolAsync(h, tool, permissions)).CallAsync(args, Context(h, permissions), default);

    [Fact]
    public async Task Create_preview_shows_the_check_and_the_json_against_empty_and_saves_nothing()
    {
        await using var h = await StartAsync(sales: false);
        var blocks = await PreviewAsync(h, "reports_create", Definition());
        var check = blocks.OfType<CalloutOutput>().Single();
        Assert.Equal("success", check.Tone);
        Assert.Contains("\"orders\"", check.Value);
        Assert.Contains("1 dataset(s)", check.Value);
        var diff = blocks.OfType<DiffOutput>().Single();
        Assert.Equal("json", diff.Title);
        Assert.All(diff.Value.Split('\n'), l => Assert.StartsWith("+", l));
        Assert.Null(await h.Store.GetDefinitionAsync("orders"));
    }

    [Fact]
    public async Task Update_preview_diffs_against_the_saved_report_without_the_stamps_and_saves_nothing()
    {
        await using var h = await StartAsync(sales: false);
        var created = await CallAsync(h, "reports_create", Definition());
        Assert.False(created.IsError, created.Text);
        var next = Definition(title: "Orders by day");
        next["version"] = 1;
        var blocks = await PreviewAsync(h, "reports_update", next);
        var lines = blocks.OfType<DiffOutput>().Single().Value.Split('\n');
        Assert.Contains(lines, l => l.StartsWith('-') && l.Contains("\"title\": \"Orders\""));
        Assert.Contains(lines, l => l.StartsWith('+') && l.Contains("Orders by day"));
        Assert.DoesNotContain(lines, l => l.Contains("updatedAt") || l.Contains("createdAt") || l.Contains("\"version\""));
        Assert.Equal("Orders", (await h.Store.GetDefinitionAsync("orders"))!.Title);
    }

    [Fact]
    public async Task The_preview_refuses_what_the_call_refuses()
    {
        await using var h = await StartAsync(sales: false);
        Assert.False((await CallAsync(h, "reports_create", Definition())).IsError);
        // a taken id, an unknown source, a stale version, a report that is not there, a caller without reports:write
        var cases = new (string Tool, JsonObject Args, string Permissions)[]
        {
            ("reports_create", Definition(), Writer),
            ("reports_create", Definition("other", source: "nope.nothing"), Writer),
            ("reports_update", Definition().Also(d => d["version"] = 7), Writer),
            ("reports_update", Definition("missing").Also(d => d["version"] = 1), Writer),
        };
        foreach (var (tool, args, permissions) in cases)
        {
            var call = await CallAsync(h, tool, args, permissions);
            var blocks = await PreviewAsync(h, tool, args, permissions);
            Assert.True(call.IsError, tool + args.ToJsonString());
            Assert.Equal("danger", blocks.OfType<CalloutOutput>().Single().Tone);
            Assert.Empty(blocks.OfType<DiffOutput>());
        }
        var blockedPreview = await PreviewAsync(h, "reports_create", Definition("third"), "reports:read");
        Assert.Equal("danger", blockedPreview.OfType<CalloutOutput>().Single().Tone);
        Assert.Null(await h.Store.GetDefinitionAsync("third"));
    }

    [Fact]
    public async Task The_preview_runs_no_dataset()
    {
        var runs = 0;
        await using var h = await StartAsync(sales: false, options: o => o.AddDataSource("app.count", (_, _) =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(Stats(("2026-12-10", 1)));
        }));
        await PreviewAsync(h, "reports_create", Definition(source: "app.count"));
        Assert.Equal(0, runs);
    }
}
