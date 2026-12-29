using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Plugin.Users.Stores;

namespace Qodalis.Server.Demo;

/// <summary>
/// Flows and tasks together: when a task of <c>DEMO</c> moves to a done status the flow <c>demo-comment-on-done</c> comments on it. The flow is a member of
/// DEMO (member kind <c>flow</c>; a project admin adds and removes it in the members list) and has been granted <c>tasks:use</c>. Made once, as an ordinary
/// flow (editable in the Console); the demo's own accounts need <c>flows:read</c> to see it. It runs after the users and the tasks seeds and never fails the start.
/// </summary>
public sealed class DemoFlowTasksSeed(FlowsService flows, IFlowsStore flowStore, ITasksStore tasks, IUserStore users, ILogger<DemoFlowTasksSeed> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            const string name = "demo-comment-on-done";
            var flow = await flowStore.GetFlowAsync(name, cancellationToken);
            if (flow == null)
            {
                var definition = new JsonObject
                {
                    ["schema"] = 1,
                    ["permissions"] = new JsonArray("tasks:use"),
                    ["nodes"] = new JsonArray(
                        new JsonObject { ["id"] = "trigger", ["type"] = "trigger.task", ["config"] = new JsonObject { ["on"] = new JsonArray("moved"), ["project"] = "DEMO", ["toCategory"] = "done" } },
                        new JsonObject
                        {
                            ["id"] = "cheer", ["type"] = "tasks.comment",
                            ["config"] = new JsonObject
                            {
                                ["ref"] = "{{ trigger.input.task.ref }}",
                                ["body"] = "Well done: \"{{ trigger.input.task.title }}\" is {{ trigger.input.task.status.name }}. (A comment from the demo flow.)",
                            },
                        }),
                    ["edges"] = new JsonArray(new JsonObject { ["id"] = "e1", ["from"] = "trigger", ["to"] = "cheer", ["port"] = "out" }),
                };
                var created = await flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest
                {
                    Name = name, Title = "Comment on finished tasks",
                    Description = "When a task of the project DEMO moves to a done status, the flow comments on it. It is a member of DEMO and may use tasks.",
                    Definition = definition,
                }, ct: cancellationToken);
                await flows.PublishAsync(FlowsService.SystemCaller, created.Id, null, cancellationToken);
                await flows.SetEnabledAsync(FlowsService.SystemCaller, created.Id, true, cancellationToken);
                flow = await flowStore.GetFlowAsync(name, cancellationToken);
            }
            var project = await tasks.GetProjectByKeyAsync("DEMO");
            if (flow == null || project == null) return;
            // DEMO needs a person with the role admin (a project's members cannot be saved without one): `root`, plus the flow as a member
            var root = await users.GetUserAsync("root");
            var members = (await tasks.GetMembersAsync(project.Id)).ToList();
            // Members that are accounts of an earlier start (the ids were random then) are dropped: they would read as raw ids
            var accounts = (await users.GetUsersAsync()).Select(u => u.Id).ToHashSet();
            var wanted = members.Where(m => m.Kind != "user" || accounts.Contains(m.SubjectId)).ToList();
            if (root != null && !wanted.Any(m => m.Kind == "user" && m.SubjectId == root.Id && m.Role == "admin")) wanted.Add(new MemberRecord(project.Id, "user", root.Id, "admin"));
            if (!wanted.Any(m => m.Kind == "flow" && m.SubjectId == flow.Id)) wanted.Add(new MemberRecord(project.Id, "flow", flow.Id, "member"));
            if (wanted.Count != members.Count || !wanted.SequenceEqual(members)) await tasks.ReplaceMembersAsync(project.Id, wanted, DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"));
        }
        catch (Exception e)
        {
            logger.LogError(e, "[demo] seeding the demo flow failed");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
