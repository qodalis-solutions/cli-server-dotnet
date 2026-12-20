using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Plugin.Reports;
using static Qodalis.Cli.Tests.ReportsTestHost;

namespace Qodalis.Cli.Tests;

/// <summary>The reports plugin's admin API: reports, permissions, runs, exports, signed links, providers and favorites.</summary>
public sealed class ReportsPluginTests
{
    private const string Reader = "reader;reports:read";
    private const string Runner = "runner;reports:read,reports:run";
    private const string Writer = "writer;reports:read,reports:run,reports:write";

    private const string UiReport = """
    {"id":"adhoc","title":"Ad hoc","parameters":[],"datasets":[{"id":"d","source":{"provider":"code","source":"app.stats"},"columns":[{"key":"day","type":"date"},{"key":"n","type":"integer"}]}],"blocks":[{"id":"t","type":"table","dataset":"d"}]}
    """;

    [Fact]
    public async Task TheListShowsCodeReports_AndFiltersByQuery()
    {
        await using var h = await StartAsync();
        var (status, list) = await h.GetAsync($"{Api}?q=sales");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        var item = list.GetProperty("items")[0];
        Assert.Equal("sales", item.GetProperty("id").GetString());
        Assert.Equal("code", item.GetProperty("origin").GetString());
        Assert.Equal(0, (await h.GetAsync($"{Api}?q=nothing-like-this")).Body.GetProperty("total").GetInt32());
        // the jobs and audit plugins ship their own reports
        Assert.Equal(["Audit", "Jobs", "Sales"], (await h.GetAsync($"{Api}/categories")).Body.EnumerateArray().Select(c => c.GetString()).ToArray());
        var (_, report) = await h.GetAsync($"{Api}/sales");
        Assert.Equal("Sales", report.GetProperty("title").GetString());
        Assert.Equal("code", report.GetProperty("datasets")[0].GetProperty("source").GetProperty("provider").GetString());
        Assert.Equal("not_found", Code((await h.GetAsync($"{Api}/missing")).Body));
        var (nf, body) = await h.GetAsync($"{Api}/sales/no-such-route/at-all");
        Assert.Equal(HttpStatusCode.NotFound, nf);
        Assert.Equal("not_found", Code(body));
    }

    [Fact]
    public async Task Permissions_EachActionNeedsItsOwn_AndARequiredPermissionHidesTheReport()
    {
        await using var h = await StartAsync(o => o.AddReport(Def(SalesJson.Replace("\"id\":\"sales\"", "\"id\":\"secret\"").Replace("\"category\":\"Sales\"", "\"category\":\"Secret\",\"requiredPermission\":\"finance:read\""))));
        Assert.Equal(1, (await h.GetAsync(Api, Reader)).Body.GetProperty("total").GetInt32());
        Assert.Equal(2, (await h.GetAsync(Api, $"u;{All},finance:read")).Body.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await h.GetAsync($"{Api}/secret", Reader)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostAsync($"{Api}/sales/run", null, Reader)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync($"{Api}/sales/run", null, Runner)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.PostAsync(Api, UiReport, Runner)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.GetAsync($"{Api}/sales/schedules", Runner)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.GetAsync($"{Api}/sources", Reader)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.GetAsync(Api, "nobody;")).Status);
    }

    [Fact]
    public async Task ACodeSource_NeedsAdmin_ToWriteAReport_ButNotToRunOne()
    {
        await using var h = await StartAsync();
        var (status, denied) = await h.PostAsync(Api, UiReport, Writer);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("source_forbidden", Code(denied));
        var (created, report) = await h.PostAsync(Api, UiReport, Admin);
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal(1, report.GetProperty("version").GetInt32());
        Assert.Equal("ui", report.GetProperty("origin").GetString());
        // a writer without admin may run it
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync($"{Api}/adhoc/run", null, Writer)).Status);
        Assert.Equal("id_taken", Code((await h.PostAsync(Api, UiReport, Admin)).Body));
    }

    [Fact]
    public async Task Update_NeedsTheCurrentVersion_AndCodeReportsAreReadOnly()
    {
        await using var h = await StartAsync();
        await h.PostAsync(Api, UiReport, Admin);
        var edited = UiReport.Replace("Ad hoc", "Ad hoc two");
        var (stale, error) = await h.PutAsync($"{Api}/adhoc", JsonDocument.Parse(edited.Replace("{\"id\"", "{\"version\":5,\"id\"")).RootElement, Admin);
        Assert.Equal(HttpStatusCode.Conflict, stale);
        Assert.Equal("stale_version", Code(error));
        var (ok, updated) = await h.PutAsync($"{Api}/adhoc", JsonDocument.Parse(edited.Replace("{\"id\"", "{\"version\":1,\"id\"")).RootElement, Admin);
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal(2, updated.GetProperty("version").GetInt32());
        Assert.Equal("code_report", Code((await h.PutAsync($"{Api}/sales", JsonDocument.Parse(SalesJson).RootElement, Admin)).Body));
        Assert.Equal("code_report", Code((await h.DeleteAsync($"{Api}/sales", Admin)).Body));
        Assert.Equal(HttpStatusCode.NoContent, (await h.DeleteAsync($"{Api}/adhoc", Admin)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Api}/adhoc", Admin)).Status);
    }

    [Fact]
    public async Task Duplicate_Import_AndTheDefinitionDownload()
    {
        await using var h = await StartAsync();
        var (_, copy) = await h.PostAsync($"{Api}/sales/duplicate", null, Admin);
        Assert.Equal("sales-copy", copy.GetProperty("id").GetString());
        Assert.Equal("sales-copy2", (await h.PostAsync($"{Api}/sales/duplicate", null, Admin)).Body.GetProperty("id").GetString());
        var response = await h.SendAsync(HttpMethod.Get, $"{Api}/sales-copy/definition", null, Admin);
        Assert.Contains("filename=\"sales-copy.json\"", response.Content.Headers.ContentDisposition!.ToString());
        var definition = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var (status, _) = await h.PostAsync($"{Api}/import", new { definition }, Admin);
        Assert.Equal(HttpStatusCode.Conflict, status);
        var (over, imported) = await h.PostAsync($"{Api}/import", new { definition, overwrite = true }, Admin);
        Assert.Equal(HttpStatusCode.Created, over);
        Assert.Equal(2, imported.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task Run_ComputesStats_StoresTheRunWithoutRows_AndListsIt()
    {
        await using var h = await StartAsync();
        var (status, run) = await h.PostAsync($"{Api}/sales/run");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("completed", run.GetProperty("status").GetString());
        Assert.Equal(12, run.GetProperty("stats").GetProperty("total").GetProperty("value").GetDouble());
        Assert.Equal(3, run.GetProperty("datasets").GetProperty("d").GetProperty("rowCount").GetInt32());
        var id = run.GetProperty("id").GetString();
        var (_, runs) = await h.GetAsync($"{Api}/sales/runs");
        Assert.Equal(1, runs.GetProperty("total").GetInt32());
        var (_, stored) = await h.GetAsync($"{Api}/sales/runs/{id}");
        Assert.False(stored.GetProperty("rowsKept").GetBoolean());
        Assert.Equal(0, stored.GetProperty("datasets").GetProperty("d").GetProperty("rows").GetArrayLength());
        // not kept: the stored run cannot be exported
        Assert.Equal("not_found", Code((await h.GetAsync($"{Api}/sales/runs/{id}/export?format=csv")).Body));
        Assert.Equal("not_found", Code((await h.GetAsync($"{Api}/sales/runs/nope")).Body));
    }

    [Fact]
    public async Task Export_AnswersTheFile_WithBothFilenames_AndKeepsTheRun()
    {
        await using var h = await StartAsync();
        var response = await h.SendAsync(HttpMethod.Get, $"{Api}/sales/export?format=csv");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var disposition = response.Content.Headers.ContentDisposition!.ToString();
        Assert.Contains("attachment; filename=\"sales-2026-12-14-1000.csv\"", disposition);
        Assert.Contains("filename*=UTF-8''sales-2026-12-14-1000.csv", disposition);
        Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
        var csv = await response.Content.ReadAsStringAsync();
        Assert.Contains("2026-12-11", csv);
        var (_, runs) = await h.GetAsync($"{Api}/sales/runs");
        var run = runs.GetProperty("items")[0];
        Assert.Equal("export", run.GetProperty("trigger").GetString());
        // a stored run with its rows exports again (cached) and links
        var runId = run.GetProperty("id").GetString();
        var again = await h.SendAsync(HttpMethod.Get, $"{Api}/sales/runs/{runId}/export?format=csv");
        Assert.Equal(csv, await again.Content.ReadAsStringAsync());
        Assert.Equal("format_unavailable", Code((await h.GetAsync($"{Api}/sales/export?format=xlsx")).Body));
        Assert.Equal("invalid_parameter", Code((await h.GetAsync($"{Api}/sales/export?format=csv&params=%5B1%5D")).Body));
    }

    [Fact]
    public async Task ASignedLink_DownloadsWithoutSignIn_AndBadOrExpiredOnesAreRefused()
    {
        await using var h = await StartAsync();
        await h.SendAsync(HttpMethod.Get, $"{Api}/sales/export?format=json");
        var runId = (await h.GetAsync($"{Api}/sales/runs")).Body.GetProperty("items")[0].GetProperty("id").GetString();
        var (status, link) = await h.PostAsync($"{Api}/sales/runs/{runId}/link", new { format = "json", expiresInHours = 2 });
        Assert.Equal(HttpStatusCode.Created, status);
        var url = link.GetProperty("url").GetString()!;
        // absolute, from the request when no PublicBaseUrl is set; the default port is dropped
        Assert.StartsWith("http://localhost/api/qcli/reports/files/", url);
        Assert.Equal("2026-12-14T12:00:00.000Z", link.GetProperty("expiresAt").GetString());
        var token = url[(url.LastIndexOf('/') + 1)..];
        var file = await h.SendAsync(HttpMethod.Get, $"/api/qcli/reports/files/{token}", null, "nobody;");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Contains("\"sales\"", await file.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await h.SendAsync(HttpMethod.Get, $"/api/qcli/reports/files/{token}x")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.SendAsync(HttpMethod.Get, "/api/qcli/reports/files/garbage")).StatusCode);
        h.Time.Advance(TimeSpan.FromHours(3));
        var (expired, body) = await h.GetAsync($"/api/qcli/reports/files/{token}");
        Assert.Equal(HttpStatusCode.Gone, expired);
        Assert.Equal("link_expired", Code(body));
        Assert.Equal("invalid_parameter", Code((await h.PostAsync($"{Api}/sales/runs/{runId}/link", new { format = "json", expiresInHours = 100000 })).Body));
    }

    [Fact]
    public async Task APublicBaseUrl_StartsEveryLink()
    {
        await using var h = await StartAsync(o => o.PublicBaseUrl = "https://reports.example.com/");
        await h.SendAsync(HttpMethod.Get, $"{Api}/sales/export?format=csv");
        var runId = (await h.GetAsync($"{Api}/sales/runs")).Body.GetProperty("items")[0].GetProperty("id").GetString();
        var (_, link) = await h.PostAsync($"{Api}/sales/runs/{runId}/link", new { format = "csv" });
        Assert.StartsWith("https://reports.example.com/api/qcli/reports/files/", link.GetProperty("url").GetString());
    }

    [Fact]
    public async Task Favorites_ArePerUser()
    {
        await using var h = await StartAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await h.JsonAsync(HttpMethod.Put, $"{Api}/sales/favorite", null, Reader)).Status);
        Assert.True((await h.GetAsync(Api, Reader)).Body.GetProperty("items")[0].GetProperty("favorite").GetBoolean());
        Assert.False((await h.GetAsync(Api, Runner)).Body.GetProperty("items")[0].GetProperty("favorite").GetBoolean());
        Assert.Equal(1, (await h.GetAsync($"{Api}?favorite=true", Reader)).Body.GetProperty("total").GetInt32());
        await h.DeleteAsync($"{Api}/sales/favorite", Reader);
        Assert.Equal(0, (await h.GetAsync($"{Api}?favorite=true", Reader)).Body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task TheActionsAreAudited()
    {
        await using var h = await StartAsync();
        await h.PostAsync(Api, UiReport, Admin);
        await h.SendAsync(HttpMethod.Get, $"{Api}/sales/export?format=csv", null, Admin);
        var store = h.Inner.Host.Services.GetRequiredService<Qodalis.Cli.Abstractions.Audit.IAuditStore>();
        var events = (await store.GetEntriesAsync()).Select(e => e.Event).ToList();
        Assert.Contains("reports.report.create", events);
        Assert.Contains("reports.export", events);
    }

    [Fact]
    public async Task Capabilities_ListTheFormats_AndWhatTheServerCanDo()
    {
        await using var h = await StartAsync();
        var (_, caps) = await h.GetAsync("/api/v1/qcli/capabilities");
        var reports = caps.GetProperty("reports");
        Assert.Equal(["csv", "json", "html", "svg"], reports.GetProperty("formats").EnumerateArray().Select(f => f.GetProperty("format").GetString()!).ToArray());
        Assert.True(reports.GetProperty("schedules").GetBoolean());
        Assert.Contains("messaging", reports.GetProperty("delivery").EnumerateArray().Select(d => d.GetString()));
        await using var bare = await StartAsync(jobs: false);
        Assert.False((await bare.GetAsync("/api/v1/qcli/capabilities")).Body.GetProperty("reports").GetProperty("schedules").GetBoolean());
    }

    [Fact]
    public async Task Retention_DeletesOldRunsAndTheirFiles()
    {
        await using var h = await StartAsync();
        await h.SendAsync(HttpMethod.Get, $"{Api}/sales/export?format=csv");
        var runId = (await h.GetAsync($"{Api}/sales/runs")).Body.GetProperty("items")[0].GetProperty("id").GetString()!;
        Assert.True(Directory.Exists(Path.Combine(h.FilesDir, runId)));
        Assert.Equal(0, await h.Service.CleanupAsync());
        h.Time.Advance(TimeSpan.FromDays(31));
        Assert.Equal(1, await h.Service.CleanupAsync());
        Assert.False(Directory.Exists(Path.Combine(h.FilesDir, runId)));
        Assert.Equal(0, (await h.GetAsync($"{Api}/sales/runs")).Body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task UnknownDefinitionProperties_AreKept_AndRoundTripThroughTheDefinitionRoute()
    {
        await using var h = await StartAsync();
        const string json = """
        {"id":"extra","title":"Extra","x-note":"kept","owner":{"team":"ops"},
         "parameters":[{"key":"n","label":"N","type":"number","hint":"ten"}],
         "datasets":[{"id":"d","source":{"provider":"code","source":"app.stats","tag":"s"},"cache":60,"columns":[{"key":"day","type":"date","unit":"d"}]}],
         "blocks":[{"id":"t","type":"table","dataset":"d","accent":"blue"}]}
        """;
        var (status, _) = await h.PostAsync($"{Api}/import", new { definition = JsonDocument.Parse(json).RootElement }, Admin);
        Assert.Equal(HttpStatusCode.Created, status);
        var (_, def) = await h.GetAsync($"{Api}/extra/definition", Admin);
        Assert.Equal("kept", def.GetProperty("x-note").GetString());
        Assert.Equal("ops", def.GetProperty("owner").GetProperty("team").GetString());
        Assert.Equal("ten", def.GetProperty("parameters")[0].GetProperty("hint").GetString());
        var dataset = def.GetProperty("datasets")[0];
        Assert.Equal(60, dataset.GetProperty("cache").GetInt32());
        Assert.Equal("s", dataset.GetProperty("source").GetProperty("tag").GetString());
        Assert.Equal("d", dataset.GetProperty("columns")[0].GetProperty("unit").GetString());
        Assert.Equal("blue", def.GetProperty("blocks")[0].GetProperty("accent").GetString());
        // it round-trips: what the route answers imports again unchanged
        var (again, _) = await h.PostAsync($"{Api}/import", new { definition = def, overwrite = true }, Admin);
        Assert.Equal(HttpStatusCode.Created, again);
        Assert.Equal("kept", (await h.GetAsync($"{Api}/extra/definition", Admin)).Body.GetProperty("x-note").GetString());
    }

    [Fact]
    public async Task TheIdRuns_IsReserved_ItIsAPathOfTheReportsApi()
    {
        await using var h = await StartAsync();
        var def = SalesJson.Replace("\"id\":\"sales\"", "\"id\":\"runs\"");
        var (status, body) = await h.PostAsync(Api, JsonDocument.Parse(def).RootElement, Admin);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("id", body.GetProperty("path").GetString());
    }
}
