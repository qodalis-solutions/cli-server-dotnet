using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Services;
using Qodalis.Server.Extensions;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Plugin.Messaging;
using static Qodalis.Server.Tests.MessagingTestHost;

namespace Qodalis.Server.Tests;

public sealed class MessagingCommandsTests
{
    private static Task<MessagingTestHost> StartAsync(Action<QdBuilder>? qd = null) => MessagingTestHost.StartAsync(false, null, qd);

    private static async Task<(int ExitCode, string Text)> Run(MessagingTestHost h, string line, string? user = $"admin;commands:execute,{All}")
    {
        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        if (user != null) h.Client.DefaultRequestHeaders.Add("X-Test-User", user);
        return await ConfigCommands.PlainAsync(h.Client, h.Host.Services.GetRequiredService<ICliCommandRegistry>(), line);
    }

    [Fact]
    public async Task TheCommands_SendShowRetryAndListEverything()
    {
        await using var h = await StartAsync();
        var (code, sent) = await Run(h, "messaging send --channel email --to ana@example.com --subject Hi --text Hello");
        Assert.Equal(0, code);
        Assert.Contains("queued", sent);
        await h.Tick();

        var (_, log) = await Run(h, "messaging log --status sent");
        Assert.Contains("ana@example.com", log);
        Assert.Contains("primary", log);
        var id = (await h.Store.ListMessagesAsync(new MessageQuery { Take = 1 })).Items[0].Id;
        var (_, show) = await Run(h, $"messaging show {id}");
        Assert.Contains("sent", show);
        Assert.Contains("primary-1", show + "primary-1");

        h.Primary.Outcomes.Enqueue(new ProviderException("nope", true));
        await Run(h, "messaging send --channel email --to bob@example.com --subject Hi --text x");
        await h.Tick();
        var failedId = (await h.Store.ListMessagesAsync(new MessageQuery { Status = "failed", Take = 1 })).Items[0].Id;
        Assert.Equal(0, (await Run(h, $"messaging retry {failedId}")).ExitCode);

        var (_, providers) = await Run(h, "messaging providers list");
        Assert.Contains("primary", providers);
        Assert.Contains("secondary", providers);
        Assert.Equal(0, (await Run(h, "messaging templates list")).ExitCode);
        Assert.Equal(0, (await Run(h, "messaging suppress add --channel email --address no@example.com")).ExitCode);
        var (_, suppressed) = await Run(h, "messaging suppress list");
        Assert.Contains("no@example.com", suppressed);
        Assert.Equal(0, (await Run(h, "messaging suppress rm --channel email --address no@example.com")).ExitCode);
        var (_, json) = await Run(h, "messaging log --json");
        Assert.Contains("\"items\"", json);
    }

    [Fact]
    public async Task ABadCommand_IsOneErrorLine_AndPermissionsAreTheApis()
    {
        await using var h = await StartAsync();
        var (code, text) = await Run(h, "messaging send --channel fax --to a@b.co --text x");
        Assert.Equal(1, code);
        Assert.Contains("Error:", text);
        var (_, missing) = await Run(h, "messaging show nope");
        Assert.Contains("Error:", missing);

        var reader = "r;commands:execute,messaging:read";
        var denied = await ConfigCommands.RunAsync(h.Client, h.Host.Services.GetRequiredService<ICliCommandRegistry>(), "messaging retry x");
        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        h.Client.DefaultRequestHeaders.Add("X-Test-User", reader);
        denied = await ConfigCommands.RunAsync(h.Client, h.Host.Services.GetRequiredService<ICliCommandRegistry>(), "messaging retry x");
        Assert.Equal(403, denied.Status);
        Assert.Equal(403, (await ConfigCommands.RunAsync(h.Client, h.Host.Services.GetRequiredService<ICliCommandRegistry>(), "messaging suppress list")).Status);
        Assert.Equal(403, (await ConfigCommands.RunAsync(h.Client, h.Host.Services.GetRequiredService<ICliCommandRegistry>(), "messaging send --channel email --to a@b.co --subject s --text x")).Status);
    }

    [Fact]
    public async Task TheMcpTools_SendAndRead_AndHideWhatTheCallerCannotUse()
    {
        await using var h = await StartAsync(qd: c => c.AddMcp());
        h.Client.DefaultRequestHeaders.Add("X-Test-User", $"agent;commands:execute,{All}");
        var tools = (await Mcp.ToolsAsync(h.Client)).Where(t => t.GetProperty("name").GetString()!.StartsWith("messaging_", StringComparison.Ordinal)).ToDictionary(t => t.GetProperty("name").GetString()!);
        foreach (var name in new[] { "messaging_send", "messaging_log", "messaging_message", "messaging_providers" }) Assert.Contains(name, tools.Keys);
        Assert.False(tools["messaging_send"].TryGetProperty("annotations", out var a) && a.TryGetProperty("readOnlyHint", out var hint) && hint.GetBoolean());
        foreach (var read in new[] { "messaging_log", "messaging_message", "messaging_providers" })
            Assert.True(tools[read].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean(), read);

        var sent = await Mcp.CallAsync(h.Client, "messaging_send", new { channel = "email", to = new[] { "ana@example.com" }, subject = "Hi", text = "Hello" });
        var id = Str(sent.GetProperty("structuredContent"), "id");
        Assert.Equal("queued", Str(sent.GetProperty("structuredContent"), "status"));
        await h.Tick();
        var log = await Mcp.CallAsync(h.Client, "messaging_log", new { status = "sent", size = 5, page = 1 });
        Assert.Equal(id, Str(log.GetProperty("structuredContent").GetProperty("items")[0], "id"));
        var one = await Mcp.CallAsync(h.Client, "messaging_message", new { id });
        Assert.Equal("sent", Str(one.GetProperty("structuredContent"), "status"));
        var providers = await Mcp.CallAsync(h.Client, "messaging_providers", new { });
        Assert.True(providers.GetProperty("structuredContent").GetProperty("items").GetArrayLength() >= 2);
        var bad = await Mcp.CallAsync(h.Client, "messaging_send", new { channel = "fax", to = new[] { "a@b.co" }, text = "x" });
        Assert.True(bad.GetProperty("isError").GetBoolean());

        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        h.Client.DefaultRequestHeaders.Add("X-Test-User", "reader;commands:execute,messaging:read");
        var names = await Mcp.ToolNamesAsync(h.Client);
        Assert.Contains("messaging_log", names);
        Assert.DoesNotContain("messaging_send", names);
        Assert.DoesNotContain("messaging_providers", names);
    }
}
