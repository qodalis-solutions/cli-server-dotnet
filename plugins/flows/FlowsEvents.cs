using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>The events the flows plugin publishes (its event catalog entries; source <c>flows</c>).</summary>
public static class FlowsEvents
{
    public const string Source = "flows";

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();

    public static void Declare(QdEventCatalogBuilder e)
    {
        const string group = "Flows";
        var read = QdEventAudienceSpec.WithPermission(FlowsPermissions.Read);
        var tasks = QdEventAudienceSpec.WithPermission(FlowsPermissions.Tasks);
        var admin = QdEventAudienceSpec.WithPermission(FlowsPermissions.Admin);
        var schema = QdEventPolicy.Fields("flowId", "name", "version", "runId", "status", "error", "taskId", "flowName", "nodeId", "title", "claimedBy", "outcome", "completedBy", "type", "revision", "source", "detail", "message", "startup", "reason", "actors");
        const string flow = """{"flowId":"f1","name":"big-orders"}""";
        e.Add("flow:created", "A flow was created or duplicated", group, audience: read, schema: schema, sample: Sample(flow))
            .Add("flow:updated", "A flow draft was saved or restored", group, audience: read, schema: schema, sample: Sample(flow))
            .Add("flow:deleted", "A flow was deleted", group, audience: read, schema: schema, sample: Sample(flow))
            .Add("flow:published", "A version of a flow was published", group, audience: read, schema: schema, sample: Sample("""{"flowId":"f1","name":"big-orders","version":2}"""))
            .Add("flow:enabled", "A flow was enabled: its automatic triggers act", group, audience: read, schema: schema, sample: Sample(flow))
            .Add("flow:disabled", "A flow was disabled", group, audience: read, schema: schema, sample: Sample(flow))
            .Add("flow:run-started", "A run of a flow started", group, audience: read, schema: schema, sample: Sample("""{"flowId":"f1","name":"big-orders","runId":"r1","status":"running"}"""))
            .Add("flow:run-waiting", "A run is waiting (a wait step or a retry)", group, audience: read, schema: schema, sample: Sample("""{"flowId":"f1","name":"big-orders","runId":"r1","status":"waiting"}"""))
            .Add("flow:run-completed", "A run completed", group, audience: read, schema: schema, sample: Sample("""{"flowId":"f1","name":"big-orders","runId":"r1","status":"completed"}"""))
            .Add("flow:run-failed", "A run failed or timed out (status failed or timed_out)", group, audience: read, schema: schema,
                sample: Sample("""{"flowId":"f1","name":"big-orders","runId":"r1","status":"failed","error":{"code":"command_failed","message":"exit 1","nodeId":"notify"}}"""))
            .Add("flow:run-cancelled", "A run was cancelled", group, audience: read, schema: schema, sample: Sample("""{"flowId":"f1","name":"big-orders","runId":"r1","status":"cancelled"}"""))
            .Add("flow:task-created", "A task for people was created (a flow waits for someone)", group, audience: tasks, schema: schema,
                sample: Sample("""{"taskId":"t1","runId":"r1","flowName":"refunds","title":"Approve the refund","actors":{"groups":["finance"]}}"""))
            .Add("flow:task-claimed", "A person claimed a task", group, audience: tasks, schema: schema,
                sample: Sample("""{"taskId":"t1","runId":"r1","flowName":"refunds","claimedBy":{"id":"u1","name":"ann"}}"""))
            .Add("flow:task-completed", "A person completed a task with an outcome", group, audience: tasks, schema: schema,
                sample: Sample("""{"taskId":"t1","runId":"r1","flowName":"refunds","outcome":"approve","completedBy":{"id":"u1","name":"ann"}}"""))
            .Add("flow:task-expired", "A task passed its due time unanswered", group, audience: tasks, schema: schema, sample: Sample("""{"taskId":"t1","runId":"r1","flowName":"refunds"}"""))
            .Add("flow:task-cancelled", "A task was cancelled (by an administrator or because its run ended)", group, audience: tasks, schema: schema,
                sample: Sample("""{"taskId":"t1","runId":"r1","flowName":"refunds","reason":"run_ended"}"""))
            .Add("flow:action-created", "A custom action was created", group, audience: read, schema: schema, sample: Sample("""{"name":"create_ticket","type":"custom.create_ticket"}"""))
            .Add("flow:action-updated", "A custom action was changed", group, audience: read, schema: schema, sample: Sample("""{"name":"create_ticket","type":"custom.create_ticket","revision":2}"""))
            .Add("flow:action-deleted", "A custom action was deleted", group, audience: read, schema: schema, sample: Sample("""{"name":"create_ticket","type":"custom.create_ticket"}"""))
            // Every copy reads the custom actions again at once (contract 35.7); the 30 second check stays as the safety net. Never shown to a socket, never kept, not a flow trigger
            .Add("flows:actions-changed", "A custom action was created, changed or deleted: every copy reads the actions again (the 30 second check stays as the safety net)", group, audience: QdEventAudienceSpec.Internal, triggers: false, history: false,
                schema: QdEventPolicy.Fields("name"), sample: Sample("""{"name":"create_ticket"}"""))
            .Add("flow:source-error", "A flow definition source failed to load", group, audience: admin, schema: schema,
                sample: Sample("""{"source":"files","detail":"flows/a.flow.yaml","message":"line 3, column 1: bad key"}"""));
    }
}
