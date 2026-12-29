using System.Text.Json.Serialization;

namespace Qodalis.Server.Plugin.Content;

/// <summary><c>ArticleSummary</c>: what a list of the admin API carries.</summary>
public class ArticleSummaryDto
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Excerpt { get; set; }
    public string Status { get; set; } = "";
    public string? Language { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset? PublishAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? SourceId { get; set; }
    public string? SourceUrl { get; set; }
    public string? CoverUrl { get; set; }
    public int CommentCount { get; set; }
    public List<string> Categories { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public Dictionary<string, List<string>> Terms { get; set; } = [];

    /// <summary>The source of an imported article; null when it has none or the source was deleted.</summary>
    public PublicSourceDto? Source { get; set; }
}

/// <summary><c>Article</c>: a summary and the rest.</summary>
public sealed class ArticleDto : ArticleSummaryDto
{
    public string? Body { get; set; }
    public List<string> Authors { get; set; } = [];
    public string? MetaTitle { get; set; }
    public string? MetaDescription { get; set; }
    public string? CanonicalUrl { get; set; }
    public string? OgImageUrl { get; set; }
    public string CommentsMode { get; set; } = "";
    public int Revision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
    public List<string> OldSlugs { get; set; } = [];

    /// <summary>The old slug the article was asked for by, when it was.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RedirectedFrom { get; set; }
}

/// <summary><c>PublicArticleSummary</c>: an article of the public API's lists.</summary>
public class PublicArticleSummaryDto
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Excerpt { get; set; }
    public string? Language { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string? SourceUrl { get; set; }
    public string? CoverUrl { get; set; }
    public int CommentCount { get; set; }
    public List<string> Categories { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public Dictionary<string, List<string>> Terms { get; set; } = [];
    public List<string> Authors { get; set; } = [];

    /// <summary>The source of an imported article; null when it has none or the source was deleted.</summary>
    public PublicSourceDto? Source { get; set; }
}

/// <summary><c>PublicArticle</c>: a public summary with the body and the SEO fields.</summary>
public sealed class PublicArticleDto : PublicArticleSummaryDto
{
    public string? Body { get; set; }
    public string? MetaTitle { get; set; }
    public string? MetaDescription { get; set; }
    public string? CanonicalUrl { get; set; }
    public string? OgImageUrl { get; set; }

    /// <summary><c>open</c>, <c>closed</c> or <c>hidden</c>: whether the site may show the comment form.</summary>
    public string CommentsMode { get; set; } = "";
}

public sealed class CategoryDto
{
    public string Id { get; set; } = "";
    public string? ParentId { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public int Position { get; set; }
    public int ArticleCount { get; set; }
}

public sealed class SourceDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string FeedUrl { get; set; } = "";
    public bool Enabled { get; set; }
    public bool RequireApproval { get; set; }
    public int SummaryLength { get; set; }
    public bool AllowImages { get; set; }
    public string? Language { get; set; }
    public Dictionary<string, List<string>> Terms { get; set; } = [];
    public List<string> Categories { get; set; } = [];
    public int IntervalMinutes { get; set; }
    public DateTimeOffset? LastFetchedAt { get; set; }
    public string? LastError { get; set; }
    public List<string> ExcludeUrlPatterns { get; set; } = [];
    public int? MaxAgeDays { get; set; }
    public string? ShortName { get; set; }
    public string? Color { get; set; }
    public string? Website { get; set; }
    public string? Group { get; set; }
}

/// <summary>The public identity of an article's source.</summary>
public sealed record PublicSourceDto(string Id, string Name, string? ShortName, string? Color, string? Website);

public sealed record ReportDto(string Reason, DateTimeOffset CreatedAt);

public sealed class AdminCommentDto
{
    public string Id { get; set; } = "";
    public string ArticleId { get; set; } = "";
    public string? ArticleTitle { get; set; }
    public string? ParentId { get; set; }
    public string? AuthorUserId { get; set; }
    public string AuthorName { get; set; } = "";
    public string? AuthorAvatarUrl { get; set; }
    public string? AuthorEmail { get; set; }
    public string Body { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? EditedAt { get; set; }
    public int ReportCount { get; set; }
    public List<ReportDto> Reports { get; set; } = [];
}

public sealed class PublicCommentDto
{
    public string Id { get; set; } = "";
    public string? ParentId { get; set; }
    public string AuthorName { get; set; } = "";

    /// <summary>The author's picture from the host's avatars hook; null for guests, without the hook or when it has no answer.</summary>
    public string? AuthorAvatarUrl { get; set; }
    public string Body { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? EditedAt { get; set; }
    public string Status { get; set; } = "";

    /// <summary>Whether the caller is signed in and the comment's author.</summary>
    public bool Mine { get; set; }

    /// <summary>For the caller's own comments: <c>createdAt + editWindowMinutes</c>; null otherwise or when editing is off.</summary>
    public DateTimeOffset? EditableUntil { get; set; }
}

public sealed record FetchResultDto(int Fetched, int Added, int Skipped, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null);

public sealed record RevisionInfoDto(int Revision, DateTimeOffset CreatedAt, string? CreatedBy);

/// <summary>Maps the stored shapes to the API's.</summary>
public static class ContentViews
{
    public static ArticleSummaryDto Summary(ContentArticle a, ContentSource? source = null)
    {
        var dto = Fill(new ArticleSummaryDto(), a);
        dto.Source = PublicSource(source);
        return dto;
    }

    private static T Fill<T>(T dto, ContentArticle a) where T : ArticleSummaryDto
    {
        dto.Id = a.Id; dto.Kind = a.Kind; dto.Slug = a.Slug; dto.Title = a.Title; dto.Excerpt = a.Excerpt; dto.Status = a.Status;
        dto.Language = a.Language; dto.PublishedAt = a.PublishedAt; dto.PublishAt = a.PublishAt; dto.UpdatedAt = a.UpdatedAt;
        dto.SourceId = a.SourceId; dto.SourceUrl = a.SourceUrl; dto.CoverUrl = a.CoverUrl; dto.CommentCount = a.CommentCount;
        dto.Categories = [.. a.Categories]; dto.Tags = [.. a.Tags]; dto.Terms = Terms(a.Terms);
        return dto;
    }

    private static Dictionary<string, List<string>> Terms(Dictionary<string, List<string>> terms) =>
        terms.ToDictionary(t => t.Key, t => new List<string>(t.Value));

    public static ArticleDto Article(ContentArticle a, string? redirectedFrom = null, ContentSource? source = null)
    {
        var dto = Fill(new ArticleDto(), a);
        dto.Source = PublicSource(source);
        dto.Body = a.Body; dto.Authors = [.. a.Authors]; dto.MetaTitle = a.MetaTitle; dto.MetaDescription = a.MetaDescription;
        dto.CanonicalUrl = a.CanonicalUrl; dto.OgImageUrl = a.OgImageUrl; dto.CommentsMode = a.CommentsMode; dto.Revision = a.Revision;
        dto.CreatedAt = a.CreatedAt; dto.CreatedBy = a.CreatedBy; dto.UpdatedBy = a.UpdatedBy; dto.OldSlugs = [.. a.OldSlugs];
        dto.RedirectedFrom = redirectedFrom;
        return dto;
    }

    private static T FillPublic<T>(T dto, ContentArticle a) where T : PublicArticleSummaryDto
    {
        dto.Id = a.Id; dto.Kind = a.Kind; dto.Slug = a.Slug; dto.Title = a.Title; dto.Excerpt = a.Excerpt; dto.Language = a.Language;
        dto.PublishedAt = a.PublishedAt; dto.SourceUrl = a.SourceUrl; dto.CoverUrl = a.CoverUrl; dto.CommentCount = a.CommentCount;
        dto.Categories = [.. a.Categories]; dto.Tags = [.. a.Tags]; dto.Terms = Terms(a.Terms); dto.Authors = [.. a.Authors];
        return dto;
    }

    public static PublicSourceDto? PublicSource(ContentSource? s) => s == null ? null : new PublicSourceDto(s.Id, s.Name, s.ShortName, s.Color, s.Website);

    public static PublicArticleSummaryDto PublicSummary(ContentArticle a, ContentSource? source = null)
    {
        var dto = FillPublic(new PublicArticleSummaryDto(), a);
        dto.Source = PublicSource(source);
        return dto;
    }

    public static PublicArticleDto PublicArticle(ContentArticle a, ContentSource? source = null)
    {
        var dto = FillPublic(new PublicArticleDto(), a);
        dto.Source = PublicSource(source);
        dto.Body = a.Body; dto.MetaTitle = a.MetaTitle; dto.MetaDescription = a.MetaDescription; dto.CanonicalUrl = a.CanonicalUrl;
        dto.OgImageUrl = a.OgImageUrl; dto.CommentsMode = a.CommentsMode;
        return dto;
    }

    public static CategoryDto Category(ContentCategoryCount c) => new()
    {
        Id = c.Category.Id, ParentId = c.Category.ParentId, Slug = c.Category.Slug, Name = c.Category.Name, Position = c.Category.Position, ArticleCount = c.ArticleCount,
    };

    public static SourceDto Source(ContentSource s) => new()
    {
        Id = s.Id, Name = s.Name, FeedUrl = s.FeedUrl, Enabled = s.Enabled, RequireApproval = s.RequireApproval, SummaryLength = s.SummaryLength,
        AllowImages = s.AllowImages, Language = s.Language, Terms = Terms(s.Terms), Categories = [.. s.Categories], IntervalMinutes = s.IntervalMinutes,
        LastFetchedAt = s.LastFetchedAt, LastError = s.LastError, ExcludeUrlPatterns = [.. s.ExcludeUrlPatterns], MaxAgeDays = s.MaxAgeDays,
        ShortName = s.ShortName, Color = s.Color, Website = s.Website, Group = s.Group,
    };

    private static string? AvatarOf(ContentComment c, IReadOnlyDictionary<string, string>? avatars) =>
        c.AuthorUserId != null && avatars != null && avatars.TryGetValue(c.AuthorUserId, out var url) ? url : null;

    public static AdminCommentDto AdminComment(ContentComment c, string? articleTitle, IEnumerable<ContentReport> reports, IReadOnlyDictionary<string, string>? avatars = null) => new()
    {
        Id = c.Id, ArticleId = c.ArticleId, ArticleTitle = articleTitle, ParentId = c.ParentId, AuthorUserId = c.AuthorUserId, AuthorName = c.AuthorName,
        AuthorAvatarUrl = AvatarOf(c, avatars), AuthorEmail = c.AuthorEmail, Body = c.Body, Status = c.Status, CreatedAt = c.CreatedAt, EditedAt = c.EditedAt, ReportCount = c.ReportCount,
        Reports = [.. reports.Select(r => new ReportDto(r.Reason, r.CreatedAt))],
    };

    public static PublicCommentDto PublicComment(ContentComment c, string? status = null, ContentCaller? caller = null, int editWindowMinutes = 0, IReadOnlyDictionary<string, string>? avatars = null)
    {
        var mine = caller != null && c.AuthorUserId != null && c.AuthorUserId == caller.UserId;
        return new()
        {
            Id = c.Id, ParentId = c.ParentId, AuthorName = c.AuthorName, AuthorAvatarUrl = AvatarOf(c, avatars), Body = c.Body, CreatedAt = c.CreatedAt, EditedAt = c.EditedAt, Status = status ?? c.Status,
            Mine = mine, EditableUntil = mine && editWindowMinutes > 0 ? c.CreatedAt.AddMinutes(editWindowMinutes) : null,
        };
    }
}
