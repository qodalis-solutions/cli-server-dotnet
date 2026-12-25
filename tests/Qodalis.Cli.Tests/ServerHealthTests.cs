using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Health;
using Qodalis.Cli.Plugin.Admin.Controllers;
using Qodalis.Cli.Plugin.Admin.Services;
using Qodalis.Cli.Plugin.Jobs;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Tests;

/// <summary>Server health (spec web-cli docs/superpowers/specs/2026-12-17-server-health-design.md): app info, outside services, needs attention.</summary>
public class ServerHealthTests
{
    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 10, 30, 0, TimeSpan.Zero);

    private sealed class Provider(string source, Func<CancellationToken, Task<IReadOnlyList<CliAttentionItem>>> get) : ICliAttentionProvider
    {
        public string Source => source;
        public int Calls;
        public Task<IReadOnlyList<CliAttentionItem>> GetAsync(CancellationToken ct) { Interlocked.Increment(ref Calls); return get(ct); }
    }

    private static CliAttentionItem Item(string id, string level, DateTimeOffset? time = null, string? source = null) =>
        new() { Id = id, Level = level, Title = id, Time = time, Source = source };

    private static Provider Of(string source, params CliAttentionItem[] items) =>
        new(source, _ => Task.FromResult<IReadOnlyList<CliAttentionItem>>(items));

    // ---- app info ----

    [Fact]
    public void AppInfo_FromOptions_WinsOverTheEnvironment()
    {
        var info = CliAppInfo.Of("RateBell", "1.6.0", T0, n => n == "QCLI_APP_VERSION" ? "9.9.9" : null);
        Assert.Equal("RateBell", info.Name);
        Assert.Equal("1.6.0", info.Version);
        Assert.Equal("2026-12-17T10:30:00.000Z", info.BuiltAt);
    }

    [Fact]
    public void AppInfo_FromTheEnvironment_FillsWhatTheHostLeftOut()
    {
        var env = new Dictionary<string, string> { ["QCLI_APP_VERSION"] = "2.0.1", ["QCLI_APP_BUILT_AT"] = "2026-12-01T08:00:00Z" };
        var info = CliAppInfo.Of("RateBell", null, null, n => env.GetValueOrDefault(n));
        Assert.Equal("2.0.1", info.Version);
        Assert.Equal("2026-12-01T08:00:00.000Z", info.BuiltAt);
        Assert.Equal(new CliAppInfo(null, "2.0.1", "2026-12-01T08:00:00.000Z"), CliAppInfo.FromEnvironment(n => env.GetValueOrDefault(n)));
    }

    [Fact]
    public void AppInfo_NotSet_IsNull_AndABadBuildTimeIsIgnored()
    {
        Assert.Equal(new CliAppInfo(null, null, null), CliAppInfo.FromEnvironment(_ => null));
        Assert.Null(CliAppInfo.FromEnvironment(n => n == "QCLI_APP_BUILT_AT" ? "yesterday-ish" : null).BuiltAt);
    }

    [Fact]
    public void SetAppInfo_RegistersTheInfo()
    {
        var services = new ServiceCollection();
        new CliBuilder(services).SetAppInfo("RateBell", "1.6.0", T0);
        using var provider = services.BuildServiceProvider();
        var info = provider.GetRequiredService<CliAppInfo>();
        Assert.Equal("RateBell", info.Name);
        Assert.Equal("1.6.0", info.Version);
        Assert.NotNull(info.BuiltAt);
    }

    [Fact]
    public async Task Status_ReportsTheApp_WithTheProcessStart()
    {
        using var esm = new CliEventSocketManager(NullLogger<CliEventSocketManager>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<ICliEventSocketManager>(esm);
        services.AddSingleton<ICliCommandRegistry>(new CliCommandRegistry(NullLogger<CliCommandRegistry>.Instance));
        services.AddSingleton(new CliAppInfo("RateBell", "1.6.0", "2026-12-17T10:30:00.000Z"));
        services.AddSingleton<ServerStatus>();
        await using var provider = services.BuildServiceProvider();

        var status = await provider.GetRequiredService<ServerStatus>().SnapshotAsync();
        var json = JsonSerializer.SerializeToElement(status);
        var app = json.GetProperty("app");
        Assert.Equal("RateBell", app.GetProperty("name").GetString());
        Assert.Equal("1.6.0", app.GetProperty("version").GetString());
        Assert.Equal("2026-12-17T10:30:00.000Z", app.GetProperty("builtAt").GetString());
        Assert.Equal(json.GetProperty("startedAt").GetString(), app.GetProperty("startedAt").GetString());
    }

    [Fact]
    public async Task Status_WithoutAppInfo_HasNullNameAndVersion()
    {
        using var esm = new CliEventSocketManager(NullLogger<CliEventSocketManager>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<ICliEventSocketManager>(esm);
        services.AddSingleton<ICliCommandRegistry>(new CliCommandRegistry(NullLogger<CliCommandRegistry>.Instance));
        services.AddSingleton(new CliAppInfo(null, null, null));
        services.AddSingleton<ServerStatus>();
        await using var provider = services.BuildServiceProvider();

        var app = JsonSerializer.SerializeToElement(await provider.GetRequiredService<ServerStatus>().SnapshotAsync()).GetProperty("app");
        Assert.Equal(JsonValueKind.Null, app.GetProperty("name").ValueKind);
        Assert.Equal(JsonValueKind.Null, app.GetProperty("version").ValueKind);
    }

    // ---- service health ----

    [Fact]
    public void Service_StateTransitions()
    {
        var time = new FakeTime(T0);
        var health = new CliServiceHealth(time);
        health.Register("mail", "Mail", "Sends the e-mails");
        var s = Assert.Single(health.GetAll());
        Assert.Equal(("unknown", 0), (s.State, s.Checks24h));
        Assert.Equal("Sends the e-mails", s.Description);

        health.ReportOk("mail");
        Assert.Equal("ok", health.GetAll()[0].State);

        time.Now = T0.AddMinutes(1);
        health.ReportFailure("mail", "smtp down");
        health.ReportFailure("mail", "smtp still down");
        s = health.GetAll()[0];
        Assert.Equal("failing", s.State);
        Assert.Equal(2, s.FailuresInRow);
        Assert.Equal("smtp still down", s.LastError);
        Assert.Equal(T0, s.LastOkAt);
        Assert.Equal(T0.AddMinutes(1), s.LastFailureAt);

        health.ReportOk("mail");
        s = health.GetAll()[0];
        Assert.Equal(("ok", 0), (s.State, s.FailuresInRow));
        Assert.Equal("smtp still down", s.LastError); // the last failure stays visible
    }

    [Fact]
    public void Service_ReportingAnUnknownId_RegistersItWithTheIdAsName()
    {
        var health = new CliServiceHealth();
        health.ReportFailure("telegram", "boom");
        var s = Assert.Single(health.GetAll());
        Assert.Equal(("telegram", "telegram", "failing"), (s.Id, s.Name, s.State));
    }

    [Fact]
    public void Service_RegisteringAgain_KeepsTheState()
    {
        var health = new CliServiceHealth();
        health.ReportFailure("push", "x");
        health.Register("push", "Push", "FCM");
        var s = Assert.Single(health.GetAll());
        Assert.Equal(("Push", "FCM", "failing"), (s.Name, s.Description, s.State));
    }

    [Fact]
    public void Service_ErrorIsCutTo500Characters()
    {
        var health = new CliServiceHealth();
        health.ReportFailure("a", new string('x', 800));
        Assert.Equal(500, health.GetAll()[0].LastError!.Length);
    }

    [Fact]
    public void Service_Counts24h_RollOverInHourlyBuckets()
    {
        var time = new FakeTime(T0);
        var health = new CliServiceHealth(time);
        health.ReportFailure("a", "x");           // hour 0
        time.Now = T0.AddHours(5);
        health.ReportOk("a");                      // hour 5
        health.ReportOk("a");
        var s = health.GetAll()[0];
        Assert.Equal((3, 1), (s.Checks24h, s.Failures24h));

        // 23 hours after the first bucket is still inside, 24 is out
        time.Now = T0.AddHours(23);
        Assert.Equal((3, 1), (health.GetAll()[0].Checks24h, health.GetAll()[0].Failures24h));
        time.Now = T0.AddHours(24);
        Assert.Equal((2, 0), (health.GetAll()[0].Checks24h, health.GetAll()[0].Failures24h));
        time.Now = T0.AddHours(30);
        Assert.Equal((0, 0), (health.GetAll()[0].Checks24h, health.GetAll()[0].Failures24h));
    }

    [Fact]
    public void Service_Ordering_FailingFirst_ThenByName()
    {
        var health = new CliServiceHealth();
        health.Register("z", "Zeta");
        health.ReportOk("b");
        health.Register("b", "Beta");
        health.ReportFailure("m", "x");
        health.Register("m", "Mu");
        health.ReportFailure("c", "x");
        health.Register("c", "Alpha");
        health.ReportOk("a");
        health.Register("a", "Aardvark");
        Assert.Equal(["Alpha", "Mu", "Aardvark", "Beta", "Zeta"], health.GetAll().Select(s => s.Name));
    }

    [Fact]
    public void Service_IsThreadSafe()
    {
        var health = new CliServiceHealth();
        Parallel.For(0, 2000, i => { if (i % 2 == 0) health.ReportOk("a"); else health.ReportFailure("a", "x"); });
        var s = health.GetAll()[0];
        Assert.Equal((2000, 1000), (s.Checks24h, s.Failures24h));
    }

    [Fact]
    public void ServicesRoute_ListsTheRegistry_AsItems()
    {
        var health = new CliServiceHealth(new FakeTime(T0));
        health.Register("mail", "Mail");
        health.ReportFailure("push", "FCM 500");
        var services = new ServiceCollection().AddSingleton<ICliServiceHealth>(health).BuildServiceProvider();
        var controller = new StatusController(Mock.Of<ICliEventSocketManager>(), Mock.Of<ICliCommandRegistry>(), services);

        var json = JsonSerializer.SerializeToElement(((OkObjectResult)controller.GetServices()).Value);
        var items = json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["push", "mail"], items.Select(i => i.GetProperty("id").GetString()));
        Assert.Equal("failing", items[0].GetProperty("state").GetString());
        Assert.Equal("FCM 500", items[0].GetProperty("lastError").GetString());
        Assert.Equal("2026-12-17T10:30:00.000Z", items[0].GetProperty("lastFailureAt").GetString());
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("lastOkAt").ValueKind);
        Assert.Equal(1, items[0].GetProperty("failuresInRow").GetInt32());
        Assert.Equal(1, items[0].GetProperty("checks24h").GetInt32());
        Assert.Equal(1, items[0].GetProperty("failures24h").GetInt32());
        Assert.Equal("unknown", items[1].GetProperty("state").GetString());
        Assert.Equal("2026-12-17T10:30:00.000Z", items[0].GetProperty("since").GetString());
        Assert.Equal("2026-12-17T10:30:00.000Z", items[1].GetProperty("since").GetString());
    }

    [Fact]
    public void Since_IsWhenTheEntryEnteredItsCurrentState_ARepeatedReportOfTheSameStateDoesNotMoveIt()
    {
        var time = new FakeTime(T0);
        var health = new CliServiceHealth(time);
        health.Register("mail", "Mail");
        Assert.Equal(T0, health.GetAll()[0].Since); // unknown since it was registered
        time.Now = T0.AddMinutes(1);
        health.ReportOk("mail");
        Assert.Equal(T0.AddMinutes(1), health.GetAll()[0].Since);
        time.Now = T0.AddMinutes(2);
        health.ReportOk("mail");
        Assert.Equal(T0.AddMinutes(1), health.GetAll()[0].Since);
        time.Now = T0.AddMinutes(3);
        health.ReportFailure("mail", "down");
        time.Now = T0.AddMinutes(4);
        health.ReportFailure("mail", "still down");
        Assert.Equal(T0.AddMinutes(3), health.GetAll()[0].Since);
        time.Now = T0.AddMinutes(5);
        health.ReportOk("mail");
        Assert.Equal(T0.AddMinutes(5), health.GetAll()[0].Since);
        health.ReportFailure("push", "first report is a failure");
        Assert.Equal(T0.AddMinutes(5), health.GetAll().Single(x => x.Id == "push").Since);
    }

    // ---- attention ----

    [Fact]
    public async Task Attention_Aggregates_ErrorsFirst_ThenNewestFirst()
    {
        var a = Of("a", Item("w-old", "warning", T0.AddHours(-3)), Item("e-old", "error", T0.AddHours(-2)));
        var b = Of("b", Item("w-new", "warning", T0), Item("e-new", "error", T0.AddHours(-1)), Item("w-none", "warning"));
        var result = await new CliAttentionService([a, b], new FakeTime(T0)).GetAsync();
        Assert.Equal(["e-new", "e-old", "w-new", "w-old", "w-none"], result.Items.Select(i => i.Id));
        Assert.Equal(T0, result.GeneratedAt);
    }

    [Fact]
    public async Task Attention_FillsTheSource_FromTheProvider()
    {
        var result = await new CliAttentionService([Of("jobs", Item("x", "error"), Item("y", "error", source: "own"))]).GetAsync();
        Assert.Equal(["jobs", "own"], result.Items.Select(i => i.Source).OrderBy(s => s == "own"));
    }

    [Fact]
    public async Task Attention_AThrowingProvider_IsSkipped_AndListedAsOneWarning()
    {
        var bad = new Provider("mail", _ => throw new InvalidOperationException("nope"));
        var good = Of("jobs", Item("j", "error"));
        var result = await new CliAttentionService([bad, good]).GetAsync();
        Assert.Equal(["j", "attention:mail"], result.Items.Select(i => i.Id));
        var warning = result.Items[1];
        Assert.Equal(("warning", "mail could not be checked", "mail"), (warning.Level, warning.Title, warning.Source));
    }

    [Fact]
    public async Task Attention_ASlowProvider_IsSkippedAfterTheTimeout()
    {
        var slow = new Provider("slow", async ct => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return []; });
        var good = Of("jobs", Item("j", "error"));
        var started = DateTime.UtcNow;
        var result = await new CliAttentionService([slow, good]) { ProviderTimeout = TimeSpan.FromSeconds(2) }.GetAsync();

        // Generous bounds: on a busy runner even the instant provider can take a while to be scheduled.
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20));
        Assert.Equal(["j", "attention:slow"], result.Items.Select(i => i.Id));
        Assert.Equal("slow could not be checked", result.Items[1].Title);
    }

    [Fact]
    public async Task Attention_IsCachedFor30Seconds()
    {
        var time = new FakeTime(T0);
        var provider = Of("a", Item("x", "error"));
        var service = new CliAttentionService([provider], time);
        var first = await service.GetAsync();
        time.Now = T0.AddSeconds(29);
        Assert.Same(first, await service.GetAsync());
        Assert.Equal(1, provider.Calls);
        time.Now = T0.AddSeconds(31);
        var later = await service.GetAsync();
        Assert.NotSame(first, later);
        Assert.Equal(2, provider.Calls);
        Assert.Equal(T0.AddSeconds(31), later.GeneratedAt);
    }

    [Fact]
    public async Task Attention_BuiltIn_OneErrorPerFailingService()
    {
        var time = new FakeTime(T0);
        var health = new CliServiceHealth(time);
        health.Register("mail", "Mail");
        health.ReportOk("mail");
        health.ReportFailure("telegram", "401 Unauthorized");
        health.ReportFailure("push", "FCM 500");
        health.ReportOk("push");
        var items = await new ServiceHealthAttentionProvider(health).GetAsync(CancellationToken.None);
        var item = Assert.Single(items);
        Assert.Equal(("service:telegram", "error", "telegram failing", "401 Unauthorized", T0, "services"),
            (item.Id, item.Level, item.Title, item.Detail, item.Time, item.Source));
    }

    [Fact]
    public async Task Attention_Route_ReturnsItemsAndGeneratedAt()
    {
        var provider = Of("jobs", new CliAttentionItem
        {
            Id = "jobs:fetch", Level = "warning", Title = "Fetch", Detail = "2 of 5 runs failed", Count = 2, Time = T0, Path = "/jobs/fetch",
        });
        var controller = new AttentionController(new CliAttentionService([provider], new FakeTime(T0)));
        var json = JsonSerializer.SerializeToElement(((OkObjectResult)await controller.Get(CancellationToken.None)).Value);
        Assert.Equal("2026-12-17T10:30:00.000Z", json.GetProperty("generatedAt").GetString());
        var item = Assert.Single(json.GetProperty("items").EnumerateArray());
        Assert.Equal("jobs:fetch", item.GetProperty("id").GetString());
        Assert.Equal("warning", item.GetProperty("level").GetString());
        Assert.Equal(2, item.GetProperty("count").GetInt32());
        Assert.Equal("/jobs/fetch", item.GetProperty("path").GetString());
        Assert.Equal("jobs", item.GetProperty("source").GetString());
        Assert.Equal("2026-12-17T10:30:00.000Z", item.GetProperty("time").GetString());
    }

    [Fact]
    public async Task Attention_Route_OmitsUnsetOptionalFields()
    {
        var controller = new AttentionController(new CliAttentionService([Of("a", Item("x", "error"))]));
        var json = JsonSerializer.SerializeToElement(((OkObjectResult)await controller.Get(CancellationToken.None)).Value);
        var item = json.GetProperty("items")[0];
        Assert.False(item.TryGetProperty("detail", out _) || item.TryGetProperty("count", out _) || item.TryGetProperty("time", out _) || item.TryGetProperty("path", out _));
        Assert.Equal("a", item.GetProperty("source").GetString());
    }

    // ---- the jobs contributor ----

    private static JobExecution Run(string job, JobExecutionStatus status, DateTime startedAt) =>
        new() { JobId = job, JobName = job, Status = status, StartedAt = startedAt };

    private static ICliAttentionProvider JobsProvider(IEnumerable<JobExecution> runs, params (string Id, string Name)[] jobs)
    {
        var manager = new Mock<ICliJobManager>();
        manager.Setup(m => m.GetJobsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(jobs.Select(j => new CliJobInfo { Id = j.Id, Name = j.Name }).ToList());
        manager.Setup(m => m.QueryExecutionsAsync(It.IsAny<JobExecutionQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((JobExecutionQuery q, CancellationToken _) =>
            {
                var list = runs.Where(r => q.Since == null || r.StartedAt >= q.Since).ToList();
                return ((IReadOnlyList<JobExecution>)list.Skip(q.Offset).Take(q.Limit).ToList(), list.Count);
            });
        var services = new ServiceCollection().AddScoped(_ => manager.Object).BuildServiceProvider();
        var type = typeof(CliJobScheduler).Assembly.GetType("Qodalis.Cli.Plugin.Jobs.JobsAttentionProvider")!;
        return (ICliAttentionProvider)Activator.CreateInstance(type, services)!;
    }

    [Fact]
    public async Task Jobs_OneWarningPerJobWithFailedRunsInTheLast24Hours()
    {
        var now = DateTime.UtcNow;
        var runs = new[]
        {
            Run("fetch", JobExecutionStatus.Completed, now.AddHours(-1)),
            Run("fetch", JobExecutionStatus.Failed, now.AddHours(-2)),
            Run("fetch", JobExecutionStatus.Failed, now.AddHours(-3)),
            Run("mail", JobExecutionStatus.Completed, now.AddHours(-1)),
            Run("old", JobExecutionStatus.Failed, now.AddHours(-30)),
            Run("send/it", JobExecutionStatus.TimedOut, now.AddHours(-4)),
        };
        var provider = JobsProvider(runs, ("fetch", "Fetch rates"), ("mail", "Mail"), ("old", "Old"), ("send/it", "Send"));
        Assert.Equal("jobs", provider.Source);

        var items = await provider.GetAsync(CancellationToken.None);
        Assert.Equal(["jobs:send/it", "jobs:fetch"], items.Select(i => i.Id));   // worst (100 % failed) first
        var fetch = items[1];
        Assert.Equal(("warning", "Fetch rates", 2, "/jobs/fetch", "jobs"), (fetch.Level, fetch.Title, fetch.Count, fetch.Path, fetch.Source));
        Assert.Equal("2 failed runs in the last 24 hours", fetch.Detail);
        Assert.Equal("/jobs/send%2Fit", items[0].Path);
        Assert.NotNull(fetch.Time);
    }

    [Fact]
    public async Task Jobs_ReadsAtMost5000Runs_OnALargeExecutionTable()
    {
        var now = DateTime.UtcNow;
        var runs = Enumerable.Range(0, 12_000).Select(_ => Run("busy", JobExecutionStatus.Failed, now.AddMinutes(-1))).ToList();
        var items = await JobsProvider(runs, ("busy", "Busy")).GetAsync(CancellationToken.None);
        Assert.Equal(5000, Assert.Single(items).Count);
    }

    [Fact]
    public async Task Jobs_NothingFailing_NoItems() =>
        Assert.Empty(await JobsProvider([Run("a", JobExecutionStatus.Completed, DateTime.UtcNow.AddHours(-1))], ("a", "A")).GetAsync(CancellationToken.None));

    // ---- permissions ----

    [Theory]
    [InlineData("/api/v1/qcli/status")]
    [InlineData("/api/v1/qcli/status/services")]
    [InlineData("/api/v1/qcli/attention")]
    public void Routes_NeedAdminAccess(string path)
    {
        var rule = CliRoutePolicy.Resolve("GET", path);
        Assert.False(rule.IsPublic);
        Assert.Equal(CliRoutePolicy.AdminAccess, rule.Permission);
    }

    [Fact]
    public void AttentionCommand_NeedsAdminAccess()
    {
        var command = new Qodalis.Cli.Plugin.Admin.Commands.AttentionCommandProcessor(new ServiceCollection().BuildServiceProvider());
        Assert.Equal([CliRoutePolicy.AdminAccess], command.RequiredPermissions);
        Assert.Equal("attention", command.Command);
    }
}
