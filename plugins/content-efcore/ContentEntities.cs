namespace Qodalis.Cli.Plugin.Content.EfCore;

/// <summary>A row of <c>QcliContentArticles</c>.</summary>
public class ContentArticleEntity
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Excerpt { get; set; }
    public string? Body { get; set; }
    public string? SourceUrl { get; set; }
    public string? SourceId { get; set; }
    public string? CoverUrl { get; set; }
    public string? Language { get; set; }

    /// <summary>A JSON array of strings.</summary>
    public string Authors { get; set; } = "[]";

    public string Status { get; set; } = "";
    public DateTime? PublishAt { get; set; }
    public DateTime? PublishedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
    public string? MetaTitle { get; set; }
    public string? MetaDescription { get; set; }
    public string? CanonicalUrl { get; set; }
    public string? OgImageUrl { get; set; }
    public string CommentsMode { get; set; } = "";
    public int CommentCount { get; set; }
    public int Revision { get; set; }
}

/// <summary>A row of <c>QcliContentSlugs</c>: an old slug of an article, for redirects.</summary>
public class ContentSlugEntity
{
    public string Slug { get; set; } = "";
    public string ArticleId { get; set; } = "";
}

/// <summary>A row of <c>QcliContentCategories</c>.</summary>
public class ContentCategoryEntity
{
    public string Id { get; set; } = "";
    public string? ParentId { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public int Position { get; set; }
}

/// <summary>A row of <c>QcliContentArticleCategories</c>.</summary>
public class ContentArticleCategoryEntity
{
    public string ArticleId { get; set; } = "";
    public string CategoryId { get; set; } = "";
}

/// <summary>A row of <c>QcliContentTags</c> (lowercased, trimmed).</summary>
public class ContentTagEntity
{
    public string ArticleId { get; set; } = "";
    public string Tag { get; set; } = "";
}

/// <summary>A row of <c>QcliContentTerms</c>: a value of a custom taxonomy.</summary>
public class ContentTermEntity
{
    public string ArticleId { get; set; } = "";
    public string Taxonomy { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>A row of <c>QcliContentRevisions</c>.</summary>
public class ContentRevisionEntity
{
    public string ArticleId { get; set; } = "";
    public int Revision { get; set; }

    /// <summary>The editable fields as JSON.</summary>
    public string Snapshot { get; set; } = "{}";

    public DateTime CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
}

/// <summary>A row of <c>QcliContentSources</c>.</summary>
public class ContentSourceEntity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string FeedUrl { get; set; } = "";
    public bool Enabled { get; set; }
    public bool RequireApproval { get; set; }
    public int SummaryLength { get; set; }
    public bool AllowImages { get; set; }
    public string? Language { get; set; }

    /// <summary>JSON: <c>{ taxonomy: [values] }</c>.</summary>
    public string Terms { get; set; } = "{}";

    /// <summary>JSON: an array of category ids.</summary>
    public string Categories { get; set; } = "[]";

    public int IntervalMinutes { get; set; }
    public DateTime? LastFetchedAt { get; set; }
    public string? LastError { get; set; }

    /// <summary>JSON: an array of URL substrings; null reads as none.</summary>
    public string? ExcludeUrlPatterns { get; set; }

    public int? MaxAgeDays { get; set; }
    public string? ShortName { get; set; }
    public string? Color { get; set; }
    public string? Website { get; set; }

    /// <summary>Column <c>GroupKey</c> (GROUP is an SQL keyword).</summary>
    public string? Group { get; set; }
}

/// <summary>A row of <c>QcliContentComments</c>.</summary>
public class ContentCommentEntity
{
    public string Id { get; set; } = "";
    public string ArticleId { get; set; } = "";
    public string? ParentId { get; set; }
    public string? AuthorUserId { get; set; }
    public string AuthorName { get; set; } = "";
    public string? AuthorEmail { get; set; }
    public string Body { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? EditedAt { get; set; }

    /// <summary>Hashed, for rate limits; never returned.</summary>
    public string? Ip { get; set; }

    public int ReportCount { get; set; }
}

/// <summary>A row of <c>QcliContentReports</c>.</summary>
public class ContentReportEntity
{
    public string Id { get; set; } = "";
    public string CommentId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string? ReporterUserId { get; set; }
    public string ReporterKey { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>A row of <c>QcliContentSettings</c>: a moderation setting as a JSON value.</summary>
public class ContentSettingEntity
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
