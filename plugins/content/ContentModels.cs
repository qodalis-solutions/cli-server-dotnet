using System.Text.Json;
using System.Text.Json.Serialization;

namespace Qodalis.Server.Plugin.Content;

/// <summary>Article kinds.</summary>
public static class ContentKinds
{
    public const string Article = "article";
    public const string Link = "link";
    public static readonly IReadOnlyList<string> All = [Article, Link];
}

/// <summary>Article statuses.</summary>
public static class ContentStatuses
{
    public const string Draft = "draft";
    public const string Scheduled = "scheduled";
    public const string Published = "published";
    public const string Hidden = "hidden";
    public const string Archived = "archived";
    public static readonly IReadOnlyList<string> All = [Draft, Scheduled, Published, Hidden, Archived];
}

/// <summary>Comment modes of an article.</summary>
public static class ContentCommentsModes
{
    public const string Open = "open";
    public const string Closed = "closed";
    public const string Hidden = "hidden";
    public static readonly IReadOnlyList<string> All = [Open, Closed, Hidden];
}

/// <summary>Comment statuses.</summary>
public static class ContentCommentStatuses
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Spam = "spam";
    public const string Deleted = "deleted";
    public static readonly IReadOnlyList<string> All = [Pending, Approved, Spam, Deleted];
}

/// <summary>The permissions of the content plugin.</summary>
public static class ContentPermissions
{
    /// <summary>Drafts and every status through the admin API.</summary>
    public const string Read = "content:read";

    /// <summary>Create, update and hide articles.</summary>
    public const string Write = "content:write";

    /// <summary>Set <c>published</c>/<c>scheduled</c>, restore revisions.</summary>
    public const string Publish = "content:publish";

    /// <summary>Sources: create, update, fetch.</summary>
    public const string Sources = "content:sources";

    /// <summary>The comment queue, status changes and reports.</summary>
    public const string ModerateComments = "comments:moderate";

    /// <summary>Settings, deleting articles and sources.</summary>
    public const string Admin = "content:admin";
}

/// <summary>An article or news link as stored, with its categories, tags and terms.</summary>
public sealed class ContentArticle
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = ContentKinds.Article;
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Excerpt { get; set; }
    public string? Body { get; set; }
    public string? SourceUrl { get; set; }
    public string? SourceId { get; set; }
    public string? CoverUrl { get; set; }
    public string? Language { get; set; }
    public List<string> Authors { get; set; } = [];
    public string Status { get; set; } = ContentStatuses.Draft;
    public DateTimeOffset? PublishAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? UpdatedBy { get; set; }
    public string? MetaTitle { get; set; }
    public string? MetaDescription { get; set; }
    public string? CanonicalUrl { get; set; }
    public string? OgImageUrl { get; set; }
    public string CommentsMode { get; set; } = ContentCommentsModes.Open;

    /// <summary>The approved comments.</summary>
    public int CommentCount { get; set; }

    /// <summary>Starts at 1, +1 with every change.</summary>
    public int Revision { get; set; } = 1;

    /// <summary>Ids of the categories.</summary>
    public List<string> Categories { get; set; } = [];

    /// <summary>Lowercased, trimmed.</summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>Custom taxonomies: taxonomy → values.</summary>
    public Dictionary<string, List<string>> Terms { get; set; } = [];

    /// <summary>The slugs the article had before (loaded with a single article only).</summary>
    public List<string> OldSlugs { get; set; } = [];

    public ContentArticle Clone() => new()
    {
        Id = Id, Kind = Kind, Slug = Slug, Title = Title, Excerpt = Excerpt, Body = Body, SourceUrl = SourceUrl, SourceId = SourceId,
        CoverUrl = CoverUrl, Language = Language, Authors = [.. Authors], Status = Status, PublishAt = PublishAt, PublishedAt = PublishedAt,
        CreatedAt = CreatedAt, UpdatedAt = UpdatedAt, CreatedBy = CreatedBy, UpdatedBy = UpdatedBy, MetaTitle = MetaTitle,
        MetaDescription = MetaDescription, CanonicalUrl = CanonicalUrl, OgImageUrl = OgImageUrl, CommentsMode = CommentsMode,
        CommentCount = CommentCount, Revision = Revision, Categories = [.. Categories], Tags = [.. Tags],
        Terms = Terms.ToDictionary(t => t.Key, t => new List<string>(t.Value)), OldSlugs = [.. OldSlugs],
    };
}

/// <summary>A stored revision: the article's editable fields as JSON (<see cref="ContentArticleInput"/>).</summary>
public sealed class ContentRevision
{
    public string ArticleId { get; set; } = "";
    public int Revision { get; set; }
    public string Snapshot { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
}

/// <summary>A category (a tree through <see cref="ParentId"/>).</summary>
public sealed class ContentCategory
{
    public string Id { get; set; } = "";
    public string? ParentId { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public int Position { get; set; }
}

/// <summary>A feed importer source.</summary>
public sealed class ContentSource
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string FeedUrl { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool RequireApproval { get; set; } = true;
    public int SummaryLength { get; set; } = 300;
    public bool AllowImages { get; set; }
    public string? Language { get; set; }
    public Dictionary<string, List<string>> Terms { get; set; } = [];
    public List<string> Categories { get; set; } = [];
    public int IntervalMinutes { get; set; } = 60;
    public DateTimeOffset? LastFetchedAt { get; set; }
    public string? LastError { get; set; }

    /// <summary>An item whose link contains any entry (case-insensitive substring) is skipped. At most 20 entries of 1-200 characters.</summary>
    public List<string> ExcludeUrlPatterns { get; set; } = [];

    /// <summary>Items dated more than this many days before now are skipped (1-3650); null: no limit.</summary>
    public int? MaxAgeDays { get; set; }

    /// <summary>Display label, at most 32 characters.</summary>
    public string? ShortName { get; set; }

    /// <summary><c>#rrggbb</c>.</summary>
    public string? Color { get; set; }

    /// <summary>Absolute http(s) URL of the publication, at most 300 characters.</summary>
    public string? Website { get; set; }

    /// <summary>Sources with the same group are language variants of one publication (same pattern as source ids, at most 64).</summary>
    public string? Group { get; set; }
}

/// <summary>The import hook's view of a new item (<see cref="ContentOptions.OnImport"/>): the hook may change <see cref="Terms"/> and <see cref="Categories"/>, or set <see cref="Skip"/>.</summary>
public sealed class ContentImportContext
{
    public required ContentSource Source { get; init; }
    public required string Title { get; init; }
    public string? Excerpt { get; init; }
    public required string SourceUrl { get; init; }
    public string? Language { get; init; }

    /// <summary>Taxonomy key to values, prefilled with the source's terms.</summary>
    public Dictionary<string, List<string>> Terms { get; init; } = [];

    /// <summary>Category ids, prefilled with the source's categories.</summary>
    public List<string> Categories { get; init; } = [];

    /// <summary>Set to true to drop the item.</summary>
    public bool Skip { get; set; }
}

/// <summary>A comment.</summary>
public sealed class ContentComment
{
    public string Id { get; set; } = "";
    public string ArticleId { get; set; } = "";
    public string? ParentId { get; set; }
    public string? AuthorUserId { get; set; }
    public string AuthorName { get; set; } = "";
    public string? AuthorEmail { get; set; }
    public string Body { get; set; } = "";
    public string Status { get; set; } = ContentCommentStatuses.Pending;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? EditedAt { get; set; }

    /// <summary>Hashed, for rate limits; never returned.</summary>
    public string? Ip { get; set; }

    public int ReportCount { get; set; }
}

/// <summary>A report of a comment.</summary>
public sealed class ContentReport
{
    public string Id { get; set; } = "";
    public string CommentId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string? ReporterUserId { get; set; }

    /// <summary>Who reported, for one report per reporter: the user id, or a hash of the IP of a guest.</summary>
    public string ReporterKey { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One page of a list.</summary>
public sealed record ContentPage<T>(IReadOnlyList<T> Items, int Total);

/// <summary>Filters of an article list (the admin API and the public one).</summary>
public sealed class ContentArticleQuery
{
    public string? Status { get; set; }
    public string? Kind { get; set; }
    public string? Language { get; set; }

    /// <summary>A category id.</summary>
    public string? CategoryId { get; set; }

    public string? Tag { get; set; }
    public string? SourceId { get; set; }

    /// <summary>
    /// Language fallback (<c>languageFallback</c>): when set, <see cref="Language"/> is not used and an article matches when its source is in
    /// this set, or when its source is not in <see cref="KnownSourceIds"/> (no source, or a deleted one) and its language equals <see cref="Language"/>.
    /// </summary>
    public IReadOnlyCollection<string>? AllowedSourceIds { get; set; }

    /// <summary>Every existing source id (used with <see cref="AllowedSourceIds"/>).</summary>
    public IReadOnlyCollection<string>? KnownSourceIds { get; set; }

    /// <summary>Several values per taxonomy key (OR within a key); used together with <see cref="Terms"/>.</summary>
    public Dictionary<string, List<string>> TermValues { get; set; } = [];

    /// <summary>Public list only: the language used when a source has none in <see cref="Language"/> (resolved to <see cref="AllowedSourceIds"/> by the service).</summary>
    public string? LanguageFallback { get; set; }

    /// <summary>With true an article matches when it matches any taxonomy key (OR across keys); default all.</summary>
    public bool MatchAny { get; set; }

    /// <summary>A case-insensitive substring of the title, excerpt or body.</summary>
    public string? Q { get; set; }

    public Dictionary<string, string> Terms { get; set; } = [];

    /// <summary>Published and due (<c>PublishedAt &lt;= Now</c>) only.</summary>
    public bool PublicOnly { get; set; }

    public DateTimeOffset Now { get; set; }
    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? To { get; set; }

    /// <summary><c>publishedAt</c>, <c>-publishedAt</c>, <c>updatedAt</c>, <c>-updatedAt</c>, <c>title</c>, <c>-title</c>.</summary>
    public string Sort { get; set; } = "-updatedAt";

    public int Page { get; set; } = 1;
    public int Size { get; set; } = 20;

    /// <summary>The taxonomy filters of <see cref="Terms"/> and <see cref="TermValues"/> together: key to values (a key in both has the values of both).</summary>
    public static Dictionary<string, List<string>> TermFilters(ContentArticleQuery query)
    {
        var filters = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in query.Terms) (filters.TryGetValue(key, out var l) ? l : filters[key] = []).Add(value);
        foreach (var (key, values) in query.TermValues) (filters.TryGetValue(key, out var l) ? l : filters[key] = []).AddRange(values);
        return filters;
    }
}

/// <summary>Filters of the admin comment list.</summary>
public sealed class ContentCommentQuery
{
    /// <summary><c>newest</c> (default: newest first) or <c>reported</c> (most reports first, then oldest first).</summary>
    public string Sort { get; set; } = "newest";

    public string? Status { get; set; }
    public string? ArticleId { get; set; }
    public int Page { get; set; } = 1;
    public int Size { get; set; } = 20;
}

/// <summary>A taxonomy with its values and their article counts.</summary>
public sealed record ContentTaxonomy(string Key, IReadOnlyList<ContentTaxonomyValue> Values);

/// <summary>A value of a taxonomy and the articles that have it.</summary>
public sealed record ContentTaxonomyValue(string Value, int Count);

/// <summary>A category with the articles in it.</summary>
public sealed record ContentCategoryCount(ContentCategory Category, int ArticleCount);

/// <summary>The moderation settings (<c>GET/PUT .../content/settings</c>).</summary>
public sealed class ContentSettings
{
    public bool AllowGuests { get; set; }
    public bool AutoApproveUsers { get; set; }
    public List<string> WordFilter { get; set; } = [];
    public int MaxLinks { get; set; } = 2;
    public int GuestRateLimitPerHour { get; set; } = 5;
    public int EditWindowMinutes { get; set; } = 15;
    public int ReportThreshold { get; set; } = 3;
    public string DefaultCommentsMode { get; set; } = ContentCommentsModes.Open;
}

/// <summary>The body of <c>POST /articles</c> and <c>PUT /articles/{id}</c>; also the shape of a revision's snapshot.</summary>
public sealed class ContentArticleInput
{
    public string? Kind { get; set; }
    public string? Title { get; set; }
    public string? Slug { get; set; }
    public string? Excerpt { get; set; }
    public string? Body { get; set; }
    public string? SourceUrl { get; set; }
    public string? CoverUrl { get; set; }
    public string? Language { get; set; }
    public List<string>? Authors { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? PublishAt { get; set; }
    public string? MetaTitle { get; set; }
    public string? MetaDescription { get; set; }
    public string? CanonicalUrl { get; set; }
    public string? OgImageUrl { get; set; }
    public string? CommentsMode { get; set; }
    public List<string>? Categories { get; set; }
    public List<string>? Tags { get; set; }
    public Dictionary<string, List<string>>? Terms { get; set; }

    /// <summary>The revision the caller edited; a different current revision is a 409.</summary>
    public int? Revision { get; set; }

    /// <summary>Which properties the body carried (so an update keeps what it does not mention).</summary>
    [JsonIgnore]
    public HashSet<string> Present { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Drops NUL characters from every text (a database column cannot hold them).</summary>
    public void StripNul()
    {
        static string? N(string? v) => ContentService.NoNul(v);
        Kind = N(Kind); Title = N(Title); Slug = N(Slug); Excerpt = N(Excerpt); Body = N(Body); SourceUrl = N(SourceUrl); CoverUrl = N(CoverUrl); Language = N(Language);
        Status = N(Status); MetaTitle = N(MetaTitle); MetaDescription = N(MetaDescription); CanonicalUrl = N(CanonicalUrl); OgImageUrl = N(OgImageUrl); CommentsMode = N(CommentsMode);
        Authors = Authors?.Select(a => N(a)!).ToList(); Categories = Categories?.Select(a => N(a)!).ToList(); Tags = Tags?.Select(a => N(a)!).ToList();
        Terms = Terms?.ToDictionary(t => N(t.Key)!, t => t.Value.Select(v => N(v)!).ToList());
    }

    /// <summary>Reads a JSON object, remembering which properties it has.</summary>
    public static ContentArticleInput FromJson(JsonElement element)
    {
        var input = element.Deserialize<ContentArticleInput>(Json) ?? new ContentArticleInput();
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject()) input.Present.Add(property.Name);
        input.StripNul();
        return input;
    }

    public bool Has(string name) => Present.Contains(name);
}

/// <summary>The import hook threw for an item: that item fails, the rest of the fetch goes on.</summary>
public sealed class ContentImportHookException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// A validation or state error with the HTTP status the API answers: <c>{ "error": "...", "code": "...", "field": "..." }</c>.
/// <c>code</c> is a stable snake_case string; without an explicit one it follows the status (<c>invalid</c>, <c>not_found</c>, ...).
/// </summary>
public sealed class ContentException(int status, string message, string? field = null, string? code = null) : Exception(message)
{
    public int Status { get; } = status;
    public string? Field { get; } = field;
    public string Code { get; } = code ?? status switch
    {
        400 => "invalid", 401 => "sign_in_required", 404 => "not_found", 403 => "forbidden", 409 => "conflict", 429 => "too_many_requests", _ => "invalid",
    };

    public static ContentException BadRequest(string message, string? field = null, string? code = null) => new(400, message, field, code);
    public static ContentException NotFound(string message, string? code = null) => new(404, message, null, code);
    public static ContentException Conflict(string message, string? field = null) => new(409, message, field);
    public static ContentException Forbidden(string message, string? code = null) => new(403, message, null, code);
    public static ContentException TooMany(string message, string? code = null) => new(429, message, null, code);
    public static ContentException SignIn(string message) => new(401, message, null, "sign_in_required");
}

/// <summary>Who does a change: the request's CLI user, the server (jobs) or an importer.</summary>
public sealed record ContentActor(string? UserId, string Name, Func<string, bool> Can)
{
    /// <summary>Unprotected server or a job: everything is allowed.</summary>
    public static ContentActor System(string name = "system") => new(null, name, _ => true);

    public static ContentActor Of(Qodalis.Server.Security.QdPrincipal? principal) =>
        principal == null ? new ContentActor(null, "anonymous", _ => true) : new ContentActor(principal.UserId, principal.UserName, principal.Can);
}
