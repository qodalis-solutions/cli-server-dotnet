using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Models;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

// Plugins can add fields to GET /capabilities (spec: web-cli docs/superpowers/specs/2026-12-19-reports-plugin-design.md, decision 24; the Node
// server's MountablePlugin.capabilities), and the Console group `insights` is known.

public class ServerCapabilitiesTests
{
    private sealed class FormatsContributor : ICliCapabilitiesContributor
    {
        public IReadOnlyDictionary<string, object?> GetCapabilities() => new Dictionary<string, object?>
        {
            ["reports"] = new { Formats = new[] { "csv", "html" }, MaxRows = 10000 },
        };
    }

    private static async Task<JsonElement> CapabilitiesAsync(McpPlainHost h)
    {
        var response = await h.Client.GetAsync("/api/v1/qcli/capabilities");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task AServerWithoutContributors_ReportsOnlyItsOwnFields()
    {
        await using var h = await McpPlainHost.StartAsync(_ => { });
        var caps = await CapabilitiesAsync(h);
        Assert.False(caps.TryGetProperty("reports", out _));
        Assert.True(caps.TryGetProperty("os", out _));
        Assert.Equal(2, caps.GetProperty("outputVersion").GetInt32());
    }

    [Fact]
    public async Task AContributorFromDi_AddsItsBlock_AsCamelCaseJson()
    {
        await using var h = await McpPlainHost.StartAsync(cli => cli.Services.AddSingleton<ICliCapabilitiesContributor, FormatsContributor>());
        var caps = await CapabilitiesAsync(h);
        var reports = caps.GetProperty("reports");
        Assert.Equal(["csv", "html"], reports.GetProperty("formats").EnumerateArray().Select(f => f.GetString()));
        Assert.Equal(10000, reports.GetProperty("maxRows").GetInt32());
        // the server's own fields are still there
        Assert.True(caps.TryGetProperty("shell", out _));
        Assert.True(caps.TryGetProperty("version", out _));
    }

    [Fact]
    public async Task AddCapabilities_IsReadOnEveryRequest_AndSeveralContributorsMerge()
    {
        var formats = new[] { "csv" };
        await using var h = await McpPlainHost.StartAsync(cli => cli
            .AddCapabilities("reports", () => new { Formats = formats })
            .AddCapabilities(() => new Dictionary<string, object?> { ["insights"] = true, ["nothing"] = null }));
        var first = await CapabilitiesAsync(h);
        Assert.Equal(["csv"], first.GetProperty("reports").GetProperty("formats").EnumerateArray().Select(f => f.GetString()));
        Assert.True(first.GetProperty("insights").GetBoolean());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("nothing").ValueKind);

        formats = ["csv", "xlsx"];
        var second = await CapabilitiesAsync(h);
        Assert.Equal(["csv", "xlsx"], second.GetProperty("reports").GetProperty("formats").EnumerateArray().Select(f => f.GetString()));
    }

    [Fact]
    public async Task TheServersOwnFieldsWin_OverAContributorsOfTheSameName()
    {
        await using var h = await McpPlainHost.StartAsync(cli => cli.AddCapabilities(() => new Dictionary<string, object?> { ["os"] = "plan9", ["outputVersion"] = 99, ["extra"] = 1 }));
        var caps = await CapabilitiesAsync(h);
        Assert.NotEqual("plan9", caps.GetProperty("os").GetString());
        Assert.Equal(2, caps.GetProperty("outputVersion").GetInt32());
        Assert.Equal(1, caps.GetProperty("extra").GetInt32());
    }

    [Fact]
    public async Task TheNameAndValueOverload_AddsOneField()
    {
        await using var h = await McpPlainHost.StartAsync(cli => cli.AddCapabilities("reports", () => new { Ready = true }));
        var caps = await CapabilitiesAsync(h);
        Assert.True(caps.GetProperty("reports").GetProperty("ready").GetBoolean());
    }

    [Fact]
    public void TheInsightsGroup_IsKnown_AnUnknownOneStillFallsBackToSystem()
    {
        Assert.Contains("insights", CliConsoleExtension.Groups);
        var builder = new CliBuilder(new ServiceCollection())
            .AddConsoleExtension(new CliConsoleExtension { Id = "reports", Title = "Reports", Entry = "/qcli/reports/extension.js", Group = "insights" })
            .AddConsoleExtension(new CliConsoleExtension { Id = "x", Title = "X", Entry = "/x.js", Group = "elsewhere" });
        Assert.Equal("insights", builder.ConsoleExtensions[0].Group);
        Assert.Equal("system", builder.ConsoleExtensions[1].Group);
    }
}
