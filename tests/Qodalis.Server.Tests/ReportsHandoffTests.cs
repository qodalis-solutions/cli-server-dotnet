using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using static Qodalis.Server.Tests.ReportsTestHost;

namespace Qodalis.Server.Tests;

/// <summary>
/// Work handed to the worker (contract section 18): an API process (<c>Background = false</c>, no pdf exporter) and a worker (a fake pdf
/// exporter) on one store and one files directory.
/// </summary>
public sealed class ReportsHandoffTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 19, 10, 30, 0, TimeSpan.Zero);

    private sealed class FakePdf : IReportExporter
    {
        public string Format => "pdf";
        public string Title => "PDF";
        public string ContentType => "application/pdf";
        public string Extension => "pdf";
        public Task<byte[]> ExportAsync(ReportRun run, ReportDefinition definition, ReportExportOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult(System.Text.Encoding.UTF8.GetBytes($"%PDF-1.4 fake {run.ReportTitle}"));
    }

    private sealed class BlockingPdf : IReportExporter
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Format => "pdf";
        public string Title => "PDF";
        public string ContentType => "application/pdf";
        public string Extension => "pdf";
        public async Task<byte[]> ExportAsync(ReportRun run, ReportDefinition definition, ReportExportOptions options, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task;
            return System.Text.Encoding.UTF8.GetBytes($"%PDF-1.4 slow {run.ReportTitle}");
        }
    }

    private sealed class Split : IAsyncDisposable
    {
        public required ReportsTestHost Api { get; init; }
        public required ReportsTestHost Worker { get; init; }
        public required string Files { get; init; }
        public int ApiQueries;
        public int WorkerQueries;

        public Task<(HttpStatusCode Status, JsonElement Body)> A(HttpMethod m, string path, object? body = null) => Api.JsonAsync(m, $"{Api_}{path}", body, Admin);
        public Task<(HttpStatusCode Status, JsonElement Body)> Get(string path) => A(HttpMethod.Get, path);
        public Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, object? body = null) => A(HttpMethod.Post, path, body ?? new { });
        private const string Api_ = ReportsTestHost.Api;

        public static async Task<Split> StartAsync(bool apiJobs = true, int workerPoll = 0, string? workerFiles = null, bool workerPdf = true, IReportExporter? workerExporter = null)
        {
            var files = Path.Combine(Path.GetTempPath(), $"qd-reports-shared-{Guid.NewGuid():N}");
            var store = new InMemoryReportsStore();
            Split? split = null;
            void Share(QdBuilder c)
            {
                c.Services.RemoveAll<IReportsStore>();
                c.Services.AddSingleton<IReportsStore>(store);
            }
            var worker = await ReportsTestHost.StartAsync(o =>
            {
                o.FilesDir = workerFiles ?? files;
                o.WorkPollMilliseconds = workerPoll;
                o.WaitPollMilliseconds = 10;
                if (workerPdf) o.AddExporter(workerExporter ?? new FakePdf());
                o.AddDataSource("app.stats", (p, ctx) =>
                {
                    Interlocked.Increment(ref split!.WorkerQueries);
                    return Task.FromResult(Stats(("2026-12-10", 3), ("2026-12-11", 4), ("2026-12-12", 5)));
                });
            }, qd: Share);
            var api = await ReportsTestHost.StartAsync(o =>
            {
                o.FilesDir = files;
                o.Background = false;
                o.WorkPollMilliseconds = 0;
                o.WaitPollMilliseconds = 10;
                o.AddDataSource("app.stats", (p, ctx) =>
                {
                    Interlocked.Increment(ref split!.ApiQueries);
                    return Task.FromResult(Stats(("2026-12-10", 3), ("2026-12-11", 4), ("2026-12-12", 5)));
                });
            }, jobs: apiJobs, qd: Share);
            split = new Split { Api = api, Worker = worker, Files = files };
            worker.Time.SetUtcNow(Noon);
            api.Time.SetUtcNow(Noon);
            // the heartbeat each wrote at start used the real clock of the test host: write it again at the test's time, and let the API read it
            await worker.Service.HeartbeatAsync();
            await api.Service.LiveWorkerFormatsAsync();
            return split;
        }

        public async ValueTask DisposeAsync()
        {
            await Api.DisposeAsync();
            await Worker.DisposeAsync();
            try
            {
                if (Directory.Exists(Files)) Directory.Delete(Files, true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static async Task<JsonElement> UntilAsync(Split s, string runId, params string[] statuses)
    {
        for (var i = 0; i < 400; i++)
        {
            var (_, body) = await s.Get($"/runs/{runId}");
            if (statuses.Contains(body.GetProperty("status").GetString())) return body;
            await Task.Delay(25);
        }
        throw new TimeoutException($"run {runId} never reached {string.Join("|", statuses)}");
    }

    private static string PathOf(JsonElement file) => new Uri(file.GetProperty("url").GetString()!, UriKind.RelativeOrAbsolute) is { IsAbsoluteUri: true } u ? u.AbsolutePath : file.GetProperty("url").GetString()!;

    private static object Sched(string[]? formats = null) => new { name = "Weekly", cron = "0 9 * * 1", timeZone = "UTC", formats = formats ?? ["csv"], @params = new { range = "last-7-days" } };

    // ------------------------------------------------------------ exports

    [Fact]
    public async Task APdfExport_QueuesInTheApi_TheWorkerWritesTheFile_TheRunIsDoneWithAWorkingLink()
    {
        await using var s = await Split.StartAsync();
        var events = new List<(string Type, JsonElement Data)>();
        s.Worker.Inner.Host.Services.GetRequiredService<IQdEventBus>().Subscribe("reports:*", (e, _) =>
        {
            events.Add((e.Type, JsonSerializer.SerializeToElement(e.Data, ReportsJson.Options)));
            return Task.CompletedTask;
        });
        var (status, queued) = await s.Get("/sales/export?format=pdf");
        Assert.Equal(HttpStatusCode.Accepted, status);
        var runId = queued.GetProperty("runId").GetString()!;
        Assert.Equal(("sales", "queued", "pdf"), (queued.GetProperty("reportId").GetString(), queued.GetProperty("status").GetString(), queued.GetProperty("format").GetString()));
        var first = (await s.Get($"/runs/{runId}")).Body;
        Assert.Equal(("export", "queued", "pdf"), (first.GetProperty("kind").GetString(), first.GetProperty("status").GetString(), first.GetProperty("format").GetString()));
        // the API does not take work
        Assert.Equal(0, await s.Api.Service.ProcessWorkAsync());
        Assert.Equal(0, s.ApiQueries);

        Assert.Equal(1, await s.Worker.Service.ProcessWorkAsync());
        Assert.Equal(1, s.WorkerQueries);
        var done = (await s.Get($"/runs/{runId}")).Body;
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.Equal("sales-2026-12-19-1030.pdf", done.GetProperty("file").GetProperty("name").GetString());
        var file = await s.Api.SendAsync(HttpMethod.Get, PathOf(done.GetProperty("file")));
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Contains("application/pdf", file.Content.Headers.ContentType!.ToString());
        Assert.Equal("%PDF-1.4 fake Sales", await file.Content.ReadAsStringAsync());
        var ready = Assert.Single(events, e => e.Type == "reports:export-ready").Data;
        Assert.Equal((runId, "pdf"), (ready.GetProperty("runId").GetString(), ready.GetProperty("format").GetString()));

        // the run is stored with its rows and file (trigger export), like any export
        var run = (await s.Get($"/sales/runs/{runId}")).Body;
        Assert.Equal(("export", "completed", true), (run.GetProperty("trigger").GetString(), run.GetProperty("status").GetString(), run.GetProperty("rowsKept").GetBoolean()));
        Assert.Equal(["pdf"], run.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("format").GetString()).ToArray());
        Assert.Equal(HttpStatusCode.Created, (await s.Post($"/sales/runs/{runId}/link", new { format = "pdf" })).Status);
        // asking again is served from the run's file
        var again = await s.Api.SendAsync(HttpMethod.Get, $"{ReportsTestHost.Api}/sales/runs/{runId}/export?format=pdf", null, Admin);
        Assert.Equal(("application/pdf", HttpStatusCode.OK), (again.Content.Headers.ContentType!.MediaType, again.StatusCode));
    }

    [Fact]
    public async Task AHandedExport_IsRunningWhileItsFileIsMade_DoneOnlyOnceTheFileExists()
    {
        var slow = new BlockingPdf();
        await using var s = await Split.StartAsync(workerExporter: slow);
        // a fresh run
        var runId = (await s.Get("/sales/export?format=pdf")).Body.GetProperty("runId").GetString()!;
        var work = s.Worker.Service.ProcessWorkAsync();
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // the rows are stored, the file is not: the poll must not say done (nor file_unavailable)
        Assert.Equal("running", (await s.Get($"/runs/{runId}")).Body.GetProperty("status").GetString());
        slow.Release.SetResult();
        await work;
        var done = (await s.Get($"/runs/{runId}")).Body;
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.Equal("pdf", done.GetProperty("file").GetProperty("format").GetString());
        var (_, run) = await s.Get($"/sales/runs/{runId}");
        Assert.Equal("completed", run.GetProperty("status").GetString());

        // the export of a stored run
        var slow2 = new BlockingPdf();
        await using var s2 = await Split.StartAsync(workerExporter: slow2);
        await s2.Api.SendAsync(HttpMethod.Get, $"{ReportsTestHost.Api}/sales/export?format=csv", null, Admin);
        var src2 = (await s2.Get("/sales/runs")).Body.GetProperty("items")[0].GetProperty("id").GetString()!;
        var queued = (await s2.Get($"/sales/runs/{src2}/export?format=pdf")).Body.GetProperty("runId").GetString()!;
        var work2 = s2.Worker.Service.ProcessWorkAsync();
        await slow2.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("running", (await s2.Get($"/runs/{queued}")).Body.GetProperty("status").GetString());
        slow2.Release.SetResult();
        await work2;
        Assert.Equal("done", (await s2.Get($"/runs/{queued}")).Body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task PostExport_TakesTheRequestAsABody_AndChecksTheParamsFirst()
    {
        await using var s = await Split.StartAsync();
        var (status, queued) = await s.Post("/sales/export", new { format = "pdf", @params = new { range = "last-7-days" } });
        Assert.Equal((HttpStatusCode.Accepted, "queued"), (status, queued.GetProperty("status").GetString()));
        await s.Worker.Service.ProcessWorkAsync();
        Assert.Equal("done", (await s.Get($"/runs/{queued.GetProperty("runId").GetString()}")).Body.GetProperty("status").GetString());
        Assert.Equal("invalid_parameter", Code((await s.Post("/sales/export", new { format = "pdf", @params = new { range = "someday" } })).Body));
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Post("/sales/export", "{\"format\":\"pdf\",\"params\":[]}")).Status);
        // a format both have is not queued
        var csv = await s.Api.SendAsync(HttpMethod.Post, $"{ReportsTestHost.Api}/sales/export", new { format = "csv" }, Admin);
        Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
    }

    [Fact]
    public async Task AStoredRunExportedInAWorkerOnlyFormat_ReusesItsRows()
    {
        await using var s = await Split.StartAsync();
        await s.Api.SendAsync(HttpMethod.Get, $"{ReportsTestHost.Api}/sales/export?format=csv", null, Admin);
        var source = (await s.Get("/sales/runs")).Body.GetProperty("items")[0].GetProperty("id").GetString()!;
        var queued = await s.Get($"/sales/runs/{source}/export?format=pdf");
        Assert.Equal(HttpStatusCode.Accepted, queued.Status);
        var before = s.WorkerQueries;
        await s.Worker.Service.ProcessWorkAsync();
        Assert.Equal(before, s.WorkerQueries);
        var done = (await s.Get($"/runs/{queued.Body.GetProperty("runId").GetString()}")).Body;
        Assert.Equal(("done", "pdf"), (done.GetProperty("status").GetString(), done.GetProperty("file").GetProperty("format").GetString()));
        // a run without rows cannot be exported by a worker either
        await s.Post("/sales/run", new { @params = new { } });
        var light = (await s.Get("/sales/runs")).Body.GetProperty("items").EnumerateArray().First(r => r.GetProperty("trigger").GetString() == "manual").GetProperty("id").GetString();
        Assert.Equal("not_found", Code((await s.Get($"/sales/runs/{light}/export?format=pdf")).Body));
    }

    [Fact]
    public async Task WithoutAWorkerThatHasTheFormat_400SaysSo_AlsoWhenTheWorkerStoppedOrItsHeartbeatIsOld()
    {
        await using var s = await Split.StartAsync();
        var dead = await s.Get("/sales/export?format=xlsx");
        Assert.Equal((HttpStatusCode.BadRequest, "format_unavailable", "the format \"xlsx\" is not available here and no worker that can make it is running"), (dead.Status, Code(dead.Body), dead.Body.GetProperty("error").GetString()));
        // the API's clock is four minutes ahead of the heartbeat
        s.Api.Time.SetUtcNow(Noon.AddSeconds(270));
        Assert.Contains("no worker", (await s.Get("/sales/export?format=pdf")).Body.GetProperty("error").GetString());
        s.Api.Time.SetUtcNow(Noon);
        Assert.Equal(HttpStatusCode.Accepted, (await s.Get("/sales/export?format=pdf")).Status);
        await s.Worker.Service.Store.DeleteWorkerAsync(s.Worker.Service.WorkerId);
        Assert.Equal("format_unavailable", Code((await s.Get("/sales/export?format=pdf")).Body));
    }

    [Fact]
    public async Task WithoutTheJobsPlugin_NothingChanges_400WithTheOldMessage()
    {
        await using var s = await Split.StartAsync(apiJobs: false);
        var res = await s.Get("/sales/export?format=pdf");
        Assert.Equal((HttpStatusCode.BadRequest, "format_unavailable", "the format \"pdf\" is not available"), (res.Status, Code(res.Body), res.Body.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task AFailingRun_EndsFailedWithTheError_AndTellsTheUser()
    {
        await using var s = await Split.StartAsync();
        s.Worker.Service.Add(Def("""
        {"id":"broken","title":"Broken","datasets":[{"id":"d","source":{"provider":"code","source":"missing.source"}}],"blocks":[{"id":"t","type":"table","dataset":"d"}]}
        """));
        s.Api.Service.Add(Def("""
        {"id":"broken","title":"Broken","datasets":[{"id":"d","source":{"provider":"code","source":"missing.source"}}],"blocks":[{"id":"t","type":"table","dataset":"d"}]}
        """));
        var failures = new List<JsonElement>();
        s.Worker.Inner.Host.Services.GetRequiredService<IQdEventBus>().Subscribe("reports:export-failed", (e, _) =>
        {
            failures.Add(JsonSerializer.SerializeToElement(e.Data, ReportsJson.Options));
            return Task.CompletedTask;
        });
        var runId = (await s.Get("/broken/export?format=pdf")).Body.GetProperty("runId").GetString()!;
        await s.Worker.Service.ProcessWorkAsync();
        var status = (await s.Get($"/runs/{runId}")).Body;
        Assert.Equal("failed", status.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(status.GetProperty("error").GetProperty("message").GetString()));
        Assert.Equal(runId, Assert.Single(failures).GetProperty("runId").GetString());
    }

    [Fact]
    public async Task AWorkerWhoseFilesDirectoryIsNotTheApis_FailsTheStatusWithFileUnavailable()
    {
        var other = Path.Combine(Path.GetTempPath(), $"qd-reports-other-{Guid.NewGuid():N}");
        try
        {
            await using var s = await Split.StartAsync(workerFiles: other);
            var runId = (await s.Get("/sales/export?format=pdf")).Body.GetProperty("runId").GetString()!;
            await s.Worker.Service.ProcessWorkAsync();
            var status = (await s.Get($"/runs/{runId}")).Body;
            Assert.Equal(("failed", "file_unavailable"), (status.GetProperty("status").GetString(), Code(status.GetProperty("error"))));
        }
        finally
        {
            if (Directory.Exists(other)) Directory.Delete(other, true);
        }
    }

    // ------------------------------------------------------------ timeouts and the claim

    [Fact]
    public async Task ARunNobodyTakes_FailsAfterTenMinutes_AndAWorkerLeavesTheFormatsItLacksQueued()
    {
        await using var s = await Split.StartAsync();
        var queued = (await s.Get("/sales/export?format=pdf")).Body.GetProperty("runId").GetString()!;
        // a run for a format the worker lacks stays queued
        var row = (await s.Worker.Service.Store.GetRunAsync(queued))!;
        row.Summary.Work!.Format = "xlsx";
        await s.Worker.Service.Store.ReplaceRunAsync(row);
        Assert.Equal(0, await s.Worker.Service.ProcessWorkAsync());
        Assert.Equal("queued", (await s.Get($"/runs/{queued}")).Body.GetProperty("status").GetString());
        s.Worker.Time.SetUtcNow(Noon.AddMinutes(11));
        await s.Worker.Service.ProcessWorkAsync();
        var failed = (await s.Get($"/runs/{queued}")).Body;
        Assert.Equal(("failed", "no_worker"), (failed.GetProperty("status").GetString(), Code(failed.GetProperty("error"))));
    }

    [Fact]
    public async Task ARunningItemOfAWorkerThatStopped_BecomesInterrupted()
    {
        await using var s = await Split.StartAsync();
        var runId = (await s.Get("/sales/export?format=pdf")).Body.GetProperty("runId").GetString()!;
        Assert.True(await s.Worker.Service.Store.ClaimRunAsync(runId, "dead-worker"));
        Assert.Equal("running", (await s.Get($"/runs/{runId}")).Body.GetProperty("status").GetString());
        s.Worker.Time.SetUtcNow(Noon.AddMinutes(30));
        await s.Worker.Service.ProcessWorkAsync();
        var failed = (await s.Get($"/runs/{runId}")).Body;
        Assert.Equal(("failed", "interrupted"), (failed.GetProperty("status").GetString(), Code(failed.GetProperty("error"))));
    }

    [Fact]
    public async Task TwoWorkersNeverRunOneItem()
    {
        await using var s = await Split.StartAsync();
        var runId = (await s.Get("/sales/export?format=pdf")).Body.GetProperty("runId").GetString()!;
        var claims = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => s.Worker.Service.Store.ClaimRunAsync(runId, $"w{i}"))));
        Assert.Single(claims, c => c);
    }

    [Fact]
    public async Task TheStatusRoute_Answers404ForAnUnknownRun_AndNeedsTheReportsReadRight()
    {
        await using var s = await Split.StartAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await s.Get("/runs/nope")).Status);
        Assert.Equal("not_found", Code((await s.Get("/runs/00000000-0000-0000-0000-000000000000")).Body));
        var runId = (await s.Get("/sales/export?format=pdf")).Body.GetProperty("runId").GetString()!;
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Api.GetAsync($"{ReportsTestHost.Api}/runs/{runId}", "u;reports:run")).Status);
        Assert.Equal(HttpStatusCode.OK, (await s.Api.GetAsync($"{ReportsTestHost.Api}/runs/{runId}", "u;reports:read")).Status);
    }

    // ------------------------------------------------------------ run now

    [Fact]
    public async Task RunNow_TheApiQueuesIt_TheWorkerTriggersTheScheduleJob_WhichTakesTheRunId()
    {
        await using var s = await Split.StartAsync();
        var created = await s.Post("/sales/schedules", Sched(["csv", "pdf"]));
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var id = created.Body.GetProperty("id").GetString()!;
        await s.Worker.Service.SyncJobsAsync();

        var (status, res) = await s.Post($"/sales/schedules/{id}/run-now");
        Assert.Equal((HttpStatusCode.Accepted, true, $"reports:schedule:{id}"), (status, res.GetProperty("queued").GetBoolean(), res.GetProperty("job").GetString()));
        var runId = res.GetProperty("runId").GetString()!;
        Assert.Equal(("queued", "schedule"), ((await s.Get($"/runs/{runId}")).Body.GetProperty("status").GetString(), (await s.Get($"/runs/{runId}")).Body.GetProperty("kind").GetString()));
        Assert.Equal(0, s.ApiQueries);

        Assert.Equal(1, await s.Worker.Service.ProcessWorkAsync());
        var done = await UntilAsync(s, runId, "done", "failed");
        Assert.Equal(("done", "schedule"), (done.GetProperty("status").GetString(), done.GetProperty("kind").GetString()));
        var run = (await s.Get($"/sales/runs/{runId}")).Body;
        Assert.Equal(("schedule", "completed", true), (run.GetProperty("trigger").GetString(), run.GetProperty("status").GetString(), run.GetProperty("rowsKept").GetBoolean()));
        Assert.Equal(["csv", "pdf"], run.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("format").GetString()!).Order().ToArray());
        var schedule = (await s.Get("/sales/schedules")).Body[0];
        Assert.Equal((runId, "completed"), (schedule.GetProperty("lastRunId").GetString(), schedule.GetProperty("lastStatus").GetString()));
        Assert.Equal(0, s.ApiQueries);
    }

    [Fact]
    public async Task RunNow_ForAScheduleWhoseJobIsUnknownToTheWorker_RunsInline()
    {
        await using var s = await Split.StartAsync();
        var id = (await s.Post("/sales/schedules", Sched())).Body.GetProperty("id").GetString()!;
        // the worker has not loaded the schedule's job yet
        var runId = (await s.Post($"/sales/schedules/{id}/run-now")).Body.GetProperty("runId").GetString()!;
        await s.Worker.Service.ProcessWorkAsync();
        Assert.Equal("done", (await s.Get($"/runs/{runId}")).Body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task ABackgroundProcess_AnswersInline200WithEveryFormat_AndHandsOverOrSaysNoWorkerOtherwise()
    {
        await using var s = await Split.StartAsync();
        // the "worker" host runs the background work and has pdf: its own schedules run inline; a plain background host lacks pdf
        var inline = (await s.Worker.PostAsync($"{ReportsTestHost.Api}/sales/schedules", Sched(), Admin)).Body.GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await s.Worker.PostAsync($"{ReportsTestHost.Api}/sales/schedules/{inline}/run-now", null, Admin)).Status);
        var plain = await ReportsTestHost.StartAsync(o =>
        {
            o.WorkPollMilliseconds = 0;
            o.FilesDir = s.Files;
        }, qd: c =>
        {
            c.Services.RemoveAll<IReportsStore>();
            c.Services.AddSingleton(s.Worker.Store);
        });
        await using (plain)
        {
            plain.Time.SetUtcNow(Noon);
            var withPdf = (await plain.PostAsync($"{ReportsTestHost.Api}/sales/schedules", Sched(["pdf"]), Admin)).Body.GetProperty("id").GetString()!;
            await s.Worker.Service.HeartbeatAsync();
            var handed = await plain.PostAsync($"{ReportsTestHost.Api}/sales/schedules/{withPdf}/run-now", null, Admin);
            Assert.Equal((HttpStatusCode.Accepted, true), (handed.Status, handed.Body.GetProperty("queued").GetBoolean()));
            // a background process takes only the work it can do
            Assert.Equal(0, await plain.Service.ProcessWorkAsync());
            await s.Worker.Service.Store.DeleteWorkerAsync(s.Worker.Service.WorkerId);
            Assert.Equal("format_unavailable", Code((await plain.PostAsync($"{ReportsTestHost.Api}/sales/schedules/{withPdf}/run-now", null, Admin)).Body));
        }
    }

    // ------------------------------------------------------------ capabilities and entry points

    [Fact]
    public async Task Capabilities_ListTheLocalFormats_TheFormatsOnlyALiveWorkerHas_AndTheTimeout()
    {
        await using var s = await Split.StartAsync();
        JsonElement Caps(ReportsTestHost h) => JsonSerializer.SerializeToElement(h.Service.Capabilities()["reports"], ReportsJson.Options);
        var api = Caps(s.Api);
        Assert.DoesNotContain("pdf", api.GetProperty("formats").EnumerateArray().Select(f => f.GetProperty("format").GetString()));
        Assert.Equal(["pdf"], api.GetProperty("queuedFormats").EnumerateArray().Select(f => f.GetString()!).ToArray());
        Assert.Equal(60, api.GetProperty("timeoutSeconds").GetInt32());
        var own = Caps(s.Worker);
        Assert.Contains("pdf", own.GetProperty("formats").EnumerateArray().Select(f => f.GetProperty("format").GetString()));
        Assert.Equal(0, own.GetProperty("queuedFormats").GetArrayLength());
        s.Api.Time.SetUtcNow(Noon.AddSeconds(270));
        await s.Api.Service.LiveWorkerFormatsAsync();
        Assert.Equal(0, Caps(s.Api).GetProperty("queuedFormats").GetArrayLength());
        // the same through the capabilities endpoint
        var http = await s.Worker.GetAsync("/api/v1/qd/capabilities");
        Assert.Equal(60, http.Body.GetProperty("reports").GetProperty("timeoutSeconds").GetInt32());
    }

    [Fact]
    public async Task TheTerminal_WaitsForTheWorkerAndPrintsTheLink_AFailureAndRunStatusSaySo()
    {
        await using var s = await Split.StartAsync(workerPoll: 20);
        var commander = $"admin;commands:execute,{All}";
        async Task<(int ExitCode, string Text)> Run(string line)
        {
            s.Api.Client.DefaultRequestHeaders.Remove("X-Test-User");
            s.Api.Client.DefaultRequestHeaders.Add("X-Test-User", commander);
            return await ConfigCommands.PlainAsync(s.Api.Client, s.Api.Inner.Host.Services.GetRequiredService<ICliCommandRegistry>(), line);
        }
        var (code, text) = await Run("reports export sales --format pdf");
        Assert.Equal(0, code);
        Assert.Contains("sales-2026-12-19-1030.pdf", text);
        var url = text.Split(' ', '\n', '\r').First(w => w.Contains("/api/qd/reports/files/"));
        var link = new Uri(url, UriKind.RelativeOrAbsolute);
        var file = await s.Api.SendAsync(HttpMethod.Get, link.IsAbsoluteUri ? link.AbsolutePath : url);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        var runId = (await s.Get("/sales/runs")).Body.GetProperty("items")[0].GetProperty("id").GetString();
        var (statusCode, status) = await Run($"reports run-status {runId}");
        Assert.Equal(0, statusCode);
        Assert.Contains("done", status);
        var (badCode, bad) = await Run("reports run-status nope");
        Assert.Equal(1, badCode);
        Assert.Contains("does not exist", bad);
    }

    [Fact]
    public async Task ScheduleRun_PrintsQueued()
    {
        await using var s = await Split.StartAsync();
        var id = (await s.Post("/sales/schedules", Sched())).Body.GetProperty("id").GetString()!;
        s.Api.Client.DefaultRequestHeaders.Remove("X-Test-User");
        s.Api.Client.DefaultRequestHeaders.Add("X-Test-User", $"admin;commands:execute,{All}");
        var (code, text) = await ConfigCommands.PlainAsync(s.Api.Client, s.Api.Inner.Host.Services.GetRequiredService<ICliCommandRegistry>(), $"reports schedule run sales {id}");
        Assert.Equal(0, code);
        Assert.Contains("Queued: runs in the worker (run ", text);
    }

    [Fact]
    public async Task Mcp_ReportsExportAnswersQueued_AndReportsRunStatusFollowsIt()
    {
        await using var s = await Split.StartAsync();
        var provider = s.Api.Inner.Host.Services.GetServices<IMcpToolProvider>().OfType<ReportsMcpToolProvider>().Single();
        var context = new McpToolContext(new QdPrincipal("u", "mcp-user", All.Split(',')), s.Api.Inner.Host.Services);
        var tools = await provider.GetToolsAsync(context, CancellationToken.None);
        async Task<McpToolResult> Call(string name, JsonObject args) => await tools.Single(t => t.Name == name).CallAsync(args, context, CancellationToken.None);
        var queued = await Call("reports_export", new JsonObject { ["id"] = "sales", ["format"] = "pdf" });
        Assert.False(queued.IsError);
        Assert.Equal("queued", (string?)queued.Structured!["status"]);
        var runId = (string)queued.Structured["runId"]!;
        Assert.Equal("queued", (string?)(await Call("reports_run_status", new JsonObject { ["runId"] = runId })).Structured!["status"]);
        await s.Worker.Service.ProcessWorkAsync();
        var done = (await Call("reports_run_status", new JsonObject { ["runId"] = runId })).Structured!;
        Assert.Equal(("done", "pdf"), ((string?)done["status"], (string?)done["file"]!["format"]));
        Assert.True((await Call("reports_run_status", new JsonObject { ["runId"] = "nope" })).IsError);
    }
}
