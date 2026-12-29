using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Tasks;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.Tasks.TasksPluginEntry), Id = "tasks", Order = 65)]

namespace Qodalis.Cli.Plugin.Tasks;

/// <summary>
/// The tasks plugin from the Console (or <c>cli.AddPlugin&lt;TasksPluginEntry&gt;()</c>): projects with a board and a list, tasks with a status, people, comments and a
/// history, and one inbox per person (My work). Kept in memory (with a notice in "Needs attention") unless <c>Qodalis.Cli.Plugin.Tasks.EfCore</c>
/// (<c>tasks-efcore</c>) sets a database store. The users plugin says who the accounts are (assignees, mentions, who sees a private project); the jobs plugin runs the
/// daily removal of deleted tasks and the reminders. Other plugins add entries to My work through <see cref="TasksService.MyWork"/>.
/// </summary>
public sealed class TasksPluginEntry : ICliPluginEntry
{
    public IReadOnlyList<string>? Provides => ["tasks"];

    /// <summary>The users plugin says who the accounts are; the jobs plugin runs the daily work (its database is the tasks-efcore entry).</summary>
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["users"] = "*" };

    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["jobs"] = "*" };

    /// <summary>The setting of each kind of notification (the server's notifications have no per-person preferences, so a kind is on or off for everyone).</summary>
    public static readonly IReadOnlyDictionary<string, string> NotifySettingKeys = new Dictionary<string, string>
    {
        ["assigned"] = "notifyAssigned", ["mentioned"] = "notifyMentioned", ["comment"] = "notifyComments", ["status"] = "notifyStatus", ["due"] = "notifyDue", ["overdue"] = "notifyOverdue",
    };

    private static readonly Dictionary<string, (string Label, string Description)> NotifyLabels = new()
    {
        ["assigned"] = ("Notify: assigned to you", "Tell a person when a task is assigned to them"),
        ["mentioned"] = ("Notify: mentioned", "Tell a person when a task or comment mentions them"),
        ["comment"] = ("Notify: comments", "Tell the assignees and watchers of a task about a new comment"),
        ["status"] = ("Notify: status changed", "Tell the watchers of a task when its status changes"),
        ["due"] = ("Notify: due tomorrow", "Put the tasks due tomorrow in the daily digest of their assignees (needs the jobs plugin)"),
        ["overdue"] = ("Notify: overdue", "Put the tasks that became overdue (the last 7 days) in the daily digest of their assignees (needs the jobs plugin)"),
    };

    /// <summary>Its settings (code options of the same keys are their defaults). All but the time zone apply without a restart.</summary>
    public static IReadOnlyList<CliConfigSettingDefinition> Settings
    {
        get
        {
            var list = new List<CliConfigSettingDefinition>
            {
                new()
                {
                    Key = "timeZone", Group = "General", Placeholder = "Europe/Chisinau", Choices = new CliConfigChoicesDeclaration { Provider = "time-zones", AllowCustom = true },
                    // A zone the server's list does not name but the runtime knows (an old alias) is accepted
                    Validate = value => CliConfigValues.AsString(value)?.Trim() is { Length: > 0 } zone && !TasksWhen.IsTimeZone(zone) ? $"{zone} is not an IANA time zone" : null, Label = "Time zone", Type = CliConfigEntryTypes.String, Default = "", RequiresRestart = true, Validation = new CliConfigValidation { Max = 64 },
                    Description = "The IANA time zone (Europe/Chisinau) whose calendar days decide what is overdue, due today or this week, My work and the daily reminders (08:00 in this zone); empty: the time zone of the server",
                },
                new()
                {
                    Key = "allowProjectCreation", Group = "General", Label = "Who may create projects", Description = "everyone: every account with tasks:use; admins: only tasks:admin",
                    Type = CliConfigEntryTypes.Enum, Default = "everyone", Validation = new CliConfigValidation { Options = ["everyone", "admins"] },
                },
                new()
                {
                    Key = "deletedTaskDays", Group = "General", Unit = "days", Label = "Deleted task days", Description = "A deleted task is kept this many days, then removed for good by the daily cleanup",
                    Type = CliConfigEntryTypes.Number, Default = 30, Validation = new CliConfigValidation { Min = 1, Max = 3650 },
                },
                new()
                {
                    Key = "flowTasksPerRun", Group = "Flows", Unit = "tasks", Label = "Tasks a flow creates per run", Type = CliConfigEntryTypes.Number, Default = FlowRules.DefaultFlowTasksPerRun, Validation = new CliConfigValidation { Min = 0, Max = 100000 },
                    Description = "The most tasks the steps of one run of a flow create; the next one fails with limit_reached. 0: no limit",
                },
                new()
                {
                    Key = "flowTasksPerHour", Group = "Flows", Unit = "tasks", Label = "Tasks a flow creates per hour", Type = CliConfigEntryTypes.Number, Default = FlowRules.DefaultFlowTasksPerHour, Validation = new CliConfigValidation { Min = 0, Max = 1000000 },
                    Description = "The most tasks the steps of one flow create in an hour, over all its runs; the next one fails with limit_reached. 0: no limit",
                },
                new()
                {
                    Key = "defaultStatuses", Group = "Projects",
                    Items = new CliConfigItems
                    {
                        Fields =
                        [
                            new() { Key = "name", Label = "Name", Type = CliConfigEntryTypes.String, Required = true, Validation = new CliConfigValidation { Max = 60 }, Placeholder = "In review" },
                            new() { Key = "category", Label = "Category", Type = CliConfigEntryTypes.Enum, Required = true, Validation = new CliConfigValidation { Options = ["todo", "active", "done"] } },
                            new() { Key = "color", Label = "Color", Type = CliConfigEntryTypes.String, Validation = new CliConfigValidation { Max = 20 }, Placeholder = "#3b82f6" },
                        ],
                    },
                    // The rules of a workflow: one todo, one done, at most 20 (the rows are checked field by field first)
                    Validate = value => value is JsonArray rows
                        ? TasksRules.WorkflowProblems([.. rows.OfType<JsonObject>().Select((row, i) => (i.ToString(), CliConfigValues.AsString(row["category"]) ?? ""))]) is { Count: > 0 } problems ? problems[0].Replace("a project keeps", "needs").Replace("a project has at most", "at most") : null
                        : null, Label = "Default statuses", Type = CliConfigEntryTypes.Json,
                    Description = "The statuses of a new project, in order: a list of { name, category (todo, active, done), color? }; it keeps at least one todo and one done status and at most 20",
                    Default = new JsonArray([.. TasksRules.DefaultStatuses.Select(s => (JsonNode?)new JsonObject { ["name"] = s.Name, ["category"] = s.Category, ["color"] = s.Color })]),
                },
            };
            foreach (var kind in NotifyKinds.All)
                list.Add(new() { Key = NotifySettingKeys[kind], Group = "Notifications", Label = NotifyLabels[kind].Label, Description = NotifyLabels[kind].Description, Type = CliConfigEntryTypes.Boolean, Default = true });
            return list;
        }
    }

    public void Register(CliPluginContext context)
    {
        var settings = context.BootSettings(new CliPluginSettingsOptions { Title = "Tasks", Description = "Projects, tasks, a board and My work", Settings = [.. Settings] });
        var timeZone = settings.Text("timeZone");
        if (timeZone.Length > 0 && !TasksWhen.IsTimeZone(timeZone))
        {
            Console.Error.WriteLine($"tasks: the time zone {timeZone} is not an IANA time zone: using the server's");
            timeZone = "";
        }
        context.Builder.AddTasks(t => t.SetTimeZone(timeZone.Length > 0 ? timeZone : null).SetSettings(() => ReadSettings(settings)));
    }

    private static int WholeCount(CliStoredConfigProvider settings, string key, int fallback)
    {
        var value = settings.Number(key, fallback);
        return value >= 0 && value <= int.MaxValue ? (int)Math.Floor(value) : fallback;
    }

    /// <summary>The live settings.</summary>
    public static TasksSettings ReadSettings(CliStoredConfigProvider settings)
    {
        var days = settings.Number("deletedTaskDays", 30);
        var statuses = new List<DefaultStatus>();
        if (settings.GetValue("settings", "defaultStatuses") is JsonArray raw)
        {
            foreach (var item in raw)
            {
                if (item is JsonObject o && o["name"] is JsonValue n && n.TryGetValue<string>(out var name) && o["category"] is JsonValue c && c.TryGetValue<string>(out var category) && TasksKinds.Categories.Contains(category))
                    statuses.Add(new DefaultStatus(name, category, o["color"] is JsonValue col && col.TryGetValue<string>(out var color) ? color : null));
            }
        }
        return new TasksSettings
        {
            AllowProjectCreation = settings.Text("allowProjectCreation") == "admins" ? "admins" : "everyone",
            DeletedTaskDays = days > 0 ? (int)days : 30,
            DefaultStatuses = statuses.Count > 0 ? [.. statuses.Take(TasksLimits.StatusesPerProject)] : TasksRules.DefaultStatuses,
            FlowTasksPerRun = WholeCount(settings, "flowTasksPerRun", FlowRules.DefaultFlowTasksPerRun),
            FlowTasksPerHour = WholeCount(settings, "flowTasksPerHour", FlowRules.DefaultFlowTasksPerHour),
            Notify = NotifyKinds.All.ToDictionary(k => k, k => settings.Flag(NotifySettingKeys[k], true)),
        };
    }
}
