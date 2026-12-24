using System.Text.Json.Nodes;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Plugin.Reports;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class ReportsEvents
{
    /// <summary>The plugin's id (its assembly's name): the source of its events.</summary>
    public static readonly string Source = typeof(ReportsEvents).Assembly.GetName().Name!;

    public static void Declare(CliEventCatalogBuilder e) => e
        .Add("reports:export-ready", "A handed-off export is ready (sent to the user who asked)", "Reports", sample: Sample("""{"runId":"r1","reportId":"sales","format":"pdf","name":"sales.pdf"}"""))
        .Add("reports:export-failed", "A handed-off export failed (sent to the user who asked)", "Reports", sample: Sample("""{"runId":"r1","reportId":"sales","format":"pdf","error":"boom"}"""))
        .Add("reports:source-error", "A report definition source failed to load", "Reports", sample: Sample("""{"source":"files","message":"bad yaml"}"""));

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();
}
