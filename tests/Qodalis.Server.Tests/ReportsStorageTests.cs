using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Plugin.Reports.EfCore;
using static Qodalis.Server.Tests.ReportsTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The plugin on its EF Core store (SQLite): reports, runs, schedules and favorites survive a restart.</summary>
public sealed class ReportsStorageTests
{
    private const string UiReport = """
    {"id":"adhoc","title":"Ad hoc","parameters":[],"datasets":[{"id":"d","source":{"provider":"code","source":"app.stats"},"columns":[{"key":"day","type":"date"},{"key":"n","type":"integer"}]}],"blocks":[{"id":"t","type":"table","dataset":"d"}]}
    """;

    private static Task<ReportsTestHost> StartAsync(string db) => ReportsTestHost.StartAsync(qd: c => c.AddReportsEfCore(o => o.UseSqlite($"Data Source={db}")));

    [Fact]
    public async Task EverythingSurvivesARestart_AndScheduleJobsComeBack()
    {
        var db = Path.Combine(Path.GetTempPath(), $"qd-reports-{Guid.NewGuid():N}.db");
        try
        {
            string runId, scheduleId;
            await using (var h = await StartAsync(db))
            {
                Assert.Equal(HttpStatusCode.Created, (await h.PostAsync(Api, UiReport, Admin)).Status);
                await h.SendAsync(HttpMethod.Get, $"{Api}/adhoc/export?format=csv", null, Admin);
                runId = (await h.GetAsync($"{Api}/adhoc/runs", Admin)).Body.GetProperty("items")[0].GetProperty("id").GetString()!;
                scheduleId = (await h.PostAsync($"{Api}/adhoc/schedules", new { name = "Daily", cron = "0 8 * * *", timeZone = "Europe/Berlin", formats = new[] { "csv" } }, Admin)).Body.GetProperty("id").GetString()!;
                await h.JsonAsync(HttpMethod.Put, $"{Api}/adhoc/favorite", null, "fan;reports:read,reports:run");
                // a stale version is refused by the database, atomically
                var (stale, error) = await h.PutAsync($"{Api}/adhoc", System.Text.Json.JsonDocument.Parse(UiReport.Replace("{\"id\"", "{\"version\":9,\"id\"")).RootElement, Admin);
                Assert.Equal(HttpStatusCode.Conflict, stale);
                Assert.Equal("stale_version", Code(error));
            }
            SqliteConnection.ClearAllPools();
            await using (var h = await StartAsync(db))
            {
                var (_, report) = await h.GetAsync($"{Api}/adhoc", Admin);
                Assert.Equal("Ad hoc", report.GetProperty("title").GetString());
                Assert.Equal(1, report.GetProperty("version").GetInt32());
                var (_, run) = await h.GetAsync($"{Api}/adhoc/runs/{runId}", Admin);
                Assert.True(run.GetProperty("rowsKept").GetBoolean());
                Assert.Equal(3, run.GetProperty("datasets").GetProperty("d").GetProperty("rows").GetArrayLength());
                // the file of the run is cached with it: the stored run exports again
                Assert.Equal(HttpStatusCode.OK, (await h.SendAsync(HttpMethod.Get, $"{Api}/adhoc/runs/{runId}/export?format=csv", null, Admin)).StatusCode);
                Assert.Equal("Europe/Berlin", (await h.GetAsync($"{Api}/adhoc/schedules", Admin)).Body[0].GetProperty("timeZone").GetString());
                Assert.True((await h.GetAsync(Api, "fan;reports:read")).Body.GetProperty("items").EnumerateArray().First(i => i.GetProperty("id").GetString() == "adhoc").GetProperty("favorite").GetBoolean());
                await h.Service.SyncJobsAsync();
                Assert.True(h.Inner.Host.Services.GetRequiredService<Qodalis.Server.Abstractions.Jobs.IQdJobRegistry>().IsRegistered($"reports:schedule:{scheduleId}"));
                Assert.Equal(HttpStatusCode.NoContent, (await h.DeleteAsync($"{Api}/adhoc", Admin)).Status);
                Assert.Empty(await h.Store.ListSchedulesAsync("adhoc"));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                File.Delete(db);
            }
            catch (IOException)
            {
            }
        }
    }
}

public sealed class SqlNamesTests
{
    [Theory]
    [InlineData("SELECT * FROM t WHERE a = @min AND b = @max", "min,max")]
    [InlineData("SELECT '@no', \"@nope\", `@nah`, [@neither] FROM t WHERE x = @yes", "yes")]
    [InlineData("SELECT 1 -- @comment\n, @after /* @block */", "after")]
    [InlineData("SELECT @@version, @x", "x")]
    [InlineData("SELECT $$ @quoted $$, $tag$ @tagged $tag$, @free", "free")]
    [InlineData("SELECT @a, @a, @b", "a,b")]
    [InlineData("SELECT 'it''s @in', @out", "out")]
    [InlineData("SELECT a@b.com, @9nope, @_ok", "b,_ok")]
    public void OnlyTheNamesTheQueryUsesAreFound(string sql, string expected) =>
        Assert.Equal(expected.Split(','), SqlNames.ParameterNames(sql).ToArray());
}
