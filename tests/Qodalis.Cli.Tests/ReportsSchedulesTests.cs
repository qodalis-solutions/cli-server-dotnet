using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Plugin.Reports;
using static Qodalis.Cli.Tests.ReportsTestHost;

namespace Qodalis.Cli.Tests;

/// <summary>Schedules on the jobs plugin (time zones), the run-now path, the delivery hook and messaging delivery.</summary>
public sealed class ReportsSchedulesTests
{
    private sealed class CaptureDelivery : ICliReportDelivery
    {
        public List<(ReportRun Run, IReadOnlyList<DeliveredFile> Files, ReportSchedule Schedule)> Calls { get; } = [];
        public Exception? Fail { get; set; }

        public Task DeliverAsync(ReportRun run, IReadOnlyList<DeliveredFile> files, ReportSchedule schedule, CancellationToken cancellationToken)
        {
            Calls.Add((run, files, schedule));
            return Fail == null ? Task.CompletedTask : Task.FromException(Fail);
        }
    }

    private static object Schedule(object? delivery = null, string cron = "30 8 * * 1", string tz = "Europe/Chisinau", string[]? formats = null) =>
        new { name = "Weekly", cron, timeZone = tz, formats = formats ?? ["csv"], delivery, @params = new { range = "last-7-days" } };

    private static async Task<IReadOnlyList<CliJobInfo>> JobsAsync(ReportsTestHost h)
    {
        await using var scope = h.Inner.Host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICliJobManager>().GetJobsAsync(CancellationToken.None);
    }

    private static async Task<string> CreateScheduleAsync(ReportsTestHost h, object body)
    {
        var (status, schedule) = await h.PostAsync($"{Api}/sales/schedules", body, Admin);
        Assert.Equal(HttpStatusCode.Created, status);
        return schedule.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task WithoutTheJobsPlugin_SchedulesAreRefused()
    {
        await using var h = await StartAsync(jobs: false);
        var (status, body) = await h.PostAsync($"{Api}/sales/schedules", Schedule(), Admin);
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("jobs_unavailable", Code(body));
        Assert.Equal("jobs_unavailable", Code((await h.GetAsync($"{Api}/sales/schedules", Admin)).Body));
    }

    [Fact]
    public async Task ASchedule_RegistersAJobWithItsTimeZone_AndLeavesWithIt()
    {
        await using var h = await StartAsync();
        var id = await CreateScheduleAsync(h, Schedule());
        var manager = h.Inner.Host.Services.GetRequiredService<ICliJobRegistry>();
        Assert.True(manager.IsRegistered($"reports:schedule:{id}"));
        var job = (await JobsAsync(h)).Single(j => j.Id == $"reports:schedule:{id}");
        Assert.Equal("30 8 * * 1", job.Schedule);
        Assert.Equal("Europe/Chisinau", job.TimeZone);
        Assert.Equal("reports", job.Group);
        Assert.Contains("report:sales", job.Tags);

        var (_, updated) = await h.PutAsync($"{Api}/sales/schedules/{id}", new { cron = "0 9 * * *", timeZone = "Europe/Berlin" }, Admin);
        Assert.Equal("0 9 * * *", updated.GetProperty("cron").GetString());
        Assert.Equal("Europe/Berlin", updated.GetProperty("timeZone").GetString());
        Assert.Equal("0 9 * * *", (await JobsAsync(h)).Single(j => j.Id == $"reports:schedule:{id}").Schedule);
        Assert.Equal(1, (await h.GetAsync($"{Api}/sales/schedules", Admin)).Body.GetArrayLength());

        Assert.Equal(HttpStatusCode.NoContent, (await h.DeleteAsync($"{Api}/sales/schedules/{id}", Admin)).Status);
        Assert.False(manager.IsRegistered($"reports:schedule:{id}"));
        Assert.Equal("not_found", Code((await h.DeleteAsync($"{Api}/sales/schedules/{id}", Admin)).Body));
    }

    [Theory]
    [InlineData("name", "")]
    [InlineData("cron", "* * * *")]
    [InlineData("cron", "61 * * * *")]
    [InlineData("timeZone", "Mars/Olympus")]
    [InlineData("formats", "xlsx")]
    public async Task AnInvalidSchedule_IsRefused(string field, string value)
    {
        await using var h = await StartAsync();
        var body = new Dictionary<string, object?> { ["name"] = "n", ["cron"] = "0 8 * * *", ["timeZone"] = "UTC", ["formats"] = new[] { "csv" } };
        body[field] = field == "formats" ? new[] { value } : value;
        var (status, error) = await h.PostAsync($"{Api}/sales/schedules", body, Admin);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(field == "formats" ? "format_unavailable" : "invalid_definition", Code(error));
    }

    [Fact]
    public async Task ADeliveryWithoutAnAddress_OrAUnknownChannel_IsRefused()
    {
        await using var h = await StartAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostAsync($"{Api}/sales/schedules", Schedule(new { kind = "messaging", channel = "fax", to = new[] { "a@b.c" } }), Admin)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostAsync($"{Api}/sales/schedules", Schedule(new { kind = "messaging", channel = "email", to = Array.Empty<string>() }), Admin)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostAsync($"{Api}/sales/schedules", Schedule(new { kind = "carrier-pigeon" }), Admin)).Status);
    }

    [Fact]
    public async Task RunNow_RunsInline_KeepsTheFiles_AndCallsTheDeliveryHook()
    {
        var delivery = new CaptureDelivery();
        await using var h = await StartAsync(o => o.UseDelivery(delivery), cli: null);
        var id = await CreateScheduleAsync(h, Schedule(new { kind = "hook" }, formats: ["csv", "json"]));
        var (status, run) = await h.PostAsync($"{Api}/sales/schedules/{id}/run-now", null, Admin);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("schedule", run.GetProperty("trigger").GetString());
        var call = Assert.Single(delivery.Calls);
        Assert.Equal(["csv", "json"], call.Files.Select(f => f.Format).ToArray());
        Assert.StartsWith("sales-2026-12-14-1200", call.Files[0].Name);
        Assert.Contains("2026-12-11", System.Text.Encoding.UTF8.GetString(call.Files[0].Bytes));
        Assert.Equal(id, call.Schedule.Id);
        var (_, schedules) = await h.GetAsync($"{Api}/sales/schedules", Admin);
        var s = schedules[0];
        Assert.Equal("completed", s.GetProperty("lastStatus").GetString());
        Assert.Equal(run.GetProperty("id").GetString(), s.GetProperty("lastRunId").GetString());
        // the run kept its rows and its files
        var (_, stored) = await h.GetAsync($"{Api}/sales/runs/{run.GetProperty("id").GetString()}", Admin);
        Assert.True(stored.GetProperty("rowsKept").GetBoolean());
        Assert.Equal(2, stored.GetProperty("files").GetArrayLength());
    }

    [Fact]
    public async Task AFailingDeliveryHook_RecordsDeliveryFailed_AndFailsTheCall()
    {
        var delivery = new CaptureDelivery { Fail = new InvalidOperationException("the sink is down") };
        await using var h = await StartAsync(o => o.UseDelivery(delivery));
        var id = await CreateScheduleAsync(h, Schedule(new { kind = "hook" }));
        var (status, _) = await h.PostAsync($"{Api}/sales/schedules/{id}/run-now", null, Admin);
        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal("delivery_failed", (await h.GetAsync($"{Api}/sales/schedules", Admin)).Body[0].GetProperty("lastStatus").GetString());
    }

    [Fact]
    public async Task AHookDelivery_WithoutAHook_Fails()
    {
        await using var h = await StartAsync();
        var id = await CreateScheduleAsync(h, Schedule(new { kind = "hook" }));
        var (status, _) = await h.PostAsync($"{Api}/sales/schedules/{id}/run-now", null, Admin);
        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal("delivery_failed", (await h.GetAsync($"{Api}/sales/schedules", Admin)).Body[0].GetProperty("lastStatus").GetString());
    }

    [Fact]
    public async Task MessagingDelivery_SendsTheTemplateWithSignedLinks_WhenTheProviderTakesNoAttachments()
    {
        await using var h = await StartAsync(o => o.PublicBaseUrl = "https://reports.example.com");
        var id = await CreateScheduleAsync(h, Schedule(new { kind = "messaging", channel = "email", to = new[] { "ana@example.com", "bob@example.com" }, attach = true }, formats: ["csv"]));
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync($"{Api}/sales/schedules/{id}/run-now", null, Admin)).Status);
        await h.Inner.Tick();
        var sent = Assert.Single(h.Email.Sent);
        Assert.Equal(["ana@example.com", "bob@example.com"], sent.To.ToArray());
        Assert.Contains("Sales", sent.Subject);
        Assert.Contains("2026-12-14", sent.Subject);
        Assert.Contains("https://reports.example.com/api/qcli/reports/files/", sent.Text);
        Assert.Contains("Orders: 12", sent.Text);
        Assert.Null(sent.Attachments);
        // the link in the message downloads the file
        var url = sent.Text!.Split(' ', '\n').First(w => w.StartsWith("https://reports.example.com/api/qcli/reports/files/"));
        var download = await h.SendAsync(HttpMethod.Get, url["https://reports.example.com".Length..]);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
    }

    [Fact]
    public async Task MessagingDelivery_ShowsCurrencyStats_AndTheDateInTheSchedulesTimeZone()
    {
        await using var h = await StartAsync();
        h.Time.SetUtcNow(new DateTimeOffset(2026, 12, 14, 22, 30, 0, TimeSpan.Zero));
        var money = SalesJson.Replace("\"id\":\"sales\"", "\"id\":\"money\"").Replace("{\"key\":\"n\",\"type\":\"integer\",\"label\":\"Orders\"}", "{\"key\":\"n\",\"type\":\"number\",\"format\":\"currency\",\"currency\":\"EUR\",\"label\":\"Orders\"}");
        var (made, madeBody) = await h.PostAsync(Api, money, Admin);
        Assert.True(made == HttpStatusCode.Created, madeBody.ToString());
        var (_, created) = await h.PostAsync($"{Api}/money/schedules", Schedule(new { kind = "messaging", channel = "email", to = new[] { "ana@example.com" } }), Admin);
        var id = created.GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync($"{Api}/money/schedules/{id}/run-now", null, Admin)).Status);
        await h.Inner.Tick();
        var sent = Assert.Single(h.Email.Sent);
        Assert.Contains("Orders: 12.00 EUR", sent.Text);
        // 22:30 UTC is already the 15th in Europe/Chisinau
        Assert.Contains("2026-12-15", sent.Subject);
    }

    [Fact]
    public async Task MessagingDelivery_AttachesTheFiles_WhenAskedAndTheProviderCan()
    {
        await using var h = await StartAsync(attachments: true);
        var id = await CreateScheduleAsync(h, Schedule(new { kind = "messaging", channel = "email", to = new[] { "ana@example.com" }, attach = true }, formats: ["csv", "json"]));
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync($"{Api}/sales/schedules/{id}/run-now", null, Admin)).Status);
        await h.Inner.Tick();
        var sent = Assert.Single(h.Email.Sent);
        Assert.Equal(2, sent.Attachments!.Count);
        Assert.StartsWith("sales-2026-12-14-1200", sent.Attachments[0].Name);
        Assert.DoesNotContain("/api/qcli/reports/files/", sent.Text);
    }

    [Fact]
    public async Task MessagingDelivery_SendsOneMessagePerUserRecipient()
    {
        await using var h = await StartAsync(o => o.PublicBaseUrl = "https://reports.example.com");
        var id = await CreateScheduleAsync(h, Schedule(new { kind = "messaging", channel = "chat", to = new[] { "room-1" } }));
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync($"{Api}/sales/schedules/{id}/run-now", null, Admin)).Status);
        await h.Inner.Tick();
        Assert.Single(h.Email.Sent);
        Assert.Equal("chat", h.Email.Sent[0].Channel);
    }

    [Fact]
    public async Task AFailedRun_FailsTheSchedule()
    {
        await using var h = await StartAsync(o => o.AddDataSource("app.broken", (p, c) => throw new InvalidOperationException("boom")));
        await h.PostAsync(Api, SalesJson.Replace("\"id\":\"sales\"", "\"id\":\"broken\"").Replace("app.stats", "app.broken"), Admin);
        var (_, created) = await h.PostAsync($"{Api}/broken/schedules", Schedule(), Admin);
        var id = created.GetProperty("id").GetString();
        var (status, error) = await h.PostAsync($"{Api}/broken/schedules/{id}/run-now", null, Admin);
        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.Equal("run_failed", Code(error));
        Assert.Equal("failed", (await h.GetAsync($"{Api}/broken/schedules", Admin)).Body[0].GetProperty("lastStatus").GetString());
    }

    [Fact]
    public async Task ASchedulesChangedEvent_AndTheStore_ReloadTheJobs()
    {
        await using var h = await StartAsync();
        // a schedule another process saved: the job appears on the next reload
        var now = "2026-12-14T10:00:00.000Z";
        await h.Store.SaveScheduleAsync(new ReportSchedule { Id = "from-elsewhere", ReportId = "sales", Name = "Other", Cron = "0 7 * * *", TimeZone = "UTC", Formats = ["csv"], CreatedAt = now, UpdatedAt = now });
        var registry = h.Inner.Host.Services.GetRequiredService<ICliJobRegistry>();
        Assert.False(registry.IsRegistered("reports:schedule:from-elsewhere"));
        await h.Service.SyncJobsAsync();
        Assert.True(registry.IsRegistered("reports:schedule:from-elsewhere"));
        await h.Store.DeleteScheduleAsync("from-elsewhere");
        await h.Service.SyncJobsAsync();
        Assert.False(registry.IsRegistered("reports:schedule:from-elsewhere"));
    }

    [Fact]
    public async Task DeletingAReport_RemovesItsSchedulesRunsAndFavorites()
    {
        await using var h = await StartAsync();
        await h.PostAsync(Api, SalesJson.Replace("\"id\":\"sales\"", "\"id\":\"mine\"").Replace("app.stats", "app.stats"), Admin);
        var (_, created) = await h.PostAsync($"{Api}/mine/schedules", Schedule(), Admin);
        var id = created.GetProperty("id").GetString();
        await h.PostAsync($"{Api}/mine/run", null, Admin);
        await h.DeleteAsync($"{Api}/mine", Admin);
        Assert.Empty(await h.Store.ListSchedulesAsync("mine"));
        Assert.Equal(0, (await h.Store.ListRunsAsync("mine", 0, 10)).Total);
        Assert.False(h.Inner.Host.Services.GetRequiredService<ICliJobRegistry>().IsRegistered($"reports:schedule:{id}"));
    }

    [Fact]
    public async Task BackgroundOff_RegistersNoJobs()
    {
        await using var h = await StartAsync(o => o.Background = false);
        var id = await CreateScheduleAsync(h, Schedule());
        Assert.False(h.Inner.Host.Services.GetRequiredService<ICliJobRegistry>().IsRegistered($"reports:schedule:{id}"));
    }
}
