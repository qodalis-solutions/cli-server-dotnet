using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Plugin.Tasks;

/// <summary>
/// The events the tasks plugin publishes (its event catalog entries; source <c>tasks</c>). The audience is declared <c>authenticated</c> and every publish narrows
/// it to the accounts that can see the project (a list of user ids per event), so a person outside a private project never receives its events.
/// </summary>
public static class TasksEvents
{
    public const string Source = "tasks";

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();

    public static void Declare(CliEventCatalogBuilder e)
    {
        const string group = "Tasks";
        var schema = CliEventPolicy.Fields("projectId", "projectKey", "ref", "taskId", "actor", "version", "fromStatusId", "toStatusId", "fromCategory", "toCategory", "fields");
        const string basic = """{"projectId":"p1","projectKey":"RB","ref":"RB-42","taskId":"t1","actor":{"id":"u1","name":"ann"},"version":3}""";
        e.Add("task:created", "A task was created", group, audience: CliEventAudienceSpec.Authenticated, schema: schema, sample: Sample(basic))
            .Add("task:updated", "A task was changed (the names of the fields, not their values)", group, audience: CliEventAudienceSpec.Authenticated, schema: schema,
                sample: Sample("""{"projectId":"p1","projectKey":"RB","ref":"RB-42","taskId":"t1","actor":{"id":"u1","name":"ann"},"version":3,"fields":["title","priority"]}"""))
            .Add("task:moved", "A task changed status or place on the board (every status change is a move: the move route, an update, a bulk change, a status deleted with its tasks moved)", group, audience: CliEventAudienceSpec.Authenticated,
                schema: schema, sample: Sample("""{"projectId":"p1","projectKey":"RB","ref":"RB-42","taskId":"t1","actor":{"id":"u1","name":"ann"},"version":3,"fields":["status"],"fromStatusId":"s1","toStatusId":"s2","fromCategory":"todo","toCategory":"active"}"""))
            .Add("task:deleted", "A task was deleted", group, audience: CliEventAudienceSpec.Authenticated, schema: schema, sample: Sample(basic))
            .Add("task:commented", "A comment was added, edited or deleted on a task", group, audience: CliEventAudienceSpec.Authenticated, schema: schema, sample: Sample(basic))
            .Add("task:mentions-read", "A person read their unread mentions (their My work count changed); sent to that person only", group, audience: CliEventAudienceSpec.Authenticated,
                schema: CliEventPolicy.Fields("actor", "marked"), sample: Sample("""{"actor":{"id":"u1","name":"ann"},"marked":3}"""))
            .Add("task:project-changed", "A project, its members, workflow or labels changed", group, audience: CliEventAudienceSpec.Authenticated, schema: schema,
                sample: Sample("""{"projectId":"p1","projectKey":"RB","actor":{"id":"u1","name":"ann"},"version":2,"fields":["members"]}"""));
    }
}
