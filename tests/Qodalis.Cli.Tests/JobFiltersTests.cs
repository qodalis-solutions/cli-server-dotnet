using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Jobs;

namespace Qodalis.Cli.Tests;

/// <summary>
/// The server-side job filters of <c>/jobs/stats</c> and <c>/jobs/executions</c> (<c>search</c>, <c>status</c>,
/// <c>tag</c>, <c>group</c>), announced as <c>jobs.filters</c> in <c>/capabilities</c> (qodalis-console#91).
/// </summary>
public class JobFiltersTests
{
    private const string Jobs = "/api/v1/qcli/jobs";

    private sealed class FailingJob : ICliJob
    {
        public Task ExecuteAsync(ICliJobExecutionContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("boom");
    }

    private static Task<McpPlainHost> StartAsync(int bulk = 0) => McpPlainHost.StartAsync(cli =>
    {
        cli.AddJob(new McpNoopJob(), o => { o.Id = "fetch-bnr"; o.Name = "Fetch BNR rates"; o.Description = "National Bank of Romania"; o.Group = "banks"; o.Interval = TimeSpan.FromHours(1); o.Tags = ["country:ro", "bank"]; });
        cli.AddJob(new McpNoopJob(), o => { o.Id = "fetch-maib"; o.Name = "Fetch MAIB rates"; o.Group = "banks"; o.Interval = TimeSpan.FromHours(1); o.Tags = ["country:md", "bank"]; });
        cli.AddJob(new FailingJob(), o => { o.Id = "broken"; o.Name = "Broken"; o.Group = "system"; o.Interval = TimeSpan.FromHours(1); o.MaxRetries = 0; });
        cli.AddJob(new McpNoopJob(), o => { o.Id = "cleanup"; o.Name = "Cleanup"; o.Description = "Removes old runs"; o.Interval = TimeSpan.FromHours(1); });
        for (var i = 0; i < bulk; i++)
        {
            var n = i;
            cli.AddJob(new McpNoopJob(), o => { o.Id = $"bulk-{n:0000}"; o.Name = $"Bulk {n}"; o.Interval = TimeSpan.FromHours(1); });
        }
    });

    private static async Task<JsonElement> GetAsync(HttpClient client, string url)
    {
        var res = await client.GetAsync(url);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static List<string> JobIds(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("jobId").GetString()!).Distinct().Order().ToList();

    private static List<string> StatJobs(JsonElement stats) =>
        stats.GetProperty("jobs").EnumerateArray().Select(e => e.GetProperty("jobId").GetString()!).Order().ToList();

    private static async Task RunAllAsync(McpPlainHost h, params string[] ids)
    {
        foreach (var id in ids) (await h.Client.PostAsync($"{Jobs}/{id}/trigger", null)).EnsureSuccessStatusCode();
        await JobTestWaits.IdleAsync((CliJobScheduler)h.Host.Services.GetRequiredService<ICliJobScheduler>());
    }

    [Fact]
    public async Task Capabilities_AnnounceTheFilters()
    {
        await using var h = await StartAsync();
        var caps = await GetAsync(h.Client, "/api/v1/qcli/capabilities");
        Assert.Equal(["search", "status", "tag", "group", "runStatus", "jobState"], caps.GetProperty("jobs").GetProperty("filters").EnumerateArray().Select(f => f.GetString()).ToList());
    }

    [Fact]
    public async Task Search_MatchesIdNameDescriptionAndGroup_IgnoringCase()
    {
        await using var h = await StartAsync();
        await RunAllAsync(h, "fetch-bnr", "fetch-maib", "broken", "cleanup");
        Assert.Equal(["fetch-bnr", "fetch-maib"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?search=FETCH")));
        Assert.Equal(["fetch-bnr"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?search=romania")));
        Assert.Equal(["cleanup"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?search=old%20runs")));
        Assert.Equal(["broken"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?search=SYSTEM")));
        Assert.Equal(["fetch-maib"], JobIds(await GetAsync(h.Client, $"{Jobs}/executions?search=maib")));
        var none = await GetAsync(h.Client, $"{Jobs}/stats?search=nothing-like-this");
        Assert.Equal(0, none.GetProperty("totals").GetProperty("total").GetInt32());
        Assert.Empty(StatJobs(none));
    }

    [Fact]
    public async Task Filters_CombineWithAndAndWithTheJobIds()
    {
        await using var h = await StartAsync();
        await RunAllAsync(h, "fetch-bnr", "fetch-maib", "broken", "cleanup");
        Assert.Equal(["fetch-bnr"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?search=fetch&tag=country:ro&group=banks")));
        Assert.Equal(["fetch-maib"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?search=fetch&tag=bank&job=fetch-maib,cleanup")));
        Assert.Empty(StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?search=fetch&group=system")));
        Assert.Equal(["fetch-bnr"], JobIds(await GetAsync(h.Client, $"{Jobs}/executions?search=bnr&tag=bank")));
    }

    [Fact]
    public async Task Status_FiltersByTheJobState_OnStatsAndExecutions()
    {
        await using var h = await StartAsync();
        await RunAllAsync(h, "fetch-bnr", "fetch-maib", "broken", "cleanup");
        (await h.Client.PostAsync($"{Jobs}/cleanup/pause", null)).EnsureSuccessStatusCode();
        (await h.Client.PostAsync($"{Jobs}/fetch-maib/stop", null)).EnsureSuccessStatusCode();

        Assert.Equal(["cleanup"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?status=paused")));
        Assert.Equal(["fetch-maib"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?status=stopped")));
        Assert.Equal(["broken", "fetch-bnr"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?status=active")));
        Assert.Equal(["broken"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?status=failing")));
        Assert.Equal(["broken", "cleanup", "fetch-bnr", "fetch-maib"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?status=all")));
        Assert.Equal(["broken"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?status=failing&search=b")));

        // on executions `status` is the run's status; the words that only name a job state select jobs
        Assert.Equal(["cleanup"], JobIds(await GetAsync(h.Client, $"{Jobs}/executions?status=paused")));
        Assert.Equal(["broken"], JobIds(await GetAsync(h.Client, $"{Jobs}/executions?status=failing")));
        Assert.Equal(["broken"], JobIds(await GetAsync(h.Client, $"{Jobs}/executions?status=failed")));
        Assert.Equal(["cleanup", "fetch-bnr", "fetch-maib"], JobIds(await GetAsync(h.Client, $"{Jobs}/executions?status=completed")));
    }

    [Fact]
    public async Task Search_AlsoMatchesTags_AndGroupIgnoresCase_AndAnUnknownStatusOnStatsIs400()
    {
        await using var h = await StartAsync();
        await RunAllAsync(h, "fetch-bnr", "fetch-maib", "broken", "cleanup");
        Assert.Equal(["fetch-maib"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?search=COUNTRY:MD")));
        Assert.Equal(["fetch-bnr", "fetch-maib"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?search=bank&group=BANKS")));
        Assert.Equal(["fetch-bnr"], StatJobs(await GetAsync(h.Client, $"{Jobs}/stats?tag=bank&tag=country:ro")));
        var bad = await h.Client.GetAsync($"{Jobs}/stats?status=weird");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
        var body = await bad.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("INVALID_QUERY", body.GetProperty("code").GetString());
        Assert.Equal("status must be one of: all, active, running, paused, stopped, failing", body.GetProperty("error").GetString());
        // on executions `running` stays the run status (nothing runs now)
        Assert.Empty(JobIds(await GetAsync(h.Client, $"{Jobs}/executions?status=running")));
    }

    [Fact]
    public async Task FiveHundredJobs_ASearchNeedsNoIdList()
    {
        await using var h = await StartAsync(bulk: 500);
        var jobs = await GetAsync(h.Client, Jobs);
        Assert.Equal(504, jobs.GetArrayLength());
        // "b" matches 501 of them (bulk-*, broken, banks): no job ids in the URL
        var stats = await GetAsync(h.Client, $"{Jobs}/stats?search=b&buckets=4");
        Assert.Equal(4, stats.GetProperty("buckets").GetArrayLength());
        Assert.Equal(0, stats.GetProperty("totals").GetProperty("total").GetInt32());

        await RunAllAsync(h, "bulk-0001", "bulk-0499", "cleanup");
        stats = await GetAsync(h.Client, $"{Jobs}/stats?search=b");
        Assert.Equal(["bulk-0001", "bulk-0499"], StatJobs(stats));
        var runs = await GetAsync(h.Client, $"{Jobs}/executions?search=b&limit=100");
        Assert.Equal(2, runs.GetProperty("total").GetInt32());
    }
}
