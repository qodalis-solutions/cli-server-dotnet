using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Jobs.Definitions;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>The preview of <c>jobs_definitions_save</c> (spec 9): the check of the job and a YAML diff, nothing saved, the same refusals as the call.</summary>
public sealed class ToolPreviewsJobsTests : IAsyncLifetime
{
    private static readonly string[] Editor = ["jobs:read", "jobs:edit", "commands:execute"];
    private JobsHost _h = null!;

    public async Task InitializeAsync() => _h = await JobsHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private McpToolContext Context(params string[] permissions) => new(new QdPrincipal("u", "ann", permissions), _h.Host.Services);

    private async Task<McpToolDefinition> SaveTool(params string[] permissions) =>
        (await _h.Host.Services.GetServices<IMcpToolProvider>().OfType<JobDefinitionsMcpToolProvider>().Single().GetToolsAsync(Context(permissions), default)).Single(t => t.Name == "jobs_definitions_save");

    private async Task<IReadOnlyList<CliServerOutput>> PreviewAsync(JsonObject args, params string[] permissions)
    {
        var tool = await SaveTool(permissions);
        Assert.NotNull(tool.PreviewAsync);
        return (await tool.PreviewAsync!(args, Context(permissions), default)).Blocks;
    }

    private async Task<McpToolResult> CallAsync(JsonObject args, params string[] permissions) => await (await SaveTool(permissions)).CallAsync(args, Context(permissions), default);

    private static JsonObject Job(string name = "ping", string command = "echo a") =>
        JobDefinitionsServiceTests.Cmd(name, [command]);

    private static JsonObject Args(JsonObject definition) => new() { ["definition"] = definition };

    [Fact]
    public async Task A_new_job_shows_the_check_and_the_yaml_against_empty_and_saves_nothing()
    {
        var blocks = await PreviewAsync(Args(Job()), Editor);
        Assert.Equal("success", blocks.OfType<CalloutOutput>().Single().Tone);
        Assert.Contains("ping", blocks.OfType<CalloutOutput>().Single().Value);
        var diff = blocks.OfType<DiffOutput>().Single();
        Assert.Equal("yaml", diff.Title);
        Assert.All(diff.Value.Split('\n'), l => Assert.StartsWith("+", l));
        await Assert.ThrowsAsync<JobDefinitionException>(() => _h.Jobs.GetAsync(JobDefinitionsService.SystemCaller, "ping"));
    }

    [Fact]
    public async Task An_existing_job_is_diffed_against_the_saved_one_and_a_yaml_text_is_read_like_the_call_reads_it()
    {
        await _h.Jobs.CreateAsync(JobDefinitionsService.SystemCaller, Job());
        var changed = Job(command: "echo b");
        var lines = (await PreviewAsync(new JsonObject { ["definition"] = changed, ["expectedRevision"] = JsonNode.Parse("1") }, Editor)).OfType<DiffOutput>().Single().Value.Split('\n');
        Assert.Contains(lines, l => l.StartsWith('-') && l.Contains("echo a"));
        Assert.Contains(lines, l => l.StartsWith('+') && l.Contains("echo b"));
        var yaml = await _h.Jobs.ToYamlAsync(JobDefinitionsService.SystemCaller, null, changed);
        var fromYaml = (await PreviewAsync(new JsonObject { ["yaml"] = yaml }, Editor)).OfType<DiffOutput>().Single().Value;
        Assert.Contains("echo b", fromYaml);
        Assert.Equal(1, (await _h.Jobs.GetAsync(JobDefinitionsService.SystemCaller, "ping")).Revision);
    }

    [Fact]
    public async Task The_preview_refuses_what_the_call_refuses()
    {
        await _h.Jobs.CreateAsync(JobDefinitionsService.SystemCaller, Job());
        var cases = new (JsonObject Args, string[] Permissions)[]
        {
            (new JsonObject { ["yaml"] = "name: [" }, Editor),
            (new JsonObject { ["definition"] = Job(), ["expectedRevision"] = JsonNode.Parse("9") }, Editor),
            (Args(Job("other", "echo a")), ["jobs:read", "jobs:edit"]),
            (new JsonObject(), Editor),
        };
        foreach (var (args, permissions) in cases)
        {
            var call = await CallAsync(args, permissions);
            var blocks = await PreviewAsync(args, permissions);
            Assert.True(call.IsError, args.ToJsonString());
            Assert.Equal("danger", blocks.OfType<CalloutOutput>().Single().Tone);
            Assert.Empty(blocks.OfType<DiffOutput>());
        }
        await Assert.ThrowsAsync<JobDefinitionException>(() => _h.Jobs.GetAsync(JobDefinitionsService.SystemCaller, "other"));
    }
}
