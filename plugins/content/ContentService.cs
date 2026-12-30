using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Plugin.Content;

/// <summary>
/// The rules of the content plugin over an <see cref="IContentStore"/>: slugs and redirects, statuses and scheduling,
/// revisions, categories, taxonomies, sources, the moderation settings, comments (see <c>ContentService.Comments.cs</c>),
/// permissions and the audit log. The admin API, the commands, the MCP tools and the jobs all call it, so they share
/// every rule.
/// </summary>
public sealed partial class ContentService
{
    private static readonly Regex LanguagePattern = new("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$", RegexOptions.CultureInvariant);
    private static readonly Regex TaxonomyPattern = new("^[A-Za-z0-9_-]{1,50}$", RegexOptions.CultureInvariant);
    private static readonly Regex SourceIdPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never };

    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;

    public ContentService(IContentStore store, ContentOptions options, TimeProvider time, IServiceProvider services, ILogger<ContentService>? logger = null)
    {
        Store = store;
        Options = options;
        _time = time;
        _services = services;
        _logger = logger;
        // Any change, on any copy, drops every cached public answer (they all carry the tag content:articles)
        services.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>()?.Namespace("content").InvalidateOn(ContentEvents.Changed, _ => [ContentCacheTags.Articles], "Drops the cached public answers");
    }

    public IContentStore Store { get; }

    public ContentOptions Options { get; }

    public DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>Raised after a source is created or changed (the background scheduler follows it).</summary>
    public event Action<ContentSource>? SourceChanged;

    /// <summary>Raised after a source is deleted.</summary>
    public event Action<string>? SourceDeleted;

    private static string NewId() => ContentIds.NewUlid();

    private static void Require(ContentActor actor, string permission)
    {
        if (!actor.Can(permission)) throw ContentException.Forbidden($"permission denied: {permission}");
    }

    // ---------------------------------------------------------------- change notice

    /// <summary>
    /// After every change: this copy drops its cached public answers before the change is reported done, and <c>content:changed</c> tells the other copies to. A cache or
    /// a bus that fails never fails the change.
    /// </summary>
    private async Task ChangedAsync(string evt, Dictionary<string, object?>? properties)
    {
        // content.article.publish -> kind article, action publish
        var parts = evt.Split('.');
        if (parts.Length < 3 || parts[0] != "content") return;
        try
        {
            if (_services.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>() is { } cache) await cache.Namespace("content").DeleteByTagAsync(ContentCacheTags.Articles);
            var data = new Dictionary<string, object?> { ["kind"] = parts[1], ["action"] = parts[2] };
            if (properties?.GetValueOrDefault("slug") is string slug) data["slug"] = slug;
            if (_services.GetService<Qodalis.Server.Abstractions.Events.IQdEventBus>() is { } bus)
            {
                var source = Qodalis.Server.Abstractions.Events.QdEventBusSourceExtensions.ForSource(bus, ContentEvents.Source)!;
                _ = source.PublishAsync(ContentEvents.Changed, data, new Qodalis.Server.Abstractions.Events.QdEventAudience(Internal: true));
                // Sites that show articles drop the rows they kept (the site plugin declares this event)
                _ = source.PublishAsync(Qodalis.Server.Abstractions.Site.SiteDataConstants.DataChangedEvent,
                    new Dictionary<string, object?> { ["source"] = ContentSiteSource.SourceId, ["collection"] = ContentSiteSource.Articles });
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("content: dropping cached answers failed: {Message}", ex.Message);
        }
    }

    // ---------------------------------------------------------------- audit

    internal async Task AuditAsync(string evt, ContentActor actor, string target, string? details = null, Dictionary<string, object?>? properties = null)
    {
        await ChangedAsync(evt, properties);
        var store = _services.GetService<IAuditStore>();
        if (store == null) return;
        try
        {
            await store.LogAsync(new AuditEntry
            {
                Timestamp = Now.ToUnixTimeMilliseconds(), Event = evt, Username = actor.Name, UserId = actor.UserId, Actor = actor.Name, ActorId = actor.UserId,
                Target = target, Details = details, Properties = properties,
            });
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("content: audit failed: {Message}", ex.Message);
        }
    }

    // ---------------------------------------------------------------- articles

    public async Task<ContentPage<ContentArticle>> ListArticlesAsync(ContentArticleQuery query, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Read);
        await ResolveCategorySlugAsync(query, ct);
        return await Store.QueryArticlesAsync(query, ct);
    }

    private async Task ResolveCategorySlugAsync(ContentArticleQuery query, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(query.CategoryId) || await Store.GetCategoryAsync(query.CategoryId, ct) != null) return;
        // a slug names it too; an unknown one matches nothing
        query.CategoryId = (await Store.GetCategoryBySlugAsync(query.CategoryId, ct))?.Id ?? "\u0000none";
    }

    /// <summary>An article by id, current slug or old slug (the old slug then comes back as the second value).</summary>
    public async Task<(ContentArticle? Article, string? RedirectedFrom)> FindAsync(string idOrSlug, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idOrSlug)) return (null, null);
        var article = await Store.GetArticleAsync(idOrSlug, ct) ?? await Store.GetArticleBySlugAsync(idOrSlug, ct);
        if (article != null) return (article, null);
        var oldOwner = await Store.FindArticleIdByOldSlugAsync(idOrSlug, ct);
        return oldOwner == null ? (null, null) : (await Store.GetArticleAsync(oldOwner, ct), idOrSlug);
    }

    public async Task<(ContentArticle Article, string? RedirectedFrom)> GetArticleAsync(string idOrSlug, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Read);
        var (article, from) = await FindAsync(idOrSlug, ct);
        return article == null ? throw ContentException.NotFound("article not found") : (article, from);
    }

    public Task<ContentArticle> CreateArticleAsync(ContentArticleInput input, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Write);
        return SaveAsync(null, input, actor, restoring: false, ct);
    }

    public async Task<ContentArticle> UpdateArticleAsync(string id, ContentArticleInput input, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Write);
        var existing = await Store.GetArticleAsync(id, ct); // changes take the id only, never a slug
        if (existing == null) throw ContentException.NotFound("article not found");
        return await SaveAsync(existing, input, actor, restoring: false, ct);
    }

    private async Task<ContentArticle> SaveAsync(ContentArticle? existing, ContentArticleInput input, ContentActor actor, bool restoring, CancellationToken ct)
    {
        var now = Now;
        var creating = existing == null;
        if (!creating && input.Revision is { } expected && expected != existing!.Revision && !restoring)
            throw ContentException.Conflict($"the article is at revision {existing.Revision}, not {expected}: reload it", "revision");

        var article = existing?.Clone() ?? new ContentArticle { Id = NewId(), CreatedAt = now, CreatedBy = Who(actor) };
        var previousStatus = existing?.Status;
        var retired = new List<string>();
        var settings = await GetSettingsCoreAsync(ct);

        // kind
        if (input.Has("kind") || creating)
        {
            var kind = string.IsNullOrWhiteSpace(input.Kind) ? (creating ? ContentKinds.Article : article.Kind) : input.Kind.Trim().ToLowerInvariant();
            if (!ContentKinds.All.Contains(kind)) throw ContentException.BadRequest("kind must be article or link", "kind");
            article.Kind = kind;
        }

        // text fields
        if (input.Has("title") || creating)
        {
            var title = input.Title?.Trim() ?? "";
            if (title.Length == 0 && (creating || input.Has("title"))) throw ContentException.BadRequest("title is required", "title");
            if (title.Length > 500) throw ContentException.BadRequest("title is at most 500 characters", "title");
            article.Title = title;
        }
        if (input.Has("excerpt")) article.Excerpt = Limit(input.Excerpt, 2000, "excerpt");
        if (input.Has("body")) article.Body = Limit(input.Body, 1_000_000, "body", trim: false);
        if (input.Has("metaTitle")) article.MetaTitle = Limit(input.MetaTitle, 300, "metaTitle");
        if (input.Has("metaDescription")) article.MetaDescription = Limit(input.MetaDescription, 1000, "metaDescription");
        if (input.Has("canonicalUrl")) article.CanonicalUrl = Url(input.CanonicalUrl, "canonicalUrl", allowRelative: false);
        if (input.Has("coverUrl")) article.CoverUrl = Url(input.CoverUrl, "coverUrl", allowRelative: true);
        if (input.Has("ogImageUrl")) article.OgImageUrl = Url(input.OgImageUrl, "ogImageUrl", allowRelative: true);
        if (input.Has("sourceUrl")) article.SourceUrl = Url(input.SourceUrl, "sourceUrl", allowRelative: false);
        if (input.Has("language"))
        {
            var language = input.Language?.Trim();
            if (language is { Length: > 35 }) throw ContentException.BadRequest("language is at most 35 characters", "language");
            if (!string.IsNullOrEmpty(language) && !LanguagePattern.IsMatch(language)) throw ContentException.BadRequest("language must be a BCP-47 tag such as en or pt-BR", "language");
            article.Language = string.IsNullOrEmpty(language) ? (creating ? "en" : null) : language;
        }
        else if (creating) article.Language = "en";
        if (input.Has("authors")) article.Authors = [.. (input.Authors ?? []).Select(a => a?.Trim() ?? "").Where(a => a.Length > 0).Distinct()];
        if (article.Authors.Any(a => a.Length > 200)) throw ContentException.BadRequest("an author is at most 200 characters", "authors");
        if (input.Has("commentsMode") || creating)
        {
            var mode = string.IsNullOrWhiteSpace(input.CommentsMode) ? (creating ? settings.DefaultCommentsMode : article.CommentsMode) : input.CommentsMode.Trim().ToLowerInvariant();
            if (!ContentCommentsModes.All.Contains(mode)) throw ContentException.BadRequest("commentsMode must be open, closed or hidden", "commentsMode");
            article.CommentsMode = mode;
        }

        // kind rules
        if (article.Kind == ContentKinds.Link)
        {
            if (string.IsNullOrEmpty(article.SourceUrl)) throw ContentException.BadRequest("a link needs a sourceUrl", "sourceUrl");
            article.Body = null;
        }
        else
        {
            article.SourceUrl = null;
        }
        if (article.SourceUrl != null)
        {
            article.SourceUrl = ContentUrls.Canonical(article.SourceUrl);
            var other = await FindBySourceUrlAsync(article.SourceUrl, article.Id, ct);
            if (other != null && other.Id != article.Id) throw ContentException.Conflict("an article with this sourceUrl exists", "sourceUrl");
        }

        // slug
        var explicitSlug = input.Has("slug") && !string.IsNullOrWhiteSpace(input.Slug);
        if (explicitSlug)
        {
            var slug = input.Slug!.Trim();
            if (!ContentSlugs.IsValid(slug)) throw ContentException.BadRequest("slug is 1-200 characters of a-z, 0-9 and -", "slug");
            if (slug != article.Slug)
            {
                if (await Store.SlugTakenAsync(slug, article.Id, ct))
                {
                    if (!restoring) throw ContentException.Conflict("slug is taken", "slug");
                    slug = await UniqueSlugAsync(slug, article.Id, ct);
                }
                if (!creating && article.Slug.Length > 0) retired.Add(article.Slug);
                article.Slug = slug;
            }
        }
        else if (creating)
        {
            var baseSlug = ContentSlugs.Slugify(article.Title);
            article.Slug = await UniqueSlugAsync(baseSlug.Length > 0 ? baseSlug : "article", article.Id, ct);
        }

        // taxonomies
        if (input.Has("categories")) article.Categories = await CategoryIdsAsync(input.Categories ?? [], ct);
        if (input.Has("tags")) article.Tags = NormalizeTags(input.Tags);
        if (input.Has("terms")) article.Terms = NormalizeTerms(input.Terms);

        // status
        if (input.Has("publishAt")) article.PublishAt = input.PublishAt?.ToUniversalTime();
        if (input.Has("status") || creating)
        {
            var status = string.IsNullOrWhiteSpace(input.Status) ? (creating ? ContentStatuses.Draft : article.Status) : input.Status.Trim().ToLowerInvariant();
            if (!ContentStatuses.All.Contains(status)) throw ContentException.BadRequest("status must be draft, scheduled, published, hidden or archived", "status");
            article.Status = status;
        }
        ApplyStatusRules(article, previousStatus, now, actor);

        article.UpdatedAt = now;
        article.UpdatedBy = Who(actor);
        article.Revision = creating ? 1 : article.Revision + 1;
        var revision = new ContentRevision
        {
            ArticleId = article.Id, Revision = article.Revision, Snapshot = Snapshot(article), CreatedAt = now, CreatedBy = Who(actor),
        };
        await Store.SaveArticleAsync(article, retired, revision, Options.KeepRevisions, existing?.Revision, ct);

        var saved = await Store.GetArticleAsync(article.Id, ct) ?? article;
        await AuditAsync(AuditEvent(previousStatus, saved, restoring), actor, $"article:{saved.Id}", saved.Title, new() { ["slug"] = saved.Slug, ["status"] = saved.Status, ["revision"] = saved.Revision });
        return saved;
    }

    private static string AuditEvent(string? previousStatus, ContentArticle saved, bool restoring)
    {
        if (restoring) return "content.article.restore";
        if (previousStatus == null) return "content.article.create";
        if (previousStatus != saved.Status && saved.Status is ContentStatuses.Published or ContentStatuses.Scheduled) return "content.article.publish";
        if (previousStatus != saved.Status && saved.Status == ContentStatuses.Hidden) return "content.article.hide";
        return "content.article.update";
    }

    /// <summary>Scheduling and publishing rules; a move into <c>published</c> or <c>scheduled</c> needs <c>content:publish</c>.</summary>
    private static void ApplyStatusRules(ContentArticle article, string? previousStatus, DateTimeOffset now, ContentActor actor)
    {
        if (article.Status is ContentStatuses.Published or ContentStatuses.Scheduled && article.Status != previousStatus)
            Require(actor, ContentPermissions.Publish);
        if (article.Status == ContentStatuses.Scheduled && article.PublishAt == null)
            throw ContentException.BadRequest("a scheduled article needs publishAt", "publishAt");
        if (article.Status == ContentStatuses.Published && article.PublishedAt == null) article.PublishedAt = now;
    }

    /// <summary>The longest <c>sourceUrl</c>, <c>coverUrl</c>, <c>canonicalUrl</c> and <c>ogImageUrl</c>: the column size, so the unique index on the source URL fits every database's key limit.</summary>
    internal const int MaxUrl = 700;

    /// <summary>Removes NUL characters (a database column cannot hold them).</summary>
    internal static string? NoNul(string? value) => value != null && value.Contains('\0') ? value.Replace("\0", "") : value;

    /// <summary>The login of the actor for <c>createdBy</c>/<c>updatedBy</c>, cut to the column; null for an anonymous caller (an unprotected server).</summary>
    private static string? Who(ContentActor actor) => actor.UserId == null && actor.Name == "anonymous" ? null : Cut(actor.Name, 256);

    private static string? Cut(string? value, int max) => value != null && value.Length > max ? value[..max] : value;

    private static string? Limit(string? value, int max, string field, bool trim = true)
    {
        if (value == null) return null;
        var text = trim ? value.Trim() : value;
        if (text.Length == 0) return null;
        if (text.Length > max) throw ContentException.BadRequest($"{field} is at most {max} characters", field);
        return text;
    }

    private static string? Url(string? value, string field, bool allowRelative)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length > MaxUrl) throw ContentException.BadRequest($"{field} is at most {MaxUrl} characters", field);
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") return text;
        if (allowRelative && text.StartsWith('/') && !text.StartsWith("//", StringComparison.Ordinal)) return text;
        throw ContentException.BadRequest($"{field} must be an http(s) URL", field);
    }

    internal static List<string> NormalizeTags(IEnumerable<string>? tags) =>
        [.. (tags ?? []).Select(t => t?.Trim() ?? "").Where(t => t.Length > 0).Select(t => (t.Length > 100 ? t[..100] : t).ToLowerInvariant()).Distinct(StringComparer.Ordinal).Take(100)];

    internal static Dictionary<string, List<string>> NormalizeTerms(Dictionary<string, List<string>>? terms)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (key, values) in terms ?? [])
        {
            var taxonomy = key?.Trim() ?? "";
            if (!TaxonomyPattern.IsMatch(taxonomy)) throw ContentException.BadRequest("a taxonomy key is 1-50 characters of letters, digits, _ and -", "terms");
            var list = (values ?? []).Select(v => v?.Trim() ?? "").Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Any(v => v.Length > 200)) throw ContentException.BadRequest("a term is at most 200 characters", "terms");
            if (list.Count > 0) result[taxonomy] = list;
        }
        return result;
    }

    private async Task<List<string>> CategoryIdsAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var result = new List<string>();
        foreach (var raw in ids.Select(i => i?.Trim() ?? "").Where(i => i.Length > 0).Distinct())
        {
            var category = await Store.GetCategoryAsync(raw, ct) ?? await Store.GetCategoryBySlugAsync(raw, ct);
            if (category == null) throw ContentException.BadRequest($"unknown category: {raw}", "categories");
            if (!result.Contains(category.Id)) result.Add(category.Id);
        }
        return result;
    }

    private Task<string> UniqueSlugAsync(string baseSlug, string articleId, CancellationToken ct) =>
        ContentSlugs.UniqueAsync(baseSlug, slug => Store.SlugTakenAsync(slug, articleId, ct));

    /// <summary>The editable fields of the article as JSON (a revision's snapshot).</summary>
    internal static string Snapshot(ContentArticle a)
    {
        var node = new JsonObject
        {
            ["kind"] = a.Kind, ["title"] = a.Title, ["slug"] = a.Slug, ["excerpt"] = a.Excerpt, ["body"] = a.Body, ["sourceUrl"] = a.SourceUrl,
            ["coverUrl"] = a.CoverUrl, ["language"] = a.Language, ["authors"] = JsonSerializer.SerializeToNode(a.Authors, SnapshotJson),
            ["status"] = a.Status, ["publishAt"] = JsonSerializer.SerializeToNode(a.PublishAt, SnapshotJson), ["metaTitle"] = a.MetaTitle,
            ["metaDescription"] = a.MetaDescription, ["canonicalUrl"] = a.CanonicalUrl, ["ogImageUrl"] = a.OgImageUrl, ["commentsMode"] = a.CommentsMode,
            ["categories"] = JsonSerializer.SerializeToNode(a.Categories, SnapshotJson), ["tags"] = JsonSerializer.SerializeToNode(a.Tags, SnapshotJson),
            ["terms"] = JsonSerializer.SerializeToNode(a.Terms, SnapshotJson),
        };
        return node.ToJsonString();
    }

    public async Task DeleteArticleAsync(string id, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Admin);
        var article = await Store.GetArticleAsync(id, ct);
        if (article == null) throw ContentException.NotFound("article not found");
        await Store.DeleteArticleAsync(article.Id, ct);
        await AuditAsync("content.article.delete", actor, $"article:{article.Id}", article.Title, new() { ["slug"] = article.Slug });
    }

    /// <summary>Applies <paramref name="action"/> (<c>publish</c>, <c>hide</c>, <c>archive</c>, <c>draft</c>, <c>delete</c>) to the articles that exist; returns how many it changed.</summary>
    public async Task<int> BulkArticlesAsync(IReadOnlyList<string> ids, string action, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, action == "delete" ? ContentPermissions.Admin : action == "publish" ? ContentPermissions.Publish : ContentPermissions.Write);
        if (!ids.Any(i => !string.IsNullOrWhiteSpace(i))) throw ContentException.BadRequest("ids is required", "ids");
        var status = action switch
        {
            "publish" => ContentStatuses.Published,
            "hide" => ContentStatuses.Hidden,
            "archive" => ContentStatuses.Archived,
            "draft" => ContentStatuses.Draft,
            "delete" => null,
            _ => throw ContentException.BadRequest("action must be publish, hide, archive, draft or delete", "action"),
        };
        var updated = 0;
        foreach (var id in ids.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct())
        {
            var article = await Store.GetArticleAsync(id, ct);
            if (article == null) continue;
            if (status == null)
            {
                await DeleteArticleAsync(article.Id, actor, ct);
            }
            else
            {
                if (article.Status == status) continue;
                var input = new ContentArticleInput { Status = status };
                input.Present.Add("status");
                await SaveAsync(article, input, actor, restoring: false, ct);
            }
            updated++;
        }
        return updated;
    }

    /// <summary>Adds the link article of a feed item (the importer): published, or a draft when the source needs approval.</summary>
    /// <returns>The new article, or <c>null</c> when the import hook skipped the item.</returns>
    /// <summary>The article (other than <paramref name="exceptId"/>) stored under the address, its canonical form or an http/https twin: articles stored before canonical addresses still match.</summary>
    internal async Task<ContentArticle?> FindBySourceUrlAsync(string url, string? exceptId, CancellationToken ct)
    {
        foreach (var candidate in ContentUrls.Variants(url))
            if (await Store.GetArticleBySourceUrlAsync(candidate, ct) is { } found && found.Id != exceptId) return found;
        return null;
    }

    internal async Task<ContentArticle?> AddImportedAsync(ContentSource source, string? title, string url, string? excerpt, string? coverUrl, DateTimeOffset publishedAt, CancellationToken ct)
    {
        var now = Now;
        var actor = $"importer:{source.Id}";
        var settings = await GetSettingsCoreAsync(ct);
        var cleanTitle = string.IsNullOrWhiteSpace(title) ? url : title.Trim();
        cleanTitle = NoNul(cleanTitle)!;
        if (cleanTitle.Length > 500) cleanTitle = cleanTitle[..499] + "…";
        var categories = new List<string>();
        foreach (var id in source.Categories)
            if (await Store.GetCategoryAsync(id, ct) is { } category && !categories.Contains(category.Id)) categories.Add(category.Id);
        var terms = source.Terms.ToDictionary(t => t.Key, t => new List<string>(t.Value));
        if (Options.OnImportHook is { } hook)
        {
            var context = new ContentImportContext
            {
                Source = source, Title = cleanTitle, Excerpt = string.IsNullOrEmpty(excerpt) ? null : excerpt, SourceUrl = url, Language = source.Language,
                Terms = terms, Categories = categories,
            };
            try
            {
                await hook(context, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning("content: the import hook failed for {Url} of source {Id}: {Failure}", url, source.Id, QdLogSafe.Failure(ex));
                throw new ContentImportHookException(ex.Message, ex);
            }
            if (context.Skip) return null;
            terms = NormalizeTerms(context.Terms);
            var hooked = new List<string>();
            foreach (var id in context.Categories.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct())
                if (await Store.GetCategoryAsync(id, ct) is { } known) hooked.Add(known.Id);
            categories = hooked;
        }
        var article = new ContentArticle
        {
            Id = NewId(), Kind = ContentKinds.Link, Title = cleanTitle, Excerpt = string.IsNullOrEmpty(excerpt) ? null : excerpt, SourceUrl = ContentUrls.Canonical(url), SourceId = source.Id,
            CoverUrl = coverUrl, Language = source.Language, Status = source.RequireApproval ? ContentStatuses.Draft : ContentStatuses.Published,
            PublishedAt = publishedAt.ToUniversalTime(), CreatedAt = now, UpdatedAt = now, CreatedBy = actor, UpdatedBy = actor,
            CommentsMode = settings.DefaultCommentsMode, Revision = 1, Categories = categories, Terms = terms,
        };
        var baseSlug = ContentSlugs.Slugify(cleanTitle);
        article.Slug = await UniqueSlugAsync(baseSlug.Length > 0 ? baseSlug : "link", article.Id, ct);
        await Store.SaveArticleAsync(article, [], new ContentRevision
        {
            ArticleId = article.Id, Revision = 1, Snapshot = Snapshot(article), CreatedAt = now, CreatedBy = actor,
        }, Options.KeepRevisions, null, ct);
        // An import is a change of content like any other: the cached public answers go (contract 22)
        await ChangedAsync("content.article.import", new() { ["slug"] = article.Slug });
        return article;
    }

    // ---------------------------------------------------------------- revisions

    public async Task<IReadOnlyList<ContentRevision>> ListRevisionsAsync(string id, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Read);
        var article = await Store.GetArticleAsync(id, ct);
        return article == null ? throw ContentException.NotFound("article not found") : await Store.ListRevisionsAsync(article.Id, ct);
    }

    public async Task<ContentRevision> GetRevisionAsync(string id, int revision, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Read);
        var article = await Store.GetArticleAsync(id, ct);
        if (article == null) throw ContentException.NotFound("article not found");
        return await Store.GetRevisionAsync(article.Id, revision, ct) ?? throw ContentException.NotFound("revision not found");
    }

    /// <summary>An update with the revision's snapshot: a new revision of its own (<c>content:publish</c>).</summary>
    public async Task<ContentArticle> RestoreRevisionAsync(string id, int revision, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Publish);
        var article = await Store.GetArticleAsync(id, ct);
        if (article == null) throw ContentException.NotFound("article not found");
        var stored = await Store.GetRevisionAsync(article.Id, revision, ct) ?? throw ContentException.NotFound("revision not found");
        using var document = JsonDocument.Parse(stored.Snapshot);
        var input = ContentArticleInput.FromJson(document.RootElement.Clone());
        input.Revision = null;
        // the content, categories, tags and terms come back; the article keeps its current status and schedule
        input.Present.Remove("status");
        input.Present.Remove("publishAt");
        return await SaveAsync(article, input, actor, restoring: true, ct);
    }

    // ---------------------------------------------------------------- scheduled publishing

    /// <summary>Moves the scheduled articles that are due to <c>published</c> (<c>PublishedAt = PublishAt</c>); returns how many.</summary>
    public async Task<int> PublishDueAsync(CancellationToken ct = default)
    {
        var now = Now;
        var actor = ContentActor.System();
        var count = 0;
        foreach (var due in await Store.DueScheduledAsync(now, ct))
        {
            var article = await Store.GetArticleAsync(due.Id, ct);
            if (article is not { Status: ContentStatuses.Scheduled } || article.PublishAt > now) continue;
            article.Status = ContentStatuses.Published;
            article.PublishedAt = article.PublishAt;
            article.UpdatedAt = now;
            article.UpdatedBy = actor.Name;
            article.Revision++;
            try
            {
                await Store.SaveArticleAsync(article, [], new ContentRevision
                {
                    ArticleId = article.Id, Revision = article.Revision, Snapshot = Snapshot(article), CreatedAt = now, CreatedBy = actor.Name,
                }, Options.KeepRevisions, article.Revision - 1, ct);
            }
            catch (ContentException ex) when (ex.Status == 409)
            {
                continue; // someone changed it meanwhile: the next run looks again
            }
            await AuditAsync("content.article.publish", actor, $"article:{article.Id}", article.Title, new() { ["slug"] = article.Slug, ["scheduled"] = true });
            count++;
        }
        return count;
    }

    // ---------------------------------------------------------------- categories and taxonomies

    public async Task<IReadOnlyList<ContentCategoryCount>> ListCategoriesAsync(ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Read);
        return await Store.ListCategoriesAsync(ct);
    }

    public async Task<ContentCategoryCount> SaveCategoryAsync(string? id, JsonElement body, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Write);
        var existing = id == null ? null : await Store.GetCategoryAsync(id, ct) ?? throw ContentException.NotFound("category not found");
        var category = existing ?? new ContentCategory { Id = NewId() };
        string? Text(string name) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        bool Has(string name) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out _);

        if (Has("name") || existing == null)
        {
            var name = Text("name")?.Trim() ?? "";
            if (name.Length is 0 or > 100) throw ContentException.BadRequest("name is 1-100 characters", "name");
            category.Name = name;
        }
        if (Has("parentId"))
        {
            var parentId = Text("parentId")?.Trim();
            if (string.IsNullOrEmpty(parentId)) category.ParentId = null;
            else
            {
                if (parentId == category.Id || await Store.GetCategoryAsync(parentId, ct) == null) throw ContentException.BadRequest("unknown parent category", "parentId");
                var all = (await Store.ListCategoriesAsync(ct)).ToDictionary(c => c.Category.Id, c => c.Category.ParentId);
                for (var cursor = parentId; cursor != null; cursor = all.GetValueOrDefault(cursor))
                    if (cursor == category.Id) throw ContentException.BadRequest("a category cannot be below itself", "parentId");
                category.ParentId = parentId;
            }
        }
        if (Has("position") && body.TryGetProperty("position", out var position) && position.ValueKind == JsonValueKind.Number && position.TryGetInt32(out var pos)) category.Position = pos;
        else if (existing == null) category.Position = (await Store.ListCategoriesAsync(ct)).Select(c => c.Category.Position).DefaultIfEmpty(-1).Max() + 1;

        var explicitSlug = Text("slug")?.Trim();
        async Task<bool> Taken(string slug) => await Store.GetCategoryBySlugAsync(slug, ct) is { } c && c.Id != category.Id;
        if (!string.IsNullOrEmpty(explicitSlug))
        {
            if (!ContentSlugs.IsValid(explicitSlug)) throw ContentException.BadRequest("slug is 1-200 characters of a-z, 0-9 and -", "slug");
            if (await Taken(explicitSlug)) throw ContentException.Conflict("slug is taken", "slug");
            category.Slug = explicitSlug;
        }
        else if (existing == null)
        {
            var baseSlug = ContentSlugs.Slugify(category.Name);
            category.Slug = await ContentSlugs.UniqueAsync(baseSlug.Length > 0 ? baseSlug : "category", Taken);
        }
        await Store.SaveCategoryAsync(category, ct);
        var count = (await Store.ListCategoriesAsync(ct)).First(c => c.Category.Id == category.Id);
        await AuditAsync(existing == null ? "content.category.create" : "content.category.update", actor, $"category:{category.Id}", category.Name);
        return count;
    }

    public async Task DeleteCategoryAsync(string id, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Write);
        var category = await Store.GetCategoryAsync(id, ct) ?? throw ContentException.NotFound("category not found");
        await Store.DeleteCategoryAsync(id, ct);
        await AuditAsync("content.category.delete", actor, $"category:{id}", category.Name);
    }

    public async Task<IReadOnlyList<ContentTaxonomy>> ListTaxonomiesAsync(ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Read);
        return await Store.ListTaxonomiesAsync(ct);
    }

    // ---------------------------------------------------------------- sources

    public async Task<IReadOnlyList<ContentSource>> ListSourcesAsync(ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Read);
        return await Store.ListSourcesAsync(ct);
    }

    public async Task<ContentSource> GetSourceAsync(string id, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Read);
        return await Store.GetSourceAsync(id, ct) ?? throw ContentException.NotFound("source not found");
    }

    /// <summary>Creates (<paramref name="id"/> null) or replaces a source from a JSON body.</summary>
    public async Task<ContentSource> SaveSourceAsync(string? id, JsonElement body, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Sources);
        var existing = id == null ? null : await Store.GetSourceAsync(id, ct) ?? throw ContentException.NotFound("source not found");
        var source = FromBody(body, existing, id);
        if (existing == null && await Store.GetSourceAsync(source.Id, ct) != null) throw ContentException.Conflict("a source with this id exists", "id");
        await Store.SaveSourceAsync(source, ct);
        await AuditAsync(existing == null ? "content.source.create" : "content.source.update", actor, $"source:{source.Id}", source.Name, new() { ["feedUrl"] = source.FeedUrl });
        SourceChanged?.Invoke(source);
        return source;
    }

    private ContentSource FromBody(JsonElement body, ContentSource? existing, string? routeId)
    {
        var source = existing == null ? new ContentSource() : new ContentSource
        {
            Id = existing.Id, LastFetchedAt = existing.LastFetchedAt, LastError = existing.LastError,
        };
        if (body.ValueKind != JsonValueKind.Object) throw ContentException.BadRequest("the body must be a JSON object");
        string? Text(string name) => body.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        bool Flag(string name, bool fallback) => body.TryGetProperty(name, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : fallback;
        int Number(string name, int fallback) => body.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : fallback;

        var name = Text("name")?.Trim() ?? existing?.Name ?? "";
        if (name.Length is 0 or > 100) throw ContentException.BadRequest("name is 1-100 characters", "name");
        source.Name = name;
        if (existing == null)
        {
            var newId = routeId ?? Text("id")?.Trim();
            if (string.IsNullOrEmpty(newId)) newId = NewId();
            if (!SourceIdPattern.IsMatch(newId)) throw ContentException.BadRequest("id is 1-64 characters of letters, digits, - and _", "id");
            source.Id = newId;
        }
        var feedUrl = Text("feedUrl")?.Trim() ?? existing?.FeedUrl ?? "";
        if (!Uri.TryCreate(feedUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw ContentException.BadRequest("feedUrl must be an http(s) URL", "feedUrl");
        if (feedUrl.Length > 2000) throw ContentException.BadRequest("feedUrl is at most 2000 characters", "feedUrl");
        source.FeedUrl = feedUrl;
        source.Enabled = Flag("enabled", existing?.Enabled ?? true);
        source.RequireApproval = Flag("requireApproval", existing?.RequireApproval ?? true);
        source.AllowImages = Flag("allowImages", existing?.AllowImages ?? false);
        source.SummaryLength = Number("summaryLength", existing?.SummaryLength ?? 300);
        if (source.SummaryLength is < 20 or > 2000) throw ContentException.BadRequest("summaryLength is 20-2000", "summaryLength");
        source.IntervalMinutes = Number("intervalMinutes", existing?.IntervalMinutes ?? 60);
        if (source.IntervalMinutes is < 1 or > 10080) throw ContentException.BadRequest("intervalMinutes is 1-10080", "intervalMinutes");
        var language = body.TryGetProperty("language", out _) ? Text("language")?.Trim() : existing?.Language;
        if (!string.IsNullOrEmpty(language) && !LanguagePattern.IsMatch(language)) throw ContentException.BadRequest("language must be a BCP-47 tag", "language");
        source.Language = string.IsNullOrEmpty(language) ? null : language;
        source.Terms = body.TryGetProperty("terms", out var terms) && terms.ValueKind == JsonValueKind.Object
            ? NormalizeTerms(terms.Deserialize<Dictionary<string, List<string>>>(SnapshotJson))
            : existing?.Terms ?? [];
        source.Categories = body.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array
            ? [.. categories.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!.Trim()).Where(c => c.Length > 0).Distinct()]
            : existing?.Categories ?? [];
        source.ExcludeUrlPatterns = existing?.ExcludeUrlPatterns ?? [];
        source.MaxAgeDays = existing?.MaxAgeDays;
        (source.ShortName, source.Color, source.Website, source.Group) = (existing?.ShortName, existing?.Color, existing?.Website, existing?.Group);
        if (body.TryGetProperty("excludeUrlPatterns", out var patterns))
        {
            if (patterns.ValueKind == JsonValueKind.Null) source.ExcludeUrlPatterns = [];
            else if (patterns.ValueKind != JsonValueKind.Array || patterns.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.String))
                throw ContentException.BadRequest("excludeUrlPatterns must be a list of texts", "excludeUrlPatterns");
            else source.ExcludeUrlPatterns = [.. patterns.EnumerateArray().Select(p => p.GetString()!)];
        }
        if (body.TryGetProperty("maxAgeDays", out var maxAge))
        {
            if (maxAge.ValueKind == JsonValueKind.Null) source.MaxAgeDays = null;
            else if (maxAge.ValueKind == JsonValueKind.Number && maxAge.TryGetInt32(out var days)) source.MaxAgeDays = days;
            else throw ContentException.BadRequest("maxAgeDays must be a number from 1 to 3650 or null", "maxAgeDays");
        }
        foreach (var field in new[] { "shortName", "color", "website", "group" })
        {
            if (!body.TryGetProperty(field, out var p)) continue;
            if (p.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) throw ContentException.BadRequest($"{field} must be a text or null", field);
            var value = p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            switch (field)
            {
                case "shortName": source.ShortName = value; break;
                case "color": source.Color = value; break;
                case "website": source.Website = value; break;
                default: source.Group = value; break;
            }
        }
        ValidateImportFields(source);
        return source;
    }

    private static readonly Regex ColorPattern = new("^#[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant);

    /// <summary>Normalizes and validates the source's import and display fields (<c>excludeUrlPatterns</c>, <c>maxAgeDays</c>, <c>shortName</c>, <c>color</c>, <c>website</c>, <c>group</c>).</summary>
    internal static void ValidateImportFields(ContentSource source)
    {
        var patterns = (source.ExcludeUrlPatterns ?? []).Select(p => NoNul(p)?.Trim() ?? "").ToList();
        if (patterns.Count > 20) throw ContentException.BadRequest("excludeUrlPatterns has at most 20 entries", "excludeUrlPatterns");
        if (patterns.Any(p => p.Length is 0 or > 200)) throw ContentException.BadRequest("an excludeUrlPatterns entry is 1-200 characters", "excludeUrlPatterns");
        source.ExcludeUrlPatterns = patterns;
        if (source.MaxAgeDays is < 1 or > 3650) throw ContentException.BadRequest("maxAgeDays is 1-3650 (or null for no limit)", "maxAgeDays");
        source.ShortName = Blank(NoNul(source.ShortName));
        if (source.ShortName is { Length: > 32 }) throw ContentException.BadRequest("shortName is at most 32 characters", "shortName");
        source.Color = Blank(NoNul(source.Color));
        if (source.Color != null && !ColorPattern.IsMatch(source.Color)) throw ContentException.BadRequest("color must be #rrggbb", "color");
        source.Website = Blank(NoNul(source.Website));
        if (source.Website != null && (source.Website.Length > 300 || !Uri.TryCreate(source.Website, UriKind.Absolute, out var site) || site.Scheme is not ("http" or "https")))
            throw ContentException.BadRequest("website must be an absolute http(s) URL of at most 300 characters", "website");
        source.Group = Blank(NoNul(source.Group));
        if (source.Group != null && !SourceIdPattern.IsMatch(source.Group)) throw ContentException.BadRequest("group is 1-64 characters of letters, digits, - and _", "group");
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Fetches a source's feed now, inline (<c>content:sources</c>), whatever the jobs plugin does.</summary>
    public async Task<FetchResultDto> FetchSourceAsync(string id, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Sources);
        var source = await Store.GetSourceAsync(id, ct) ?? throw ContentException.NotFound("source not found");
        var result = await _services.GetRequiredService<ContentImporter>().ImportAsync(source, ct);
        await AuditAsync("content.source.fetch", actor, $"source:{source.Id}", source.Name,
            new() { ["fetched"] = result.Fetched, ["added"] = result.Added, ["skipped"] = result.Skipped, ["error"] = result.Error });
        return result;
    }

    public async Task DeleteSourceAsync(string id, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Admin);
        var source = await Store.GetSourceAsync(id, ct) ?? throw ContentException.NotFound("source not found");
        await Store.DeleteSourceAsync(id, ct);
        await AuditAsync("content.source.delete", actor, $"source:{id}", source.Name);
        SourceDeleted?.Invoke(id);
    }

    /// <summary>
    /// Puts the sources of the host's code in the store: the fields the code sets win, <c>LastFetchedAt</c> and
    /// <c>LastError</c> are kept. Called when the server starts.
    /// </summary>
    public async Task UpsertCodeSourcesAsync(CancellationToken ct = default)
    {
        foreach (var code in Options.Sources)
        {
            if (!SourceIdPattern.IsMatch(code.Id) || !Uri.TryCreate(code.FeedUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                _logger?.LogWarning("content: source {Id} ignored: an id of letters, digits, - and _ and an http(s) feedUrl are required", code.Id);
                continue;
            }
            var existing = await Store.GetSourceAsync(code.Id, ct);
            var source = new ContentSource
            {
                Id = code.Id, Name = string.IsNullOrWhiteSpace(code.Name) ? code.Id : code.Name, FeedUrl = code.FeedUrl, Enabled = code.Enabled,
                RequireApproval = code.RequireApproval, SummaryLength = code.SummaryLength, AllowImages = code.AllowImages, Language = code.Language,
                Terms = NormalizeTerms(code.Terms), Categories = [.. code.Categories], IntervalMinutes = Math.Max(1, code.IntervalMinutes),
                LastFetchedAt = existing?.LastFetchedAt, LastError = existing?.LastError,
                ExcludeUrlPatterns = [.. code.ExcludeUrlPatterns], MaxAgeDays = code.MaxAgeDays, ShortName = code.ShortName, Color = code.Color, Website = code.Website, Group = code.Group,
            };
            try
            {
                ValidateImportFields(source);
            }
            catch (ContentException ex)
            {
                _logger?.LogWarning("content: source {Id} ignored: {Message}", code.Id, ex.Message);
                continue;
            }
            await Store.SaveSourceAsync(source, ct);
        }
    }

    // ---------------------------------------------------------------- settings and statistics

    internal async Task<ContentSettings> GetSettingsCoreAsync(CancellationToken ct)
    {
        var raw = await Store.GetSettingsAsync(ct);
        var settings = new ContentSettings();
        T Read<T>(string key, T fallback) => raw.TryGetValue(key, out var json) ? JsonSerializer.Deserialize<T>(json, SnapshotJson) ?? fallback : fallback;
        settings.AllowGuests = Read("allowGuests", settings.AllowGuests);
        settings.AutoApproveUsers = Read("autoApproveUsers", settings.AutoApproveUsers);
        settings.WordFilter = Read("wordFilter", settings.WordFilter);
        settings.MaxLinks = Read("maxLinks", settings.MaxLinks);
        settings.GuestRateLimitPerHour = Read("guestRateLimitPerHour", settings.GuestRateLimitPerHour);
        settings.EditWindowMinutes = Read("editWindowMinutes", settings.EditWindowMinutes);
        settings.ReportThreshold = Read("reportThreshold", settings.ReportThreshold);
        settings.DefaultCommentsMode = Read("defaultCommentsMode", settings.DefaultCommentsMode);
        return settings;
    }

    public async Task<ContentSettings> GetSettingsAsync(ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Admin);
        return await GetSettingsCoreAsync(ct);
    }

    /// <summary>Changes the settings the body names (the rest stay); returns all of them.</summary>
    public async Task<ContentSettings> UpdateSettingsAsync(JsonElement body, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Admin);
        if (body.ValueKind != JsonValueKind.Object) throw ContentException.BadRequest("the body must be a JSON object");
        var settings = await GetSettingsCoreAsync(ct);
        bool Bool(string name, bool current) => !body.TryGetProperty(name, out var p) ? current
            : p.ValueKind is JsonValueKind.True or JsonValueKind.False ? p.GetBoolean() : throw ContentException.BadRequest($"{name} must be true or false", name);
        int Int(string name, int current, int min, int max)
        {
            if (!body.TryGetProperty(name, out var p)) return current;
            if (p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var n) || n < min || n > max) throw ContentException.BadRequest($"{name} must be a number from {min} to {max}", name);
            return n;
        }
        settings.AllowGuests = Bool("allowGuests", settings.AllowGuests);
        settings.AutoApproveUsers = Bool("autoApproveUsers", settings.AutoApproveUsers);
        settings.MaxLinks = Int("maxLinks", settings.MaxLinks, 0, 100);
        settings.GuestRateLimitPerHour = Int("guestRateLimitPerHour", settings.GuestRateLimitPerHour, 1, 100000);
        settings.EditWindowMinutes = Int("editWindowMinutes", settings.EditWindowMinutes, 0, 10080);
        settings.ReportThreshold = Int("reportThreshold", settings.ReportThreshold, 1, 1000);
        if (body.TryGetProperty("wordFilter", out var words))
        {
            if (words.ValueKind != JsonValueKind.Array || words.GetArrayLength() > 500 || words.EnumerateArray().Any(w => w.ValueKind != JsonValueKind.String))
                throw ContentException.BadRequest("wordFilter must be a list of at most 500 words", "wordFilter");
            settings.WordFilter = [.. words.EnumerateArray().Select(w => w.GetString()!.Trim()).Where(w => w.Length is > 0 and <= 100).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        if (body.TryGetProperty("defaultCommentsMode", out var mode))
        {
            var value = mode.ValueKind == JsonValueKind.String ? mode.GetString()?.Trim().ToLowerInvariant() : null;
            if (value == null || !ContentCommentsModes.All.Contains(value)) throw ContentException.BadRequest("defaultCommentsMode must be open, closed or hidden", "defaultCommentsMode");
            settings.DefaultCommentsMode = value;
        }
        var values = new Dictionary<string, object>
        {
            ["allowGuests"] = settings.AllowGuests, ["autoApproveUsers"] = settings.AutoApproveUsers, ["wordFilter"] = settings.WordFilter,
            ["maxLinks"] = settings.MaxLinks, ["guestRateLimitPerHour"] = settings.GuestRateLimitPerHour, ["editWindowMinutes"] = settings.EditWindowMinutes,
            ["reportThreshold"] = settings.ReportThreshold, ["defaultCommentsMode"] = settings.DefaultCommentsMode,
        };
        foreach (var (key, value) in values) await Store.SetSettingAsync(key, JsonSerializer.Serialize(value, SnapshotJson), ct);
        await AuditAsync("content.settings.update", actor, "settings:content", null, values.ToDictionary(v => v.Key, v => (object?)v.Value));
        return settings;
    }

    public async Task<object> StatsAsync(ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.Read);
        var counts = await Store.CountArticlesByStatusAsync(ct);
        var sources = await Store.ListSourcesAsync(ct);
        return new
        {
            articles = ContentStatuses.All.ToDictionary(s => s, s => counts.GetValueOrDefault(s)),
            pendingComments = await Store.CountPendingCommentsAsync(ct),
            sources = sources.Count,
            lastImport = sources.Max(s => s.LastFetchedAt),
        };
    }
}
