using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class ReportsEvents
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(ReportsEvents).Assembly.GetName().Name!;

    public static void Declare(QdEventCatalogBuilder e) => e
        .Add("reports:export-ready", "A handed-off export is ready (sent to the user who asked)", "Reports", audience: QdEventAudienceSpec.PermissionOrUser("reports:admin"),
            schema: QdEventPolicy.Fields("runId", "reportId", "format", "name", "user"), sample: Sample("""{"runId":"r1","reportId":"sales","format":"pdf","name":"sales.pdf","user":"ann"}"""))
        .Add("reports:export-failed", "A handed-off export failed (sent to the user who asked)", "Reports", audience: QdEventAudienceSpec.PermissionOrUser("reports:admin"),
            schema: QdEventPolicy.Fields("runId", "reportId", "format", "error", "user"), sample: Sample("""{"runId":"r1","reportId":"sales","format":"pdf","error":"boom","user":"ann"}"""))
        .Add("reports:source-error", "A report definition source failed to load", "Reports", audience: QdEventAudienceSpec.WithPermission("reports:admin"),
            schema: QdEventPolicy.Fields("source", "message", "startup"), sample: Sample("""{"source":"files","message":"bad yaml","startup":false}"""))
        .Add("reports.schedules.changed", "The report schedules changed: every copy looks at them again", "Reports", audience: QdEventAudienceSpec.Internal, triggers: false);

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
