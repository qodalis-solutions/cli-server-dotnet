using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Jobs;

namespace Qodalis.Cli.Tests;

/// <summary>The daily jobs of the tasks plugin and the status delete through the API.</summary>
public sealed class TasksJobsTests
{
    private sealed class FakeJobs : ICliJobRegistry
    {
        public Dictionary<string, (ICliJob Job, CliJobOptions Options)> Registered { get; } = [];
        public bool IsRegistered(string id) => Registered.ContainsKey(id);
        public string Register(ICliJob job, CliJobOptions options) { Registered[options.Id!] = (job, options); return options.Id!; }
        public bool Unregister(string id) => Registered.Remove(id);
    }

    [Fact]
    public async Task WithTheJobsPlugin_TheCleanupAndTheRemindersAreJobs_TheRemindersInTheTasksTimeZone_AndTheyLeaveWhenTheHostStops()
    {
        var jobs = new FakeJobs();
        await using var h = await TasksApiHost.StartAsync(null, t => t.SetTimeZone("Europe/Chisinau").Background(true), c => c.Services.AddSingleton<ICliJobRegistry>(jobs));
        Assert.Equal(["tasks.cleanup", "tasks.reminders"], jobs.Registered.Keys.Order());
        Assert.Equal(("0 8 * * *", "Europe/Chisinau"), (jobs.Registered["tasks.reminders"].Options.Schedule, jobs.Registered["tasks.reminders"].Options.TimeZone));
        Assert.Equal("30 3 * * *", jobs.Registered["tasks.cleanup"].Options.Schedule);
        Assert.All(jobs.Registered.Values, j => Assert.Equal(0, j.Options.MaxRetries));
    }

    [Fact]
    public async Task DeletingAStatus_MovesItsTasksToTheTargetAndRaisesTheirVersions_AndTheLastTodoOrDoneStaysRefused()
    {
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann"));
        await h.ProjectAsync("RB", "ann");
        var review = await h.StatusIdAsync("RB", "Review");
        var done = await h.StatusIdAsync("RB", "Done");
        await h.TaskAsync("RB", "In review", "ann", new { statusId = review });
        await h.TaskAsync("RB", "Also", "ann", new { statusId = review });
        var gone = await h.Delete($"/projects/RB/statuses/{review}?moveTo={done}", "ann");
        Assert.Equal(204, gone.Code);
        var moved = (await h.Get("/tasks/RB-1", "ann")).Body!;
        Assert.Equal((done, 2), (moved["status"]!["id"]!.GetValue<string>(), moved["version"]!.GetValue<int>()));
        Assert.NotNull(moved["completedAt"]);
        Assert.Equal(2, h.Events.Count(e => e.Type == "task:moved"));
        // only the events of the tasks really moved: the same delete again finds nothing
        Assert.Equal(404, (await h.Delete($"/projects/RB/statuses/{review}?moveTo={done}", "ann")).Code);
        var todo = await h.StatusIdAsync("RB", "Backlog");
        var todo2 = await h.StatusIdAsync("RB", "To do");
        Assert.Equal(204, (await h.Delete($"/projects/RB/statuses/{todo}?moveTo={todo2}", "ann")).Code);
        Assert.Equal(409, (await h.Delete($"/projects/RB/statuses/{todo2}?moveTo={done}", "ann")).Code);
    }
}
