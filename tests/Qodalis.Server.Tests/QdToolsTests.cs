using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Audit.Extensions;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Tests;

/// <summary>A provider with fixed tools (a plugin's), named by its feature.</summary>
internal sealed class FakeToolProvider(string name, params McpToolDefinition[] tools) : IMcpToolProvider
{
    public string? Feature => name;

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<McpToolDefinition>>(tools);
}

internal static class ToolTestKit
{
    /// <summary>A tool with an integer argument <c>n</c>; <paramref name="call"/> defaults to "&lt;name&gt; ran".</summary>
    public static McpToolDefinition Tool(string name, Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>>? call = null,
        IReadOnlyList<string>? permissions = null, McpToolAnnotations? annotations = null,
        Func<JsonObject, McpToolContext, CancellationToken, Task<QdToolClass>>? classify = null,
        Func<JsonObject, McpToolContext, CancellationToken, Task<QdToolPreview>>? preview = null) => new()
    {
        Name = name,
        Description = $"tool {name}",
        InputSchema = McpSchema.Object(new JsonObject { ["n"] = McpSchema.Property("integer") }),
        RequiredPermissions = permissions ?? [],
        Annotations = annotations,
        ClassifyAsync = classify,
        PreviewAsync = preview,
        CallAsync = call ?? ((_, _, _) => Task.FromResult(McpToolResult.Ok($"{name} ran"))),
    };

    public static QdPrincipal Caller(params string[] permissions) => new("u1", "ann", permissions, "s1");

    public static Task<McpPlainHost> OpenAsync(Action<QdBuilder>? configure = null, params IMcpToolProvider[] providers) =>
        McpPlainHost.StartAsync(qd => configure?.Invoke(qd), services =>
        {
            foreach (var provider in providers) services.AddMcpToolProvider(provider);
        });

    public static Task<UsersTestHost> ProtectedAsync(Action<QdBuilder>? configure = null, params IMcpToolProvider[] providers) =>
        UsersTestHost.StartAsync(configureQd: qd => configure?.Invoke(qd), configureServices: services =>
        {
            foreach (var provider in providers) services.AddMcpToolProvider(provider);
        });
}

public class QdToolsTests
{
    private static readonly Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Unused =
        (_, _, _) => Task.FromResult(McpToolResult.Ok("ran"));

    [Fact]
    public async Task It_is_a_registered_service_and_works_with_the_MCP_endpoint_off()
    {
        await using var h = await ToolTestKit.OpenAsync(null, new FakeToolProvider("a", ToolTestKit.Tool("one")));
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        var list = await tools.ListAsync(null);
        var one = Assert.Single(list, t => t.Name == "one");
        Assert.Equal("a", one.Provider);
        Assert.False(one.HasPreview);
        Assert.Empty(one.RequiredPermissions);
        Assert.Same(tools, h.Host.Services.GetRequiredService<QdTools>());
        // the endpoint stays off
        var res = await Mcp.PostAsync(h.Client, Mcp.Request("ping"));
        Assert.Equal(404, (int)res.StatusCode);
    }

    [Fact]
    public async Task The_built_in_tools_are_served_while_the_MCP_endpoint_is_off()
    {
        await using var h = await ToolTestKit.OpenAsync(qd => qd.AddFileSystem(o => o.UseInMemory()));
        var names = (await h.Host.Services.GetRequiredService<IQdTools>().ListAsync(null)).Select(t => t.Name).ToList();
        Assert.Contains("server_info", names);
        Assert.Contains(names, n => n.StartsWith("config_"));
        Assert.Contains(names, n => n.StartsWith("fs_"));
    }

    [Fact]
    public async Task A_tool_whose_permissions_the_caller_lacks_is_left_out_of_list_get_and_call()
    {
        await using var h = await ToolTestKit.ProtectedAsync(null,
            new FakeToolProvider("a", ToolTestKit.Tool("open"), ToolTestKit.Tool("secret", permissions: ["x:do"])));
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        var ann = ToolTestKit.Caller("commands:execute");
        var names = (await tools.ListAsync(ann)).Select(t => t.Name).ToList();
        Assert.Contains("open", names);
        Assert.DoesNotContain("secret", names);
        Assert.Null(await tools.GetAsync(ann, "secret"));
        await Assert.ThrowsAsync<QdToolNotFoundException>(() => tools.CallAsync(ann, "secret", new JsonObject()));
        await Assert.ThrowsAsync<QdToolNotFoundException>(() => tools.ClassifyAsync(ann, "secret", new JsonObject()));
        var bob = ToolTestKit.Caller("x:do");
        Assert.Contains("secret", (await tools.ListAsync(bob)).Select(t => t.Name));
        Assert.Equal("secret ran", (await tools.CallAsync(bob, "secret", new JsonObject())).Text);
    }

    [Fact]
    public async Task A_protected_server_shows_nothing_to_nobody()
    {
        await using var h = await ToolTestKit.ProtectedAsync(null, new FakeToolProvider("a", ToolTestKit.Tool("open")));
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        Assert.Empty(await tools.ListAsync(null));
        await Assert.ThrowsAsync<QdToolNotFoundException>(() => tools.CallAsync(null, "open", new JsonObject()));
    }

    [Fact]
    public async Task The_first_provider_wins_a_name_collision()
    {
        await using var h = await ToolTestKit.OpenAsync(null,
            new FakeToolProvider("first", ToolTestKit.Tool("dup")), new FakeToolProvider("second", ToolTestKit.Tool("dup")));
        var info = await h.Host.Services.GetRequiredService<IQdTools>().GetAsync(null, "dup");
        Assert.Equal("first", info!.Provider);
    }

    [Fact]
    public async Task List_filters_to_read_only_tools_on_request()
    {
        await using var h = await ToolTestKit.OpenAsync(null,
            new FakeToolProvider("a", ToolTestKit.Tool("r", annotations: McpToolAnnotations.ReadOnly), ToolTestKit.Tool("w")));
        var names = (await h.Host.Services.GetRequiredService<IQdTools>().ListAsync(null, readOnly: true)).Select(t => t.Name).ToList();
        Assert.Contains("r", names);
        Assert.DoesNotContain("w", names);
    }

    [Fact]
    public async Task Bad_arguments_are_an_error_result_without_running_the_tool_and_an_exception_is_one_too()
    {
        var ran = 0;
        await using var h = await ToolTestKit.OpenAsync(null, new FakeToolProvider("a",
            ToolTestKit.Tool("t", (_, _, _) => { ran++; return Task.FromResult(McpToolResult.Ok("ran")); }),
            ToolTestKit.Tool("boom", (_, _, _) => throw new InvalidOperationException("kaput"))));
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        var bad = await tools.CallAsync(null, "t", new JsonObject { ["n"] = "not a number" });
        Assert.True(bad.IsError);
        Assert.Equal(0, ran);
        var boom = await tools.CallAsync(null, "boom", new JsonObject());
        Assert.True(boom.IsError);
        Assert.Contains("kaput", boom.Text);
    }

    [Fact]
    public async Task Validate_gives_the_reason_the_arguments_do_not_fit_and_null_when_they_do()
    {
        await using var h = await ToolTestKit.OpenAsync(null, new FakeToolProvider("a", ToolTestKit.Tool("t")));
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        Assert.Null(await tools.ValidateAsync(null, "t", new JsonObject { ["n"] = 3 }));
        Assert.Contains("'n'", await tools.ValidateAsync(null, "t", new JsonObject { ["n"] = "x" }));
        Assert.Contains("other", await tools.ValidateAsync(null, "t", new JsonObject { ["other"] = 1 }));
        await Assert.ThrowsAsync<QdToolNotFoundException>(() => tools.ValidateAsync(null, "missing", new JsonObject()));
    }

    [Fact]
    public async Task Classify_follows_the_annotations_and_a_tools_own_classify_wins_and_may_read_the_arguments()
    {
        await using var h = await ToolTestKit.OpenAsync(null, new FakeToolProvider("a",
            ToolTestKit.Tool("d", annotations: McpToolAnnotations.Destructive),
            ToolTestKit.Tool("r", annotations: McpToolAnnotations.ReadOnly),
            ToolTestKit.Tool("c"),
            ToolTestKit.Tool("own", annotations: McpToolAnnotations.ReadOnly,
                classify: (_, _, _) => Task.FromResult(QdToolClass.Destructive)),
            ToolTestKit.Tool("byArgs", classify: async (args, _, _) =>
            {
                await Task.Yield();
                return args["n"]?.GetValue<int>() == 1 ? QdToolClass.Read : QdToolClass.Change;
            })));
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        Assert.Equal(QdToolClass.Destructive, await tools.ClassifyAsync(null, "d", new JsonObject()));
        Assert.Equal(QdToolClass.Read, await tools.ClassifyAsync(null, "r", new JsonObject()));
        Assert.Equal(QdToolClass.Change, await tools.ClassifyAsync(null, "c", new JsonObject()));
        Assert.Equal(QdToolClass.Destructive, await tools.ClassifyAsync(null, "own", new JsonObject()));
        Assert.Equal(QdToolClass.Read, await tools.ClassifyAsync(null, "byArgs", new JsonObject { ["n"] = 1 }));
        Assert.Equal(QdToolClass.Change, await tools.ClassifyAsync(null, "byArgs", new JsonObject { ["n"] = 2 }));
    }

    [Fact]
    public async Task Preview_never_calls_the_tool_and_is_null_without_a_preview()
    {
        var ran = 0;
        var blocks = new List<CliServerOutput> { new TextOutput { Value = "would change 2 rows" } };
        Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> run = (_, _, _) => { ran++; return Task.FromResult(McpToolResult.Ok("ran")); };
        await using var h = await ToolTestKit.OpenAsync(null, new FakeToolProvider("a",
            ToolTestKit.Tool("p", run, preview: (_, _, _) => Task.FromResult(new QdToolPreview(blocks))),
            ToolTestKit.Tool("np", run)));
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        Assert.True((await tools.GetAsync(null, "p"))!.HasPreview);
        Assert.Same(blocks, (await tools.PreviewAsync(null, "p", new JsonObject()))!.Blocks);
        Assert.Null(await tools.PreviewAsync(null, "np", new JsonObject()));
        Assert.Equal(0, ran);
    }

    [Fact]
    public async Task The_tool_runs_as_the_caller_passed_in_and_sees_it_only_on_a_protected_server()
    {
        QdPrincipal? ambient = null;
        QdPrincipal? contextual = null;
        var who = ToolTestKit.Tool("who", (_, ctx, _) =>
        {
            ambient = QdCallerScope.Current;
            contextual = ctx.Principal;
            return Task.FromResult(McpToolResult.Ok("ok"));
        });
        var ann = ToolTestKit.Caller("commands:execute");

        await using (var guarded = await ToolTestKit.ProtectedAsync(null, new FakeToolProvider("a", who)))
        {
            await guarded.Host.Services.GetRequiredService<IQdTools>().CallAsync(ann, "who", new JsonObject());
            Assert.Same(ann, ambient);
            Assert.Same(ann, contextual);
        }

        ambient = contextual = null;
        // On an unprotected server the tool is not given the caller's auth (as the MCP endpoint never did)
        await using var open = await ToolTestKit.OpenAsync(null, new FakeToolProvider("a", who));
        await open.Host.Services.GetRequiredService<IQdTools>().CallAsync(ann, "who", new JsonObject());
        Assert.Null(contextual);
        // and with no caller at all there is none: never a made-up one
        ambient = null;
        await open.Host.Services.GetRequiredService<IQdTools>().CallAsync(null, "who", new JsonObject());
        Assert.Null(ambient);
        Assert.Null(contextual);
    }

    private static McpToolDefinition Writer(string eventName) => ToolTestKit.Tool("writer", async (_, ctx, ct) =>
    {
        var store = ctx.Services.GetRequiredService<IAuditStore>();
        await store.LogAsync(new AuditEntry { Event = eventName, Username = "ann", Timestamp = 1, Metadata = new AuditMetadata { SessionId = "s" } });
        return McpToolResult.Ok("ok");
    });

    [Fact]
    public async Task The_audit_entries_written_during_a_call_carry_its_origin_and_only_those()
    {
        await using var h = await ToolTestKit.ProtectedAsync(null, new FakeToolProvider("a", Writer("x.inside")));
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        var store = h.Host.Services.GetRequiredService<IAuditStore>();
        await tools.CallAsync(ToolTestKit.Caller("*"), "writer", new JsonObject(), new QdToolCallOptions { Origin = new QdToolOrigin("ai", "c1") });
        await store.LogAsync(new AuditEntry { Event = "x.outside", Username = "ann", Timestamp = 2 });
        await tools.CallAsync(ToolTestKit.Caller("*"), "writer", new JsonObject());
        var entries = await store.GetEntriesAsync(new AuditQueryOptions { Limit = 100 });
        var inside = entries.Where(e => e.Event == "x.inside").OrderBy(e => e.Metadata?.Via == null).ToList();
        Assert.Equal("ai", inside[0].Metadata!.Via);
        Assert.Equal("c1", inside[0].Metadata!.ViaId);
        Assert.Equal("s", inside[0].Metadata!.SessionId);
        Assert.Null(inside[1].Metadata!.Via);
        var outside = entries.Single(e => e.Event == "x.outside");
        Assert.Null(outside.Metadata?.Via);
        Assert.Null(outside.Metadata?.ViaId);
    }

    [Fact]
    public async Task A_call_with_no_caller_still_carries_the_origin_to_the_audit_entries()
    {
        await using var h = await ToolTestKit.OpenAsync(qd => qd.AddAudit(), new FakeToolProvider("a", Writer("x.inside")));
        await h.Host.Services.GetRequiredService<IQdTools>().CallAsync(null, "writer", new JsonObject(),
            new QdToolCallOptions { Origin = new QdToolOrigin("ai", "c9") });
        var entry = Assert.Single(await h.Host.Services.GetRequiredService<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Limit = 10 }));
        Assert.Equal("ai", entry.Metadata!.Via);
        Assert.Equal("c9", entry.Metadata.ViaId);
    }

    [Fact]
    public async Task The_data_explorers_audit_entries_carry_the_origin_too()
    {
        await using var h = await ToolTestKit.OpenAsync(qd =>
        {
            qd.AddAudit();
            qd.AddDataExplorerProvider(new FakeDataExplorerProvider(), o => { o.Name = "db"; o.Description = "Test"; });
        });
        var tools = h.Host.Services.GetRequiredService<IQdTools>();
        var query = (string q) => new JsonObject { ["source"] = "db", ["query"] = q };
        Assert.False((await tools.CallAsync(null, "data_query", query("SELECT 1"), new QdToolCallOptions { Origin = new QdToolOrigin("ai", "c1") })).IsError);
        Assert.False((await tools.CallAsync(null, "data_query", query("SELECT 2"))).IsError);
        var entries = (await h.Host.Services.GetRequiredService<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Limit = 100 }))
            .Where(e => e.Event.Contains("query")).ToList();
        Assert.Equal(2, entries.Count);
        Assert.Single(entries, e => e.Metadata?.Via == "ai" && e.Metadata.ViaId == "c1");
        Assert.Single(entries, e => e.Metadata?.Via == null);
    }

    [Fact]
    public async Task A_command_tool_returns_its_output_as_blocks_with_the_same_text()
    {
        await using var h = await ToolTestKit.OpenAsync(Mcp.AddTestProcessors);
        var result = await h.Host.Services.GetRequiredService<IQdTools>().CallAsync(null, "rich", new JsonObject());
        Assert.True(result.IsError);
        Assert.Contains("A | B", result.Text);
        Assert.NotNull(result.Blocks);
        Assert.Contains(result.Blocks, b => b is TableOutput t && t.Rows!.Length == 2);
    }
}

/// <summary>What a plugin that starts with the host (the assistant) finds in the plugin services when the MCP endpoint is off.</summary>
public class QdToolsPluginServiceTests
{
    private sealed class Reader(Qodalis.Server.Plugins.QdPluginServices services) : Microsoft.Extensions.Hosting.IHostedService
    {
        public IQdTools? Found { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Found = services.Get<IQdTools>(QdTools.PluginService);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_plugin_that_starts_with_the_host_finds_the_tool_service_without_the_MCP_endpoint()
    {
        Reader? reader = null;
        await using var h = await McpPlainHost.StartAsync(_ => { }, services =>
            services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp => reader = new Reader(sp.GetRequiredService<Qodalis.Server.Plugins.QdPluginServices>())));
        Assert.NotNull(reader?.Found);
        Assert.Same(h.Host.Services.GetRequiredService<IQdTools>(), reader!.Found);
        Assert.NotEmpty(await reader.Found!.ListAsync(null));
    }
}
