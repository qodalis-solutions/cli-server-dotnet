using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// Where the site plugin keeps its data: <see cref="InMemorySiteStore"/> (tests, the demo) or a database (<c>Qodalis.Server.Plugin.Site.EfCore</c>).
/// Implementations are singletons and thread-safe; they only keep and find, the rules live in <see cref="SiteService"/>. Dates are ISO strings
/// (<see cref="SiteIds.Iso"/>), ids are ULIDs. It mirrors the Node plugin's <c>SiteStore</c> (<c>server-node/plugins/site/store.ts</c>) method for method.
/// </summary>
public interface ISiteStore
{
    /// <summary>
    /// True when <see cref="InTransactionAsync"/> is a real database transaction: what a unit writes is kept together or not at all, so the service does not take back rows after a failure
    /// (it still removes files it wrote). False on the memory store, where the service takes back what it made itself.
    /// </summary>
    bool IsTransactional { get; }

    /// <summary>
    /// Runs <paramref name="work"/> as one unit of the store: every read and write the work makes through this store is in one transaction (committed when it returns, rolled back when it throws), on the
    /// store's own connection, and it sees its own writes. A failed statement inside is rolled back to a savepoint so that the work may handle it (a taken key) and go on. Calls nest: an inner call joins the outer unit.
    /// The transaction opens at the first store call, so a caller that takes its locks first never waits for one while it holds the database.
    /// </summary>
    Task InTransactionAsync(Func<Task> work, CancellationToken ct = default);

    // Sites
    Task<SiteRecord?> GetSiteAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<SiteRecord>> ListSitesAsync(CancellationToken ct = default);
    /// <summary>Inserts (<paramref name="create"/>) or updates; an update with <paramref name="expectedRevision"/> only applies when the stored revision is that one, else throws <see cref="SiteRevisionConflictException"/>.</summary>
    Task SaveSiteAsync(SiteRecord site, bool create, int? expectedRevision = null, CancellationToken ct = default);
    /// <summary>
    /// Raises <see cref="SiteRecord.SourceRevision"/> of the sites, one transaction (a change the store cannot see itself: a block pack switched on or off). The store raises it on its own, in the transaction of the change,
    /// for every save that feeds the live pages (<see cref="SiteFeeds"/>): the site record, a menu, a header, footer or shared part, a replaced media file, the files of a theme (every site that uses it).
    /// </summary>
    Task BumpSourceAsync(IReadOnlyList<string> siteIds, CancellationToken ct = default);
    /// <summary>Removes the site and every row it owns.</summary>
    Task DeleteSiteAsync(string id, CancellationToken ct = default);
    /// <summary>The sites that have an active version, for the serving handler.</summary>
    Task<IReadOnlyList<RoutingEntry>> RoutingTableAsync(CancellationToken ct = default);
    Task<int> CountSitesAsync(CancellationToken ct = default);

    // Pages
    Task<PageRecord?> GetPageAsync(string id, CancellationToken ct = default);
    /// <summary>Every page of the site, ordered by parent, position, slug. Not limited by the query: creating a page is refused at <see cref="SiteLimits.MaxPagesPerSite"/> (2000), which bounds it.</summary>
    Task<IReadOnlyList<PageRecord>> ListPagesAsync(string siteId, CancellationToken ct = default);
    Task<int> CountPagesAsync(string? siteId = null, CancellationToken ct = default);
    /// <summary>
    /// Writes the page and, with <paramref name="revision"/>, its revision (older ones beyond <paramref name="keepRevisions"/> are dropped, the published one stays).
    /// With <paramref name="expectedRevision"/> the update only applies when the stored revision is that one (else <see cref="SiteRevisionConflictException"/>).
    /// A second page with the same (site, parent, slug) throws <see cref="SiteStoreConflictException"/>.
    /// </summary>
    Task SavePageAsync(PageRecord page, bool create, RevisionRecord? revision, int keepRevisions, int? expectedRevision = null, CancellationToken ct = default);
    /// <summary>
    /// Sets parent and position of several pages in one transaction (a move renumbers the siblings); <c>Touch</c> also sets the page's <c>UpdatedAt</c>/<c>UpdatedBy</c>. When two pages of one
    /// site and parent have the same slug afterwards, nothing is moved and <see cref="SiteStoreConflictException"/> (<c>page slug</c>) is thrown.
    /// </summary>
    Task MovePagesAsync(IReadOnlyList<PageMove> moves, string updatedAt, string? updatedBy, CancellationToken ct = default);
    Task DeletePageAsync(string id, CancellationToken ct = default);

    // Revisions
    Task<SitePage<RevisionSummary>> ListRevisionsAsync(string pageId, int skip, int take, CancellationToken ct = default);
    Task<RevisionRecord?> GetRevisionAsync(string pageId, int revision, CancellationToken ct = default);
    /// <summary>
    /// Several revisions at once: the ones that exist, in no set order (callers match them by <see cref="RevisionRecord.PageId"/> and <see cref="RevisionRecord.Revision"/>); keys that do not exist are
    /// left out, an empty list gives an empty answer. The EF store reads them in chunks of at most 200 keys (one query per chunk). The usage and bundle scans of the service load the published
    /// revisions of many pages with this and never with one <see cref="GetRevisionAsync"/> per page (Node: <c>getRevisions</c>).
    /// </summary>
    Task<IReadOnlyList<RevisionRecord>> GetRevisionsAsync(IReadOnlyList<RevisionKey> keys, CancellationToken ct = default);

    // Menus
    Task<IReadOnlyList<MenuRecord>> ListMenusAsync(string siteId, CancellationToken ct = default);
    Task<MenuRecord?> GetMenuAsync(string id, CancellationToken ct = default);
    Task SaveMenuAsync(MenuRecord menu, bool create, CancellationToken ct = default);
    Task DeleteMenuAsync(string id, CancellationToken ct = default);

    // Parts (Phase 4: headers, footers, shared sections, snippets, templates; Node: listParts, getPart, savePart, deletePart)
    /// <summary>
    /// Every part of the site (at most <see cref="SiteLimits.MaxParts"/> by the service's limit), with its document, ordered by kind, then name in UTF-16 code unit order
    /// (<c>string.CompareOrdinal</c>), then id: the same on every store whatever the database's collation. The service filters by kind and searches names; it also sorts for its list
    /// (name, then id).
    /// </summary>
    Task<IReadOnlyList<PartRecord>> ListPartsAsync(string siteId, CancellationToken ct = default);
    /// <summary>The parts of the site (the service checks <see cref="SiteLimits.MaxParts"/> with it, best effort across processes).</summary>
    Task<int> CountPartsAsync(string siteId, CancellationToken ct = default);
    Task<PartRecord?> GetPartAsync(string id, CancellationToken ct = default);
    /// <summary>
    /// Inserts (<paramref name="create"/>; an id that exists throws <see cref="SiteStoreConflictException"/> <c>part</c>) or updates. An update with <paramref name="expectedRevision"/> only applies when
    /// the stored revision is that one, else throws <see cref="SiteRevisionConflictException"/> (also when the part is gone). The store does not enforce a unique name: the service does, under its lock.
    /// </summary>
    Task SavePartAsync(PartRecord part, bool create, int? expectedRevision = null, CancellationToken ct = default);
    Task DeletePartAsync(string id, CancellationToken ct = default);

    // Forms and submissions
    Task<IReadOnlyList<FormRecord>> ListFormsAsync(string siteId, CancellationToken ct = default);
    Task<FormRecord?> GetFormAsync(string id, CancellationToken ct = default);
    Task SaveFormAsync(FormRecord form, bool create, CancellationToken ct = default);
    /// <summary>Removes the form and its submissions.</summary>
    Task DeleteFormAsync(string id, CancellationToken ct = default);
    /// <summary>Submissions per form: all and <c>new</c>.</summary>
    Task<IReadOnlyDictionary<string, SubmissionCount>> SubmissionCountsAsync(IReadOnlyList<string> formIds, CancellationToken ct = default);
    Task<int> NewSubmissionCountAsync(CancellationToken ct = default);
    Task<SubmissionRecord?> GetSubmissionAsync(string id, CancellationToken ct = default);
    Task SaveSubmissionAsync(SubmissionRecord submission, CancellationToken ct = default);
    Task SetSubmissionStatusAsync(string id, string status, CancellationToken ct = default);
    Task DeleteSubmissionAsync(string id, CancellationToken ct = default);
    /// <summary>Newest first.</summary>
    Task<SitePage<SubmissionRecord>> ListSubmissionsAsync(string formId, string? status, int skip, int take, CancellationToken ct = default);
    /// <summary>Newest first; the submissions in any of <paramref name="statuses"/> (what a public list shows).</summary>
    Task<SitePage<SubmissionRecord>> ListSubmissionsInAsync(string formId, IReadOnlyList<string> statuses, int skip, int take, CancellationToken ct = default);
    /// <summary>Replaces the values of a submission (the fields a flow sets).</summary>
    Task SetSubmissionDataAsync(string id, JsonObject data, CancellationToken ct = default);
    /// <summary>Every submission of the form, oldest first (CSV export).</summary>
    Task<IReadOnlyList<SubmissionRecord>> AllSubmissionsAsync(string formId, CancellationToken ct = default);
    // Presses of action buttons: accepted ones are rows (the last 7 days are counted from them), refusals only move the counter row of the action
    /// <summary>Stores an accepted press and counts it in the action's counters (<c>Total</c>, <c>LastAt</c>).</summary>
    Task AddPressAsync(ActionPressRecord press, CancellationToken ct = default);
    /// <summary>Adds <paramref name="count"/> refused presses to the action's counters (the last refusal is <paramref name="at"/> and <paramref name="reason"/>). One row per action, updated in place.</summary>
    Task AddRefusalsAsync(string siteId, string actionId, int count, string at, string reason, CancellationToken ct = default);
    /// <summary>The counters of an action: from its counter row, and the accepted presses since <paramref name="since7Days"/> (counted by the index, never a scan of refusals).</summary>
    Task<ActionStats> PressStatsAsync(string siteId, string actionId, string since7Days, CancellationToken ct = default);
    /// <summary>Removes the counters and the presses of an action, or of the whole site.</summary>
    Task DeletePressesAsync(string siteId, string? actionId = null, CancellationToken ct = default);
    /// <summary>Removes the accepted presses older than <paramref name="before"/> (the counters stay).</summary>
    Task PurgePressesAsync(string before, CancellationToken ct = default);
    /// <summary>Submissions of the form from this hashed address since <paramref name="since"/> (any status).</summary>
    Task<int> CountSubmissionsByIpAsync(string formId, string ipHash, string since, CancellationToken ct = default);
    /// <summary>Removes the form's submissions created before <paramref name="before"/>, except the approved ones (they are published content); returns how many.</summary>
    Task<int> PurgeSubmissionsAsync(string formId, string before, CancellationToken ct = default);

    // Media (links to files of the filesystem plugin; the bytes stay there)
    Task<MediaRecord?> GetMediaAsync(string id, CancellationToken ct = default);
    /// <summary>The link of the site at that path (case sensitive).</summary>
    Task<MediaRecord?> GetMediaByPathAsync(string siteId, string path, CancellationToken ct = default);
    /// <summary>Every link, of every site, at one of the paths.</summary>
    Task<IReadOnlyList<MediaRecord>> MediaAtPathsAsync(IReadOnlyList<string> paths, CancellationToken ct = default);
    /// <summary>Every link at <paramref name="folder"/> or below it (a prefix query on the folder and a <c>/</c>).</summary>
    Task<IReadOnlyList<MediaRecord>> MediaUnderAsync(string folder, CancellationToken ct = default);
    /// <summary>Updates only the columns of the patch (never the alt text), so it needs no lock.</summary>
    Task PatchMediaAsync(string id, MediaPatch patch, CancellationToken ct = default);
    Task<SitePage<MediaRecord>> ListMediaAsync(string siteId, string? q, int skip, int take, CancellationToken ct = default);
    /// <summary>Every media of the site (for the bundle and the usage checks).</summary>
    Task<IReadOnlyList<MediaRecord>> AllMediaAsync(string siteId, CancellationToken ct = default);
    /// <summary>A new link with an id that exists, or a path the site already links, throws <see cref="SiteStoreConflictException"/> (<c>media</c> / <c>media path</c>).</summary>
    Task SaveMediaAsync(MediaRecord media, bool create, CancellationToken ct = default);
    Task DeleteMediaAsync(string id, CancellationToken ct = default);

    // Data sets (global, not per site)
    Task<DatasetRecord?> GetDatasetAsync(string id, CancellationToken ct = default);
    /// <summary>By name, then id.</summary>
    Task<SitePage<DatasetRecord>> ListDatasetsAsync(int skip, int take, CancellationToken ct = default);
    Task<IReadOnlyList<DatasetRecord>> AllDatasetsAsync(CancellationToken ct = default);
    /// <summary>A new data set with an id that exists throws <see cref="SiteStoreConflictException"/> (<c>dataset</c>).</summary>
    Task SaveDatasetAsync(DatasetRecord dataset, bool create, CancellationToken ct = default);
    Task DeleteDatasetAsync(string id, CancellationToken ct = default);

    // Themes (installed packages: global, not per site; migration step 7. Node: getTheme ... themeUsage)
    Task<ThemeRecord?> GetThemeAsync(string id, CancellationToken ct = default);
    /// <summary>Installed themes by name, then id (ordinal); <paramref name="q"/> matches id, name, author or description (case-insensitive).</summary>
    Task<SitePage<ThemeRecord>> ListThemesAsync(string? q, int skip, int take, CancellationToken ct = default);
    /// <summary>Every installed theme (the bundled-theme sync, the usage of themes); a few dozen at most.</summary>
    Task<IReadOnlyList<ThemeRecord>> AllThemesAsync(CancellationToken ct = default);
    /// <summary>The files of a theme without their bytes, ordered by path (ordinal).</summary>
    Task<IReadOnlyList<ThemeFileInfo>> ListThemeFilesAsync(string themeId, CancellationToken ct = default);
    Task<ThemeFileRecord?> GetThemeFileAsync(string themeId, string path, CancellationToken ct = default);
    /// <summary>Every file of the theme with its bytes (a build, an export, a check), ordered by path.</summary>
    Task<IReadOnlyList<ThemeFileRecord>> ReadThemeFilesAsync(string themeId, CancellationToken ct = default);
    /// <summary>
    /// Installs or replaces (the old files go in the same transaction). Without <c>replace</c>, an id that exists throws <see cref="SiteStoreConflictException"/> (<c>theme</c>);
    /// two files with one path throw it as <c>theme file</c>.
    /// </summary>
    Task SaveThemeAsync(ThemeRecord theme, IReadOnlyList<ThemeFileRecord> files, bool replace, CancellationToken ct = default);
    /// <summary>Sets the trust of an installed theme (null clears it); false when there is no such theme.</summary>
    Task<bool> SetThemeTrustAsync(string id, ThemeTrust? trust, CancellationToken ct = default);
    /// <summary>Removes the theme and its files. With <paramref name="unlessUsed"/> nothing is removed (false) when a site uses it, decided in the same transaction as the delete.</summary>
    Task<bool> DeleteThemeAsync(string id, bool unlessUsed = false, CancellationToken ct = default);
    /// <summary>The sites that have this theme (id and name), by name, then id.</summary>
    Task<IReadOnlyList<ThemeSiteRef>> SitesUsingThemeAsync(string themeId, CancellationToken ct = default);
    /// <summary>How many sites use each theme id.</summary>
    Task<IReadOnlyDictionary<string, int>> ThemeUsageAsync(CancellationToken ct = default);

    // Versions
    Task<VersionRecord?> GetVersionAsync(string id, CancellationToken ct = default);
    /// <summary>Newest first.</summary>
    Task<SitePage<VersionRecord>> ListVersionsAsync(string siteId, int skip, int take, CancellationToken ct = default);
    /// <summary>The highest version number of the site (0 when none).</summary>
    Task<int> LastVersionNumberAsync(string siteId, CancellationToken ct = default);
    Task<VersionFileRecord?> GetVersionFileAsync(string versionId, string path, CancellationToken ct = default);
    Task<IReadOnlyList<VersionFileRecord>> ListVersionFilesAsync(string versionId, CancellationToken ct = default);
    /// <summary>Deletes the version and its files (the service refuses the active one).</summary>
    Task DeleteVersionAsync(string id, CancellationToken ct = default);
    Task SetActiveVersionAsync(string siteId, string? versionId, string updatedAt, CancellationToken ct = default);
    /// <summary>
    /// The publish transaction. Throws <see cref="SiteStoreConflictException"/> naming what failed: <c>version number</c> (the number is taken: another publish at the same moment),
    /// <c>version file</c> (a duplicate file path or version id inside one commit). Returns the ids of the versions it pruned.
    /// </summary>
    Task<IReadOnlyList<string>> CommitPublishAsync(PublishCommit commit, CancellationToken ct = default);

    // Redirects
    Task<SitePage<RedirectRecord>> ListRedirectsAsync(string siteId, int skip, int take, CancellationToken ct = default);
    Task<IReadOnlyList<RedirectRecord>> AllRedirectsAsync(string siteId, CancellationToken ct = default);
    Task<RedirectRecord?> GetRedirectAsync(string id, CancellationToken ct = default);
    Task<RedirectRecord?> FindRedirectAsync(string siteId, string fromPath, CancellationToken ct = default);
    /// <summary>Inserts; a redirect from the same path already there throws <see cref="SiteStoreConflictException"/>.</summary>
    Task SaveRedirectAsync(RedirectRecord redirect, CancellationToken ct = default);
    Task DeleteRedirectAsync(string id, CancellationToken ct = default);
}
