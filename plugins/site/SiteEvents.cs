using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;

namespace Qodalis.Server.Plugin.Site;

/// <summary>How an audit name becomes the <c>kind</c> and <c>action</c> of the <c>site:changed</c> event.</summary>
public static class SiteChanges
{
    /// <summary>
    /// <c>site.&lt;kind&gt;.&lt;action&gt;</c> (<c>site.page.update</c>: page, update) or <c>site.&lt;action&gt;</c> (<c>site.publish</c>: site, publish); anything else: kind <c>site</c>, the whole name as the action.
    /// </summary>
    public static (string Kind, string Action) ChangeOf(string evt)
    {
        var parts = evt.Split('.');
        if (parts[0] != "site" || parts.Length < 2) return ("site", evt);
        if (parts.Length == 2) return ("site", parts[1]);
        return (parts[1], string.Join(".", parts.Skip(2)));
    }
}

/// <summary>The events the plugin publishes (its event catalog entries).</summary>
internal static class SiteEvents
{
    /// <summary>The source of the plugin's events.</summary>
    public static readonly string Source = SiteConstants.EventSource;

    private static JsonObject Sample(string json) => JsonNode.Parse(json)!.AsObject();

    public static void Declare(QdEventCatalogBuilder e) => e
        .Add(SiteConstants.ChangedEvent, "A site changed (a page, a menu, a publish, ...): every copy of the server reads its routing table again", "Site", audience: QdEventAudienceSpec.Internal,
            triggers: false, schema: QdEventPolicy.Fields("kind", "action", "siteId"), sample: Sample("""{"kind":"page","action":"update","siteId":"01H..."}"""))
        .Add(Qodalis.Server.Abstractions.Site.SiteDataConstants.DataChangedEvent, "Rows of a data source changed (a data set, approved submissions, articles, ...): every copy of the server drops the rows it kept", "Site",
            audience: QdEventAudienceSpec.Internal, triggers: false, publishable: true, schema: QdEventPolicy.Fields("source", "collection"), sample: Sample("""{"source":"content","collection":"articles"}"""))
        .Add(SiteConstants.PublishedEvent, "A site was published: a new version is live", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Read),
            schema: QdEventPolicy.Fields("siteId", "versionId", "number:integer"), sample: Sample("""{"siteId":"01H...","versionId":"01H...","number":3}"""))
        .Add(SiteConstants.FormSubmittedEvent, "A visitor submitted a form of a site (spam is not reported)", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Forms),
            schema: QdEventPolicy.Fields("siteId", "formId", "submissionId"), sample: Sample("""{"siteId":"01H...","formId":"01H...","submissionId":"01H..."}"""));
}
