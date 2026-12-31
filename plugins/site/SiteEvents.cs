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
            schema: QdEventPolicy.Fields("siteId", "siteName", "cause", "versionId", "number:integer", "note"), sample: Sample("""{"siteId":"01H...","siteName":"Company","cause":"person","versionId":"01H...","number":3,"note":""}"""))
        .Add(SiteConstants.PageUnpublishedEvent, "A page was taken offline with a publish of its site", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Read),
            schema: QdEventPolicy.Fields("siteId", "siteName", "pageId", "title", "path", "versionId"), sample: Sample("""{"siteId":"01H...","siteName":"Company","pageId":"01H...","title":"Old offer","path":"/offer","versionId":"01H..."}"""))
        .Add(SiteConstants.PublishFailedEvent, "A publish of a site did not work (the build or the commit failed); nothing went live", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Read),
            schema: QdEventPolicy.Fields("siteId", "siteName", "error", "code"), sample: Sample("""{"siteId":"01H...","siteName":"Company","error":"the home page must be published","code":"home_not_published"}"""))
        .Add(SiteConstants.MediaAddedEvent, "A file was added to the media of a site (an upload or a link to a file of Files)", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Read),
            schema: QdEventPolicy.Fields("siteId", "siteName", "mediaId", "path", "name", "contentType", "how"), sample: Sample("""{"siteId":"01H...","siteName":"Company","mediaId":"01H...","path":"/data/site-media/logo.png","name":"logo.png","contentType":"image/png","how":"upload"}"""))
        .Add(SiteConstants.PageNotFoundEvent, "A visitor asked a live site for an address it does not have (sampled: the same address at most once a minute, ten a minute per site; files with an extension are not reported)", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Read),
            schema: QdEventPolicy.Fields("siteId", "siteName", "path", "referrer"), sample: Sample("""{"siteId":"01H...","siteName":"Company","path":"/old-page","referrer":"https://example.com/"}"""))
        .Add(SiteConstants.FormSubmittedEvent, "A visitor submitted a form of a site (spam is not reported)", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Forms),
            schema: QdEventPolicy.Fields("siteId", "siteName", "formId", "formName", "submissionId", "data:object", "pagePath"),
            sample: Sample("""{"siteId":"01H...","siteName":"Company","formId":"01H...","formName":"Contact","submissionId":"01H...","data":{"email":"ana@example.com"},"pagePath":"/contact"}"""))
        .Add(SiteConstants.ActionPressedEvent, "A visitor pressed a button of a site that starts a flow (a flow starts from it with the site and the action as filters). The page (pageId, pagePath, pageTitle) comes from the request of the visitor and may be forged: a flow must not trust it for anything that matters", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Edit),
            schema: QdEventPolicy.Fields("siteId", "siteName", "actionId", "actionName", "pageId", "pagePath", "pageTitle", "input:object", "fields:object", "visitor:object", "test:boolean"),
            sample: Sample("""{"siteId":"01H...","siteName":"Company","actionId":"callback","actionName":"Request a callback","pageId":"01H...","pagePath":"/pricing","input":{},"fields":{"plan":"pro"},"visitor":{"addressHash":"a1b2","userAgent":"Mozilla/5.0","language":"en"}}"""))
        .Add(SiteConstants.SubmissionStatusChangedEvent, "The status of a form submission changed (a person or a flow approved, rejected, marked it)", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Forms),
            schema: QdEventPolicy.Fields("siteId", "siteName", "formId", "formName", "submissionId", "status", "previousStatus"),
            sample: Sample("""{"siteId":"01H...","siteName":"Company","formId":"01H...","formName":"Guestbook","submissionId":"01H...","status":"approved","previousStatus":"new"}"""))
        .Add(SiteConstants.PageSavedEvent, "A page of a site was created, saved or restored (a draft: it is not live until published)", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Read),
            schema: QdEventPolicy.Fields("siteId", "siteName", "pageId", "title", "slug", "revision:integer", "action"),
            sample: Sample("""{"siteId":"01H...","siteName":"Company","pageId":"01H...","title":"About","slug":"about","revision":4,"action":"update"}"""))
        .Add(SiteConstants.PagePublishedEvent, "A page went live with a publish of its site", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Read),
            schema: QdEventPolicy.Fields("siteId", "siteName", "pageId", "title", "path", "revision:integer", "versionId"),
            sample: Sample("""{"siteId":"01H...","siteName":"Company","pageId":"01H...","title":"About","path":"/about","revision":4,"versionId":"01H..."}"""))
        .Add(SiteConstants.ThemeAppliedEvent, "The look (theme) of a site was changed: a theme applied or taken back, the theme tokens edited, or a site made from a theme (nothing is published)", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Read),
            schema: QdEventPolicy.Fields("siteId", "siteName", "themeId", "themeVersion", "scheme", "change"),
            sample: Sample("""{"siteId":"01H...","siteName":"Company","themeId":"harbor","themeVersion":"3.4.0","scheme":"pine","change":"apply"}"""))
        .Add(SiteConstants.ThemeInstalledEvent, "A theme was installed or updated on the server (an upload, an export of a site, the Plugin store)", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Themes),
            schema: QdEventPolicy.Fields("themeId", "name", "version", "source", "updated:boolean", "previousVersion"),
            sample: Sample("""{"themeId":"harbor","name":"Harbor","version":"3.4.0","source":"upload","updated":false}"""))
        .Add(SiteConstants.ThemeRemovedEvent, "A theme was removed from the server", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Themes),
            schema: QdEventPolicy.Fields("themeId", "name", "version", "source"), sample: Sample("""{"themeId":"harbor","name":"Harbor","version":"3.4.0","source":"upload"}"""))
        .Add(SiteConstants.AddressChangedEvent, "The address of a site (its path or hosts) was changed", "Site", audience: QdEventAudienceSpec.WithPermission(SitePermissions.Read),
            schema: QdEventPolicy.Fields("siteId", "siteName", "pathPrefix", "hosts:array", "previousPathPrefix", "previousHosts:array", "rebuilt:boolean"),
            sample: Sample("""{"siteId":"01H...","siteName":"Company","pathPrefix":"/shop","hosts":[],"previousPathPrefix":"","previousHosts":[],"rebuilt":false}"""));
}
