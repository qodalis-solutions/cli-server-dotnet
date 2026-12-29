using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Expressions;
using Qodalis.Server.Parameters;
using ParameterList = Qodalis.Server.Parameters.Parameters;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>The statuses of a task.</summary>
public static class FlowTaskStatuses
{
    public const string Open = "open", Completed = "completed", Cancelled = "cancelled", Expired = "expired";

    public static readonly IReadOnlyList<string> All = [Open, Completed, Cancelled, Expired];
}

/// <summary>A person as a task keeps them: the account id and the name shown.</summary>
public sealed record FlowTaskPerson(string Id, string Name);

/// <summary>A task for people (contract section 7c) as stored and as the API answers it.</summary>
public sealed record FlowTaskRecord
{
    public string Id { get; init; } = "";
    public string RunId { get; init; } = "";
    public string FlowId { get; init; } = "";
    public string FlowName { get; init; } = "";
    public string NodeId { get; init; } = "";
    public int Visit { get; init; } = 1;
    public string Title { get; init; } = "";
    public string? Description { get; init; }

    /// <summary>A parameter list (section 7b): what the person fills in.</summary>
    public JsonArray Form { get; init; } = [];

    /// <summary><c>[{ name, title?, style? }]</c>: the buttons (their names are the ports of the step).</summary>
    public JsonArray Outcomes { get; init; } = [];

    public FlowActors Actors { get; init; } = new();
    public string Status { get; init; } = FlowTaskStatuses.Open;
    public FlowTaskPerson? ClaimedBy { get; init; }
    public string? ClaimedAt { get; init; }
    public FlowTaskPerson? CompletedBy { get; init; }
    public string? CompletedAt { get; init; }
    public string? Outcome { get; init; }
    public JsonObject? Values { get; init; }
    public string? Comment { get; init; }
    public string? DueAt { get; init; }
    public string? RemindAt { get; init; }
    public string CreatedAt { get; init; } = "";

    /// <summary>A copy that shares no JSON with this one.</summary>
    public FlowTaskRecord Copy() => this with { Form = (JsonArray)Form.DeepClone(), Outcomes = (JsonArray)Outcomes.DeepClone(), Values = (JsonObject?)Values?.DeepClone() };
}

/// <summary>What a task list is of: the actor keys of the caller (lower-cased names and groups, the permissions an actor row holds) and who they are.</summary>
public sealed record FlowTaskMine(string UserId, IReadOnlyList<FlowActorKey> Keys);

public sealed record FlowTaskQuery
{
    public IReadOnlyList<string>? Status { get; init; }

    /// <summary>A flow id or name.</summary>
    public string? Flow { get; init; }

    /// <summary>A run id: only the tasks of that run.</summary>
    public string? Run { get; init; }

    /// <summary>
    /// The time reads are made at: an <c>open</c> task whose due time passed is not open then but <c>expired</c> (reads never write; the sweep and the actions
    /// make it so in the store). Null: the stored status.
    /// </summary>
    public string? Now { get; init; }

    /// <summary>Null: every task. Else the open or closed tasks whose actors hold one of the keys, plus those the user claimed.</summary>
    public FlowTaskMine? Mine { get; init; }

    public FlowPageRequest Paging { get; init; } = new(1, 20);
}

/// <summary>What the person completed a task with.</summary>
public sealed record FlowTaskAnswer(string Outcome, JsonObject? Values, string? Comment);

/// <summary>The rules of the step <c>human.task</c> and its outcomes.</summary>
public static class FlowTasks
{
    public const string Permission = "flows:tasks";

    public static readonly IReadOnlyList<string> Styles = ["default", "primary", "success", "warning", "danger"];
    public static readonly Regex OutcomeNamePattern = new(@"^[a-z][a-zA-Z0-9_]{0,39}\z", RegexOptions.CultureInvariant);

    /// <summary>Names an outcome may not take: they are ports of the step besides the outcomes.</summary>
    public static readonly IReadOnlySet<string> ReservedOutcomes = new HashSet<string>(["timeout", "error"], StringComparer.Ordinal);

    public const int MaxOutcomes = 10;
    public const double MaxTaskDurationMs = 30d * 86_400_000;

    /// <summary>approve and reject, the outcomes of a task that names none.</summary>
    public static JsonArray DefaultOutcomes() => new(
        new JsonObject { ["name"] = "approve", ["title"] = "Approve", ["style"] = "primary" },
        new JsonObject { ["name"] = "reject", ["title"] = "Reject", ["style"] = "danger" });

    /// <summary>The outcomes of a step's config: the written list, else approve and reject.</summary>
    public static JsonArray OutcomesOf(JsonObject config) => config["outcomes"] is JsonArray { Count: > 0 } list ? (JsonArray)list.DeepClone() : DefaultOutcomes();

    /// <summary>The ports of a task step: one per outcome, <c>timeout</c> when <c>due</c> is set.</summary>
    public static IReadOnlyList<string> Ports(JsonObject config)
    {
        var ports = OutcomesOf(config).Select(o => o is JsonObject obj && FlowExpression.IsString(obj["name"], out var name) ? name : "").Where(n => n.Length > 0).ToList();
        var due = config["due"];
        if (due != null && !(FlowExpression.IsString(due, out var text) && text.Length == 0)) ports.Add("timeout");
        return ports;
    }

    private static FlowIssue Problem(string code, string field, string message) => new(code, message, "error", Field: field);

    /// <summary>The problems of the settings of a <c>human.task</c> node (as written: templates are checked when rendered). Each carries only its field; the validator adds the node.</summary>
    public static List<FlowIssue> Validate(JsonObject config)
    {
        var output = new List<FlowIssue>();
        const string needActors = "a task needs actors: users, groups or a permission";
        if (!config.ContainsKey("actors")) output.Add(Problem("missing_field", "actors", needActors));
        else
        {
            foreach (var i in FlowActorRules.Validate(config["actors"], "actors")) output.Add(Problem(i.Code, i.Field, i.Message));
            if (config["actors"] is JsonObject actors && (FlowActors.FromJson(actors) ?? new FlowActors()).IsEmpty) output.Add(Problem("missing_field", "actors", needActors));
        }
        foreach (var i in ParameterList.Validate(config["form"], "form")) output.Add(Problem(i.Code, i.Field, i.Message));
        if (config.ContainsKey("outcomes"))
        {
            if (config["outcomes"] is not JsonArray { Count: > 0 and <= MaxOutcomes } list) output.Add(Problem("invalid_field", "outcomes", $"outcomes must be a list of 1 to {MaxOutcomes} outcomes"));
            else
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i] is not JsonObject o || !FlowExpression.IsString(o["name"], out var name) || !OutcomeNamePattern.IsMatch(name))
                    {
                        output.Add(Problem("invalid_field", $"outcomes.{i}.name", "an outcome name must match ^[a-z][a-zA-Z0-9_]{0,39}$"));
                        continue;
                    }
                    if (ReservedOutcomes.Contains(name)) output.Add(Problem("invalid_field", $"outcomes.{i}.name", $"{name} cannot be an outcome name (it is a port or a key of a step)"));
                    else if (seen.Contains(name)) output.Add(Problem("invalid_field", $"outcomes.{i}.name", $"the outcome {name} is used twice"));
                    seen.Add(name);
                    if (o.ContainsKey("title") && !(FlowExpression.IsString(o["title"], out var title) && title.Length <= 100))
                        output.Add(Problem("invalid_field", $"outcomes.{i}.title", "title must be text of at most 100 characters"));
                    if (o.ContainsKey("style") && !(FlowExpression.IsString(o["style"], out var style) && Styles.Contains(style)))
                        output.Add(Problem("invalid_field", $"outcomes.{i}.style", "style must be default, primary, success, warning or danger"));
                }
            }
        }
        foreach (var key in new[] { "due", "remind" })
        {
            var v = config[key];
            if (v == null || (FlowExpression.IsString(v, out var text) && text.Length == 0)) continue;
            // The format of the duration is the generic check's; here only the limit
            if (FlowExpression.IsString(v, out text) && !text.Contains("{{", StringComparison.Ordinal) && (FlowModel.ParseDuration(text) ?? 0) > MaxTaskDurationMs)
                output.Add(Problem("invalid_field", key, $"{key} is at most 30 days"));
        }
        return output;
    }
}
