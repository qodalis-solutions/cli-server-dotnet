using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Extensions;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>
/// The lists the tasks steps and filters pick from, each limited to what the caller may see (the service's own access rules): <c>tasks.projects</c> (the key), <c>tasks.statuses</c>,
/// <c>tasks.people</c> (the account id), <c>tasks.labels</c> and <c>tasks.tasks</c> (the ref, <c>RB-42</c>); the last four take the project's key as the param <c>project</c>.
/// What the service refuses a caller (no <c>tasks:use</c>, a project they cannot see, no such project) is an empty list, so a picker degrades to text.
/// </summary>
internal static class TasksChoices
{
    private static readonly string[] Permission = [TasksNames.Use, TasksNames.Admin];

    private static TasksCaller CallerOf(QdConfigChoiceRequest request)
    {
        var context = request.Caller;
        if (context == null) return TasksCaller.System;
        var who = context.Caller;
        return new TasksCaller { UserId = who?.UserId, UserName = who?.UserName, Permissions = who?.Permissions, Can = context.HasPermission };
    }

    private static string? Project(QdConfigChoiceRequest request) => request.Params.TryGetValue("project", out var key) && key.Trim().Length > 0 ? key.Trim().ToUpperInvariant() : null;

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static Dictionary<string, string?> Query(QdConfigChoiceRequest request, string? project = null)
    {
        var query = new Dictionary<string, string?> { ["page"] = "1", ["size"] = "50" };
        if (!string.IsNullOrWhiteSpace(request.Q)) query["q"] = request.Q.Trim();
        if (project != null) query["project"] = project;
        return query;
    }

    private static QdConfigChoiceProvider Safely(Func<QdConfigChoiceRequest, TasksService, Task<IReadOnlyList<QdConfigChoice>>> list, QdBuilder builder) => async request =>
    {
        if (builder.RuntimeServices?.GetService<TasksService>() is not { } tasks) return [];
        try
        {
            return await list(request, tasks);
        }
        catch (Exception)
        {
            return [];
        }
    };

    public static void Add(QdBuilder builder)
    {
        var options = new QdChoiceProviderOptions { Permission = Permission, Replace = true };
        builder.AddChoiceProvider("tasks.projects", Safely(async (r, tasks) =>
        {
            var page = await tasks.ListProjectsAsync(CallerOf(r), Query(r));
            return [.. (page["items"] as JsonArray ?? []).OfType<JsonObject>().Select(p => new QdConfigChoice
            {
                Value = Text(p["key"]) ?? "",
                Label = $"{Text(p["key"])} · {Text(p["name"])}",
                Badge = p["archivedAt"] != null ? "archived" : null,
            })];
        }, builder), options);
        builder.AddChoiceProvider("tasks.statuses", Safely(async (r, tasks) =>
        {
            if (Project(r) is not { } key) return [];
            var list = await tasks.ListStatusesAsync(CallerOf(r), key);
            return [.. (list["items"] as JsonArray ?? []).OfType<JsonObject>().Select(s => new QdConfigChoice { Value = Text(s["name"]) ?? "", Description = Text(s["category"]) })];
        }, builder), options);
        builder.AddChoiceProvider("tasks.people", Safely(async (r, tasks) =>
        {
            if (Project(r) is not { } key) return [];
            var page = await tasks.PeopleListAsync(CallerOf(r), Query(r, key));
            return [.. (page["items"] as JsonArray ?? []).OfType<JsonObject>().Select(u => new QdConfigChoice { Value = Text(u["id"]) ?? "", Label = Text(u["name"]), Description = Text(u["id"]) })];
        }, builder), options);
        builder.AddChoiceProvider("tasks.labels", Safely(async (r, tasks) =>
        {
            if (Project(r) is not { } key) return [];
            var list = await tasks.ListLabelsAsync(CallerOf(r), key);
            return [.. (list["items"] as JsonArray ?? []).OfType<JsonObject>().Select(l => new QdConfigChoice { Value = Text(l["name"]) ?? "" })];
        }, builder), options);
        builder.AddChoiceProvider("tasks.tasks", Safely(async (r, tasks) =>
        {
            var page = await tasks.ListTasksAsync(CallerOf(r), Query(r, Project(r)));
            return [.. (page["items"] as JsonArray ?? []).OfType<JsonObject>().Select(t => new QdConfigChoice
            {
                Value = Text(t["ref"]) ?? "",
                Label = $"{Text(t["ref"])} · {Text(t["title"])}",
                Description = t["status"] is JsonObject status ? Text(status["name"]) : null,
            })];
        }, builder), options);
    }
}
