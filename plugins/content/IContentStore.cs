namespace Qodalis.Server.Plugin.Content;

/// <summary>
/// Where the content plugin keeps its data: an in-memory store (<see cref="InMemoryContentStore"/>, tests and the demo)
/// or a database (<c>Qodalis.Server.Plugin.Content.EfCore</c>). Implementations are singletons and thread-safe. The rules
/// (slugs, statuses, revisions, comment moderation) live in <see cref="ContentService"/>; a store only keeps and finds.
/// </summary>
/// <summary>The effect of a stored report: the comment's report count, and whether it went back to pending.</summary>
public sealed record ContentReportOutcome(int ReportCount, bool MovedToPending);

public interface IContentStore
{
    // Articles

    Task<ContentArticle?> GetArticleAsync(string id, CancellationToken ct = default);

    /// <summary>The article whose current slug is <paramref name="slug"/>.</summary>
    Task<ContentArticle?> GetArticleBySlugAsync(string slug, CancellationToken ct = default);

    /// <summary>The id of the article that had <paramref name="slug"/> before (a redirect).</summary>
    Task<string?> FindArticleIdByOldSlugAsync(string slug, CancellationToken ct = default);

    Task<ContentArticle?> GetArticleBySourceUrlAsync(string sourceUrl, CancellationToken ct = default);

    /// <summary>Whether another article has the slug now or had it before.</summary>
    Task<bool> SlugTakenAsync(string slug, string? exceptArticleId, CancellationToken ct = default);

    Task<ContentPage<ContentArticle>> QueryArticlesAsync(ContentArticleQuery query, CancellationToken ct = default);

    /// <summary>The <c>scheduled</c> articles whose <c>PublishAt</c> is due.</summary>
    Task<IReadOnlyList<ContentArticle>> DueScheduledAsync(DateTimeOffset now, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates the article with its categories, tags and terms; remembers <paramref name="retiredSlugs"/> as old
    /// slugs (and forgets the article's old slug equal to its current one); stores <paramref name="revision"/> and keeps
    /// only the newest <paramref name="keepRevisions"/>.
    /// </summary>
    /// <remarks>
    /// With <paramref name="expectedRevision"/> the write is an update of that revision only (<c>WHERE Id AND Revision</c>): another
    /// writer's change makes it fail with a 409 <see cref="ContentException"/> and nothing is written.
    /// </remarks>
    Task SaveArticleAsync(ContentArticle article, IReadOnlyList<string> retiredSlugs, ContentRevision? revision, int keepRevisions, int? expectedRevision = null, CancellationToken ct = default);

    /// <summary>Removes the article and its slugs, links, revisions, comments and reports.</summary>
    Task<bool> DeleteArticleAsync(string id, CancellationToken ct = default);

    Task<IReadOnlyList<ContentRevision>> ListRevisionsAsync(string articleId, CancellationToken ct = default);

    Task<ContentRevision?> GetRevisionAsync(string articleId, int revision, CancellationToken ct = default);

    // Categories and taxonomies

    Task<IReadOnlyList<ContentCategoryCount>> ListCategoriesAsync(CancellationToken ct = default);

    Task<ContentCategory?> GetCategoryAsync(string id, CancellationToken ct = default);

    Task<ContentCategory?> GetCategoryBySlugAsync(string slug, CancellationToken ct = default);

    Task SaveCategoryAsync(ContentCategory category, CancellationToken ct = default);

    /// <summary>Removes the category, its links to articles, and moves its children to its parent.</summary>
    Task<bool> DeleteCategoryAsync(string id, CancellationToken ct = default);

    Task<IReadOnlyList<ContentTaxonomy>> ListTaxonomiesAsync(CancellationToken ct = default);

    // Sources

    Task<IReadOnlyList<ContentSource>> ListSourcesAsync(CancellationToken ct = default);

    Task<ContentSource?> GetSourceAsync(string id, CancellationToken ct = default);

    Task SaveSourceAsync(ContentSource source, CancellationToken ct = default);

    Task<bool> DeleteSourceAsync(string id, CancellationToken ct = default);

    // Comments

    Task<ContentComment?> GetCommentAsync(string id, CancellationToken ct = default);

    Task SaveCommentAsync(ContentComment comment, CancellationToken ct = default);

    Task<ContentPage<ContentComment>> QueryCommentsAsync(ContentCommentQuery query, CancellationToken ct = default);

    /// <summary>The approved comments of an article, oldest first, with the pending ones of <paramref name="alsoPendingOfUserId"/> when set.</summary>
    Task<ContentPage<ContentComment>> QueryApprovedCommentsAsync(string articleId, int page, int size, string? alsoPendingOfUserId = null, CancellationToken ct = default);

    /// <summary>Sets the article's <c>CommentCount</c> to its approved comments and returns it.</summary>
    Task<int> RecountCommentsAsync(string articleId, CancellationToken ct = default);

    /// <summary>The comments (any status) from a hashed IP since a time: the guest rate limit.</summary>
    Task<int> CountCommentsByIpSinceAsync(string ipHash, DateTimeOffset since, CancellationToken ct = default);

    /// <summary>
    /// Stores the report unless its reporter (<see cref="ContentReport.ReporterKey"/>) already reported the comment (then <c>null</c>), counts it
    /// on the comment and, when the comment is approved and now has <paramref name="threshold"/> reports, sets it <c>pending</c>. The count
    /// and the status change are single atomic updates: concurrent reports lose nothing.
    /// </summary>
    Task<ContentReportOutcome?> AddReportAsync(ContentReport report, int threshold, CancellationToken ct = default);

    /// <summary>Sets a comment's status in one conditional update (clearing its report count when <paramref name="clearReports"/>); <c>false</c> when it is missing or has that status already.</summary>
    Task<bool> SetCommentStatusAsync(string id, string status, bool clearReports, CancellationToken ct = default);

    /// <summary>The reports of a reporter key (user id or hashed IP) since a time: the report rate limit.</summary>
    Task<int> CountReportsByKeySinceAsync(string reporterKey, DateTimeOffset since, CancellationToken ct = default);

    Task<IReadOnlyList<ContentReport>> ListReportsAsync(IReadOnlyCollection<string> commentIds, CancellationToken ct = default);

    // Settings and statistics

    /// <summary>The raw settings by key (JSON values).</summary>
    Task<IReadOnlyDictionary<string, string>> GetSettingsAsync(CancellationToken ct = default);

    Task SetSettingAsync(string key, string json, CancellationToken ct = default);

    /// <summary>The articles per status.</summary>
    Task<IReadOnlyDictionary<string, int>> CountArticlesByStatusAsync(CancellationToken ct = default);

    Task<int> CountPendingCommentsAsync(CancellationToken ct = default);
}
