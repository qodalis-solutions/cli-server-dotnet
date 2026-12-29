using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Security;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Plugin.Content;

/// <summary>The body of a public comment request.</summary>
public sealed class ContentCommentInput
{
    public string? Body { get; set; }
    public string? ParentId { get; set; }
    public string? AuthorName { get; set; }
    public string? AuthorEmail { get; set; }

    /// <summary>The honeypot: a field no human sees. When filled the comment is stored as spam.</summary>
    public string? Website { get; set; }
}

public sealed partial class ContentService
{
    public const string PendingNotificationKind = "content.comment.pending";
    private const string IpSaltKey = "ipSalt";

    [GeneratedRegex(@"https?://\S*|www\.\S*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    private string? _ipSalt;

    private async Task<string> HashIpAsync(string? ip, CancellationToken ct)
    {
        _ipSalt ??= await ReadOrCreateSaltAsync(ct);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{_ipSalt}|{ip ?? "unknown"}")))[..32].ToLowerInvariant();
    }

    private async Task<string> ReadOrCreateSaltAsync(CancellationToken ct)
    {
        var settings = await Store.GetSettingsAsync(ct);
        if (settings.TryGetValue(IpSaltKey, out var json) && JsonSerializer.Deserialize<string>(json) is { Length: > 0 } salt) return salt;
        var created = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await Store.SetSettingAsync(IpSaltKey, JsonSerializer.Serialize(created), ct);
        return created;
    }

    /// <summary>Whether the text trips the word filter (whole words, any case) or has more links than <c>maxLinks</c>.</summary>
    internal static bool NeedsReview(string body, ContentSettings settings)
    {
        if (LinkPattern().Matches(body).Count > settings.MaxLinks) return true;
        foreach (var word in settings.WordFilter.Where(w => w.Length > 0))
            if (Regex.IsMatch(body, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(word)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return true;
        return false;
    }

    private async Task<ContentArticle> PublicArticleAsync(string slugOrId, CancellationToken ct)
    {
        var article = await Store.GetArticleBySlugAsync(slugOrId, ct);
        if (article is not { Status: ContentStatuses.Published } || article.PublishedAt > Now) throw ContentException.NotFound("article not found", "article_not_found");
        return article;
    }

    // ---------------------------------------------------------------- public API

    /// <summary>A published article by slug, or the current slug when it is an old one (a redirect).</summary>
    public async Task<(ContentArticle? Article, string? RedirectTo)> GetPublicArticleAsync(string slug, CancellationToken ct = default)
    {
        var article = await Store.GetArticleBySlugAsync(slug, ct);
        if (article != null) return article is { Status: ContentStatuses.Published } && article.PublishedAt <= Now ? (article, null) : (null, null);
        var owner = await Store.FindArticleIdByOldSlugAsync(slug, ct);
        var current = owner == null ? null : await Store.GetArticleAsync(owner, ct);
        return current is { Status: ContentStatuses.Published } && current.PublishedAt <= Now ? (null, current.Slug) : (null, null);
    }

    public async Task<ContentPage<ContentArticle>> ListPublicArticlesAsync(ContentArticleQuery query, CancellationToken ct = default)
    {
        query.PublicOnly = true;
        query.Now = Now;
        query.Status = null;
        query.Size = Math.Clamp(query.Size, 1, 100);
        if (!query.Sort.Contains("publishedAt") && !query.Sort.Contains("title")) query.Sort = "-publishedAt";
        await ResolveCategorySlugAsync(query, ct);
        if (!string.IsNullOrEmpty(query.LanguageFallback) && !string.IsNullOrEmpty(query.Language))
        {
            var sources = await Store.ListSourcesAsync(ct);
            query.AllowedSourceIds = LanguageSources(sources, query.Language, query.LanguageFallback);
            query.KnownSourceIds = [.. sources.Select(s => s.Id)];
        }
        return await Store.QueryArticlesAsync(query, ct);
    }

    /// <summary>
    /// The sources whose articles a language filter shows: sources are grouped by <c>Group</c> (one without is its own group); a group
    /// uses its sources of <paramref name="language"/>, else those of <paramref name="fallback"/>, else its first source by id.
    /// </summary>
    internal static HashSet<string> LanguageSources(IEnumerable<ContentSource> sources, string language, string fallback)
    {
        bool Is(ContentSource s, string l) => string.Equals(s.Language, l, StringComparison.OrdinalIgnoreCase);
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in sources.GroupBy(s => s.Group ?? "\u0000" + s.Id, StringComparer.Ordinal))
        {
            var members = group.OrderBy(s => s.Id, StringComparer.Ordinal).ToList();
            var chosen = members.Where(s => Is(s, language)).ToList();
            if (chosen.Count == 0) chosen = [.. members.Where(s => Is(s, fallback))];
            if (chosen.Count == 0) chosen = [members[0]];
            foreach (var s in chosen) allowed.Add(s.Id);
        }
        return allowed;
    }

    /// <summary>The sources of the articles, by id (an article of a deleted source has none).</summary>
    public async Task<IReadOnlyDictionary<string, ContentSource>> SourcesOfAsync(IEnumerable<ContentArticle> articles, CancellationToken ct = default)
    {
        var ids = articles.Select(a => a.SourceId).Where(i => i != null).Distinct().ToHashSet();
        if (ids.Count == 0) return new Dictionary<string, ContentSource>();
        return (await Store.ListSourcesAsync(ct)).Where(s => ids.Contains(s.Id)).ToDictionary(s => s.Id);
    }

    /// <summary>The approved comments of a published article (and the caller's own pending ones when signed in); a hidden-comments article answers 404.</summary>
    public async Task<ContentPage<ContentComment>> ListPublicCommentsAsync(string slug, int page, int size, ContentCaller? principal = null, CancellationToken ct = default)
    {
        var article = await PublicArticleAsync(slug, ct);
        if (article.CommentsMode == ContentCommentsModes.Hidden) throw ContentException.NotFound("comments are not available", "comments_unavailable");
        return await Store.QueryApprovedCommentsAsync(article.Id, page, size, principal?.UserId, ct);
    }

    /// <summary>
    /// Adds a comment: signed-in users, or guests when <c>allowGuests</c>. A filled honeypot is answered like a comment
    /// but stored as spam. Returns the comment and the status to show its author.
    /// </summary>
    public async Task<ContentComment> AddCommentAsync(string slug, ContentCommentInput input, ContentCaller? principal, string? ip, CancellationToken ct = default)
    {
        var article = await PublicArticleAsync(slug, ct);
        if (article.CommentsMode == ContentCommentsModes.Hidden) throw ContentException.NotFound("comments are not available", "comments_unavailable");
        if (article.CommentsMode == ContentCommentsModes.Closed) throw ContentException.Forbidden("comments are closed", "comments_closed");
        var settings = await GetSettingsCoreAsync(ct);

        var body = input.Body ?? "";
        if (string.IsNullOrWhiteSpace(body) || body.Length > 5000) throw ContentException.BadRequest("body is 1-5000 characters", "body", "comment_body_invalid");

        string authorName;
        string? authorEmail = null;
        if (principal != null)
        {
            authorName = principal.UserName;
        }
        else
        {
            if (!settings.AllowGuests) throw ContentException.SignIn("sign in to comment");
            authorName = input.AuthorName?.Trim() ?? "";
            if (authorName.Length is 0 or > 80) throw ContentException.BadRequest("authorName is 1-80 characters", "authorName", "author_name_invalid");
            var email = input.AuthorEmail?.Trim();
            if (!string.IsNullOrEmpty(email))
            {
                if (email.Length > 320 || !EmailPattern().IsMatch(email)) throw ContentException.BadRequest("authorEmail is not a valid email address", "authorEmail", "author_email_invalid");
                authorEmail = email;
            }
        }

        string? parentId = null;
        if (!string.IsNullOrWhiteSpace(input.ParentId))
        {
            var parent = await Store.GetCommentAsync(input.ParentId.Trim(), ct);
            if (parent == null || parent.ArticleId != article.Id || parent.ParentId != null || parent.Status is ContentCommentStatuses.Deleted or ContentCommentStatuses.Spam)
                throw ContentException.BadRequest("parentId must be a top-level comment of this article", "parentId", "parent_invalid");
            parentId = parent.Id;
        }

        var now = Now;
        var ipHash = await HashIpAsync(ip, ct);
        var spam = !string.IsNullOrWhiteSpace(input.Website);
        if (!spam && principal == null && settings.GuestRateLimitPerHour > 0
            && await Store.CountCommentsByIpSinceAsync(ipHash, now.AddHours(-1), ct) >= settings.GuestRateLimitPerHour)
            throw ContentException.TooMany("too many comments: try again later", "comment_rate_limited");

        var trusted = principal != null && ((principal.Principal?.Can(ContentPermissions.ModerateComments) ?? false) || settings.AutoApproveUsers);
        var status = spam ? ContentCommentStatuses.Spam
            : trusted && !NeedsReview(body, settings) ? ContentCommentStatuses.Approved
            : ContentCommentStatuses.Pending;
        var comment = new ContentComment
        {
            Id = NewId(), ArticleId = article.Id, ParentId = parentId, AuthorUserId = principal?.UserId, AuthorName = authorName, AuthorEmail = authorEmail,
            Body = body, Status = status, CreatedAt = now, Ip = ipHash,
        };
        await Store.SaveCommentAsync(comment, ct);
        await Store.RecountCommentsAsync(article.Id, ct);
        await ChangedAsync("content.comment.create", new() { ["slug"] = article.Slug });
        if (status == ContentCommentStatuses.Pending) NotifyPending(comment, article);
        return comment;
    }

    private void NotifyPending(ContentComment comment, ContentArticle article)
    {
        if (_services.GetService<IQdNotifications>() is not { } notifications) return;
        try
        {
            var text = comment.Body.Length > 140 ? comment.Body[..140] + "…" : comment.Body;
            notifications.Notify(new QdNotificationInput
            {
                Key = NotificationKey(comment.Id), Kind = PendingNotificationKind, Severity = QdNotificationSeverities.Info,
                Title = "Comment awaiting moderation", Message = $"{comment.AuthorName} on “{article.Title}”: {text}".Trim(),
                Link = "/qd/modules/content", RequiredPermission = ContentPermissions.ModerateComments,
                Data = new JsonObject { ["commentId"] = comment.Id, ["articleId"] = article.Id },
            });
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("content: notification failed: {Message}", ex.Message);
        }
    }

    private void ResolvePending(string commentId)
    {
        try
        {
            _services.GetService<IQdNotifications>()?.Resolve(NotificationKey(commentId));
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("content: notification failed: {Message}", ex.Message);
        }
    }

    private static string NotificationKey(string commentId) => $"{PendingNotificationKind}:{commentId}";

    /// <summary>
    /// The pictures of these comments' authors (user id to URL) from one call of the avatars hook; empty without a hook, without author ids, or when the hook
    /// throws (logged: pictures are decoration, the comments must still show).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> ResolveAuthorAvatarsAsync(IEnumerable<ContentComment> comments, CancellationToken ct = default)
    {
        var found = new Dictionary<string, string>();
        if (Options.AuthorAvatarsHook is not { } hook) return found;
        var ids = comments.Select(c => c.AuthorUserId).Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).Distinct().ToList();
        if (ids.Count == 0) return found;
        try
        {
            var answer = await hook(ids, ct);
            if (answer != null)
                foreach (var (id, url) in answer)
                    if (!string.IsNullOrWhiteSpace(url)) found[id] = url.Trim();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("content: the author avatars hook failed: {Failure}", QdLogSafe.Failure(ex));
        }
        return found;
    }

    /// <summary>The minutes an author may change or delete a comment (0: never).</summary>
    public async Task<int> EditWindowMinutesAsync(CancellationToken ct = default) => (await GetSettingsCoreAsync(ct)).EditWindowMinutes;

    private async Task<ContentComment> OwnCommentAsync(string id, ContentCaller? principal, CancellationToken ct)
    {
        if (principal == null) throw ContentException.SignIn("sign in to change a comment");
        var comment = await Store.GetCommentAsync(id, ct);
        if (comment is null or { Status: ContentCommentStatuses.Deleted or ContentCommentStatuses.Spam }) throw ContentException.NotFound("comment not found", "comment_not_found");
        if (comment.AuthorUserId != principal.UserId) throw ContentException.Forbidden("only the author can change a comment", "not_comment_author");
        var settings = await GetSettingsCoreAsync(ct);
        if (Now - comment.CreatedAt > TimeSpan.FromMinutes(settings.EditWindowMinutes)) throw ContentException.Forbidden("the time to change this comment is over", "edit_window_over");
        return comment;
    }

    /// <summary>The author changes the text within <c>editWindowMinutes</c>; text that trips the filters goes back to <c>pending</c>.</summary>
    public async Task<ContentComment> EditCommentAsync(string id, string? body, ContentCaller? principal, CancellationToken ct = default)
    {
        var comment = await OwnCommentAsync(id, principal, ct);
        if (string.IsNullOrWhiteSpace(body) || body.Length > 5000) throw ContentException.BadRequest("body is 1-5000 characters", "body", "comment_body_invalid");
        var settings = await GetSettingsCoreAsync(ct);
        comment.Body = body;
        comment.EditedAt = Now;
        if (comment.Status == ContentCommentStatuses.Approved && NeedsReview(body, settings)) comment.Status = ContentCommentStatuses.Pending;
        await Store.SaveCommentAsync(comment, ct);
        await Store.RecountCommentsAsync(comment.ArticleId, ct);
        await ChangedAsync("content.comment.edit", null);
        if (comment.Status == ContentCommentStatuses.Pending && await Store.GetArticleAsync(comment.ArticleId, ct) is { } article) NotifyPending(comment, article);
        return comment;
    }

    /// <summary>The author deletes it within the edit window: it is kept as <c>deleted</c> (for counts and the audit).</summary>
    public async Task DeleteOwnCommentAsync(string id, ContentCaller? principal, CancellationToken ct = default)
    {
        var comment = await OwnCommentAsync(id, principal, ct);
        comment.Status = ContentCommentStatuses.Deleted;
        await Store.SaveCommentAsync(comment, ct);
        await Store.RecountCommentsAsync(comment.ArticleId, ct);
        ResolvePending(comment.Id);
        await AuditAsync("content.comment.delete", new ContentActor(principal!.UserId, principal.UserName, _ => false), $"comment:{comment.Id}", comment.AuthorName,
            new() { ["articleId"] = comment.ArticleId, ["byAuthor"] = true });
    }

    /// <summary>A report of a comment the caller can see: an approved one, or their own. At <c>reportThreshold</c> reports it returns to <c>pending</c>.</summary>
    public async Task ReportCommentAsync(string id, string? reason, ContentCaller? principal, string? ip = null, CancellationToken ct = default)
    {
        var comment = await Store.GetCommentAsync(id, ct);
        // only an approved comment of a public article can be reported: anything else does not exist for the reporter
        var article = comment == null ? null : await Store.GetArticleAsync(comment.ArticleId, ct);
        var visible = comment is { Status: ContentCommentStatuses.Approved } && article is { Status: ContentStatuses.Published } && article.PublishedAt <= Now;
        if (!visible) throw ContentException.NotFound("comment not found", "comment_not_found");
        if (principal == null && !(await GetSettingsCoreAsync(ct)).AllowGuests) throw ContentException.SignIn("sign in to report a comment");
        var text = reason?.Trim() ?? "";
        if (text.Length is 0 or > 500) throw ContentException.BadRequest("reason is 1-500 characters", "reason", "report_reason_invalid");
        var settings = await GetSettingsCoreAsync(ct);
        // one report per reporter: a user by id, a guest by hashed IP; guests are rate-limited like guest comments
        var key = principal != null ? $"user:{principal.UserId}" : $"ip:{await HashIpAsync(ip, ct)}";
        if (principal == null && settings.GuestRateLimitPerHour > 0 && await Store.CountReportsByKeySinceAsync(key, Now.AddHours(-1), ct) >= settings.GuestRateLimitPerHour)
            throw ContentException.TooMany("too many reports: try again later", "report_rate_limited");
        var outcome = await Store.AddReportAsync(new ContentReport { Id = NewId(), CommentId = comment!.Id, Reason = text, ReporterUserId = principal?.UserId, ReporterKey = key, CreatedAt = Now }, settings.ReportThreshold, ct);
        if (outcome == null) return; // the same reporter again: nothing changes
        if (outcome.MovedToPending)
        {
            comment.ReportCount = outcome.ReportCount;
            comment.Status = ContentCommentStatuses.Pending;
            await Store.RecountCommentsAsync(comment.ArticleId, ct);
            NotifyPending(comment, article!);
            await AuditAsync("content.comment.reported", ContentActor.System(), $"comment:{comment.Id}", comment.AuthorName,
                new() { ["articleId"] = comment.ArticleId, ["reports"] = outcome.ReportCount });
        }
    }

    // ---------------------------------------------------------------- moderation

    public async Task<(IReadOnlyList<AdminCommentDto> Items, int Total)> ListCommentsAsync(ContentCommentQuery query, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.ModerateComments);
        if (!string.IsNullOrEmpty(query.Status) && !ContentCommentStatuses.All.Contains(query.Status))
            throw ContentException.BadRequest("status must be pending, approved, spam or deleted", "status");
        if (query.Sort is not ("newest" or "reported")) throw ContentException.BadRequest("sort must be newest or reported", "sort");
        var page = await Store.QueryCommentsAsync(query, ct);
        var reports = (await Store.ListReportsAsync([.. page.Items.Select(c => c.Id)], ct)).ToLookup(r => r.CommentId);
        var titles = new Dictionary<string, string?>();
        foreach (var articleId in page.Items.Select(c => c.ArticleId).Distinct())
            titles[articleId] = (await Store.GetArticleAsync(articleId, ct))?.Title;
        var avatars = await ResolveAuthorAvatarsAsync(page.Items, ct);
        return ([.. page.Items.Select(c => ContentViews.AdminComment(c, titles.GetValueOrDefault(c.ArticleId), reports[c.Id], avatars))], page.Total);
    }

    /// <summary>Sets the status of the comments that exist (<c>approve</c>, <c>spam</c>, <c>delete</c>, <c>pending</c>); returns how many changed.</summary>
    public async Task<int> ModerateCommentsAsync(IReadOnlyList<string> ids, string action, ContentActor actor, CancellationToken ct = default)
    {
        Require(actor, ContentPermissions.ModerateComments);
        if (!ids.Any(i => !string.IsNullOrWhiteSpace(i))) throw ContentException.BadRequest("ids is required", "ids");
        var (status, evt) = action switch
        {
            "approve" => (ContentCommentStatuses.Approved, "content.comment.approve"),
            "spam" => (ContentCommentStatuses.Spam, "content.comment.spam"),
            "delete" => (ContentCommentStatuses.Deleted, "content.comment.delete"),
            "pending" => (ContentCommentStatuses.Pending, "content.comment.pending"),
            _ => throw ContentException.BadRequest("action must be approve, spam, delete or pending", "action"),
        };
        var updated = 0;
        var articles = new HashSet<string>();
        foreach (var id in ids.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct())
        {
            var comment = await Store.GetCommentAsync(id, ct);
            if (comment == null || !await Store.SetCommentStatusAsync(id, status, clearReports: status == ContentCommentStatuses.Approved, ct)) continue;
            articles.Add(comment.ArticleId);
            if (status != ContentCommentStatuses.Pending) ResolvePending(comment.Id);
            await AuditAsync(evt, actor, $"comment:{comment.Id}", comment.AuthorName, new() { ["articleId"] = comment.ArticleId });
            updated++;
        }
        foreach (var articleId in articles) await Store.RecountCommentsAsync(articleId, ct);
        return updated;
    }

    /// <summary>
    /// Who calls a public comment route: with the commenter hook only what it answers (null: signed out; a throwing hook is a logged 500, never
    /// anonymous access), else the CLI principal.
    /// </summary>
    public async Task<ContentCaller?> ResolveCallerAsync(HttpContext http, CancellationToken ct)
    {
        if (Options.CommenterHook is not { } hook) return ContentCaller.Of(http.GetQdPrincipal());
        ContentCommenter? commenter;
        try
        {
            commenter = await hook(http, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError("content: the commenter hook failed: {Failure}", QdLogSafe.Failure(ex));
            throw new ContentException(500, "the commenter could not be identified", null, "internal_error");
        }
        if (commenter == null) return null;
        var name = commenter.Name?.Trim() ?? "";
        if (name.Length > 80) name = name[..80].TrimEnd();
        if (string.IsNullOrWhiteSpace(commenter.UserId) || name.Length == 0) throw ContentException.BadRequest("the commenter needs an id and a name", null, "invalid");
        return new ContentCaller(commenter.UserId, name);
    }
}
