using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Tasks;

namespace Qodalis.Server.Demo;

/// <summary>
/// The demo project of the tasks plugin: <c>DEMO</c> with a few tasks, made at the start when the database holds no project yet (anyone with
/// <c>tasks:use</c> sees it). It runs after the users seed, so the people exist, and never fails the start.
/// </summary>
public sealed class DemoTasksSeed(TasksService tasks, ILogger<DemoTasksSeed> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var caller = TasksCaller.System;
            var existing = await tasks.ListProjectsAsync(caller, new Dictionary<string, string?> { ["archived"] = "all", ["size"] = "1" });
            if (existing["total"]!.GetValue<int>() > 0) return;
            await tasks.CreateProjectAsync(caller, new JsonObject { ["key"] = "DEMO", ["name"] = "Demo project", ["description"] = "A few tasks to try the board, the list and My work." });
            var statuses = (await tasks.ListStatusesAsync(caller, "DEMO"))["items"]!.AsArray();
            string Status(string name) => statuses.First(s => s!["name"]!.GetValue<string>() == name)!["id"]!.GetValue<string>();
            var bug = await tasks.AddLabelAsync(caller, "DEMO", new JsonObject { ["name"] = "bug", ["color"] = "#ef4444" });
            var seed = new[]
            {
                new JsonObject { ["title"] = "Write the welcome page", ["priority"] = "high", ["description"] = "Short and friendly." },
                new JsonObject { ["title"] = "Fix the sign-in redirect", ["priority"] = "urgent", ["labels"] = new JsonArray(bug["id"]!.GetValue<string>()), ["statusId"] = Status("In progress") },
                new JsonObject { ["title"] = "Review the pricing copy", ["priority"] = "medium", ["statusId"] = Status("Review"), ["dueAt"] = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd") },
                new JsonObject { ["title"] = "Set up the staging server", ["priority"] = "low", ["statusId"] = Status("Done") },
                new JsonObject { ["title"] = "Plan the next release", ["priority"] = "none", ["statusId"] = Status("To do") },
            };
            foreach (var task in seed)
            {
                task["project"] = "DEMO";
                await tasks.CreateTaskAsync(caller, task);
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, "[demo] seeding the demo project failed");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
