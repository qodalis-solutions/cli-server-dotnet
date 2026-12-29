using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Notifications;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>Comments: who may comment, how they are moderated, limits, edits, reports, counts and the moderator notification.</summary>
public abstract partial class ContentTests
{
    private const string Alice = "alice;commands:execute";
    private const string Bob = "bob;commands:execute";
    private const string Moderator = "mod;comments:moderate";

    private static string Comments(string slug) => $"{Public}/articles/{slug}/comments";

    private static async Task<JsonElement> Settings(ContentTestHost h, object changes)
    {
        var (status, body) = await h.PutAsync($"{Admin}/settings", changes);
        Assert.Equal(HttpStatusCode.OK, status);
        return body;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Say(ContentTestHost h, string slug, string text, string? user = null, object? more = null)
    {
        var body = new Dictionary<string, object?> { ["body"] = text };
        if (more != null) foreach (var p in more.GetType().GetProperties()) body[p.Name] = p.GetValue(more);
        return await h.PostAsync(Comments(slug), body, user);
    }

    private static async Task<List<string>> Approved(ContentTestHost h, string slug) =>
        [.. (await h.GetAsync(Comments(slug))).Body.GetProperty("items").EnumerateArray().Select(c => Str(c, "body"))];

    private static async Task<int> CountOf(ContentTestHost h, string slug) =>
        (await h.GetAsync($"{Public}/articles/{slug}")).Body.GetProperty("commentCount").GetInt32();

    [Fact]
    public async Task ACommentDropsTheCachedPublicAnswers_SoTheCountIsNotStale()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        await Settings(h, new { allowGuests = true, requireApproval = false });
        Assert.Equal(0, await CountOf(h, "post"));
        Assert.Equal(0, await CountOf(h, "post")); // now a hit
        await h.PostAsync(Comments("post"), new Dictionary<string, object?> { ["body"] = "hi", ["authorName"] = "Ann", ["authorEmail"] = "a@example.com" }, Moderator);
        Assert.Equal(1, await CountOf(h, "post"));
    }

    [Fact]
    public async Task Guests_NeedTheSetting_AndAreHeldForModeration()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        var (denied, error) = await Say(h, "post", "hello");
        Assert.Equal(HttpStatusCode.Unauthorized, denied);
        Assert.Contains("sign in", Str(error, "error"));

        await Settings(h, new { allowGuests = true });
        var (noName, missing) = await Say(h, "post", "hello");
        Assert.Equal(HttpStatusCode.BadRequest, noName);
        Assert.Equal("authorName", Str(missing, "field"));
        Assert.Equal("authorEmail", Str((await Say(h, "post", "hello", null, new { authorName = "Guest", authorEmail = "not-an-email" })).Body, "field"));
        Assert.Equal("body", Str((await Say(h, "post", "  ", null, new { authorName = "Guest" })).Body, "field"));
        Assert.Equal("body", Str((await Say(h, "post", new string('x', 5001), null, new { authorName = "Guest" })).Body, "field"));

        var (created, comment) = await Say(h, "post", "A <b>guest</b> comment", null, new { authorName = "Guest", authorEmail = "g@example.com" });
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal("pending", Str(comment, "status"));
        Assert.Equal("Guest", Str(comment, "authorName"));
        Assert.Equal("A <b>guest</b> comment", Str(comment, "body"));
        Assert.False(comment.TryGetProperty("authorEmail", out _));
        Assert.False(comment.TryGetProperty("ip", out _));
        Assert.Empty(await Approved(h, "post"));
        Assert.Equal(0, await CountOf(h, "post"));
        var (_, queue) = await h.GetAsync($"{Admin}/comments?status=pending");
        var item = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal("Post", Str(item, "articleTitle"));
        Assert.Equal("g@example.com", Str(item, "authorEmail"));
        Assert.False(item.TryGetProperty("ip", out _));
    }

    [Fact]
    public async Task SignedInUsers_AreApprovedWhenTrusted_OtherwisePending()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        var (_, plain) = await Say(h, "post", "first", Alice);
        Assert.Equal("pending", Str(plain, "status"));
        Assert.Equal("alice", Str(plain, "authorName"));
        var (_, byMod) = await Say(h, "post", "from a moderator", Moderator);
        Assert.Equal("approved", Str(byMod, "status"));
        Assert.Equal(["from a moderator"], await Approved(h, "post"));
        Assert.Equal(1, await CountOf(h, "post"));

        await Settings(h, new { autoApproveUsers = true });
        Assert.Equal("approved", Str((await Say(h, "post", "second", Alice)).Body, "status"));
        Assert.Equal(2, await CountOf(h, "post"));
        // the signed-in name wins over a name in the body
        Assert.Equal("bob", Str((await Say(h, "post", "third", Bob, new { authorName = "Mallory" })).Body, "authorName"));
    }

    [Fact]
    public async Task TheWordFilter_AndTheLinkLimit_HoldCommentsBack()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        await Settings(h, new { autoApproveUsers = true, wordFilter = new[] { "Viagra", "casino" }, maxLinks = 2 });
        Assert.Equal("pending", Str((await Say(h, "post", "buy VIAGRA now", Alice)).Body, "status"));
        Assert.Equal("pending", Str((await Say(h, "post", "the Casino.", Alice)).Body, "status"));
        Assert.Equal("approved", Str((await Say(h, "post", "a casinos-free zone, no match inside words: discasino", Alice)).Body, "status"));
        Assert.Equal("approved", Str((await Say(h, "post", "two links https://a.example and www.b.example are fine", Alice)).Body, "status"));
        Assert.Equal("pending", Str((await Say(h, "post", "three: http://a.example https://b.example www.c.example", Alice)).Body, "status"));
        Assert.Equal("approved", Str((await Say(h, "post", "one link https://www.example.com/path counts once", Alice)).Body, "status"));
        await Settings(h, new { maxLinks = 0 });
        Assert.Equal("pending", Str((await Say(h, "post", "see https://a.example", Alice)).Body, "status"));
        var settings = (await h.GetAsync($"{Admin}/settings")).Body;
        Assert.Equal(["Viagra", "casino"], Strings(settings.GetProperty("wordFilter")));
    }

    [Fact]
    public async Task AFilledHoneypot_IsAnsweredLikeAComment_ButStoredAsSpam()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        await Settings(h, new { allowGuests = true });
        var (status, comment) = await Say(h, "post", "buy now", null, new { authorName = "Bot", website = "http://spam.example" });
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("pending", Str(comment, "status"));
        var (_, spam) = await h.GetAsync($"{Admin}/comments?status=spam");
        Assert.Equal("buy now", Str(spam.GetProperty("items")[0], "body"));
        Assert.Equal(0, (await h.GetAsync($"{Admin}/comments?status=pending")).Body.GetProperty("total").GetInt32());
        Assert.Equal(0, await CountOf(h, "post"));
    }

    [Fact]
    public async Task GuestsAreRateLimited_PerHour()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        await Settings(h, new { allowGuests = true, guestRateLimitPerHour = 2 });
        Assert.Equal(HttpStatusCode.Created, (await Say(h, "post", "one", null, new { authorName = "G" })).Status);
        Assert.Equal(HttpStatusCode.Created, (await Say(h, "post", "two", null, new { authorName = "G" })).Status);
        var (limited, body) = await Say(h, "post", "three", null, new { authorName = "G" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited);
        Assert.Contains("too many", Str(body, "error"));
        // signed-in users are not limited; the window moves on
        Assert.Equal(HttpStatusCode.Created, (await Say(h, "post", "four", Alice)).Status);
        h.Time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(HttpStatusCode.Created, (await Say(h, "post", "five", null, new { authorName = "G" })).Status);
    }

    [Fact]
    public async Task RepliesGoOneLevelDeep_AndStayInTheirArticle()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        await h.PublishedAsync("Other");
        var parent = Str((await Say(h, "post", "parent", Moderator)).Body, "id");
        var (replied, reply) = await Say(h, "post", "reply", Moderator, new { parentId = parent });
        Assert.Equal(HttpStatusCode.Created, replied);
        Assert.Equal(parent, Str(reply, "parentId"));
        var (deeper, error) = await Say(h, "post", "deeper", Moderator, new { parentId = Str(reply, "id") });
        Assert.Equal(HttpStatusCode.BadRequest, deeper);
        Assert.Equal("parentId", Str(error, "field"));
        Assert.Equal(HttpStatusCode.BadRequest, (await Say(h, "other", "elsewhere", Moderator, new { parentId = parent })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Say(h, "post", "ghost", Moderator, new { parentId = "nope" })).Status);
        Assert.Equal(["parent", "reply"], await Approved(h, "post"));
        Assert.Equal(2, (await h.GetAsync(Comments("post"))).Body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task TheAuthor_EditsAndDeletes_WithinTheWindow()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        await Settings(h, new { autoApproveUsers = true, editWindowMinutes = 15 });
        var comment = Str((await Say(h, "post", "typo", Alice)).Body, "id");
        var (denied, _) = await h.JsonAsync(HttpMethod.Patch, $"{Public}/comments/{comment}", new { body = "x" }, Bob);
        Assert.Equal(HttpStatusCode.Forbidden, denied);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.JsonAsync(HttpMethod.Patch, $"{Public}/comments/{comment}", new { body = "x" })).Status);

        h.Time.Advance(TimeSpan.FromMinutes(10));
        var (edited, body) = await h.JsonAsync(HttpMethod.Patch, $"{Public}/comments/{comment}", new { body = "fixed" }, Alice);
        Assert.Equal(HttpStatusCode.OK, edited);
        Assert.Equal("fixed", Str(body, "body"));
        Assert.Equal(h.Time.GetUtcNow(), body.GetProperty("editedAt").GetDateTimeOffset());
        Assert.Equal(["fixed"], await Approved(h, "post"));
        Assert.Equal("body", Str((await h.JsonAsync(HttpMethod.Patch, $"{Public}/comments/{comment}", new { body = "" }, Alice)).Body, "field"));

        // an edit that trips the filter goes back to moderation
        await Settings(h, new { wordFilter = new[] { "forbidden" } });
        Assert.Equal("pending", Str((await h.JsonAsync(HttpMethod.Patch, $"{Public}/comments/{comment}", new { body = "now forbidden" }, Alice)).Body, "status"));
        Assert.Equal(0, await CountOf(h, "post"));

        h.Time.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(HttpStatusCode.Forbidden, (await h.JsonAsync(HttpMethod.Patch, $"{Public}/comments/{comment}", new { body = "late" }, Alice)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.JsonAsync(HttpMethod.Delete, $"{Public}/comments/{comment}", null, Alice)).Status);

        var second = Str((await Say(h, "post", "to delete", Alice)).Body, "id");
        Assert.Equal(1, await CountOf(h, "post"));
        Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Delete, $"{Public}/comments/{second}", user: Alice)).StatusCode);
        Assert.Equal(0, await CountOf(h, "post"));
        // kept as deleted for the counts and the audit; gone for everybody
        Assert.Equal("deleted", Str((await h.GetAsync($"{Admin}/comments?status=deleted")).Body.GetProperty("items")[0], "status"));
        Assert.Equal(HttpStatusCode.NotFound, (await h.JsonAsync(HttpMethod.Patch, $"{Public}/comments/{second}", new { body = "x" }, Alice)).Status);
    }

    [Fact]
    public async Task Reports_ReturnACommentToPending_AtTheThreshold()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        var comment = Str((await Say(h, "post", "rude", Moderator)).Body, "id");
        Assert.Equal(1, await CountOf(h, "post"));
        Assert.Equal("reason", Str((await h.PostAsync($"{Public}/comments/{comment}/report", new { reason = "" }, Alice)).Body, "field"));
        // three different reporters
        for (var i = 1; i <= 2; i++)
            Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Post, $"{Public}/comments/{comment}/report", new { reason = $"report {i}" }, $"reporter{i};commands:execute")).StatusCode);
        Assert.Equal(1, await CountOf(h, "post"));
        Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Post, $"{Public}/comments/{comment}/report", new { reason = "report 3" }, "reporter3;commands:execute")).StatusCode);

        Assert.Equal(0, await CountOf(h, "post"));
        Assert.Empty(await Approved(h, "post"));
        var (_, queue) = await h.GetAsync($"{Admin}/comments?status=pending");
        var item = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal(3, item.GetProperty("reportCount").GetInt32());
        Assert.Equal(["report 1", "report 2", "report 3"], item.GetProperty("reports").EnumerateArray().Select(r => Str(r, "reason")).ToList());
        // a pending comment can no longer be reported by others; approving resets its reports
        Assert.Equal(HttpStatusCode.NotFound, (await h.PostAsync($"{Public}/comments/{comment}/report", new { reason = "again" })).Status);
        await h.PostAsync($"{Admin}/comments/bulk", new { ids = new[] { comment }, action = "approve" });
        Assert.Equal(0, (await h.GetAsync($"{Admin}/comments?status=approved")).Body.GetProperty("items")[0].GetProperty("reportCount").GetInt32());
        Assert.Equal(1, await CountOf(h, "post"));
        await Settings(h, new { reportThreshold = 1 });
        await h.SendAsync(HttpMethod.Post, $"{Public}/comments/{comment}/report", new { reason = "now it is one" }, "reporter4;commands:execute");
        Assert.Equal(0, await CountOf(h, "post"));
    }

    [Fact]
    public async Task CommentsMode_ClosesOrHidesTheComments_AndOnlyPublishedArticlesTakeThem()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Open", new { commentsMode = "open" });
        await h.PublishedAsync("Closed", new { commentsMode = "closed" });
        await h.PublishedAsync("Hidden", new { commentsMode = "hidden" });
        await h.CreateAsync(new { title = "Draft" });
        await Say(h, "open", "kept", Moderator);

        Assert.Equal(HttpStatusCode.Forbidden, (await Say(h, "closed", "no", Moderator)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(Comments("closed"))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Say(h, "hidden", "no", Moderator)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync(Comments("hidden"))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Say(h, "draft", "no", Moderator)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync(Comments("draft"))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Say(h, "missing", "no", Moderator)).Status);
        Assert.Equal("closed", Str((await h.GetAsync($"{Public}/articles/closed")).Body, "commentsMode"));

        // the default mode comes from the settings
        await Settings(h, new { defaultCommentsMode = "closed" });
        Assert.Equal("closed", Str(await h.CreateAsync(new { title = "New" }), "commentsMode"));
        Assert.Equal("defaultCommentsMode", Str((await h.PutAsync($"{Admin}/settings", new { defaultCommentsMode = "nope" })).Body, "field"));
    }

    [Fact]
    public async Task ModeratorsApproveMarkSpamAndDelete_InBulk_AndTheCountFollows()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        var ids = new List<string>();
        for (var i = 1; i <= 4; i++) ids.Add(Str((await Say(h, "post", $"c{i}", Alice)).Body, "id"));
        Assert.Equal(4, (await h.GetAsync($"{Admin}/comments?status=pending")).Body.GetProperty("total").GetInt32());
        Assert.Equal(4, (await h.GetAsync($"{Admin}/stats")).Body.GetProperty("pendingComments").GetInt32());

        Assert.Equal(2, (await h.PostAsync($"{Admin}/comments/bulk", new { ids = ids.Take(2).Append("missing"), action = "approve" })).Body.GetProperty("updated").GetInt32());
        Assert.Equal(2, await CountOf(h, "post"));
        Assert.Equal(1, (await h.PostAsync($"{Admin}/comments/bulk", new { ids = new[] { ids[2] }, action = "spam" })).Body.GetProperty("updated").GetInt32());
        Assert.Equal(1, (await h.PostAsync($"{Admin}/comments/bulk", new { ids = new[] { ids[0] }, action = "delete" })).Body.GetProperty("updated").GetInt32());
        Assert.Equal(0, (await h.PostAsync($"{Admin}/comments/bulk", new { ids = new[] { ids[0] }, action = "delete" })).Body.GetProperty("updated").GetInt32());
        Assert.Equal(1, await CountOf(h, "post"));
        Assert.Equal(["c2"], await Approved(h, "post"));
        Assert.Equal(1, (await h.PostAsync($"{Admin}/comments/bulk", new { ids = new[] { ids[1] }, action = "pending" })).Body.GetProperty("updated").GetInt32());
        Assert.Equal(0, await CountOf(h, "post"));
        Assert.Equal("action", Str((await h.PostAsync($"{Admin}/comments/bulk", new { ids, action = "boom" })).Body, "field"));
        Assert.Equal("status", Str((await h.GetAsync($"{Admin}/comments?status=weird")).Body, "field"));
        Assert.Equal(ids[3], Str((await h.GetAsync($"{Admin}/comments?articleId={Str((await h.GetAsync($"{Public}/articles/post")).Body, "id")}&status=pending&size=1")).Body.GetProperty("items")[0], "id"));
    }

    [Fact]
    public async Task APendingComment_NotifiesTheModerators_UntilItIsDecided()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        var notifications = h.Host.Services.GetRequiredService<IQdNotifications>();
        var id = Str((await Say(h, "post", "please review", Alice)).Body, "id");
        var notification = notifications.Get($"content.comment.pending:{id}");
        Assert.NotNull(notification);
        Assert.NotNull(notification);
        Assert.Equal("content.comment.pending", notification!.Kind);
        Assert.Equal("comments:moderate", notification.RequiredPermission);
        Assert.Contains("please review", notification.Message);

        await h.PostAsync($"{Admin}/comments/bulk", new { ids = new[] { id }, action = "approve" });
        Assert.Null(notifications.Get($"content.comment.pending:{id}"));
        // an approved comment does not notify
        var approved = Str((await Say(h, "post", "from a moderator", Moderator)).Body, "id");
        Assert.Null(notifications.Get($"content.comment.pending:{approved}"));
    }

    [Fact]
    public async Task DeletingAnArticle_RemovesItsComments()
    {
        await using var h = await StartAsync();
        var article = await h.PublishedAsync("Post");
        await Say(h, "post", "gone soon", Moderator);
        await h.SendAsync(HttpMethod.Delete, $"{Admin}/articles/{Str(article, "id")}");
        Assert.Equal(0, (await h.GetAsync($"{Admin}/comments")).Body.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task TheSettings_AreValidated_AndKept()
    {
        await using var h = await StartAsync();
        var defaults = (await h.GetAsync($"{Admin}/settings")).Body;
        Assert.False(defaults.GetProperty("allowGuests").GetBoolean());
        Assert.False(defaults.GetProperty("autoApproveUsers").GetBoolean());
        Assert.Equal(2, defaults.GetProperty("maxLinks").GetInt32());
        Assert.Equal(5, defaults.GetProperty("guestRateLimitPerHour").GetInt32());
        Assert.Equal(15, defaults.GetProperty("editWindowMinutes").GetInt32());
        Assert.Equal(3, defaults.GetProperty("reportThreshold").GetInt32());
        Assert.Equal("open", Str(defaults, "defaultCommentsMode"));
        Assert.Empty(defaults.GetProperty("wordFilter").EnumerateArray());
        Assert.False(defaults.TryGetProperty("ipSalt", out _));

        var changed = await Settings(h, new { maxLinks = 7, wordFilter = new[] { " a ", "a", "b" } });
        Assert.Equal(7, changed.GetProperty("maxLinks").GetInt32());
        Assert.Equal(["a", "b"], Strings(changed.GetProperty("wordFilter")));
        Assert.Equal(5, changed.GetProperty("guestRateLimitPerHour").GetInt32());
        Assert.Equal("maxLinks", Str((await h.PutAsync($"{Admin}/settings", new { maxLinks = -1 })).Body, "field"));
        Assert.Equal("allowGuests", Str((await h.PutAsync($"{Admin}/settings", new { allowGuests = "yes" })).Body, "field"));
        Assert.Equal(7, (await h.GetAsync($"{Admin}/settings")).Body.GetProperty("maxLinks").GetInt32());
    }
}
