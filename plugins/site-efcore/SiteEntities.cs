namespace Qodalis.Server.Plugin.Site.EfCore;

// The rows of the site tables. Dates are ISO 8601 UTC text (varchar(30)), as everywhere in this plugin; JSON values (hosts, theme, documents, ...) are text.

/// <summary>A row of <c>QdSiteSites</c>.</summary>
public class SiteEntity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string PathPrefix { get; set; } = "";
    /// <summary>A JSON array of strings.</summary>
    public string Hosts { get; set; } = "[]";
    public string BaseUrl { get; set; } = "";
    public string Language { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string? LogoMediaId { get; set; }
    public string? FaviconMediaId { get; set; }
    public string? HeaderMenuId { get; set; }
    public string? FooterMenuId { get; set; }
    public string FooterText { get; set; } = "";
    /// <summary>The folder of Files uploads go to; null or empty: the default (migration step 6 adds the column, nullable, no default).</summary>
    public string? MediaFolder { get; set; }
    public bool Indexable { get; set; }
    /// <summary>A site-only host (the Console, the private API and the sockets are not answered on the site's hosts); null reads as false (migration step 7 adds the column, nullable).</summary>
    public bool? IsolateHost { get; set; }
    public string Theme { get; set; } = "{}";
    public string HomePageId { get; set; } = "";
    /// <summary>A JSON array of strings; null on a row written before dynamic data (step 2 adds the column without a default).</summary>
    public string? DataCollections { get; set; }
    /// <summary>The header part pages use by default; null: the built-in one (migration step 4 adds the column).</summary>
    public string? Header { get; set; }
    public string? Footer { get; set; }
    /// <summary>The installed theme the site uses; null: the built-in look (migration step 7 adds the three theme columns, nullable).</summary>
    public string? ThemeId { get; set; }
    public string? ThemeVersion { get; set; }
    public string? ThemeScheme { get; set; }
    /// <summary>The site's own maintenance page as JSON <c>{"message":"..."}</c>; null: off (migration step 7 adds the column, nullable).</summary>
    public string? Maintenance { get; set; }
    /// <summary>The site's named texts as a JSON object; null: none (migration step 7 adds the column, nullable).</summary>
    public string? Texts { get; set; }
    /// <summary>The owner's own scripts as a JSON array; null: none (migration step 7 adds the column, nullable).</summary>
    public string? Scripts { get; set; }
    /// <summary>The consent banner texts as a JSON object; null: none (migration step 7 adds the column, nullable).</summary>
    public string? Consent { get; set; }
    /// <summary>The actions buttons start as a JSON array; null: none (migration step 7 adds the column, nullable).</summary>
    public string? Actions { get; set; }
    public string? ActiveVersionId { get; set; }
    public int Revision { get; set; }
    /// <summary>Raised by the store with every change that feeds the live pages; null reads as 0 (migration step 7 adds the column, nullable).</summary>
    public int? SourceRevision { get; set; }
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>A row of <c>QdSitePages</c>.</summary>
public class SitePageEntity
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string ParentId { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public int Position { get; set; }
    public string Layout { get; set; } = "";
    public string Document { get; set; } = "{}";
    public string SeoTitle { get; set; } = "";
    public string SeoDescription { get; set; } = "";
    public string? SeoOgImageMediaId { get; set; }
    public string SeoCanonicalUrl { get; set; } = "";
    public bool SeoNoindex { get; set; }
    public bool InSitemap { get; set; }
    public string Status { get; set; } = "";
    public int? PublishedRevision { get; set; }
    public string? PublishedAt { get; set; }
    public int Revision { get; set; }
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
    /// <summary><c>page</c> or <c>item</c>; null on a row written before dynamic data.</summary>
    public string? Kind { get; set; }
    public string? ItemCollection { get; set; }
    /// <summary><c>default</c>, <c>none</c> or a part id; null on a row written before Phase 4, read as <c>default</c> (migration step 4 adds the column).</summary>
    public string? Header { get; set; }
    public string? Footer { get; set; }
}

/// <summary>A row of <c>QdSiteParts</c> (Phase 4): a header, footer, shared section, snippet or template of a site.</summary>
public class SitePartEntity
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string Document { get; set; } = "{}";
    public int Revision { get; set; }
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>A row of <c>QdSiteRevisions</c>: a snapshot of a page (key: page, revision).</summary>
public class SiteRevisionEntity
{
    public string PageId { get; set; } = "";
    public int Revision { get; set; }
    public string Snapshot { get; set; } = "{}";
    public string CreatedAt { get; set; } = "";
    public string? CreatedBy { get; set; }
}

/// <summary>A row of <c>QdSiteMenus</c>.</summary>
public class SiteMenuEntity
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Items { get; set; } = "[]";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>A row of <c>QdSiteForms</c>.</summary>
public class SiteFormEntity
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Fields { get; set; } = "[]";
    public string SubmitLabel { get; set; } = "";
    public string SuccessMessage { get; set; } = "";
    public string ErrorMessage { get; set; } = "";
    public string? ConsentLabel { get; set; }
    public bool Notify { get; set; }
    public int RetentionDays { get; set; }
    /// <summary>A JSON array of field names; null on a row written before dynamic data.</summary>
    public string? PublicFields { get; set; }
    /// <summary>Migration step 7 adds the column, nullable: null reads as true (the behaviour before the setting).</summary>
    public bool? Moderation { get; set; }
    public string UpdatedAt { get; set; } = "";
}

/// <summary>A row of <c>QdSiteDatasets</c>: a data set (a query of the data explorer offered to sites as a collection).</summary>
public class SiteDatasetEntity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    public string Query { get; set; } = "";
    public string? KeyField { get; set; }
    /// <summary>A JSON array of <c>{ name, label, type }</c>.</summary>
    public string Fields { get; set; } = "[]";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>A row of <c>QdSiteSubmissions</c>.</summary>
public class SiteSubmissionEntity
{
    public string Id { get; set; } = "";
    public string FormId { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string Data { get; set; } = "{}";
    public string PagePath { get; set; } = "";
    public string IpHash { get; set; } = "";
    public string Status { get; set; } = "";
}

/// <summary>A row of <c>QdSiteActionPresses</c> (migration step 7): one accepted press of an action button; the last seven days are counted from these.</summary>
public class SiteActionPressEntity
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string ActionId { get; set; } = "";
    public string At { get; set; } = "";
    public string? IpHash { get; set; }
}

/// <summary>A row of <c>QdSiteActionCounters</c> (migration step 7, key: site, action): the counters of an action, moved in place; refused presses are only counted here, never stored one by one.</summary>
public class SiteActionCounterEntity
{
    public string SiteId { get; set; } = "";
    public string ActionId { get; set; } = "";
    public int Pressed { get; set; }
    public int Refused { get; set; }
    public string? LastPressedAt { get; set; }
    public string? LastRefusedAt { get; set; }
    public string? LastRefusedReason { get; set; }
}

/// <summary>A row of <c>QdSiteMedia</c>: a link to a file of Files (the bytes stay there).</summary>
public class SiteMediaEntity
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    /// <summary>The path in Files, case sensitive (migration step 6 adds the column, <c>NOT NULL DEFAULT ''</c>; a row of before has <c>/.unlinked/&lt;id&gt;/&lt;FileName&gt;</c>).</summary>
    public string Path { get; set; } = "";
    /// <summary>The etag of the file when it was linked or last refreshed (migration step 6, <c>NOT NULL DEFAULT ''</c>).</summary>
    public string Etag { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Size { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string Alt { get; set; } = "";
    /// <summary>Marked decorative (migration step 7 adds the column, nullable: null reads as false).</summary>
    public bool? Decorative { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? CreatedBy { get; set; }
}

/// <summary>A row of <c>QdSiteVersions</c>: a published build of a site.</summary>
public class SiteVersionEntity
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public int Number { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? CreatedBy { get; set; }
    public string EngineVersion { get; set; } = "";
    /// <summary>A JSON array of <c>{ pageId, path }</c>.</summary>
    public string Routes { get; set; } = "[]";
    public int FileCount { get; set; }
    public string Note { get; set; } = "";
    /// <summary>A JSON array of strings (the build's warnings); null on a row written before Phase 4 (migration step 4 adds the column).</summary>
    public string? Warnings { get; set; }
    /// <summary>The site's revision when the version was built; null on a row written before migration step 5 added the column.</summary>
    public int? SiteRevision { get; set; }
    /// <summary>The site's source revision the bundle of the version was made at; null reads as 0 (migration step 7 adds the column, nullable).</summary>
    public int? SourceRevision { get; set; }
    /// <summary>The theme the version was built with (migration step 7, nullable): kept even when the theme is removed later.</summary>
    public string? ThemeId { get; set; }
    public string? ThemeVersion { get; set; }
    /// <summary>The outside hosts the scripts of the version use, a JSON array of strings; null: none (migration step 7 adds the column, nullable).</summary>
    public string? ScriptHosts { get; set; }
    /// <summary>What the build was made of, as JSON (<c>scriptIds</c>, <c>scriptLabels</c>); null: nothing recorded (migration step 7 adds the column, nullable).</summary>
    public string? Meta { get; set; }
}

/// <summary>A row of <c>QdSiteVersionFiles</c> (key: version, path).</summary>
public class SiteVersionFileEntity
{
    public string VersionId { get; set; } = "";
    public string Path { get; set; } = "";
    public string ContentType { get; set; } = "";
    public int Status { get; set; }
    public string Content { get; set; } = "";
    public string ETag { get; set; } = "";
    /// <summary>Null (the text of the file) or <c>base64</c> (the bytes of a built picture or font); migration step 7 adds the column, nullable.</summary>
    public string? Encoding { get; set; }
}

/// <summary>A row of <c>QdSiteRedirects</c>.</summary>
public class SiteRedirectEntity
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string FromPath { get; set; } = "";
    public string ToPath { get; set; } = "";
    public bool Auto { get; set; }
    public string CreatedAt { get; set; } = "";
}

/// <summary>A row of <c>QdSiteThemes</c> (migration step 7): an installed theme. The files are rows of <c>QdSiteThemeFiles</c>; the zip is not kept.</summary>
public class SiteThemeEntity
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string Name { get; set; } = "";
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary><c>bundled</c>, <c>store</c>, <c>upload</c> or <c>export</c>.</summary>
    public string Source { get; set; } = "";
    public string? Package { get; set; }
    public string Integrity { get; set; } = "";
    /// <summary>The manifest as JSON text.</summary>
    public string Manifest { get; set; } = "{}";
    public bool HasScripts { get; set; }
    public long Size { get; set; }
    public string InstalledAt { get; set; } = "";
    public string? InstalledBy { get; set; }
    /// <summary>The trust of the theme's scripts as JSON text (<c>trusted</c>, <c>givenBy</c>, <c>scripts</c>, ...); null: none.</summary>
    public string? Trust { get; set; }
}

/// <summary>A row of <c>QdSiteThemeFiles</c> (key: theme, path). <see cref="Content"/> is the bytes as base64.</summary>
public class SiteThemeFileEntity
{
    public string ThemeId { get; set; } = "";
    public string Path { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Size { get; set; }
    public string Hash { get; set; } = "";
    public string Content { get; set; } = "";
}
