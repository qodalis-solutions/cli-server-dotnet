using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using static Qodalis.Server.Tests.ReportsTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The <c>reports</c> terminal commands (output v2), the MCP tools and the reports the jobs and audit plugins ship.</summary>
public sealed class ReportsCommandsTests
{
    private static readonly string Commander = $"admin;commands:execute,{All}";

    private static async Task<(int ExitCode, string Text)> Run(ReportsTestHost h, string line, string? user = null)
    {
        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        h.Client.DefaultRequestHeaders.Add("X-Test-User", user ?? Commander);
        return await ConfigCommands.PlainAsync(h.Client, h.Inner.Host.Services.GetRequiredService<ICliCommandRegistry>(), line);
    }

    [Fact]
    public async Task ListShowAndRun_PrintReportsStatsAndTables()
    {
        await using var h = await StartAsync();
        var (code, list) = await Run(h, "reports list --q sales");
        Assert.Equal(0, code);
        Assert.Contains("sales", list);
        Assert.Contains("code", list);
        var (_, show) = await Run(h, "reports show sales");
        Assert.Contains("Sales", show);
        Assert.Contains("app.stats", show);
        Assert.Contains("Range", show);
        var (runCode, run) = await Run(h, "reports run sales --param range=last-7-days --tz Europe/Chisinau");
        Assert.Equal(0, runCode);
        Assert.Contains("Orders", run);
        Assert.Contains("12", run);
        Assert.Contains("2026-12-11", run);
        var (_, json) = await Run(h, "reports run sales --json");
        Assert.Contains("\"status\": \"completed\"", json);
        Assert.Equal(2, (await h.GetAsync($"{Api}/sales/runs", Admin)).Body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Export_AnswersALinkThatDownloads()
    {
        await using var h = await StartAsync(o => o.PublicBaseUrl = "https://reports.example.com");
        var (code, text) = await Run(h, "reports export sales --format csv");
        Assert.Equal(0, code);
        Assert.Contains("https://reports.example.com/api/qd/reports/files/", text);
        var url = text.Split(' ', '\n', '\r').First(w => w.StartsWith("https://reports.example.com/"));
        var file = await h.SendAsync(HttpMethod.Get, url["https://reports.example.com".Length..]);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Contains("2026-12-11", await file.Content.ReadAsStringAsync());
        var (bad, error) = await Run(h, "reports export sales --format xlsx");
        Assert.Equal(1, bad);
        Assert.Contains("Error:", error);
        Assert.Contains("xlsx", error);
    }

    [Fact]
    public async Task RunsAndSchedules_AreListed_AndAScheduleRunsFromTheTerminal()
    {
        await using var h = await StartAsync();
        await Run(h, "reports run sales");
        var (_, runs) = await Run(h, "reports runs sales");
        Assert.Contains("manual", runs);
        var (_, none) = await Run(h, "reports schedules sales");
        Assert.Contains("No schedules", none);
        var (_, created) = await h.PostAsync($"{Api}/sales/schedules", new { name = "Daily", cron = "0 8 * * *", timeZone = "UTC", formats = new[] { "csv" } }, Admin);
        var id = created.GetProperty("id").GetString();
        var (_, schedules) = await Run(h, "reports schedules sales");
        Assert.Contains("Daily", schedules);
        var (code, ran) = await Run(h, $"reports schedule run sales {id}");
        Assert.Equal(0, code);
        Assert.Contains("completed", ran);
    }

    [Fact]
    public async Task AnErrorIsOneLine_AndPermissionsAreTheApis()
    {
        await using var h = await StartAsync();
        var (code, text) = await Run(h, "reports show ghost");
        Assert.Equal(1, code);
        Assert.Contains("Error: the report \"ghost\" does not exist", text);
        Assert.Equal(1, (await Run(h, "reports run sales --param nokey")).ExitCode);
    }

    private static McpToolContext Context(ReportsTestHost h, string permissions) =>
        new(new QdPrincipal("u", "mcp-user", permissions.Split(',')), h.Inner.Host.Services);

    [Fact]
    public async Task TheMcpTools_ListGetRunAndExport()
    {
        await using var h = await StartAsync(o => o.PublicBaseUrl = "https://reports.example.com");
        var provider = h.Inner.Host.Services.GetServices<IMcpToolProvider>().OfType<ReportsMcpToolProvider>().Single();
        var context = Context(h, All);
        // the authoring and schedule tools are in ReportsMcpTests
        var tools = (await provider.GetToolsAsync(context, CancellationToken.None)).Where(t => t.Name is "reports_export" or "reports_get" or "reports_list" or "reports_run").ToList();
        Assert.Equal(["reports_export", "reports_get", "reports_list", "reports_run"], tools.Select(t => t.Name).Order().ToArray());
        Assert.All(tools, t => Assert.True(t.Annotations?.ReadOnlyHint));
        McpToolDefinition Tool(string name) => tools.Single(t => t.Name == name);

        var list = await Tool("reports_list").CallAsync(new JsonObject { ["q"] = "sales" }, context, CancellationToken.None);
        Assert.False(list.IsError);
        Assert.Contains("sales: Sales [Sales]", list.Text);
        var get = await Tool("reports_get").CallAsync(new JsonObject { ["id"] = "sales" }, context, CancellationToken.None);
        Assert.Equal("Sales", get.Structured!["title"]!.GetValue<string>());
        var run = await Tool("reports_run").CallAsync(new JsonObject { ["id"] = "sales", ["params"] = new JsonObject { ["range"] = "last-30-days" } }, context, CancellationToken.None);
        Assert.Equal("completed", run.Structured!["status"]!.GetValue<string>());
        Assert.Equal(3, run.Structured["datasets"]!["d"]!["rowCount"]!.GetValue<int>());
        Assert.Equal(3, run.Structured["datasets"]!["d"]!["rows"]!.AsArray().Count);
        var export = await Tool("reports_export").CallAsync(new JsonObject { ["id"] = "sales", ["format"] = "csv" }, context, CancellationToken.None);
        Assert.StartsWith("https://reports.example.com/api/qd/reports/files/", export.Structured!["url"]!.GetValue<string>());
        var bad = await Tool("reports_run").CallAsync(new JsonObject { ["id"] = "ghost" }, context, CancellationToken.None);
        Assert.True(bad.IsError);
        var denied = await Tool("reports_run").CallAsync(new JsonObject { ["id"] = "sales" }, Context(h, "reports:read"), CancellationToken.None);
        Assert.True(denied.IsError);
        Assert.Contains("reports:run", denied.Text);
    }

    [Fact]
    public async Task TheAuditReport_CountsActionsPerUserAndDay()
    {
        await using var h = await StartAsync();
        var audit = h.Inner.Host.Services.GetRequiredService<IAuditStore>();
        long At(int day) => new DateTimeOffset(2026, 12, day, 9, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        foreach (var (day, user) in new[] { (10, "ana"), (10, "ana"), (10, "bob"), (12, "ana") })
            await audit.LogAsync(new AuditEntry { Id = Guid.NewGuid().ToString("N"), Timestamp = At(day), Event = "x", Username = user, Actor = user });
        var denied = await h.PostAsync($"{Api}/audit.actions-per-user/run", null, "r;reports:read,reports:run");
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
        var (status, run) = await h.PostAsync($"{Api}/audit.actions-per-user/run", new { @params = new { range = new { from = "2026-12-01T00:00:00.000Z", to = "2026-12-14T00:00:00.000Z" } } }, $"a;{All},audit:read");
        Assert.Equal(HttpStatusCode.OK, status);
        var rows = run.GetProperty("datasets").GetProperty("actions").GetProperty("rows").EnumerateArray().Select(r => $"{r[0].GetString()}/{r[1].GetString()}/{r[2].GetInt32()}").ToArray();
        Assert.Equal(["2026-12-10/ana/2", "2026-12-10/bob/1", "2026-12-12/ana/1"], rows);
        Assert.Equal(4, run.GetProperty("stats").GetProperty("total").GetProperty("value").GetDouble());
    }

    [Fact]
    public async Task TheJobsReports_AreOnlyForJobsReaders_AndRun()
    {
        await using var h = await StartAsync();
        var (_, ids) = await h.GetAsync($"{Api}?q=jobs.&size=100", $"j;{All},jobs:read");
        Assert.Equal(["jobs.failed-by-job", "jobs.runs-by-outcome"], ids.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).Order().ToArray());
        Assert.Equal(0, (await h.GetAsync($"{Api}?q=jobs.", "r;reports:read")).Body.GetProperty("total").GetInt32());
        var (status, run) = await h.PostAsync($"{Api}/jobs.runs-by-outcome/run", null, $"j;{All},jobs:read");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("completed", run.GetProperty("status").GetString());
    }
}
