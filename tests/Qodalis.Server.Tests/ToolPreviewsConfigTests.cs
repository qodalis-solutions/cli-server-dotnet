using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>The preview of <c>config_set</c> (spec 9): the old and the new value of each setting, a secret as the mask on both sides, the refusals of the call.</summary>
public sealed class ToolPreviewsConfigTests : IAsyncLifetime
{
    private ConfigTestHost _h = null!;

    public async Task InitializeAsync() => _h = await ConfigTestHost.StartAsync(qd =>
    {
        qd.AddMcp();
        qd.AllowAnonymousAdmin(false);
        qd.AddConfigProvider(new QdStoredConfigProvider(new QdStoredConfigProviderOptions
        {
            Id = "demo",
            Title = "Demo",
            Sections =
            [
                new()
                {
                    Id = "main",
                    Title = "Main",
                    Settings =
                    [
                        new() { Key = "limit", Type = QdConfigEntryTypes.Number, Default = 5 },
                        new() { Key = "apiKey", Type = QdConfigEntryTypes.Secret },
                        new() { Key = "port", Type = QdConfigEntryTypes.Number, Default = 80, RequiresRestart = true },
                    ],
                },
            ],
        }));
    });

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task<McpToolDefinition> Tool(QdPrincipal? principal) =>
        (await _h.Host.Services.GetServices<IMcpToolProvider>().OfType<ConfigMcpToolProvider>().Single().GetToolsAsync(new McpToolContext(principal, _h.Host.Services), default)).Single(t => t.Name == "config_set");

    private async Task<IReadOnlyList<CliServerOutput>> PreviewAsync(JsonObject args, QdPrincipal? principal)
    {
        var tool = await Tool(principal);
        Assert.NotNull(tool.PreviewAsync);
        return (await tool.PreviewAsync!(args, new McpToolContext(principal, _h.Host.Services), default)).Blocks;
    }

    private static readonly QdPrincipal Root = new("root", "root", ["*"], "s");

    private static JsonObject Set(JsonObject changes, string? version = null)
    {
        var args = new JsonObject { ["provider"] = "demo", ["section"] = "main", ["changes"] = changes };
        if (version != null) args["version"] = version;
        return args;
    }

    private async Task<IQdConfigService> Service() => _h.Host.Services.GetRequiredService<IQdConfigService>();

    [Fact]
    public async Task Shows_each_setting_now_and_new_a_reset_as_the_default_a_secret_as_the_mask_on_both_sides_and_changes_nothing()
    {
        var config = await Service();
        await config.UpdateAsync("demo", "main", new QdConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { ["limit"] = 7, ["apiKey"] = "sk-LIVE-123456" } }, ConfigTestHost.All);
        var blocks = await PreviewAsync(Set(new JsonObject { ["limit"] = null, ["apiKey"] = "sk-NEW-7654321", ["port"] = 81 }), Root);
        var rows = blocks.OfType<TableOutput>().Single().Rows.ToDictionary(r => (string)r[0]!, r => ((string?)r[1], (string?)r[2]));
        Assert.Equal(("7", "5 (default)"), rows["limit"]);
        Assert.Equal((QdConfigConstants.SecretMask, QdConfigConstants.SecretMask), rows["apiKey"]);
        Assert.Equal(("80", "81"), rows["port"]);
        Assert.Contains(blocks.OfType<CalloutOutput>(), c => c.Title == "Restart required");
        var shown = System.Text.Json.JsonSerializer.Serialize(blocks.Select(b => (object)b));
        Assert.DoesNotContain("sk-LIVE-123456", shown);
        Assert.DoesNotContain("sk-NEW-7654321", shown);
        var view = (await config.GetAsync("demo", ConfigTestHost.All)).Sections[0].Entries.ToDictionary(e => e.Key);
        Assert.Equal(7, (int)view["limit"].Value!);
    }

    [Fact]
    public async Task A_cleared_secret_and_a_secret_that_was_not_set_say_so()
    {
        var blocks = await PreviewAsync(Set(new JsonObject { ["apiKey"] = null }), Root);
        var row = blocks.OfType<TableOutput>().Single().Rows.Single();
        Assert.Equal(("(not set)", "(cleared)"), ((string?)row[1], (string?)row[2]));
    }

    [Fact]
    public async Task The_preview_refuses_what_the_call_refuses_for_who_asks()
    {
        // no config:write (and no sign-in on a server that keeps changes for the signed-in): the same refusal as the call
        foreach (var principal in new QdPrincipal?[] { new("r", "reader", ["config:read"], "s"), null })
        {
            var blocks = await PreviewAsync(Set(new JsonObject { ["limit"] = 9 }), principal);
            var callout = Assert.IsType<CalloutOutput>(Assert.Single(blocks));
            Assert.Equal("danger", callout.Tone);
            Assert.Contains("config:write", callout.Value);
            var call = await (await Tool(principal)).CallAsync(Set(new JsonObject { ["limit"] = 9 }), new McpToolContext(principal, _h.Host.Services), default);
            Assert.True(call.IsError);
        }
        // unknown section and key, a read-only key, a stale version
        foreach (var args in new[]
                 {
                     new JsonObject { ["provider"] = "demo", ["section"] = "nope", ["changes"] = new JsonObject { ["x"] = 1 } },
                     Set(new JsonObject { ["nope"] = 1 }),
                     Set(new JsonObject { ["limit"] = 1 }, version: "stale"),
                 })
        {
            var blocks = await PreviewAsync(args, Root);
            Assert.True(blocks.Count == 1 && blocks[0] is CalloutOutput { Tone: "danger" }, args.ToJsonString() + " -> " + string.Join(",", blocks.Select(b => b.GetType().Name)));
        }
    }
}
