using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>Permissions of the site plugin (the API, the terminal commands and the MCP tools check them).</summary>
public static class SitePermissions
{
    public const string Read = "site:read";
    public const string Edit = "site:edit";
    public const string Publish = "site:publish";
    public const string Design = "site:design";
    public const string Forms = "site:forms";
    public const string Admin = "site:admin";
    /// <summary>Install, upload, update, download and remove themes (a theme can run its own scripts on the pages of a site).</summary>
    public const string Themes = "site:themes";
    /// <summary>Add, change and remove the scripts of a site and its consent banner texts: they run in every visitor's browser.</summary>
    public const string Scripts = "site:scripts";
}

/// <summary>Limits of the spec ("Data model", "Publishing"), shared by the service and the tests.</summary>
public static class SiteLimits
{
    public const int MaxPagesPerSite = 2000;
    public const int MaxDepth = 4;
    public const int MaxHosts = 20;
    /// <summary>The longest path of Files a link or a media folder holds.</summary>
    public const int MaxMediaPathLength = 400;
    public const int MaxMenuItems = 50;
    public const int MaxFormFields = 30;
    public const int MaxSelectOptions = 50;
    public const int MaxBuildFiles = 2500;
    public const int MaxBuildBytes = 20 * 1024 * 1024;
    public const int MaxRevisions = 50;
    /// <summary>A page path (and a build file path) longer than this is refused: it is the width of the key columns.</summary>
    public const int MaxPathLength = 400;
    public const int MaxFormBodyBytes = 64 * 1024;
    /// <summary>Dynamic data: collections a site may use, rows of a preview, fields of a data set, public fields of a form, the largest <c>dataMaxRows</c>.</summary>
    public const int MaxDataCollections = 100;
    public const int MaxPreviewRows = 50;
    public const int MaxDatasetFields = 64;
    public const int MaxPublicFields = 30;
    public const int MaxDataMaxRows = 5000;
    /// <summary>Parts (headers, footers, shared sections, snippets, templates) a site may have (Phase 4).</summary>
    public const int MaxParts = 100;
    /// <summary>Warnings kept on a version (and accepted from a client that built it), each at most 500 code points.</summary>
    public const int MaxWarnings = 100;
}

/// <summary>Names and constants of the site plugin.</summary>
public static class SiteConstants
{
    public static readonly string[] PageLayouts = ["default", "narrow", "landing"];
    /// <summary>The kinds of a part: <c>header</c>, <c>footer</c>, <c>shared</c> (rendered by the engine) and <c>snippet</c>, <c>template</c> (library items of the editor, never in a bundle). The kind of a part never changes.</summary>
    public static readonly string[] PartKinds = ["header", "footer", "shared", "snippet", "template"];
    /// <summary>The kinds the engine renders (the ones a bundle carries).</summary>
    public static readonly string[] BundlePartKinds = ["header", "footer", "shared"];
    /// <summary>A part id never starts with this: the engine's own built-in header and footer are <c>builtin-header</c> and <c>builtin-footer</c>.</summary>
    public const string BuiltinPartPrefix = "builtin-";
    /// <summary>The non-id values of a page's <c>Header</c> / <c>Footer</c>: the site's choice, or no header / footer at all.</summary>
    public static readonly string[] PageChrome = ["default", "none"];
    /// <summary><c>read</c> is the older name of what a person does when they have looked at one; <c>done</c> is the status of a flow that has dealt with it.</summary>
    public static readonly string[] SubmissionStatuses = ["new", "read", "approved", "rejected", "spam", "done"];
    /// <summary>The statuses a public list shows for a form without moderation (everything but spam and rejected).</summary>
    public static readonly string[] PublicUnmoderated = ["new", "read", "approved", "done"];
    public const string SubmissionStatusChangedEvent = "site:submission-status-changed";
    public static readonly string[] ReservedRootSlugs = ["api", "ws", "qd", "assets", "404"];
    public static readonly string[] ReservedPrefixSegments = ["api", "ws", "qd"];
    /// <summary>The admin API.</summary>
    public const string AdminPrefix = "/api/v1/qd/site";
    /// <summary>The anonymous routes: uploads and form posts.</summary>
    public const string PublicPrefix = "/api/qd/site/public";
    public const string PurgeJobId = "site-purge-submissions";
    public const string ChangedEvent = "site:changed";
    public const string PublishedEvent = "site:published";
    public const string FormSubmittedEvent = "site:form-submitted";
    /// <summary>A visitor pressed a button that starts a flow.</summary>
    public const string ActionPressedEvent = "site:action-pressed";
    public const string PageSavedEvent = "site:page-saved";
    public const string PagePublishedEvent = "site:page-published";
    public const string PageUnpublishedEvent = "site:page-unpublished";
    public const string PublishFailedEvent = "site:publish-failed";
    public const string MediaAddedEvent = "site:media-added";
    public const string PageNotFoundEvent = "site:page-not-found";
    public const string ThemeAppliedEvent = "site:theme-applied";
    public const string ThemeInstalledEvent = "site:theme-installed";
    public const string ThemeRemovedEvent = "site:theme-removed";
    public const string AddressChangedEvent = "site:address-changed";
    public const string EventSource = "Qodalis.Server.Plugin.Site";
}

/// <summary>An error the API answers with <see cref="Status"/> and <c>{ error, code, field?, ...extra }</c> (<see cref="Extra"/>: <c>errors</c> of a document, <c>usage</c> of a file in use).</summary>
public sealed class SiteException : Exception
{
    public int Status { get; }
    public string Code { get; }
    public string? Field { get; }
    public IReadOnlyDictionary<string, JsonNode?>? Extra { get; }

    public SiteException(string message, int status = 400, string? field = null, string? code = null, IReadOnlyDictionary<string, JsonNode?>? extra = null) : base(message)
    {
        Status = status;
        Field = field;
        Code = code ?? DefaultCode(status);
        Extra = extra;
    }

    /// <summary>The generic <c>code</c> of an error without a specific one: by status.</summary>
    public static string DefaultCode(int status) => status switch
    {
        400 => "invalid", 401 => "sign_in_required", 403 => "forbidden", 404 => "not_found", 409 => "conflict",
        413 => "too_large", 415 => "unsupported_type", 429 => "too_many_requests", _ => "invalid",
    };

    /// <summary>The JSON body of the answer.</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["error"] = Message, ["code"] = Code };
        if (!string.IsNullOrEmpty(Field)) o["field"] = Field;
        if (Extra != null) foreach (var (k, v) in Extra) o[k] = v?.DeepClone();
        return o;
    }
}

/// <summary>An optimistic update found a newer revision (page or site).</summary>
public sealed class SiteRevisionConflictException() : Exception("the record was changed by someone else");

/// <summary>Two sites cannot share an address, a version number cannot be taken twice: the store reports it, the service answers 409.</summary>
public sealed class SiteStoreConflictException(string what) : Exception($"{what} already exists")
{
    public string What { get; } = what;
}

/// <summary>Who makes a request: the signed-in user (protected servers), or an open server's anonymous caller who may do everything.</summary>
public sealed class SiteCaller
{
    public string? Name { get; init; }
    public string? UserId { get; init; }
    public bool SignedIn { get; init; }
    public required Func<string, bool> Can { get; init; }
    /// <summary>The client's address, for the form rate limit (hashed before it is stored).</summary>
    public string? Ip { get; init; }
    /// <summary>The caller as the data explorer service knows them (<c>CanQuery</c>): data sets are written and tested only on sources this caller may query. Null: the system (may do everything).</summary>
    public Qodalis.Server.Abstractions.DataExplorer.DataExplorerCaller? Explorer { get; init; }

    /// <summary>The caller as the data explorer knows them, from a signed-in account (a server without sign-in has none: the system).</summary>
    public static Qodalis.Server.Abstractions.DataExplorer.DataExplorerCaller ExplorerOf(string? userId, string? userName, Func<string, bool> can, string? ip) =>
        new() { UserId = userId, UserName = userName, RemoteAddress = ip, HasPermission = can };

    /// <summary>The caller of code (jobs, startup): may do everything.</summary>
    public static SiteCaller System { get; } = new() { Can = _ => true };
}

public sealed record SiteRoute(string PageId, string Path);

/// <summary>One accepted press of an action button (a refused one is only counted, never stored): kept for the counters of the last 7 days. Nothing personal beyond the hashed address.</summary>
public sealed record ActionPressRecord(string Id, string SiteId, string ActionId, string At, string? IpHash);

/// <summary>The counters of an action: presses that started its flow, those of the last 7 days, the last one's time, the refused ones and the last refusal.</summary>
public sealed record ActionStats(int Total, int Last7Days, string? LastAt, int Refused, ActionRefusal? LastRefused);

/// <summary>When the last refused press happened and why (a short code).</summary>
public sealed record ActionRefusal(string At, string Reason);

public sealed record SiteRecord
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string PathPrefix { get; init; } = "";
    public IReadOnlyList<string> Hosts { get; init; } = [];
    public string BaseUrl { get; init; } = "";
    public string Language { get; init; } = "en";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string? LogoMediaId { get; init; }
    public string? FaviconMediaId { get; init; }
    public string? HeaderMenuId { get; init; }
    public string? FooterMenuId { get; init; }
    public string FooterText { get; init; } = "";
    /// <summary>The folder of Files uploads from the site go to ('' : the default <c>&lt;first writable root&gt;/site-media/&lt;slug&gt;</c>).</summary>
    public string MediaFolder { get; init; } = "";
    public bool Indexable { get; init; } = true;
    /// <summary>
    /// A site-only host: a request to one of the site's <see cref="Hosts"/> is answered only with the site (its pages, built assets, the anonymous public routes and its 404), never with the Console, the private API or a socket.
    /// Needs at least one host; routing only, no file names it, so it feeds no page (migration step 7, nullable column: a row of before reads false).
    /// </summary>
    public bool IsolateHost { get; init; }
    /// <summary>The theme tokens (the engine's <c>ThemeTokens</c>) as JSON.</summary>
    public JsonObject Theme { get; init; } = new();
    public string HomePageId { get; init; } = "";
    /// <summary>The id of the header part pages use by default; null: the engine's built-in one (Phase 4; a row of before reads null).</summary>
    public string? Header { get; init; }
    /// <summary>The id of the footer part pages use by default; null: the built-in one.</summary>
    public string? Footer { get; init; }
    /// <summary>The collections (<c>&lt;source&gt;/&lt;collection&gt;</c>) the site may show; its own form collections are always allowed.</summary>
    public IReadOnlyList<string> DataCollections { get; init; } = [];
    /// <summary>The installed theme the site uses; null: the built-in look <c>base</c> (migration step 7).</summary>
    public string? ThemeId { get; init; }
    /// <summary>The version of that theme the site was last applied or published with.</summary>
    public string? ThemeVersion { get; init; }
    /// <summary>The colour scheme of the theme the site picked; null: the theme's own tokens.</summary>
    public string? ThemeScheme { get; init; }
    /// <summary>Maintenance of this site: while it is set every address of the site answers 503 with the message (the admin and API stay); null: off (migration step 7).</summary>
    public SiteMaintenance? Maintenance { get; init; }
    /// <summary>Named texts any text field can show (<c>{ "bind": { "text": "name" } }</c>), at most 100 of at most 2000 characters (migration step 7; a row of before reads none).</summary>
    public IReadOnlyDictionary<string, string> Texts { get; init; } = new Dictionary<string, string>();
    /// <summary>The owner's own scripts (<see cref="SiteScripts"/>: presets, external scripts, own code; at most 20, checked by <c>SiteScripts.Validate</c>); an empty list for none (migration step 7). Never changed in place.</summary>
    public JsonArray Scripts { get; init; } = [];
    /// <summary>The consent banner texts <c>{ text?, accept?, reject? }</c> for the scripts that need consent; empty: the defaults of the site's language (migration step 7). Never changed in place.</summary>
    public JsonObject Consent { get; init; } = new();
    /// <summary>The things buttons start (at most 50, each a JSON object checked by <c>SiteActions.Validate</c>: id, name, enabled, flowId, success, failure, input, fields, confirm, limit); an empty list for none (migration step 7). Changed only by the actions API.</summary>
    public JsonArray Actions { get; init; } = [];
    public string? ActiveVersionId { get; init; }
    public int Revision { get; init; } = 1;
    /// <summary>
    /// Raised by the store, in the same transaction as every change that feeds the live pages (see <see cref="SiteFeeds"/>: the site's texts and settings that reach pages, menus, the header, footer and shared parts, a replaced
    /// media file, the files of the theme it uses), never written by a save of the site record. A version records the value its bundle was made at: the live pages are out of date (<c>rebuildNeeded</c>) when this is higher (migration step 7).
    /// </summary>
    public int SourceRevision { get; init; }
    /// <summary>ISO 8601 UTC with milliseconds (<c>2026-12-14T10:00:00.000Z</c>), as every date of this plugin.</summary>
    public string CreatedAt { get; init; } = "";
    public string UpdatedAt { get; init; } = "";
}

/// <summary>What feeds the live pages of a site, for <see cref="SiteRecord.SourceRevision"/> (the same rules as the Node store's <c>siteFeedsDiffer</c> and <c>mediaPatchFeeds</c>).</summary>
public static class SiteFeeds
{
    /// <summary>
    /// Whether a save from <paramref name="prev"/> to <paramref name="next"/> changes anything that reaches the live pages. Not feeds: <c>Hosts</c> and <c>IsolateHost</c> (routing), <c>MediaFolder</c>, <c>Maintenance</c>, <c>ActiveVersionId</c>, <c>Revision</c>,
    /// <c>SourceRevision</c> and the timestamps. An absent list or object is the same as an empty one, an absent text the same as an empty one.
    /// </summary>
    public static bool Differ(SiteRecord prev, SiteRecord next) =>
        prev.Name != next.Name || prev.Language != next.Language || prev.BaseUrl != next.BaseUrl || prev.PathPrefix != next.PathPrefix || prev.Title != next.Title || prev.Description != next.Description
        || Blank(prev.LogoMediaId) != Blank(next.LogoMediaId) || Blank(prev.FaviconMediaId) != Blank(next.FaviconMediaId) || Blank(prev.HeaderMenuId) != Blank(next.HeaderMenuId) || Blank(prev.FooterMenuId) != Blank(next.FooterMenuId)
        || prev.FooterText != next.FooterText || prev.Indexable != next.Indexable || !JsonNode.DeepEquals(prev.Theme, next.Theme) || prev.HomePageId != next.HomePageId
        || Blank(prev.Header) != Blank(next.Header) || Blank(prev.Footer) != Blank(next.Footer) || !prev.DataCollections.SequenceEqual(next.DataCollections, StringComparer.Ordinal)
        || Blank(prev.ThemeId) != Blank(next.ThemeId) || Blank(prev.ThemeVersion) != Blank(next.ThemeVersion) || Blank(prev.ThemeScheme) != Blank(next.ThemeScheme)
        || prev.Texts.Count != next.Texts.Count || prev.Texts.Any(t => !next.Texts.TryGetValue(t.Key, out var v) || v != t.Value)
        || !JsonNode.DeepEquals(prev.Scripts, next.Scripts) || !JsonNode.DeepEquals(prev.Consent, next.Consent) || !JsonNode.DeepEquals(prev.Actions, next.Actions);

    /// <summary>Whether a change of a media link alters what a page shows: other bytes (<c>Etag</c>, <c>Size</c>, <c>ContentType</c>) or another address (<c>Path</c>).</summary>
    public static bool MediaDiffer(MediaRecord was, MediaRecord now) => was.Path != now.Path || was.Etag != now.Etag || was.Size != now.Size || was.ContentType != now.ContentType;

    private static string Blank(string? s) => s ?? "";
}

/// <summary>What a revision keeps of a page.</summary>
public sealed record PageSnapshot
{
    public string Title { get; init; } = "";
    public string Slug { get; init; } = "";
    public string Layout { get; init; } = "default";
    public JsonObject Document { get; init; } = new();
    public string SeoTitle { get; init; } = "";
    public string SeoDescription { get; init; } = "";
    public string? SeoOgImageMediaId { get; init; }
    public string SeoCanonicalUrl { get; init; } = "";
    public bool SeoNoindex { get; init; }
    public bool InSitemap { get; init; } = true;
    /// <summary><c>default</c>, <c>none</c> or a part id; null: the snapshot is of before Phase 4 (the stored snapshot is never rewritten; a reader takes null as <c>default</c>).</summary>
    public string? Header { get; init; }
    public string? Footer { get; init; }

    public JsonObject SeoJson() => new()
    {
        ["title"] = SeoTitle, ["description"] = SeoDescription, ["ogImageMediaId"] = SeoOgImageMediaId, ["canonicalUrl"] = SeoCanonicalUrl, ["noindex"] = SeoNoindex,
    };
}

public sealed record PageRecord
{
    public string Id { get; init; } = "";
    public string SiteId { get; init; } = "";
    /// <summary>Empty at the root.</summary>
    public string ParentId { get; init; } = "";
    /// <summary>Empty only for the home page.</summary>
    public string Slug { get; init; } = "";
    public string Title { get; init; } = "";
    public int Position { get; init; }
    public string Layout { get; init; } = "default";
    public JsonObject Document { get; init; } = new();
    public string SeoTitle { get; init; } = "";
    public string SeoDescription { get; init; } = "";
    public string? SeoOgImageMediaId { get; init; }
    public string SeoCanonicalUrl { get; init; } = "";
    public bool SeoNoindex { get; init; }
    public bool InSitemap { get; init; } = true;
    /// <summary><c>default</c> (the site's), <c>none</c> or the id of a part of kind header / footer. The row stores the text <c>default</c>, never null (a row of before Phase 4 reads <c>default</c>).</summary>
    public string Header { get; init; } = "default";
    public string Footer { get; init; } = "default";
    /// <summary><c>item</c>: served once per row of <see cref="ItemCollection"/>, at <c>&lt;path&gt;/&lt;key&gt;</c>; else <c>page</c>.</summary>
    public string Kind { get; init; } = "page";
    /// <summary><c>&lt;source&gt;/&lt;collection&gt;</c> of an item page; empty otherwise.</summary>
    public string ItemCollection { get; init; } = "";
    /// <summary><c>draft</c> or <c>published</c>.</summary>
    public string Status { get; init; } = "draft";
    public int? PublishedRevision { get; init; }
    public string? PublishedAt { get; init; }
    public int Revision { get; init; } = 1;
    public string CreatedAt { get; init; } = "";
    public string UpdatedAt { get; init; } = "";
    public string? CreatedBy { get; init; }
    public string? UpdatedBy { get; init; }

    public PageSnapshot Snapshot() => new()
    {
        Title = Title, Slug = Slug, Layout = Layout, Document = Document, SeoTitle = SeoTitle, SeoDescription = SeoDescription,
        SeoOgImageMediaId = SeoOgImageMediaId, SeoCanonicalUrl = SeoCanonicalUrl, SeoNoindex = SeoNoindex, InSitemap = InSitemap, Header = Header, Footer = Footer,
    };

    /// <summary><c>draft</c>, <c>published</c> (the published revision is the current one) or <c>changed</c>.</summary>
    public string State() => PublishedRevision == null ? "draft" : PublishedRevision == Revision ? "published" : "changed";
}

public sealed record RevisionRecord(string PageId, int Revision, PageSnapshot Snapshot, string CreatedAt, string? CreatedBy);

/// <summary>The key of a revision: the page and its revision number (see <see cref="ISiteStore.GetRevisionsAsync"/>).</summary>
public sealed record RevisionKey(string PageId, int Revision);

/// <summary>A revision without its snapshot (the list).</summary>
public sealed record RevisionSummary(int Revision, string CreatedAt, string? CreatedBy);

public sealed record MenuRecord(string Id, string SiteId, string Name, JsonArray Items, string UpdatedAt);

/// <summary>
/// A part of a site (Phase 4): a header, a footer or a shared section (rendered by the engine), or a snippet or template (library items). <see cref="Document"/> is a page document
/// (<c>{ version, blocks }</c>). The name is stored trimmed and NFC (the service), unique per site and kind by the service's name key, not by the store.
/// </summary>
public sealed record PartRecord
{
    public string Id { get; init; } = "";
    public string SiteId { get; init; } = "";
    /// <summary>One of <see cref="SiteConstants.PartKinds"/>; never changes.</summary>
    public string Kind { get; init; } = "shared";
    public string Name { get; init; } = "";
    public JsonObject Document { get; init; } = new() { ["version"] = 1, ["blocks"] = new JsonArray() };
    public int Revision { get; init; } = 1;
    public string CreatedAt { get; init; } = "";
    public string UpdatedAt { get; init; } = "";
    public string? CreatedBy { get; init; }
    public string? UpdatedBy { get; init; }
}

public sealed record FormRecord
{
    public string Id { get; init; } = "";
    public string SiteId { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>The engine's <c>FormField[]</c> as JSON.</summary>
    public JsonArray Fields { get; init; } = [];
    public string SubmitLabel { get; init; } = "Send";
    public string SuccessMessage { get; init; } = "";
    public string ErrorMessage { get; init; } = "";
    public string? ConsentLabel { get; init; }
    public bool Notify { get; init; }
    public int RetentionDays { get; init; }
    /// <summary>Names of the fields of an approved submission that a site may show; empty: the form is not a collection.</summary>
    public IReadOnlyList<string> PublicFields { get; init; } = [];
    /// <summary>On (the default): public lists show only approved submissions. Off: every submission that is not spam or rejected. (Migration step 7; null in a row of before reads as true.)</summary>
    public bool Moderation { get; init; } = true;
    public string UpdatedAt { get; init; } = "";
}

/// <summary>A field of a data set: a column of its query as a field of a collection.</summary>
public sealed record DatasetField(string Name, string Label, Qodalis.Server.Abstractions.Site.SiteFieldType Type);

/// <summary>A data set: rows of a read-only query on a data explorer source, offered to sites as the collection <c>datasets/&lt;id&gt;</c>.</summary>
public sealed record DatasetRecord
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Source { get; init; } = "";
    public string Query { get; init; } = "";
    public string? KeyField { get; init; }
    public IReadOnlyList<DatasetField> Fields { get; init; } = [];
    public string CreatedAt { get; init; } = "";
    public string UpdatedAt { get; init; } = "";
}

public sealed record SubmissionRecord
{
    public string Id { get; init; } = "";
    public string FormId { get; init; } = "";
    public string SiteId { get; init; } = "";
    public string CreatedAt { get; init; } = "";
    /// <summary>Text and boolean values by field name.</summary>
    public JsonObject Data { get; init; } = new();
    public string PagePath { get; init; } = "";
    public string IpHash { get; init; } = "";
    /// <summary><c>new</c>, <c>read</c>, <c>approved</c>, <c>rejected</c>, <c>spam</c> or <c>done</c> (see <see cref="SiteConstants.SubmissionStatuses"/>).</summary>
    public string Status { get; init; } = "new";
}

/// <summary>A file of Files linked to a site (the bytes stay in the file storage).</summary>
public sealed record MediaRecord
{
    public string Id { get; init; } = "";
    public string SiteId { get; init; } = "";
    /// <summary>The path of the file in Files (<c>/data/site-media/blog/logo.png</c>); follows the file when it is moved or renamed.</summary>
    public string Path { get; init; } = "";
    /// <summary>The name of the file (the last segment of <see cref="Path"/>): the last part of the public address.</summary>
    public string FileName { get; init; } = "";
    public string ContentType { get; init; } = "";
    /// <summary>The etag of the file when it was linked or last refreshed.</summary>
    public string Etag { get; init; } = "";
    public long Size { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string Alt { get; init; } = "";
    /// <summary>A picture marked decorative: an empty alt text on purpose (migration step 7; null in a row of before reads as false).</summary>
    public bool Decorative { get; init; }
    public string CreatedAt { get; init; } = "";
    public string? CreatedBy { get; init; }
}

/// <summary>
/// What a refresh of a link changes (never the alt text, which a person edits): the file moved, was renamed or was overwritten. A null field is left as it is;
/// <see cref="SetDimensions"/> says <see cref="Width"/> and <see cref="Height"/> (which may be null) are written.
/// </summary>
public sealed record MediaPatch
{
    public string? Path { get; init; }
    public string? FileName { get; init; }
    public string? ContentType { get; init; }
    public string? Etag { get; init; }
    public long? Size { get; init; }
    public bool SetDimensions { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }

    /// <summary>The record with the patch applied.</summary>
    public MediaRecord Apply(MediaRecord m) => m with
    {
        Path = Path ?? m.Path, FileName = FileName ?? m.FileName, ContentType = ContentType ?? m.ContentType, Etag = Etag ?? m.Etag, Size = Size ?? m.Size,
        Width = SetDimensions ? Width : m.Width, Height = SetDimensions ? Height : m.Height,
    };
}

public sealed record VersionRecord
{
    public string Id { get; init; } = "";
    public string SiteId { get; init; } = "";
    public int Number { get; init; }
    public string CreatedAt { get; init; } = "";
    public string? CreatedBy { get; init; }
    public string EngineVersion { get; init; } = "";
    public IReadOnlyList<SiteRoute> Routes { get; init; } = [];
    public int FileCount { get; init; }
    public string Note { get; init; } = "";
    /// <summary>What the build skipped or replaced (the engine's warnings), cleaned by the service; empty for a version of before Phase 4.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>The <c>revision</c> of the site at the moment the version was built; set once when the version is made, never changed (activation and later saves leave it). Null for a version of before the field: the JSON omits it.</summary>
    public int? SiteRevision { get; init; }
    /// <summary>The site's <see cref="SiteRecord.SourceRevision"/> read before the bundle of this version was made (so a change made during the build still counts); set once, never changed. Null for a version of before the field: it counts as 0 (migration step 7).</summary>
    public int? SourceRevision { get; init; }
    /// <summary>The theme the version was built with (kept even if the theme is removed later); null: the built-in look (migration step 7).</summary>
    public string? ThemeId { get; init; }
    /// <summary>The version of that theme; null exactly when <see cref="ThemeId"/> is null.</summary>
    public string? ThemeVersion { get; init; }
    /// <summary>The outside hosts the site's scripts of this version use (the Content-Security-Policy of its pages names them); empty: none (migration step 7).</summary>
    public IReadOnlyList<string> ScriptHosts { get; init; } = [];
    /// <summary>The identity (<see cref="SiteScripts.Identity"/>) of each owner script that was on when the version was built, sorted; activating the version compares them with the site's scripts now (migration step 7, in <c>Meta</c>).</summary>
    public IReadOnlyList<string> ScriptIds { get; init; } = [];
    /// <summary>The label of each identity in <see cref="ScriptIds"/> as the owner knew it then, so a person can be told which script it is.</summary>
    public IReadOnlyDictionary<string, ScriptLabel> ScriptLabels { get; init; } = new Dictionary<string, ScriptLabel>();
    /// <summary>Whether the theme the version was built with was a trusted one (bundled, or from the Plugin store or marked so): at serve time a theme script runs unsandboxed only if the version was built with a trusted theme (migration step 7, in <c>Meta</c>).</summary>
    public bool ThemeTrusted { get; init; }
    /// <summary>The hashes (first 20 hex characters of SHA-256) of the scripts of the theme as the version was built, sorted: a theme script that is not one of them is not known to the version (migration step 7, in <c>Meta</c>).</summary>
    public IReadOnlyList<string> ThemeScripts { get; init; } = [];
}

/// <summary>The id, name and kind of an owner script, kept with a version.</summary>
public sealed record ScriptLabel(string Id, string Name, string Kind);

/// <summary>A file of a built version. <paramref name="Encoding"/> is null (the text of the file) or <c>base64</c> (the bytes of a picture or a font of a theme, decoded when served or exported).</summary>
public sealed record VersionFileRecord(string Path, string ContentType, int Status, string Content, string Etag, string? Encoding = null);

/// <summary>Where an installed theme came from.</summary>
public static class ThemeSources
{
    public const string Bundled = "bundled", Store = "store", Upload = "upload", Export = "export";
    public static readonly string[] All = [Bundled, Store, Upload, Export];
}

/// <summary>An installed theme (a package, global, not per site). Node: <c>ThemeRecord</c>. The files are <see cref="ThemeFileRecord"/>s; the zip itself is not kept (the download packs the files again).</summary>
public sealed record ThemeRecord
{
    /// <summary><c>[a-z][a-z0-9-]{1,39}</c> and never <c>base</c>.</summary>
    public string Id { get; init; } = "";
    public string Version { get; init; } = "";
    public string Name { get; init; } = "";
    public string Author { get; init; } = "";
    public string Description { get; init; } = "";
    /// <summary>One of <see cref="ThemeSources"/>.</summary>
    public string Source { get; init; } = ThemeSources.Upload;
    /// <summary>The npm name of the package when it came from the Plugin store.</summary>
    public string? Package { get; init; }
    /// <summary><c>sha512-&lt;base64&gt;</c> of the package as it was installed.</summary>
    public string Integrity { get; init; } = "";
    /// <summary>The manifest (<c>theme.json</c>) as JSON.</summary>
    public JsonObject Manifest { get; init; } = new();
    public bool HasScripts { get; init; }
    /// <summary>The size of the packed file in bytes.</summary>
    public long Size { get; init; }
    public string InstalledAt { get; init; } = "";
    public string? InstalledBy { get; init; }
    /// <summary>The decision about the scripts of the theme (a store install, or an administrator); null: not trusted (a bundled theme is always trusted, see <c>SiteService.IsTrustedTheme</c>).</summary>
    public ThemeTrust? Trust { get; init; }
}

/// <summary>A script file of a package with its hash: what a trust is for. <see cref="Sha256"/> is 64 lowercase hex characters.</summary>
public sealed record ThemeScriptHash(string Path, string Sha256);

/// <summary>
/// Where the scripts of a theme stand (Node: <c>ThemeTrust</c>): trusted themes run without the sandbox. <see cref="GivenBy"/> is <c>store</c> (the Plugin store's review of exactly these scripts, over https)
/// or <c>admin</c>; an administrator's "no" stays until an administrator changes it, an administrator's "yes" holds only for identical script hashes. Stored as JSON text.
/// </summary>
public sealed record ThemeTrust
{
    public bool Trusted { get; init; }
    public string? GivenBy { get; init; }
    /// <summary>The scripts (path and hash) the decision is for.</summary>
    public IReadOnlyList<ThemeScriptHash>? Scripts { get; init; }
    public string? Publisher { get; init; }
    public bool? Verified { get; init; }
    /// <summary>What the Plugin store said about the review of exactly these scripts, recorded even over http; never the server's decision (<see cref="Trusted"/> is).</summary>
    public bool? StoreReviewed { get; init; }
    public string? By { get; init; }
    public string? At { get; init; }
    /// <summary>Store-given trust only: since when the store has answered nothing but "I do not know"; cleared by a definite answer.</summary>
    public string? UnconfirmedSince { get; init; }
    /// <summary>Set when the store withdrew its trust (a definite no, or 7 days unconfirmed); only a trust carrying it is audited as "given back", any other positive answer is "granted"; both clear it.</summary>
    public string? WithdrawnAt { get; init; }

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["trusted"] = Trusted };
        if (GivenBy != null) o["givenBy"] = GivenBy;
        if (Scripts != null) o["scripts"] = new JsonArray(Scripts.Select(x => (JsonNode?)new JsonObject { ["path"] = x.Path, ["sha256"] = x.Sha256 }).ToArray());
        if (Publisher != null) o["publisher"] = Publisher;
        if (Verified != null) o["verified"] = Verified;
        if (StoreReviewed != null) o["storeReviewed"] = StoreReviewed;
        if (By != null) o["by"] = By;
        if (At != null) o["at"] = At;
        if (UnconfirmedSince != null) o["unconfirmedSince"] = UnconfirmedSince;
        if (WithdrawnAt != null) o["withdrawnAt"] = WithdrawnAt;
        return o;
    }

    public static ThemeTrust FromJson(JsonObject o)
    {
        string? S(string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        bool? B(string k) => o[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
        return new ThemeTrust
        {
            Trusted = B("trusted") == true, GivenBy = S("givenBy"), Publisher = S("publisher"), Verified = B("verified"), StoreReviewed = B("storeReviewed"), By = S("by"), At = S("at"), UnconfirmedSince = S("unconfirmedSince"), WithdrawnAt = S("withdrawnAt"),
            Scripts = o["scripts"] is JsonArray a ? a.OfType<JsonObject>().Select(x => new ThemeScriptHash(S2(x, "path"), S2(x, "sha256"))).ToList() : null,
        };
    }

    private static string S2(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    /// <summary>The JSON text a store keeps; <c>FromText</c> reads it back (a text that is not an object is "not trusted").</summary>
    public string ToText() => ToJson().ToJsonString();

    public static ThemeTrust? FromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text) is JsonObject o ? FromJson(o) : new ThemeTrust(); }
        catch (System.Text.Json.JsonException) { return new ThemeTrust(); }
    }
}

/// <summary>A file of an installed theme. <see cref="Content"/> is the bytes as base64; <see cref="Hash"/> is the SHA-256 of the bytes, 64 lowercase hex characters.</summary>
public sealed record ThemeFileRecord(string Path, string ContentType, long Size, string Hash, string Content);

/// <summary>A theme file without its bytes (the list of a theme's files).</summary>
public sealed record ThemeFileInfo(string Path, string ContentType, long Size, string Hash);

/// <summary>A site that uses a theme (id and name).</summary>
public sealed record ThemeSiteRef(string Id, string Name);

public sealed record RedirectRecord(string Id, string SiteId, string FromPath, string ToPath, bool Auto, string CreatedAt);

/// <summary>The routing table's row: what the serving handler needs of a site that has an active version.</summary>
/// <param name="Maintenance">The message of the site's maintenance page while it is in maintenance (may be empty); null: it is not.</param>
public sealed record RoutingEntry(string SiteId, string PathPrefix, IReadOnlyList<string> Hosts, string ActiveVersionId, string? Maintenance = null, string BaseUrl = "", bool IsolateHost = false);

/// <summary>A site in maintenance: the message of its 503 page (up to 300 characters, may be empty).</summary>
public sealed record SiteMaintenance(string Message);

public sealed record SitePage<T>(IReadOnlyList<T> Items, int Total);

public sealed record PublishPageChange(string PageId, int Revision, string At);

/// <summary>What the publish transaction writes together (see "Publishing" in the spec).</summary>
public sealed record PublishCommit
{
    public string SiteId { get; init; } = "";
    public VersionRecord Version { get; init; } = new();
    public IReadOnlyList<VersionFileRecord> Files { get; init; } = [];
    /// <summary>The pages published at their current revision.</summary>
    public IReadOnlyList<PublishPageChange> Publish { get; init; } = [];
    /// <summary>The pages back to drafts.</summary>
    public IReadOnlyList<string> Unpublish { get; init; } = [];
    /// <summary>Redirects saved (an existing row of the same <c>FromPath</c> is replaced).</summary>
    public IReadOnlyList<RedirectRecord> RedirectsToSave { get; init; } = [];
    public IReadOnlyList<string> RedirectIdsToDelete { get; init; } = [];
    /// <summary>Versions beyond this count (newest first) are deleted, never the active one.</summary>
    public int KeepVersions { get; init; } = 20;
}

public sealed record PageMove(string Id, string ParentId, int Position, bool Touch);

public sealed record SubmissionCount(int Total, int New);

/// <summary>Ids and dates of the plugin.</summary>
public static class SiteIds
{
    private const string Encoding = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private static readonly object Lock = new();
    private static long _lastTime;
    private static byte[] _lastRandom = [];

    /// <summary>An uppercase ULID: 10 characters of time, 16 of randomness; strictly increasing within a process.</summary>
    public static string NewId(long? nowMs = null)
    {
        lock (Lock)
        {
            var time = Math.Max(nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _lastTime);
            if (time == _lastTime && _lastRandom.Length == 16)
            {
                var next = (byte[])_lastRandom.Clone();
                for (var i = 15; i >= 0; i--)
                {
                    if (next[i] < 31) { next[i]++; break; }
                    next[i] = 0;
                }
                _lastRandom = next;
            }
            else
            {
                var bytes = RandomNumberGenerator.GetBytes(16);
                for (var i = 0; i < 16; i++) bytes[i] = (byte)(i == 0 ? bytes[i] % 16 : bytes[i] % 32);
                _lastRandom = bytes;
                _lastTime = time;
            }
            var chars = new char[26];
            var t = time;
            for (var i = 9; i >= 0; i--) { chars[i] = Encoding[(int)(t % 32)]; t /= 32; }
            for (var i = 0; i < 16; i++) chars[10 + i] = Encoding[_lastRandom[i]];
            return new string(chars);
        }
    }

    /// <summary>A date as this plugin writes it: <c>2026-12-14T10:00:00.000Z</c>.</summary>
    public static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    public static string IsoNow() => Iso(DateTimeOffset.UtcNow);

    /// <summary>Normalizes a date of a database (a <see cref="DateTime"/>, <see cref="DateTimeOffset"/> or text) to <see cref="Iso"/>, or null.</summary>
    public static string? ToIso(object? value) => value switch
    {
        null => null,
        string { Length: 0 } => null,
        DateTimeOffset o => Iso(o),
        DateTime d => Iso(new DateTimeOffset(d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : d)),
        string s => DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var p) ? Iso(p) : s,
        _ => value.ToString(),
    };

    /// <summary>The path of a page: parent path + <c>/</c> + slug (home: <c>/</c>).</summary>
    public static string JoinPath(string parentPath, string slug) => slug == "" ? "/" : parentPath == "/" ? $"/{slug}" : $"{parentPath}/{slug}";
}
