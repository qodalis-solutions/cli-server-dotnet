using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Jobs;

namespace Qodalis.Cli.Tests;

/// <summary>The jobs list and the log lines of a run take page/size (+ filters) and answer { items, total }; without page they answer as before.</summary>
public class JobsPagingTests
{
    private const string Jobs = "/api/v1/qcli/jobs";

    private sealed class ChattyJob : ICliJob
    {
        public Task ExecuteAsync(ICliJobExecutionContext context, CancellationToken cancellationToken)
        {
            for (var i = 0; i < 4; i++) context.Logger.Info($"info {i}");
            for (var i = 0; i < 3; i++) context.Logger.Warning($"warn {i}");
            return Task.CompletedTask;
        }
    }

    private static Task<McpPlainHost> StartAsync() => McpPlainHost.StartAsync(cli =>
    {
        for (var i = 0; i < 5; i++)
        {
            var n = i;
            cli.AddJob(new McpNoopJob(), o => { o.Id = $"job-{n}"; o.Name = $"Job {(char)('E' - n)}"; o.Group = n < 2 ? "banks" : "system"; o.Interval = TimeSpan.FromHours(1); o.Tags = n % 2 == 0 ? ["even"] : ["odd"]; });
        }
        cli.AddJob(new ChattyJob(), o => { o.Id = "chatty"; o.Name = "Chatty"; o.Interval = TimeSpan.FromHours(1); });
    });

    private static Func<string, Task<(int, JsonElement)>> Getter(HttpClient client) => async url =>
    {
        var res = await client.GetAsync(url);
        return ((int)res.StatusCode, await res.Content.ReadFromJsonAsync<JsonElement>());
    };

    [Fact]
    public async Task Jobs_ArePaged_ByName_WithFilters_AndKeepTheOldAnswerWithoutPage()
    {
        await using var h = await StartAsync();
        var get = Getter(h.Client);
        await PagingChecks.CheckAsync(get, Jobs, 6);
        var (_, plain) = await get(Jobs);
        Assert.Equal(JsonValueKind.Array, plain.ValueKind);
        var (_, names) = await get($"{Jobs}?page=1&size=100");
        Assert.Equal(["Chatty", "Job A", "Job B", "Job C", "Job D", "Job E"], names.GetProperty("items").EnumerateArray().Select(j => j.GetProperty("name").GetString()).ToList());
        Assert.Equal(2, (await get($"{Jobs}?page=1&group=banks")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(3, (await get($"{Jobs}?page=1&tag=even")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(1, (await get($"{Jobs}?page=1&q=chat")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(400, (await get($"{Jobs}?page=1&status=bogus")).Item1);
        Assert.Equal(1, (await get($"{Jobs}?page=1&q=job&tag=even&group=banks")).Item2.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task TheLogLinesOfARun_ArePaged_OldestFirst_FilteredByLevel_AndKeepTheOldAnswerWithoutPage()
    {
        await using var h = await StartAsync();
        (await h.Client.PostAsync($"{Jobs}/chatty/trigger", null)).EnsureSuccessStatusCode();
        await JobTestWaits.IdleAsync((CliJobScheduler)h.Host.Services.GetRequiredService<ICliJobScheduler>());
        var get = Getter(h.Client);
        var (_, history) = await get($"{Jobs}/chatty/history");
        var execId = history.GetProperty("items")[0].GetProperty("id").GetString();
        var url = $"{Jobs}/chatty/history/{execId}";
        await PagingChecks.CheckAsync(get, url, 7);
        var (_, plain) = await get(url);
        Assert.Equal(7, plain.GetProperty("logs").GetArrayLength());
        var (_, first) = await get($"{url}?page=1&size=2");
        Assert.Equal("info 0", first.GetProperty("items")[0].GetProperty("message").GetString());
        Assert.Equal(3, (await get($"{url}?page=1&level=WARNING")).Item2.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Facets_CountByStatusTagAndGroup_EachIgnoringItsOwnFilter()
    {
        await using var h = await StartAsync();
        var get = Getter(h.Client);
        (await h.Client.PostAsync($"{Jobs}/job-1/pause", null)).EnsureSuccessStatusCode();
        static Dictionary<string, int> Counts(JsonElement list, string key) =>
            list.EnumerateArray().ToDictionary(e => e.GetProperty(key).GetString()!, e => e.GetProperty("count").GetInt32());

        var (status, all) = await get($"{Jobs}/facets");
        Assert.Equal(200, status);
        Assert.Equal(6, all.GetProperty("total").GetInt32());
        Assert.Equal(1, all.GetProperty("byStatus").GetProperty("paused").GetInt32());
        Assert.Equal(5, all.GetProperty("byStatus").GetProperty("active").GetInt32());
        Assert.Equal(0, all.GetProperty("byStatus").GetProperty("failing").GetInt32());
        Assert.Equal(new Dictionary<string, int> { ["even"] = 3, ["odd"] = 2 }, Counts(all.GetProperty("tags"), "tag"));
        Assert.Equal(new Dictionary<string, int> { ["system"] = 3, ["banks"] = 2 }, Counts(all.GetProperty("groups"), "group"));
        Assert.Equal(["banks", "system"], all.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("group").GetString()).ToList()); // by name
        Assert.Equal(["even", "odd"], all.GetProperty("tags").EnumerateArray().Select(g => g.GetProperty("tag").GetString()).ToList());

        var banks = (await get($"{Jobs}/facets?group=banks")).Item2;
        Assert.Equal(2, banks.GetProperty("total").GetInt32());
        Assert.Equal(new Dictionary<string, int> { ["even"] = 1, ["odd"] = 1 }, Counts(banks.GetProperty("tags"), "tag"));
        Assert.Equal(2, Counts(banks.GetProperty("groups"), "group")["banks"]); // the group counts ignore the group filter
        Assert.Equal(3, Counts(banks.GetProperty("groups"), "group")["system"]);

        var even = (await get($"{Jobs}/facets?tag=even")).Item2;
        Assert.Equal(3, even.GetProperty("total").GetInt32());
        Assert.Equal(2, Counts(even.GetProperty("tags"), "tag")["odd"]); // the tag counts ignore the tag filter
        Assert.Equal(new Dictionary<string, int> { ["system"] = 2, ["banks"] = 1 }, Counts(even.GetProperty("groups"), "group"));

        var paused = (await get($"{Jobs}/facets?status=paused")).Item2;
        Assert.Equal(1, paused.GetProperty("total").GetInt32());
        Assert.Equal(5, paused.GetProperty("byStatus").GetProperty("active").GetInt32()); // the status counts ignore the status filter
        Assert.Equal(1, (await get($"{Jobs}/facets?q=chat")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(400, (await get($"{Jobs}/facets?status=bogus")).Item1);
    }

    [Fact]
    public async Task Executions_ArePaged_NewestFirst_WithFilters_AndKeepLimitOffsetWithoutPage()
    {
        await using var h = await StartAsync();
        var scheduler = (CliJobScheduler)h.Host.Services.GetRequiredService<ICliJobScheduler>();
        for (var i = 0; i < 4; i++)
        {
            (await h.Client.PostAsync($"{Jobs}/chatty/trigger", null)).EnsureSuccessStatusCode();
            await JobTestWaits.IdleAsync(scheduler);
        }
        for (var i = 0; i < 3; i++)
        {
            (await h.Client.PostAsync($"{Jobs}/job-1/trigger", null)).EnsureSuccessStatusCode();
            await JobTestWaits.IdleAsync(scheduler);
        }
        var get = Getter(h.Client);
        var url = $"{Jobs}/executions";
        await PagingChecks.CheckAsync(get, url + "?x=1", 7);

        var (_, all) = await get($"{url}?page=1&size=100");
        var starts = all.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("startedAt").GetDateTime()).ToList();
        Assert.Equal([.. starts.OrderByDescending(t => t)], starts); // newest first
        Assert.True(all.GetProperty("items")[0].TryGetProperty("jobId", out _));
        Assert.True(all.GetProperty("items")[0].TryGetProperty("jobName", out _));
        Assert.False(all.TryGetProperty("limit", out _));

        Assert.Equal(3, (await get($"{url}?page=1&job=job-1")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(4, (await get($"{url}?page=1&q=chat")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(7, (await get($"{url}?page=1&runStatus=completed")).Item2.GetProperty("total").GetInt32());
        // `runStatus` (repeatable) filters the runs; `byStatus` counts under the same filters except `runStatus`
        var failedOnly = (await get($"{url}?page=1&runStatus=failed")).Item2;
        Assert.Equal(0, failedOnly.GetProperty("total").GetInt32());
        Assert.Equal(7, failedOnly.GetProperty("byStatus").GetProperty("completed").GetInt32());
        Assert.Equal(0, failedOnly.GetProperty("byStatus").GetProperty("failed").GetInt32());
        Assert.Equal(["running", "completed", "failed", "cancelled", "timed_out"], failedOnly.GetProperty("byStatus").EnumerateObject().Select(p => p.Name).ToList());
        Assert.Equal(7, (await get($"{url}?page=1&runStatus=failed&runStatus=Completed")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(7, (await get($"{url}?page=1&runStatus=failed,completed")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(3, (await get($"{url}?page=1&job=job-1&runStatus=failed")).Item2.GetProperty("byStatus").GetProperty("completed").GetInt32());
        Assert.Equal(400, (await get($"{url}?page=1&runStatus=bogus")).Item1);
        // `jobState` is always the job's state: it never means a run status
        Assert.Equal(400, (await get($"{url}?page=1&jobState=completed")).Item1);
        Assert.Equal(400, (await get($"{url}?page=1&jobState=timed_out")).Item1);
        Assert.Equal(7, (await get($"{url}?page=1&jobState=active")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(7, (await get($"{url}?page=1&jobState=all")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(0, (await get($"{url}?page=1&jobState=paused")).Item2.GetProperty("total").GetInt32());
        (await h.Client.PostAsync($"{Jobs}/job-1/pause", null)).EnsureSuccessStatusCode();
        var pausedState = (await get($"{url}?page=1&jobState=paused")).Item2;
        Assert.Equal(3, pausedState.GetProperty("total").GetInt32());
        Assert.Equal(3, pausedState.GetProperty("byStatus").GetProperty("completed").GetInt32()); // byStatus honours jobState
        Assert.Equal(4, (await get($"{url}?page=1&jobState=active")).Item2.GetProperty("total").GetInt32());
        // with `jobState`, `status` is read only as a run status: a job-state word in it is no job filter
        Assert.Equal(3, (await get($"{url}?page=1&jobState=paused&status=active")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(3, (await get($"{url}?page=1&jobState=paused&status=completed")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(0, (await get($"{url}?page=1&jobState=paused&status=failed")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(3, (await get($"{url}?page=1&jobState=paused&runStatus=completed")).Item2.GetProperty("total").GetInt32());
        (await h.Client.PostAsync($"{Jobs}/job-1/resume", null)).EnsureSuccessStatusCode();
        // `status` is the job state: paused jobs have no runs here, so nothing matches and nothing is counted
        (await h.Client.PostAsync($"{Jobs}/job-1/pause", null)).EnsureSuccessStatusCode();
        var pausedJobs = (await get($"{url}?page=1&status=paused")).Item2;
        Assert.Equal(3, pausedJobs.GetProperty("total").GetInt32());
        Assert.Equal(3, pausedJobs.GetProperty("byStatus").GetProperty("completed").GetInt32());
        // a bare run status in `status` still works (as before); a job state in it selects the jobs
        Assert.Equal(7, (await get($"{url}?page=1&status=completed")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(0, (await get($"{url}?page=1&status=failed")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(7, (await get($"{url}?page=1&status=failed")).Item2.GetProperty("byStatus").GetProperty("completed").GetInt32());
        // timed_out and timedout both name the run status
        Assert.Equal(0, (await get($"{url}?page=1&runStatus=timed_out")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(0, (await get($"{url}?page=1&runStatus=TimedOut&runStatus=cancelled")).Item2.GetProperty("total").GetInt32());
        (await h.Client.PostAsync($"{Jobs}/job-1/resume", null)).EnsureSuccessStatusCode();
        Assert.False((await get($"{url}?limit=5")).Item2.TryGetProperty("byStatus", out _));
        // a time window: from the 3rd newest start (included) to the newest start (excluded)
        var since = starts[2].ToString("O");
        var until = starts[0].ToString("O");
        Assert.Equal(starts.Count(t => t >= starts[2] && t < starts[0]), (await get($"{url}?page=1&since={Uri.EscapeDataString(since)}&until={Uri.EscapeDataString(until)}")).Item2.GetProperty("total").GetInt32());

        // without `page` the answer keeps limit and offset
        var (_, old) = await get($"{url}?limit=2&offset=1");
        Assert.Equal(2, old.GetProperty("items").GetArrayLength());
        Assert.Equal(1, old.GetProperty("offset").GetInt32());
        Assert.Equal(7, old.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task ATimedOutRun_IsWrittenAsTimedOut_EverywhereAndBothSpellingsAreAccepted()
    {
        await using var h = await StartAsync();
        var store = h.Host.Services.GetRequiredService<ICliJobStorageProvider>();
        await store.SaveExecutionAsync(new JobExecution { Id = "slow-1", JobId = "job-1", JobName = "Job D", Status = JobExecutionStatus.TimedOut, StartedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow, Duration = 5 });
        var get = Getter(h.Client);

        Assert.Equal("timed_out", JobExecutionStatus.TimedOut.ToWire());
        Assert.True(JobExecutionStatusNames.TryParse("timed_out", out var a) && a == JobExecutionStatus.TimedOut);
        Assert.True(JobExecutionStatusNames.TryParse("TimedOut", out var b) && b == JobExecutionStatus.TimedOut);
        Assert.False(JobExecutionStatusNames.TryParse("bogus", out _));

        var (_, page) = await get($"{Jobs}/executions?page=1&runStatus=timed_out");
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        Assert.Equal("timed_out", page.GetProperty("items")[0].GetProperty("status").GetString());
        Assert.Equal(1, (await get($"{Jobs}/executions?page=1&runStatus=timedout")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(1, (await get($"{Jobs}/executions?page=1&status=timed_out")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(1, (await get($"{Jobs}/executions?status=timedout")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(1, (await get($"{Jobs}/executions?page=1")).Item2.GetProperty("byStatus").GetProperty("timed_out").GetInt32());
        Assert.False((await get($"{Jobs}/executions?page=1")).Item2.GetProperty("byStatus").TryGetProperty("timedout", out _));
        Assert.Equal(1, (await get($"{Jobs}/job-1/history?status=timed_out")).Item2.GetProperty("total").GetInt32());
        Assert.Equal("timed_out", (await get($"{Jobs}/job-1/history/slow-1")).Item2.GetProperty("status").GetString());
        // the history clear filter
        Assert.Equal(1, (await (await h.Client.DeleteAsync($"{Jobs}/job-1/history?status=timed_out")).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deleted").GetInt32());
    }

    [Fact]
    public async Task Executions_RefuseATimeThatIsNotIso_AndHistoryDeleteRefusesAnUnreadableStatus()
    {
        await using var h = await StartAsync();
        var get = Getter(h.Client);
        foreach (var field in new[] { "since", "until" })
        {
            var (status, body) = await get($"{Jobs}/executions?page=1&{field}=yesterday");
            Assert.Equal(400, status);
            Assert.Equal(field, body.GetProperty("field").GetString());
        }
        Assert.Equal(200, (await get($"{Jobs}/executions?page=1&since=2026-01-01T00:00:00Z&until=2027-01-01")).Item1);

        // a run that must survive: an unreadable status never means "every run"
        (await h.Client.PostAsync($"{Jobs}/chatty/trigger", null)).EnsureSuccessStatusCode();
        await JobTestWaits.IdleAsync((CliJobScheduler)h.Host.Services.GetRequiredService<ICliJobScheduler>());
        foreach (var bad in new[] { "bogus", "failed,completed", "1" })
        {
            var res = await h.Client.DeleteAsync($"{Jobs}/chatty/history?status={Uri.EscapeDataString(bad)}");
            Assert.Equal(400, (int)res.StatusCode);
        }
        var repeated = await h.Client.DeleteAsync($"{Jobs}/chatty/history?status=failed&status=completed");
        Assert.Equal(400, (int)repeated.StatusCode);
        Assert.Equal(1, (await get($"{Jobs}/chatty/history")).Item2.GetProperty("total").GetInt32());
        // a readable one (either spelling of the timed-out status) still deletes
        Assert.Equal(200, (int)(await h.Client.DeleteAsync($"{Jobs}/chatty/history?status=timedout")).StatusCode);
        Assert.Equal(1, (await (await h.Client.DeleteAsync($"{Jobs}/chatty/history?status=completed")).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deleted").GetInt32());
    }
}
