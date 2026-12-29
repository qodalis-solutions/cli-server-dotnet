namespace Qodalis.Server.Plugin.Content;

/// <summary>The content store in memory: the default (tests, the demo); nothing survives a restart.</summary>
public sealed class InMemoryContentStore : IContentStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ContentArticle> _articles = [];
    private readonly Dictionary<string, string> _oldSlugs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ContentRevision>> _revisions = [];
    private readonly Dictionary<string, ContentCategory> _categories = [];
    private readonly Dictionary<string, ContentSource> _sources = [];
    private readonly Dictionary<string, ContentComment> _comments = [];
    private readonly List<ContentReport> _reports = [];
    private readonly Dictionary<string, string> _settings = [];

    private ContentArticle WithOldSlugs(ContentArticle a)
    {
        var copy = a.Clone();
        copy.OldSlugs = [.. _oldSlugs.Where(o => o.Value == a.Id).Select(o => o.Key).Order(StringComparer.Ordinal)];
        return copy;
    }

    public Task<ContentArticle?> GetArticleAsync(string id, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_articles.TryGetValue(id, out var a) ? WithOldSlugs(a) : null);
    }

    public Task<ContentArticle?> GetArticleBySlugAsync(string slug, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_articles.Values.FirstOrDefault(a => a.Slug == slug) is { } a ? WithOldSlugs(a) : null);
    }

    public Task<string?> FindArticleIdByOldSlugAsync(string slug, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_oldSlugs.TryGetValue(slug, out var id) ? id : null);
    }

    public Task<ContentArticle?> GetArticleBySourceUrlAsync(string sourceUrl, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_articles.Values.FirstOrDefault(a => a.SourceUrl == sourceUrl) is { } a ? WithOldSlugs(a) : null);
    }

    public Task<bool> SlugTakenAsync(string slug, string? exceptArticleId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var current = _articles.Values.Any(a => a.Slug == slug && a.Id != exceptArticleId);
            var old = _oldSlugs.TryGetValue(slug, out var owner) && owner != exceptArticleId;
            return Task.FromResult(current || old);
        }
    }

    public Task<ContentPage<ContentArticle>> QueryArticlesAsync(ContentArticleQuery query, CancellationToken ct = default)
    {
        lock (_gate)
        {
            IEnumerable<ContentArticle> items = _articles.Values;
            if (query.PublicOnly) items = items.Where(a => a.Status == ContentStatuses.Published && a.PublishedAt <= query.Now);
            if (!string.IsNullOrEmpty(query.Status)) items = items.Where(a => a.Status == query.Status);
            if (!string.IsNullOrEmpty(query.Kind)) items = items.Where(a => a.Kind == query.Kind);
            if (query.AllowedSourceIds != null)
            {
                var allowed = query.AllowedSourceIds;
                var known = query.KnownSourceIds ?? [];
                items = items.Where(a => a.SourceId != null && allowed.Contains(a.SourceId)
                    || (a.SourceId == null || !known.Contains(a.SourceId)) && string.Equals(a.Language, query.Language, StringComparison.OrdinalIgnoreCase));
            }
            else if (!string.IsNullOrEmpty(query.Language)) items = items.Where(a => string.Equals(a.Language, query.Language, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(query.CategoryId)) items = items.Where(a => a.Categories.Contains(query.CategoryId));
            if (!string.IsNullOrEmpty(query.Tag)) items = items.Where(a => a.Tags.Contains(query.Tag.Trim(), StringComparer.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(query.SourceId)) items = items.Where(a => a.SourceId == query.SourceId);
            var filters = ContentArticleQuery.TermFilters(query);
            if (filters.Count > 0)
            {
                bool TermHas(ContentArticle a, KeyValuePair<string, List<string>> f) =>
                    a.Terms.Any(t => string.Equals(t.Key, f.Key, StringComparison.OrdinalIgnoreCase) && f.Value.Any(v => t.Value.Contains(v, StringComparer.OrdinalIgnoreCase)));
                items = query.MatchAny ? items.Where(a => filters.Any(f => TermHas(a, f))) : items.Where(a => filters.All(f => TermHas(a, f)));
            }
            if (!string.IsNullOrWhiteSpace(query.Q))
            {
                var q = query.Q.Trim();
                items = items.Where(a => Has(a.Title, q) || Has(a.Excerpt, q) || Has(a.Body, q));
            }
            if (query.From is { } from) items = items.Where(a => a.PublishedAt >= from);
            if (query.To is { } to) items = items.Where(a => a.PublishedAt <= to);

            var list = Sort(items, query.Sort).ToList();
            var size = Math.Clamp(query.Size, 1, 100);
            var page = list.Skip((Math.Max(query.Page, 1) - 1) * size).Take(size).Select(WithOldSlugs).ToList();
            return Task.FromResult(new ContentPage<ContentArticle>(page, list.Count));
        }
    }

    private static bool Has(string? text, string q) => text != null && text.Contains(q, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<ContentArticle> Sort(IEnumerable<ContentArticle> items, string sort) => sort switch
    {
        "publishedAt" => items.OrderBy(a => a.PublishedAt == null).ThenBy(a => a.PublishedAt).ThenBy(a => a.Id, StringComparer.Ordinal),
        "-publishedAt" => items.OrderBy(a => a.PublishedAt == null).ThenByDescending(a => a.PublishedAt).ThenByDescending(a => a.Id, StringComparer.Ordinal),
        "updatedAt" => items.OrderBy(a => a.UpdatedAt).ThenBy(a => a.Id, StringComparer.Ordinal),
        "title" => items.OrderBy(a => a.Title, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Id, StringComparer.Ordinal),
        "-title" => items.OrderByDescending(a => a.Title, StringComparer.OrdinalIgnoreCase).ThenByDescending(a => a.Id, StringComparer.Ordinal),
        _ => items.OrderByDescending(a => a.UpdatedAt).ThenByDescending(a => a.Id, StringComparer.Ordinal),
    };

    public Task<IReadOnlyList<ContentArticle>> DueScheduledAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ContentArticle>>([.. _articles.Values
                .Where(a => a.Status == ContentStatuses.Scheduled && a.PublishAt <= now).OrderBy(a => a.PublishAt).Select(a => a.Clone())]);
    }

    public Task SaveArticleAsync(ContentArticle article, IReadOnlyList<string> retiredSlugs, ContentRevision? revision, int keepRevisions, int? expectedRevision = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (expectedRevision != null && (!_articles.TryGetValue(article.Id, out var current) || current.Revision != expectedRevision))
                throw ContentException.Conflict("the article was changed meanwhile: reload it", "revision");
            var copy = article.Clone();
            copy.OldSlugs = [];
            copy.Tags = [.. copy.Tags.Order(StringComparer.Ordinal)]; // as a database returns them
            _articles[copy.Id] = copy;
            foreach (var slug in retiredSlugs) _oldSlugs[slug] = copy.Id;
            if (_oldSlugs.TryGetValue(copy.Slug, out var owner) && owner == copy.Id) _oldSlugs.Remove(copy.Slug);
            if (revision != null)
            {
                if (!_revisions.TryGetValue(copy.Id, out var list)) _revisions[copy.Id] = list = [];
                list.RemoveAll(r => r.Revision == revision.Revision);
                list.Add(new ContentRevision
                {
                    ArticleId = revision.ArticleId, Revision = revision.Revision, Snapshot = revision.Snapshot,
                    CreatedAt = revision.CreatedAt, CreatedBy = revision.CreatedBy,
                });
                list.Sort((a, b) => b.Revision.CompareTo(a.Revision));
                if (list.Count > keepRevisions) list.RemoveRange(keepRevisions, list.Count - keepRevisions);
            }
        }
        return Task.CompletedTask;
    }

    public Task<bool> DeleteArticleAsync(string id, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_articles.Remove(id)) return Task.FromResult(false);
            foreach (var slug in _oldSlugs.Where(o => o.Value == id).Select(o => o.Key).ToList()) _oldSlugs.Remove(slug);
            _revisions.Remove(id);
            var commentIds = _comments.Values.Where(c => c.ArticleId == id).Select(c => c.Id).ToHashSet();
            foreach (var commentId in commentIds) _comments.Remove(commentId);
            _reports.RemoveAll(r => commentIds.Contains(r.CommentId));
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<ContentRevision>> ListRevisionsAsync(string articleId, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ContentRevision>>(
                _revisions.TryGetValue(articleId, out var list) ? [.. list.OrderByDescending(r => r.Revision)] : []);
    }

    public Task<ContentRevision?> GetRevisionAsync(string articleId, int revision, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_revisions.TryGetValue(articleId, out var list) ? list.FirstOrDefault(r => r.Revision == revision) : null);
    }

    public Task<IReadOnlyList<ContentCategoryCount>> ListCategoriesAsync(CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ContentCategoryCount>>([.. _categories.Values
                .OrderBy(c => c.Position).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => new ContentCategoryCount(Clone(c), _articles.Values.Count(a => a.Categories.Contains(c.Id))))]);
    }

    private static ContentCategory Clone(ContentCategory c) => new() { Id = c.Id, ParentId = c.ParentId, Slug = c.Slug, Name = c.Name, Position = c.Position };

    public Task<ContentCategory?> GetCategoryAsync(string id, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_categories.TryGetValue(id, out var c) ? Clone(c) : null);
    }

    public Task<ContentCategory?> GetCategoryBySlugAsync(string slug, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_categories.Values.FirstOrDefault(c => c.Slug == slug) is { } c ? Clone(c) : null);
    }

    public Task SaveCategoryAsync(ContentCategory category, CancellationToken ct = default)
    {
        lock (_gate) _categories[category.Id] = Clone(category);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteCategoryAsync(string id, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_categories.TryGetValue(id, out var category)) return Task.FromResult(false);
            _categories.Remove(id);
            foreach (var child in _categories.Values.Where(c => c.ParentId == id)) child.ParentId = category.ParentId;
            foreach (var article in _articles.Values) article.Categories.Remove(id);
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<ContentTaxonomy>> ListTaxonomiesAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            var pairs = _articles.Values.SelectMany(a => a.Terms.SelectMany(t => t.Value.Select(v => (Key: t.Key, Value: v))));
            return Task.FromResult<IReadOnlyList<ContentTaxonomy>>([.. pairs.GroupBy(p => p.Key).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new ContentTaxonomy(g.Key, [.. g.GroupBy(p => p.Value).OrderBy(v => v.Key, StringComparer.Ordinal)
                    .Select(v => new ContentTaxonomyValue(v.Key, v.Count()))]))]);
        }
    }

    private static ContentSource Clone(ContentSource s) => new()
    {
        Id = s.Id, Name = s.Name, FeedUrl = s.FeedUrl, Enabled = s.Enabled, RequireApproval = s.RequireApproval, SummaryLength = s.SummaryLength,
        AllowImages = s.AllowImages, Language = s.Language, Terms = s.Terms.ToDictionary(t => t.Key, t => new List<string>(t.Value)),
        Categories = [.. s.Categories], IntervalMinutes = s.IntervalMinutes, LastFetchedAt = s.LastFetchedAt, LastError = s.LastError,
        ExcludeUrlPatterns = [.. s.ExcludeUrlPatterns], MaxAgeDays = s.MaxAgeDays, ShortName = s.ShortName, Color = s.Color, Website = s.Website, Group = s.Group,
    };

    public Task<IReadOnlyList<ContentSource>> ListSourcesAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<ContentSource>>([.. _sources.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Select(Clone)]);
    }

    public Task<ContentSource?> GetSourceAsync(string id, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_sources.TryGetValue(id, out var s) ? Clone(s) : null);
    }

    public Task SaveSourceAsync(ContentSource source, CancellationToken ct = default)
    {
        lock (_gate) _sources[source.Id] = Clone(source);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteSourceAsync(string id, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_sources.Remove(id));
    }

    private static ContentComment Clone(ContentComment c) => new()
    {
        Id = c.Id, ArticleId = c.ArticleId, ParentId = c.ParentId, AuthorUserId = c.AuthorUserId, AuthorName = c.AuthorName,
        AuthorEmail = c.AuthorEmail, Body = c.Body, Status = c.Status, CreatedAt = c.CreatedAt, EditedAt = c.EditedAt, Ip = c.Ip, ReportCount = c.ReportCount,
    };

    public Task<ContentComment?> GetCommentAsync(string id, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_comments.TryGetValue(id, out var c) ? Clone(c) : null);
    }

    public Task SaveCommentAsync(ContentComment comment, CancellationToken ct = default)
    {
        lock (_gate) _comments[comment.Id] = Clone(comment);
        return Task.CompletedTask;
    }

    public Task<ContentPage<ContentComment>> QueryCommentsAsync(ContentCommentQuery query, CancellationToken ct = default)
    {
        lock (_gate)
        {
            IEnumerable<ContentComment> items = _comments.Values;
            if (!string.IsNullOrEmpty(query.Status)) items = items.Where(c => c.Status == query.Status);
            if (!string.IsNullOrEmpty(query.ArticleId)) items = items.Where(c => c.ArticleId == query.ArticleId);
            var list = (query.Sort == "reported"
                ? items.OrderByDescending(c => c.ReportCount).ThenBy(c => c.CreatedAt).ThenBy(c => c.Id, StringComparer.Ordinal)
                : items.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id, StringComparer.Ordinal)).ToList();
            var size = Math.Clamp(query.Size, 1, 100);
            return Task.FromResult(new ContentPage<ContentComment>([.. list.Skip((Math.Max(query.Page, 1) - 1) * size).Take(size).Select(Clone)], list.Count));
        }
    }

    public Task<ContentPage<ContentComment>> QueryApprovedCommentsAsync(string articleId, int page, int size, string? alsoPendingOfUserId = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var list = _comments.Values.Where(c => c.ArticleId == articleId && (c.Status == ContentCommentStatuses.Approved || (alsoPendingOfUserId != null && c.Status == ContentCommentStatuses.Pending && c.AuthorUserId == alsoPendingOfUserId)))
                .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
            size = Math.Clamp(size, 1, 100);
            return Task.FromResult(new ContentPage<ContentComment>([.. list.Skip((Math.Max(page, 1) - 1) * size).Take(size).Select(Clone)], list.Count));
        }
    }

    public Task<int> RecountCommentsAsync(string articleId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var count = _comments.Values.Count(c => c.ArticleId == articleId && c.Status == ContentCommentStatuses.Approved);
            if (_articles.TryGetValue(articleId, out var article)) article.CommentCount = count;
            return Task.FromResult(count);
        }
    }

    public Task<int> CountCommentsByIpSinceAsync(string ipHash, DateTimeOffset since, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_comments.Values.Count(c => c.Ip == ipHash && c.CreatedAt >= since));
    }

    public Task<ContentReportOutcome?> AddReportAsync(ContentReport report, int threshold, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_reports.Any(r => r.CommentId == report.CommentId && r.ReporterKey == report.ReporterKey)) return Task.FromResult<ContentReportOutcome?>(null);
            if (!_comments.TryGetValue(report.CommentId, out var comment)) return Task.FromResult<ContentReportOutcome?>(null);
            _reports.Add(new ContentReport { Id = report.Id, CommentId = report.CommentId, Reason = report.Reason, ReporterUserId = report.ReporterUserId, ReporterKey = report.ReporterKey, CreatedAt = report.CreatedAt });
            comment.ReportCount++;
            var moved = comment.Status == ContentCommentStatuses.Approved && comment.ReportCount >= threshold;
            if (moved) comment.Status = ContentCommentStatuses.Pending;
            return Task.FromResult<ContentReportOutcome?>(new ContentReportOutcome(comment.ReportCount, moved));
        }
    }

    public Task<bool> SetCommentStatusAsync(string id, string status, bool clearReports, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_comments.TryGetValue(id, out var comment) || comment.Status == status) return Task.FromResult(false);
            comment.Status = status;
            if (clearReports) comment.ReportCount = 0;
            return Task.FromResult(true);
        }
    }

    public Task<int> CountReportsByKeySinceAsync(string reporterKey, DateTimeOffset since, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_reports.Count(r => r.ReporterKey == reporterKey && r.CreatedAt >= since));
    }

    public Task<IReadOnlyList<ContentReport>> ListReportsAsync(IReadOnlyCollection<string> commentIds, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<ContentReport>>([.. _reports.Where(r => commentIds.Contains(r.CommentId)).OrderBy(r => r.CreatedAt)]);
    }

    public Task<IReadOnlyDictionary<string, string>> GetSettingsAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(_settings));
    }

    public Task SetSettingAsync(string key, string json, CancellationToken ct = default)
    {
        lock (_gate) _settings[key] = json;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, int>> CountArticlesByStatusAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyDictionary<string, int>>(_articles.Values.GroupBy(a => a.Status).ToDictionary(g => g.Key, g => g.Count()));
    }

    public Task<int> CountPendingCommentsAsync(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_comments.Values.Count(c => c.Status == ContentCommentStatuses.Pending));
    }
}
