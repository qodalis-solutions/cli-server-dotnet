using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;

namespace Qodalis.Server.Plugin.Site;

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class SiteEvents
{
    /// <summary>The source of the plugin's events.</summary>
    public static readonly string Source = SiteConstants.EventSource;

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();

    public static void Declare(QdEventCatalogBuilder e) => e
        .Add(SiteConstants.ChangedEvent, "A site changed (a page, a menu, a publish, ...): every copy of the server reads its routing table again", "Site", audience: QdEventAudienceSpec.Internal,
            triggers: false, schema: QdEventPolicy.Fields("kind", "action", "siteId"), sample: Sample("""{"kind":"page","action":"update","siteId":"01H..."}"""))
        .Add(SiteConstants.PublishedEvent, "A site was published: a new version is live", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Read),
            schema: QdEventPolicy.Fields("siteId", "versionId", "number:integer"), sample: Sample("""{"siteId":"01H...","versionId":"01H...","number":3}"""))
        .Add(SiteConstants.FormSubmittedEvent, "A visitor submitted a form of a site (spam is not reported)", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Forms),
            schema: QdEventPolicy.Fields("siteId", "formId", "submissionId"), sample: Sample("""{"siteId":"01H...","formId":"01H...","submissionId":"01H..."}"""));
}
