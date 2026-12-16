using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Content.EfCore;

/// <summary>Options of the EF Core content store (<c>AddContentEfCore(..., o =&gt; ...)</c>).</summary>
public sealed class EfCoreContentStoreOptions : QcliTableNameOptions
{
    /// <summary>
    /// Creates the content tables on first use when they do not exist. On for the plugin's own context; off for the host's
    /// (<c>AddContentEfCore&lt;THostContext&gt;()</c>), whose migrations create them (<c>modelBuilder.ApplyQcliContent()</c>).
    /// Set it explicitly to change that.
    /// </summary>
    public bool? EnsureCreated { get; set; }
}

/// <summary>
/// <see cref="IContentStore"/> in a database through EF Core, over <typeparamref name="TContext"/>: the plugin's
/// <see cref="ContentDbContext"/>, or a host's <c>DbContext</c> whose model has the content entities
/// (<see cref="ContentModelBuilderExtensions.ApplyQcliContent"/>). Rows are read without tracking and written in one
/// <c>SaveChanges</c> (a transaction) per call.
/// </summary>
public sealed class EfCoreContentStore<TContext> : IContentStore where TContext : DbContext
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IServiceProvider _services;
    private readonly bool _ensureCreated;
    private readonly IReadOnlyDictionary<string, string> _renames;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public EfCoreContentStore(IServiceProvider services, EfCoreContentStoreOptions? options = null)
    {
        _services = services;
        _ensureCreated = options?.EnsureCreated ?? typeof(TContext) == typeof(ContentDbContext);
        _renames = new Dictionary<string, string>();
    }

    // ---------------------------------------------------------------- context

    private sealed class Lease(TContext context, AsyncServiceScope? scope) : IAsyncDisposable
    {
        public TContext Db { get; } = context;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            if (scope != null) await scope.Value.DisposeAsync();
        }
    }

    /// <summary>The source columns added after the first release: tables of an earlier version get them when the store creates its schema.</summary>
    public static readonly string[] SourceColumns = ["ExcludeUrlPatterns", "MaxAgeDays", "ShortName", "Color", "Website", "GroupKey"];

    private async Task<Lease> OpenAsync(CancellationToken ct)
    {
        Lease lease;
        if (_services.GetService<IDbContextFactory<TContext>>() is { } factory)
        {
            lease = new Lease(await factory.CreateDbContextAsync(ct), null);
        }
        else
        {
            var scope = _services.CreateAsyncScope();
            lease = new Lease(scope.ServiceProvider.GetRequiredService<TContext>(), scope);
        }
        lease.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        if (!_initialized && _ensureCreated)
        {
            await _initLock.WaitAsync(ct);
            try
            {
                if (!_initialized)
                {
                    await QcliEfStoreSchema.EnsureAsync(lease.Db, _renames, ct);
                    await QcliEfStoreSchema.EnsureColumnsAsync(lease.Db, lease.Db.Model.FindEntityType(typeof(ContentSourceEntity))!.GetTableName()!, SourceColumns, ct);
                    _initialized = true;
                }
            }
            catch
            {
                await lease.DisposeAsync();
                throw;
            }
            finally
            {
                _initLock.Release();
            }
        }
        return lease;
    }

    private static DateTime? Db(DateTimeOffset? value) => value?.UtcDateTime;

    private static DateTime Db(DateTimeOffset value) => value.UtcDateTime;

    private static DateTimeOffset? At(DateTime? value) => value is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;

    private static DateTimeOffset At(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static List<string> Strings(string? json) => string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<string>>(json, Json) ?? [];

    private static Dictionary<string, List<string>> Terms(string? json) =>
        string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<Dictionary<string, List<string>>>(json, Json) ?? [];

    // ---------------------------------------------------------------- articles

    private static ContentArticle Map(ContentArticleEntity e) => new()
    {
        Id = e.Id, Kind = e.Kind, Slug = e.Slug, Title = e.Title, Excerpt = e.Excerpt, Body = e.Body, SourceUrl = e.SourceUrl, SourceId = e.SourceId,
        CoverUrl = e.CoverUrl, Language = e.Language, Authors = Strings(e.Authors), Status = e.Status, PublishAt = At(e.PublishAt), PublishedAt = At(e.PublishedAt),
        CreatedAt = At(e.CreatedAt), UpdatedAt = At(e.UpdatedAt), CreatedBy = e.CreatedBy, UpdatedBy = e.UpdatedBy, MetaTitle = e.MetaTitle,
        MetaDescription = e.MetaDescription, CanonicalUrl = e.CanonicalUrl, OgImageUrl = e.OgImageUrl, CommentsMode = e.CommentsMode,
        CommentCount = e.CommentCount, Revision = e.Revision,
    };

    private static void Fill(ContentArticleEntity e, ContentArticle a)
    {
        e.Id = a.Id; e.Kind = a.Kind; e.Slug = a.Slug; e.Title = a.Title; e.Excerpt = a.Excerpt; e.Body = a.Body; e.SourceUrl = a.SourceUrl; e.SourceId = a.SourceId;
        e.CoverUrl = a.CoverUrl; e.Language = a.Language; e.Authors = JsonSerializer.Serialize(a.Authors, Json); e.Status = a.Status; e.PublishAt = Db(a.PublishAt);
        e.PublishedAt = Db(a.PublishedAt); e.CreatedAt = Db(a.CreatedAt); e.UpdatedAt = Db(a.UpdatedAt); e.CreatedBy = a.CreatedBy; e.UpdatedBy = a.UpdatedBy;
        e.MetaTitle = a.MetaTitle; e.MetaDescription = a.MetaDescription; e.CanonicalUrl = a.CanonicalUrl; e.OgImageUrl = a.OgImageUrl;
        e.CommentsMode = a.CommentsMode; e.CommentCount = a.CommentCount; e.Revision = a.Revision;
    }

    /// <summary>The categories, tags, terms (and the old slugs when asked) of the articles.</summary>
    private static async Task<List<ContentArticle>> HydrateAsync(TContext db, List<ContentArticleEntity> entities, bool oldSlugs, CancellationToken ct)
    {
        var articles = entities.Select(Map).ToList();
        if (articles.Count == 0) return articles;
        var ids = articles.Select(a => a.Id).ToList();
        var categories = (await db.Set<ContentArticleCategoryEntity>().Where(c => ids.Contains(c.ArticleId)).ToListAsync(ct)).ToLookup(c => c.ArticleId);
        var tags = (await db.Set<ContentTagEntity>().Where(t => ids.Contains(t.ArticleId)).ToListAsync(ct)).ToLookup(t => t.ArticleId);
        var terms = (await db.Set<ContentTermEntity>().Where(t => ids.Contains(t.ArticleId)).ToListAsync(ct)).ToLookup(t => t.ArticleId);
        var slugs = oldSlugs ? (await db.Set<ContentSlugEntity>().Where(s => ids.Contains(s.ArticleId)).ToListAsync(ct)).ToLookup(s => s.ArticleId) : null;
        foreach (var a in articles)
        {
            a.Categories = [.. categories[a.Id].Select(c => c.CategoryId).Order(StringComparer.Ordinal)];
            a.Tags = [.. tags[a.Id].Select(t => t.Tag).Order(StringComparer.Ordinal)];
            a.Terms = terms[a.Id].GroupBy(t => t.Taxonomy).OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Select(t => t.Value).Order(StringComparer.Ordinal).ToList());
            if (slugs != null) a.OldSlugs = [.. slugs[a.Id].Select(s => s.Slug).Order(StringComparer.Ordinal)];
        }
        return articles;
    }

    private static async Task<ContentArticle?> FirstAsync(TContext db, IQueryable<ContentArticleEntity> query, CancellationToken ct)
    {
        var entity = await query.FirstOrDefaultAsync(ct);
        return entity == null ? null : (await HydrateAsync(db, [entity], true, ct))[0];
    }

    public async Task<ContentArticle?> GetArticleAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await FirstAsync(l.Db, l.Db.Set<ContentArticleEntity>().Where(a => a.Id == id), ct);
    }

    public async Task<ContentArticle?> GetArticleBySlugAsync(string slug, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await FirstAsync(l.Db, l.Db.Set<ContentArticleEntity>().Where(a => a.Slug == slug), ct);
    }

    public async Task<string?> FindArticleIdByOldSlugAsync(string slug, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await l.Db.Set<ContentSlugEntity>().Where(s => s.Slug == slug).Select(s => s.ArticleId).FirstOrDefaultAsync(ct);
    }

    public async Task<ContentArticle?> GetArticleBySourceUrlAsync(string sourceUrl, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await FirstAsync(l.Db, l.Db.Set<ContentArticleEntity>().Where(a => a.SourceUrl == sourceUrl), ct);
    }

    public async Task<bool> SlugTakenAsync(string slug, string? exceptArticleId, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await l.Db.Set<ContentArticleEntity>().AnyAsync(a => a.Slug == slug && a.Id != exceptArticleId, ct)
               || await l.Db.Set<ContentSlugEntity>().AnyAsync(s => s.Slug == slug && s.ArticleId != exceptArticleId, ct);
    }

    public async Task<ContentPage<ContentArticle>> QueryArticlesAsync(ContentArticleQuery query, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var db = l.Db;
        IQueryable<ContentArticleEntity> q = db.Set<ContentArticleEntity>();
        if (query.PublicOnly)
        {
            var now = Db(query.Now);
            q = q.Where(a => a.Status == ContentStatuses.Published && a.PublishedAt <= now);
        }
        if (!string.IsNullOrEmpty(query.Status)) q = q.Where(a => a.Status == query.Status);
        if (!string.IsNullOrEmpty(query.Kind)) q = q.Where(a => a.Kind == query.Kind);
        if (query.AllowedSourceIds != null)
        {
            var language = (query.Language ?? "").ToLower();
            var allowed = query.AllowedSourceIds.ToList();
            var known = (query.KnownSourceIds ?? []).ToList();
            q = q.Where(a => (a.SourceId != null && allowed.Contains(a.SourceId))
                || ((a.SourceId == null || !known.Contains(a.SourceId)) && a.Language != null && a.Language.ToLower() == language));
        }
        else if (!string.IsNullOrEmpty(query.Language))
        {
            var language = query.Language.ToLower();
            q = q.Where(a => a.Language != null && a.Language.ToLower() == language);
        }
        if (!string.IsNullOrEmpty(query.CategoryId))
        {
            var category = query.CategoryId;
            q = q.Where(a => db.Set<ContentArticleCategoryEntity>().Any(c => c.ArticleId == a.Id && c.CategoryId == category));
        }
        if (!string.IsNullOrEmpty(query.Tag))
        {
            var tag = query.Tag.Trim().ToLowerInvariant();
            q = q.Where(a => db.Set<ContentTagEntity>().Any(t => t.ArticleId == a.Id && t.Tag.ToLower() == tag));
        }
        if (!string.IsNullOrEmpty(query.SourceId)) q = q.Where(a => a.SourceId == query.SourceId);
        var filters = ContentArticleQuery.TermFilters(query);
        var termPredicates = new List<System.Linq.Expressions.Expression<Func<ContentArticleEntity, bool>>>();
        foreach (var (taxonomy, values) in filters)
        {
            var tax = taxonomy.ToLowerInvariant();
            var vals = values.Select(v => v.ToLowerInvariant()).Distinct().ToList();
            termPredicates.Add(a => db.Set<ContentTermEntity>().Any(t => t.ArticleId == a.Id && t.Taxonomy.ToLower() == tax && vals.Contains(t.Value.ToLower())));
        }
        if (termPredicates.Count > 0)
        {
            if (!query.MatchAny)
                foreach (var predicate in termPredicates) q = q.Where(predicate);
            else
            {
                // OR across the keys: one expression, each key's test with the article parameter replaced
                var parameter = termPredicates[0].Parameters[0];
                var body = termPredicates.Select(p => new ParameterReplacer(p.Parameters[0], parameter).Visit(p.Body)!).Aggregate(System.Linq.Expressions.Expression.OrElse);
                q = q.Where(System.Linq.Expressions.Expression.Lambda<Func<ContentArticleEntity, bool>>(body, parameter));
            }
        }
        if (!string.IsNullOrWhiteSpace(query.Q))
        {
            var text = query.Q.Trim().ToLower();
            q = q.Where(a => a.Title.ToLower().Contains(text) || (a.Excerpt != null && a.Excerpt.ToLower().Contains(text)) || (a.Body != null && a.Body.ToLower().Contains(text)));
        }
        if (query.From is { } from)
        {
            var f = Db(from);
            q = q.Where(a => a.PublishedAt >= f);
        }
        if (query.To is { } to)
        {
            var t = Db(to);
            q = q.Where(a => a.PublishedAt <= t);
        }

        var total = await q.CountAsync(ct);
        q = query.Sort switch
        {
            "publishedAt" => q.OrderBy(a => a.PublishedAt == null).ThenBy(a => a.PublishedAt).ThenBy(a => a.Id),
            "-publishedAt" => q.OrderBy(a => a.PublishedAt == null).ThenByDescending(a => a.PublishedAt).ThenByDescending(a => a.Id),
            "updatedAt" => q.OrderBy(a => a.UpdatedAt).ThenBy(a => a.Id),
            "title" => q.OrderBy(a => a.Title.ToLower()).ThenBy(a => a.Id),
            "-title" => q.OrderByDescending(a => a.Title.ToLower()).ThenByDescending(a => a.Id),
            _ => q.OrderByDescending(a => a.UpdatedAt).ThenByDescending(a => a.Id),
        };
        var size = Math.Clamp(query.Size, 1, 100);
        var rows = await q.Skip((Math.Max(query.Page, 1) - 1) * size).Take(size).ToListAsync(ct);
        return new ContentPage<ContentArticle>(await HydrateAsync(db, rows, false, ct), total);
    }

    public async Task<IReadOnlyList<ContentArticle>> DueScheduledAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var cutoff = Db(now);
        var rows = await l.Db.Set<ContentArticleEntity>().Where(a => a.Status == ContentStatuses.Scheduled && a.PublishAt <= cutoff).OrderBy(a => a.PublishAt).ToListAsync(ct);
        return await HydrateAsync(l.Db, rows, false, ct);
    }

    public async Task SaveArticleAsync(ContentArticle article, IReadOnlyList<string> retiredSlugs, ContentRevision? revision, int keepRevisions, int? expectedRevision = null, CancellationToken ct = default)
    {
        // a deadlock with a concurrent writer rolled this write back (nothing is committed): again, and only then a conflict
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await SaveOnceAsync(article, retiredSlugs, revision, expectedRevision, ct);
                break;
            }
            catch (DbUpdateException ex) when (IsDeadlock(ex))
            {
                // retried (with a short random pause so the writers do not collide again), and only then a conflict
                if (attempt >= 3) throw Conflict();
                await Task.Delay(Random.Shared.Next(5, 40) * (attempt + 1), ct);
            }
        }
        if (revision != null) await TrimRevisionsAsync(article.Id, keepRevisions, ct);
    }

    /// <summary>Drops the revisions past the kept ones. The article is already committed: a failure here (a deadlock with a writer) is not the caller's, the next save trims again.</summary>
    private async Task TrimRevisionsAsync(string articleId, int keepRevisions, CancellationToken ct)
    {
        try
        {
            await using var l = await OpenAsync(ct);
            l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            var stale = await l.Db.Set<ContentRevisionEntity>().Where(r => r.ArticleId == articleId).OrderByDescending(r => r.Revision).Skip(keepRevisions).ToListAsync(ct);
            if (stale.Count == 0) return;
            l.Db.Set<ContentRevisionEntity>().RemoveRange(stale);
            await l.Db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
        }
    }

    private async Task SaveOnceAsync(ContentArticle article, IReadOnlyList<string> retiredSlugs, ContentRevision? revision, int? expectedRevision, CancellationToken ct)
    {
        await using var l = await OpenAsync(ct);
        var db = l.Db;
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var entity = await db.Set<ContentArticleEntity>().FirstOrDefaultAsync(a => a.Id == article.Id, ct);
        if (entity == null)
        {
            entity = new ContentArticleEntity();
            Fill(entity, article);
            db.Set<ContentArticleEntity>().Add(entity);
        }
        else
        {
            if (expectedRevision != null && entity.Revision != expectedRevision) throw Conflict();
            Fill(entity, article);
        }
        if (expectedRevision != null && entity.Id != article.Id) throw Conflict();

        // the links are diffed against the rows, so one SaveChanges (one transaction) writes the whole article
        await SyncAsync(db.Set<ContentArticleCategoryEntity>(), c => c.ArticleId == article.Id, c => c.CategoryId,
            article.Categories.Distinct(), id => new ContentArticleCategoryEntity { ArticleId = article.Id, CategoryId = id }, ct);
        await SyncAsync(db.Set<ContentTagEntity>(), t => t.ArticleId == article.Id, t => t.Tag,
            article.Tags.Distinct(), tag => new ContentTagEntity { ArticleId = article.Id, Tag = tag }, ct);
        await SyncAsync(db.Set<ContentTermEntity>(), t => t.ArticleId == article.Id, t => t.Taxonomy + "\u0000" + t.Value,
            article.Terms.SelectMany(t => t.Value.Distinct().Select(v => t.Key + "\u0000" + v)),
            key => new ContentTermEntity { ArticleId = article.Id, Taxonomy = key.Split('\u0000')[0], Value = key.Split('\u0000')[1] }, ct);

        var oldSlugs = await db.Set<ContentSlugEntity>().Where(s => s.ArticleId == article.Id || retiredSlugs.Contains(s.Slug)).ToListAsync(ct);
        db.Set<ContentSlugEntity>().RemoveRange(oldSlugs.Where(s => s.Slug == article.Slug));
        foreach (var slug in retiredSlugs.Where(s => s != article.Slug && oldSlugs.All(o => o.Slug != s)))
            db.Set<ContentSlugEntity>().Add(new ContentSlugEntity { Slug = slug, ArticleId = article.Id });

        if (revision != null)
        {
            var existing = await db.Set<ContentRevisionEntity>().FirstOrDefaultAsync(r => r.ArticleId == article.Id && r.Revision == revision.Revision, ct);
            if (existing != null) db.Set<ContentRevisionEntity>().Remove(existing);
            db.Set<ContentRevisionEntity>().Add(new ContentRevisionEntity
            {
                ArticleId = article.Id, Revision = revision.Revision, Snapshot = revision.Snapshot, CreatedAt = Db(revision.CreatedAt), CreatedBy = revision.CreatedBy,
            });
        }
        try
        {
            // one explicit transaction: the article, its links and its revision commit together or not at all, whatever the provider does for SaveChanges
            // (MySql.EntityFrameworkCore left the article updated when the revision insert then failed)
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw Conflict();
        }
        catch (DbUpdateException ex) when (!IsDeadlock(ex))
        {
            // a unique key or the revision's primary key lost a race: another request wrote first
            throw await ConflictFromAsync(ex, article, ct) ?? (Exception)ex;
        }
    }

    /// <summary>Maps a unique or primary key violation to the 409 it stands for (the slug, the source URL, or the revision); <c>null</c> for any other error.</summary>
    private async Task<ContentException?> ConflictFromAsync(DbUpdateException error, ContentArticle article, CancellationToken ct)
    {
        if (!IsKeyViolation(error)) return null;
        await using var l = await OpenAsync(ct);
        if (await l.Db.Set<ContentArticleEntity>().AnyAsync(a => a.Slug == article.Slug && a.Id != article.Id, ct)) return ContentException.Conflict("slug is taken", "slug");
        if (article.SourceUrl != null && await l.Db.Set<ContentArticleEntity>().AnyAsync(a => a.SourceUrl == article.SourceUrl && a.Id != article.Id, ct))
            return ContentException.Conflict("an article with this sourceUrl exists", "sourceUrl");
        return Conflict();
    }

    /// <summary>Whether the database refused a write for a unique index, a primary key or a deadlock with a concurrent writer, on any provider: the caller's answer is a 409.</summary>
    internal static bool IsKeyViolation(Exception error)
    {
        for (var e = error; e != null; e = e.InnerException)
        {
            var text = e.Message;
            if (text.Contains("UNIQUE constraint", StringComparison.OrdinalIgnoreCase) || text.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Duplicate entry", StringComparison.OrdinalIgnoreCase) || text.Contains("PRIMARY KEY constraint", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unique index", StringComparison.OrdinalIgnoreCase) || text.Contains("23505")) return true;
            var number = e.GetType().GetProperty("Number")?.GetValue(e) as int?;
            if (number is 1062 or 2601 or 2627) return true;
            if (e.GetType().GetProperty("SqlState")?.GetValue(e) as string is "23505") return true;
        }
        return IsDeadlock(error);
    }

    /// <summary>A deadlock or serialization failure with a concurrent writer (MySQL 1213, SQL Server 1205, PostgreSQL 40P01/40001): the transaction was rolled back.</summary>
    internal static bool IsDeadlock(Exception error)
    {
        for (var e = error; e != null; e = e.InnerException)
        {
            if (e.GetType().GetProperty("Number")?.GetValue(e) as int? is 1213 or 1205) return true;
            if (e.GetType().GetProperty("SqlState")?.GetValue(e) as string is "40001" or "40P01") return true;
        }
        return false;
    }

    private static ContentException Conflict() => ContentException.Conflict("the article was changed meanwhile: reload it", "revision");

    /// <summary>Makes the rows of <paramref name="where"/> the ones named by <paramref name="wanted"/> (by <paramref name="key"/>): removes the others, adds the missing.</summary>
    private static async Task SyncAsync<T>(DbSet<T> set, System.Linq.Expressions.Expression<Func<T, bool>> where, Func<T, string> key, IEnumerable<string> wanted,
        Func<string, T> create, CancellationToken ct) where T : class
    {
        var existing = await set.Where(where).ToListAsync(ct);
        var keep = wanted.ToHashSet(StringComparer.Ordinal);
        set.RemoveRange(existing.Where(e => !keep.Contains(key(e))));
        var have = existing.Select(key).ToHashSet(StringComparer.Ordinal);
        set.AddRange(keep.Where(k => !have.Contains(k)).Select(create));
    }

    public async Task<bool> DeleteArticleAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var db = l.Db;
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var entity = await db.Set<ContentArticleEntity>().FirstOrDefaultAsync(a => a.Id == id, ct);
        if (entity == null) return false;
        var commentIds = await db.Set<ContentCommentEntity>().Where(c => c.ArticleId == id).Select(c => c.Id).ToListAsync(ct);
        db.Set<ContentReportEntity>().RemoveRange(await db.Set<ContentReportEntity>().Where(r => commentIds.Contains(r.CommentId)).ToListAsync(ct));
        db.Set<ContentCommentEntity>().RemoveRange(await db.Set<ContentCommentEntity>().Where(c => c.ArticleId == id).ToListAsync(ct));
        db.Set<ContentArticleCategoryEntity>().RemoveRange(await db.Set<ContentArticleCategoryEntity>().Where(c => c.ArticleId == id).ToListAsync(ct));
        db.Set<ContentTagEntity>().RemoveRange(await db.Set<ContentTagEntity>().Where(t => t.ArticleId == id).ToListAsync(ct));
        db.Set<ContentTermEntity>().RemoveRange(await db.Set<ContentTermEntity>().Where(t => t.ArticleId == id).ToListAsync(ct));
        db.Set<ContentRevisionEntity>().RemoveRange(await db.Set<ContentRevisionEntity>().Where(r => r.ArticleId == id).ToListAsync(ct));
        db.Set<ContentSlugEntity>().RemoveRange(await db.Set<ContentSlugEntity>().Where(s => s.ArticleId == id).ToListAsync(ct));
        db.Set<ContentArticleEntity>().Remove(entity);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<ContentRevision>> ListRevisionsAsync(string articleId, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await l.Db.Set<ContentRevisionEntity>().Where(r => r.ArticleId == articleId).OrderByDescending(r => r.Revision).ToListAsync(ct);
        return [.. rows.Select(MapRevision)];
    }

    public async Task<ContentRevision?> GetRevisionAsync(string articleId, int revision, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var row = await l.Db.Set<ContentRevisionEntity>().FirstOrDefaultAsync(r => r.ArticleId == articleId && r.Revision == revision, ct);
        return row == null ? null : MapRevision(row);
    }

    private static ContentRevision MapRevision(ContentRevisionEntity r) =>
        new() { ArticleId = r.ArticleId, Revision = r.Revision, Snapshot = r.Snapshot, CreatedAt = At(r.CreatedAt), CreatedBy = r.CreatedBy };

    // ---------------------------------------------------------------- categories and taxonomies

    private static ContentCategory Map(ContentCategoryEntity e) => new() { Id = e.Id, ParentId = e.ParentId, Slug = e.Slug, Name = e.Name, Position = e.Position };

    public async Task<IReadOnlyList<ContentCategoryCount>> ListCategoriesAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await l.Db.Set<ContentCategoryEntity>().ToListAsync(ct);
        var counts = await l.Db.Set<ContentArticleCategoryEntity>().GroupBy(c => c.CategoryId).Select(g => new { Id = g.Key, Count = g.Count() }).ToListAsync(ct);
        var byId = counts.ToDictionary(c => c.Id, c => c.Count);
        return [.. rows.OrderBy(c => c.Position).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Select(c => new ContentCategoryCount(Map(c), byId.GetValueOrDefault(c.Id)))];
    }

    public async Task<ContentCategory?> GetCategoryAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var row = await l.Db.Set<ContentCategoryEntity>().FirstOrDefaultAsync(c => c.Id == id, ct);
        return row == null ? null : Map(row);
    }

    public async Task<ContentCategory?> GetCategoryBySlugAsync(string slug, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var row = await l.Db.Set<ContentCategoryEntity>().FirstOrDefaultAsync(c => c.Slug == slug, ct);
        return row == null ? null : Map(row);
    }

    public async Task SaveCategoryAsync(ContentCategory category, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var row = await l.Db.Set<ContentCategoryEntity>().FirstOrDefaultAsync(c => c.Id == category.Id, ct);
        if (row == null) l.Db.Set<ContentCategoryEntity>().Add(row = new ContentCategoryEntity { Id = category.Id });
        row.ParentId = category.ParentId;
        row.Slug = category.Slug;
        row.Name = category.Name;
        row.Position = category.Position;
        await l.Db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteCategoryAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var db = l.Db;
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var row = await db.Set<ContentCategoryEntity>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (row == null) return false;
        foreach (var child in await db.Set<ContentCategoryEntity>().Where(c => c.ParentId == id).ToListAsync(ct)) child.ParentId = row.ParentId;
        db.Set<ContentArticleCategoryEntity>().RemoveRange(await db.Set<ContentArticleCategoryEntity>().Where(c => c.CategoryId == id).ToListAsync(ct));
        db.Set<ContentCategoryEntity>().Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<ContentTaxonomy>> ListTaxonomiesAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await l.Db.Set<ContentTermEntity>().GroupBy(t => new { t.Taxonomy, t.Value }).Select(g => new { g.Key.Taxonomy, g.Key.Value, Count = g.Count() }).ToListAsync(ct);
        return [.. rows.GroupBy(r => r.Taxonomy).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ContentTaxonomy(g.Key, [.. g.OrderBy(v => v.Value, StringComparer.Ordinal).Select(v => new ContentTaxonomyValue(v.Value, v.Count))]))];
    }

    // ---------------------------------------------------------------- sources

    private static ContentSource Map(ContentSourceEntity e) => new()
    {
        Id = e.Id, Name = e.Name, FeedUrl = e.FeedUrl, Enabled = e.Enabled, RequireApproval = e.RequireApproval, SummaryLength = e.SummaryLength,
        AllowImages = e.AllowImages, Language = e.Language, Terms = Terms(e.Terms), Categories = Strings(e.Categories), IntervalMinutes = e.IntervalMinutes,
        LastFetchedAt = At(e.LastFetchedAt), LastError = e.LastError, ExcludeUrlPatterns = Strings(e.ExcludeUrlPatterns), MaxAgeDays = e.MaxAgeDays,
        ShortName = e.ShortName, Color = e.Color, Website = e.Website, Group = e.Group,
    };

    public async Task<IReadOnlyList<ContentSource>> ListSourcesAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await l.Db.Set<ContentSourceEntity>().ToListAsync(ct);
        return [.. rows.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Select(Map)];
    }

    public async Task<ContentSource?> GetSourceAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var row = await l.Db.Set<ContentSourceEntity>().FirstOrDefaultAsync(s => s.Id == id, ct);
        return row == null ? null : Map(row);
    }

    public async Task SaveSourceAsync(ContentSource source, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var row = await l.Db.Set<ContentSourceEntity>().FirstOrDefaultAsync(s => s.Id == source.Id, ct);
        if (row == null) l.Db.Set<ContentSourceEntity>().Add(row = new ContentSourceEntity { Id = source.Id });
        row.Name = source.Name; row.FeedUrl = source.FeedUrl; row.Enabled = source.Enabled; row.RequireApproval = source.RequireApproval;
        row.SummaryLength = source.SummaryLength; row.AllowImages = source.AllowImages; row.Language = source.Language;
        row.Terms = JsonSerializer.Serialize(source.Terms, Json); row.Categories = JsonSerializer.Serialize(source.Categories, Json);
        row.IntervalMinutes = source.IntervalMinutes; row.LastFetchedAt = Db(source.LastFetchedAt);
        row.LastError = source.LastError is { Length: > 2000 } error ? error[..2000] : source.LastError;
        row.ExcludeUrlPatterns = source.ExcludeUrlPatterns.Count == 0 ? null : JsonSerializer.Serialize(source.ExcludeUrlPatterns, Json);
        row.MaxAgeDays = source.MaxAgeDays; row.ShortName = source.ShortName; row.Color = source.Color; row.Website = source.Website; row.Group = source.Group;
        await l.Db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteSourceAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var row = await l.Db.Set<ContentSourceEntity>().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (row == null) return false;
        l.Db.Set<ContentSourceEntity>().Remove(row);
        await l.Db.SaveChangesAsync(ct);
        return true;
    }

    // ---------------------------------------------------------------- comments

    private static ContentComment Map(ContentCommentEntity e) => new()
    {
        Id = e.Id, ArticleId = e.ArticleId, ParentId = e.ParentId, AuthorUserId = e.AuthorUserId, AuthorName = e.AuthorName, AuthorEmail = e.AuthorEmail,
        Body = e.Body, Status = e.Status, CreatedAt = At(e.CreatedAt), EditedAt = At(e.EditedAt), Ip = e.Ip, ReportCount = e.ReportCount,
    };

    public async Task<ContentComment?> GetCommentAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var row = await l.Db.Set<ContentCommentEntity>().FirstOrDefaultAsync(c => c.Id == id, ct);
        return row == null ? null : Map(row);
    }

    public async Task SaveCommentAsync(ContentComment comment, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var row = await l.Db.Set<ContentCommentEntity>().FirstOrDefaultAsync(c => c.Id == comment.Id, ct);
        if (row == null) l.Db.Set<ContentCommentEntity>().Add(row = new ContentCommentEntity { Id = comment.Id });
        row.ArticleId = comment.ArticleId; row.ParentId = comment.ParentId; row.AuthorUserId = comment.AuthorUserId; row.AuthorName = comment.AuthorName;
        row.AuthorEmail = comment.AuthorEmail; row.Body = comment.Body; row.Status = comment.Status; row.CreatedAt = Db(comment.CreatedAt);
        row.EditedAt = Db(comment.EditedAt); row.Ip = comment.Ip; row.ReportCount = comment.ReportCount;
        await l.Db.SaveChangesAsync(ct);
    }

    public async Task<ContentPage<ContentComment>> QueryCommentsAsync(ContentCommentQuery query, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        IQueryable<ContentCommentEntity> q = l.Db.Set<ContentCommentEntity>();
        if (!string.IsNullOrEmpty(query.Status)) q = q.Where(c => c.Status == query.Status);
        if (!string.IsNullOrEmpty(query.ArticleId)) q = q.Where(c => c.ArticleId == query.ArticleId);
        var total = await q.CountAsync(ct);
        var ordered = query.Sort == "reported"
            ? q.OrderByDescending(c => c.ReportCount).ThenBy(c => c.CreatedAt).ThenBy(c => c.Id)
            : q.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id);
        var size = Math.Clamp(query.Size, 1, 100);
        var rows = await ordered.Skip((Math.Max(query.Page, 1) - 1) * size).Take(size).ToListAsync(ct);
        return new ContentPage<ContentComment>([.. rows.Select(Map)], total);
    }

    public async Task<ContentPage<ContentComment>> QueryApprovedCommentsAsync(string articleId, int page, int size, string? alsoPendingOfUserId = null, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var q = l.Db.Set<ContentCommentEntity>().Where(c => c.ArticleId == articleId
            && (c.Status == ContentCommentStatuses.Approved || (alsoPendingOfUserId != null && c.Status == ContentCommentStatuses.Pending && c.AuthorUserId == alsoPendingOfUserId)));
        var total = await q.CountAsync(ct);
        size = Math.Clamp(size, 1, 100);
        var rows = await q.OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).Skip((Math.Max(page, 1) - 1) * size).Take(size).ToListAsync(ct);
        return new ContentPage<ContentComment>([.. rows.Select(Map)], total);
    }

    public async Task<int> RecountCommentsAsync(string articleId, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var count = await l.Db.Set<ContentCommentEntity>().CountAsync(c => c.ArticleId == articleId && c.Status == ContentCommentStatuses.Approved, ct);
        var article = await l.Db.Set<ContentArticleEntity>().FirstOrDefaultAsync(a => a.Id == articleId, ct);
        if (article != null && article.CommentCount != count)
        {
            article.CommentCount = count;
            await l.Db.SaveChangesAsync(ct);
        }
        return count;
    }

    public async Task<int> CountCommentsByIpSinceAsync(string ipHash, DateTimeOffset since, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var cutoff = Db(since);
        return await l.Db.Set<ContentCommentEntity>().CountAsync(c => c.Ip == ipHash && c.CreatedAt >= cutoff, ct);
    }

    public async Task<ContentReportOutcome?> AddReportAsync(ContentReport report, int threshold, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        if (await l.Db.Set<ContentReportEntity>().AnyAsync(r => r.CommentId == report.CommentId && r.ReporterKey == report.ReporterKey, ct)) return null;
        l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        l.Db.Set<ContentReportEntity>().Add(new ContentReportEntity
        {
            Id = report.Id, CommentId = report.CommentId, Reason = report.Reason, ReporterUserId = report.ReporterUserId, ReporterKey = report.ReporterKey, CreatedAt = Db(report.CreatedAt),
        });
        try
        {
            await l.Db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // the same reporter, at the same moment: the unique index decided
            await using var again = await OpenAsync(ct);
            if (await again.Db.Set<ContentReportEntity>().AnyAsync(r => r.CommentId == report.CommentId && r.ReporterKey == report.ReporterKey, ct)) return null;
            throw;
        }
        var id = report.CommentId;
        // the count and the status change are single UPDATEs: a concurrent report or moderation loses nothing
        await using var u = await OpenAsync(ct);
        await u.Db.Set<ContentCommentEntity>().Where(c => c.Id == id).ExecuteUpdateAsync(s => s.SetProperty(c => c.ReportCount, c => c.ReportCount + 1), ct);
        var moved = await u.Db.Set<ContentCommentEntity>().Where(c => c.Id == id && c.Status == ContentCommentStatuses.Approved && c.ReportCount >= threshold)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, ContentCommentStatuses.Pending), ct) > 0;
        var count = await u.Db.Set<ContentCommentEntity>().Where(c => c.Id == id).Select(c => c.ReportCount).FirstOrDefaultAsync(ct);
        return new ContentReportOutcome(count, moved);
    }

    public async Task<bool> SetCommentStatusAsync(string id, string status, bool clearReports, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var q = l.Db.Set<ContentCommentEntity>().Where(c => c.Id == id && c.Status != status);
        return clearReports
            ? await q.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, status).SetProperty(c => c.ReportCount, 0), ct) > 0
            : await q.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, status), ct) > 0;
    }

    public async Task<int> CountReportsByKeySinceAsync(string reporterKey, DateTimeOffset since, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var cutoff = Db(since);
        return await l.Db.Set<ContentReportEntity>().CountAsync(r => r.ReporterKey == reporterKey && r.CreatedAt >= cutoff, ct);
    }

    public async Task<IReadOnlyList<ContentReport>> ListReportsAsync(IReadOnlyCollection<string> commentIds, CancellationToken ct = default)
    {
        if (commentIds.Count == 0) return [];
        await using var l = await OpenAsync(ct);
        var ids = commentIds.ToList();
        var rows = await l.Db.Set<ContentReportEntity>().Where(r => ids.Contains(r.CommentId)).OrderBy(r => r.CreatedAt).ToListAsync(ct);
        return [.. rows.Select(r => new ContentReport { Id = r.Id, CommentId = r.CommentId, Reason = r.Reason, ReporterUserId = r.ReporterUserId, ReporterKey = r.ReporterKey, CreatedAt = At(r.CreatedAt) })];
    }

    // ---------------------------------------------------------------- settings and statistics

    public async Task<IReadOnlyDictionary<string, string>> GetSettingsAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return (await l.Db.Set<ContentSettingEntity>().ToListAsync(ct)).ToDictionary(s => s.Key, s => s.Value);
    }

    public async Task SetSettingAsync(string key, string json, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        l.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
        var row = await l.Db.Set<ContentSettingEntity>().FirstOrDefaultAsync(s => s.Key == key, ct);
        if (row == null) l.Db.Set<ContentSettingEntity>().Add(new ContentSettingEntity { Key = key, Value = json });
        else row.Value = json;
        await l.Db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyDictionary<string, int>> CountArticlesByStatusAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return (await l.Db.Set<ContentArticleEntity>().GroupBy(a => a.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct))
            .ToDictionary(g => g.Status, g => g.Count);
    }

    public async Task<int> CountPendingCommentsAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await l.Db.Set<ContentCommentEntity>().CountAsync(c => c.Status == ContentCommentStatuses.Pending, ct);
    }
}

internal sealed class ParameterReplacer(System.Linq.Expressions.ParameterExpression from, System.Linq.Expressions.ParameterExpression to) : System.Linq.Expressions.ExpressionVisitor
{
    protected override System.Linq.Expressions.Expression VisitParameter(System.Linq.Expressions.ParameterExpression node) => node == from ? to : base.VisitParameter(node);
}
