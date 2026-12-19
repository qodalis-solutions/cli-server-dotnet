using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Cli.Services;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Plugin.Jobs;

namespace Qodalis.Cli.Tests;

// A job's TimeZone (spec: web-cli docs/superpowers/specs/2026-12-19-reports-plugin-design.md, decision 18): the cron is evaluated in that zone
// (DST included), shown in job info and settable through the update API. Cases as in the Node server's jobs-timezone test, on a fake clock.

public sealed class JobsTimeZoneTests : IDisposable
{
    private readonly InMemoryJobStorageProvider _storage = new();
    private readonly JobTestClock _time;
    private readonly CliJobScheduler _scheduler;

    public JobsTimeZoneTests() : this(new DateTimeOffset(2026, 1, 10, 0, 0, 0, TimeSpan.Zero))
    {
    }

    private JobsTimeZoneTests(DateTimeOffset start)
    {
        _time = new JobTestClock(start);
        _scheduler = new CliJobScheduler(_storage, new CliEventBus(), NullLogger<CliJobScheduler>.Instance, null, _time);
    }

    public void Dispose()
    {
        _scheduler.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        _scheduler.Dispose();
    }

    private sealed class NoopJob : ICliJob
    {
        public Task ExecuteAsync(ICliJobExecutionContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private JobRegistration Register(string id, CliJobOptions options)
    {
        options.Id = id;
        options.Name = id;
        _scheduler.Register(new NoopJob(), options);
        return _scheduler.Jobs[id];
    }

    private async Task<DateTime?> NextAsync(string cron, DateTimeOffset now, string? zone)
    {
        _time.SetUtcNow(now);
        var reg = Register($"j{Guid.NewGuid():N}", new CliJobOptions { Schedule = cron, TimeZone = zone });
        await _scheduler.StartAsync(CancellationToken.None);
        return reg.NextRunAt;
    }

    private static DateTime Utc(string iso) => DateTime.Parse(iso, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

    [Theory]
    [InlineData("2026-01-10T00:00:00Z", "2026-01-10T07:00:00Z")]
    [InlineData("2026-07-10T00:00:00Z", "2026-07-10T06:00:00Z")]
    public async Task NineInChisinau_IsSevenUtcInWinter_AndSixUtcInSummer(string now, string expected)
    {
        Assert.Equal(Utc(expected), await NextAsync("0 9 * * *", DateTimeOffset.Parse(now), "Europe/Chisinau"));
    }

    [Fact]
    public async Task AcrossTheDstChange_TheLocalTimeStaysNine()
    {
        // Chisinau: UTC+2 until 2026-03-29 03:00, then UTC+3
        Assert.Equal(Utc("2026-03-29T06:00:00Z"), await NextAsync("0 9 * * *", DateTimeOffset.Parse("2026-03-28T08:00:00Z"), "Europe/Chisinau"));
        // New York: the day the clocks went forward (second Sunday of March) is 09:00 EDT, the day before 09:00 EST
        Assert.Equal(Utc("2026-03-08T13:00:00Z"), await NextAsync("0 9 * * *", DateTimeOffset.Parse("2026-03-07T20:00:00Z"), "America/New_York"));
        Assert.Equal(Utc("2026-03-07T14:00:00Z"), await NextAsync("0 9 * * *", DateTimeOffset.Parse("2026-03-06T20:00:00Z"), "America/New_York"));
        // autumn: back on 2026-11-01
        Assert.Equal(Utc("2026-11-01T14:00:00Z"), await NextAsync("0 9 * * *", DateTimeOffset.Parse("2026-11-01T00:00:00Z"), "America/New_York"));
        Assert.Equal(Utc("2026-11-01T14:00:00Z"), await NextAsync("0 9 * * *", DateTimeOffset.Parse("2026-10-31T14:30:00Z"), "America/New_York"));
    }

    [Fact]
    public async Task TheNextOccurrenceAfterAFiredOne_FollowsTheZone_AcrossTheChange()
    {
        _time.SetUtcNow(DateTimeOffset.Parse("2026-03-28T08:00:00Z"));
        var reg = Register("dst", new CliJobOptions { Schedule = "0 9 * * *", TimeZone = "Europe/Chisinau" });
        await _scheduler.StartAsync(CancellationToken.None);
        Assert.Equal(Utc("2026-03-29T06:00:00Z"), reg.NextRunAt);
        // the occurrence fires: the next one is 09:00 local the day after, one hour earlier in UTC than 24 h later... (DST began that day)
        _time.Advance(TimeSpan.FromHours(22));
        Assert.Equal(Utc("2026-03-30T06:00:00Z"), reg.NextRunAt);
    }

    [Fact]
    public async Task WithoutAZone_TheCronStaysInUtc_AsBefore()
    {
        Assert.Equal(Utc("2026-07-10T09:00:00Z"), await NextAsync("0 9 * * *", DateTimeOffset.Parse("2026-07-10T00:00:00Z"), null));
    }

    [Fact]
    public async Task TheMissedRunCheck_ReadsTheCronInTheZone()
    {
        // 09:00 in Tokyo (UTC+9) is 00:00 UTC. Last run 2026-01-09T23:00Z, now 2026-01-10T00:30Z: the 00:00 UTC occurrence was missed...
        _time.SetUtcNow(DateTimeOffset.Parse("2026-01-10T00:30:00Z"));
        var tokyo = Register("tokyo", new CliJobOptions { Schedule = "0 9 * * *", TimeZone = "Asia/Tokyo", RunOnStart = true });
        await _storage.SaveJobStateAsync("tokyo", new JobState { LastRunAt = DateTime.Parse("2026-01-09T23:00:00Z").ToUniversalTime() });
        // ...while in UTC the same job's next occurrence after 23:00Z is 09:00Z the day after: nothing missed
        var utc = Register("utc", new CliJobOptions { Schedule = "0 9 * * *", RunOnStart = true });
        await _storage.SaveJobStateAsync("utc", new JobState { LastRunAt = DateTime.Parse("2026-01-09T23:00:00Z").ToUniversalTime() });
        await _scheduler.StartAsync(CancellationToken.None);
        await Until.TrueAsync(() => tokyo.LastRunAt != null && tokyo.LastRunAt > DateTime.Parse("2026-01-10T00:00:00Z").ToUniversalTime(), "the missed Tokyo occurrence runs on start");
        Assert.True(utc.LastRunAt == DateTime.Parse("2026-01-09T23:00:00Z").ToUniversalTime(), "the UTC job missed nothing");
    }

    [Fact]
    public void RegisterValidatesTheZone()
    {
        var error = Assert.Throws<ArgumentException>(() => Register("bad", new CliJobOptions { Schedule = "0 9 * * *", TimeZone = "Mars/Phobos" }));
        Assert.Contains("TimeZone", error.Message);
        Assert.Throws<ArgumentException>(() => Register("empty", new CliJobOptions { Schedule = "0 9 * * *", TimeZone = " " }));
        Register("ok", new CliJobOptions { Schedule = "0 9 * * *", TimeZone = "Europe/Chisinau" });
    }

    [Fact]
    public void IsValidTimeZone_KnowsIanaNames()
    {
        Assert.True(CliJobScheduler.IsValidTimeZone("Europe/Chisinau"));
        Assert.True(CliJobScheduler.IsValidTimeZone("America/New_York"));
        Assert.False(CliJobScheduler.IsValidTimeZone("Mars/Phobos"));
        Assert.False(CliJobScheduler.IsValidTimeZone(""));
        Assert.False(CliJobScheduler.IsValidTimeZone(null));
    }

    [Fact]
    public async Task JobInfoShowsTheZoneForACronJobOnly()
    {
        Register("ny", new CliJobOptions { Schedule = "0 9 * * *", TimeZone = "America/New_York" });
        Register("plain", new CliJobOptions { Schedule = "0 9 * * *" });
        Register("every", new CliJobOptions { Interval = TimeSpan.FromHours(1), TimeZone = "America/New_York" });
        var manager = new SchedulerJobManager(_scheduler, _storage);
        Assert.Equal("America/New_York", (await manager.GetJobAsync("ny", CancellationToken.None))!.TimeZone);
        Assert.Null((await manager.GetJobAsync("plain", CancellationToken.None))!.TimeZone);
        Assert.Null((await manager.GetJobAsync("every", CancellationToken.None))!.TimeZone);
        var dto = JsonSerializer.Serialize(CliJobsController.MapJobDto((await manager.GetJobAsync("ny", CancellationToken.None))!));
        Assert.Contains("\"timeZone\":\"America/New_York\"", dto);
    }

    [Fact]
    public async Task UpdateOptions_ChangesTheZone_AndRearmsTheTimer_AnInvalidOneIsRefusedAndNotApplied()
    {
        _time.SetUtcNow(DateTimeOffset.Parse("2026-01-10T00:00:00Z"));
        var reg = Register("j", new CliJobOptions { Schedule = "0 9 * * *" });
        await _scheduler.StartAsync(CancellationToken.None);
        Assert.Equal(Utc("2026-01-10T09:00:00Z"), reg.NextRunAt);

        await _scheduler.UpdateOptionsAsync("j", o => o.TimeZone = "Asia/Tokyo");
        Assert.Equal("Asia/Tokyo", reg.Options.TimeZone);
        // 09:00 in Tokyo is 00:00 UTC: it is now, so the next one is tomorrow
        Assert.Equal(Utc("2026-01-11T00:00:00Z"), reg.NextRunAt);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => _scheduler.UpdateOptionsAsync("j", o => o.TimeZone = "Mars/Phobos"));
        Assert.Equal(nameof(CliJobOptions.TimeZone), error.ParamName);
        Assert.Equal("Asia/Tokyo", reg.Options.TimeZone);

        await _scheduler.UpdateOptionsAsync("j", o => o.TimeZone = null);
        Assert.Null(reg.Options.TimeZone);
        Assert.Equal(Utc("2026-01-10T09:00:00Z"), reg.NextRunAt);
    }

    [Fact]
    public async Task PutJob_SetsTheZoneLikeTheSchedule_InvalidIs400_NullGoesBackToUtc()
    {
        var reg = Register("j", new CliJobOptions { Schedule = "0 9 * * *" });
        var manager = new SchedulerJobManager(_scheduler, _storage);
        var controller = new CliJobsController(manager);
        await _scheduler.StartAsync(CancellationToken.None);

        var ok = await controller.UpdateJob("j", Request("""{"timeZone":"Europe/Chisinau","schedule":"30 8 * * *"}"""), CancellationToken.None);
        Assert.IsType<OkObjectResult>(ok);
        Assert.Equal(("Europe/Chisinau", "30 8 * * *"), (reg.Options.TimeZone, reg.Options.Schedule));
        Assert.Equal("Europe/Chisinau", (await manager.GetJobAsync("j", CancellationToken.None))!.TimeZone);

        var bad = Assert.IsType<BadRequestObjectResult>(await controller.UpdateJob("j", Request("""{"timeZone":"Nope/Zone"}"""), CancellationToken.None));
        Assert.Contains("INVALID_TIME_ZONE", JsonSerializer.Serialize(bad.Value));
        Assert.Equal("Europe/Chisinau", reg.Options.TimeZone);
        var notAText = Assert.IsType<BadRequestObjectResult>(await controller.UpdateJob("j", Request("""{"timeZone":5}"""), CancellationToken.None));
        Assert.Contains("INVALID_TIME_ZONE", JsonSerializer.Serialize(notAText.Value));

        // left out: kept; null: back to UTC
        await controller.UpdateJob("j", Request("""{"description":"x"}"""), CancellationToken.None);
        Assert.Equal("Europe/Chisinau", reg.Options.TimeZone);
        await controller.UpdateJob("j", Request("""{"timeZone":null}"""), CancellationToken.None);
        Assert.Null(reg.Options.TimeZone);
    }

    private static UpdateJobRequest Request(string json) => JsonSerializer.Deserialize<UpdateJobRequest>(json, JsonSerializerOptions.Web)!;
}
