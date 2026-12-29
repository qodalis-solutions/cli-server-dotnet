using System.Net;
using System.Text.Json;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>Public comments: <c>code</c> on every error (spec 2026-12-16), <c>mine</c> and <c>editableUntil</c> on comments.</summary>
public abstract partial class ContentTests
{
    private static void ExpectError(HttpStatusCode expected, HttpStatusCode status, JsonElement body, string code)
    {
        Assert.Equal(expected, status);
        Assert.Equal(code, Str(body, "code"));
        Assert.True(body.TryGetProperty("error", out _));
    }

    private static Task<(HttpStatusCode Status, JsonElement Body)> Patch(ContentTestHost h, string id, string text, string? user = null) =>
        h.JsonAsync(HttpMethod.Patch, $"{Public}/comments/{id}", new { body = text }, user);

    [Fact]
    public async Task ErrorCodes_OfThePublicRoutes()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        await h.PublishedAsync("Closed", new { commentsMode = "closed" });
        await h.PublishedAsync("Hidden", new { commentsMode = "hidden" });

        var (s, b) = await h.GetAsync($"{Public}/articles/nope");
        ExpectError(HttpStatusCode.NotFound, s, b, "article_not_found");
        (s, b) = await h.GetAsync(Comments("nope"));
        ExpectError(HttpStatusCode.NotFound, s, b, "article_not_found");
        (s, b) = await Say(h, "nope", "x", Alice);
        ExpectError(HttpStatusCode.NotFound, s, b, "article_not_found");
        (s, b) = await h.GetAsync(Comments("hidden"));
        ExpectError(HttpStatusCode.NotFound, s, b, "comments_unavailable");
        (s, b) = await Say(h, "hidden", "x", Alice);
        ExpectError(HttpStatusCode.NotFound, s, b, "comments_unavailable");
        (s, b) = await Say(h, "closed", "x", Alice);
        ExpectError(HttpStatusCode.Forbidden, s, b, "comments_closed");

        // guests off
        (s, b) = await Say(h, "post", "x");
        ExpectError(HttpStatusCode.Unauthorized, s, b, "sign_in_required");
        (s, b) = await Patch(h, "x", "y");
        ExpectError(HttpStatusCode.Unauthorized, s, b, "sign_in_required");
        (s, b) = await h.PostAsync($"{Public}/comments/x/report", new { reason = "r" });
        ExpectError(HttpStatusCode.NotFound, s, b, "comment_not_found");

        await Settings(h, new { autoApproveUsers = true, editWindowMinutes = 15 });
        (s, b) = await Say(h, "post", "  ", Alice);
        ExpectError(HttpStatusCode.BadRequest, s, b, "comment_body_invalid");
        Assert.Equal("body", Str(b, "field"));
        (s, b) = await Say(h, "post", new string('x', 5001), Alice);
        ExpectError(HttpStatusCode.BadRequest, s, b, "comment_body_invalid");
        (s, b) = await Say(h, "post", "x", Alice, new { parentId = "missing" });
        ExpectError(HttpStatusCode.BadRequest, s, b, "parent_invalid");

        var id = Str((await Say(h, "post", "mine", Alice)).Body, "id");
        (s, b) = await h.PostAsync($"{Public}/comments/{id}/report", new { reason = "r" });
        ExpectError(HttpStatusCode.Unauthorized, s, b, "sign_in_required");
        (s, b) = await h.PostAsync($"{Public}/comments/{id}/report", new { reason = "" }, Bob);
        ExpectError(HttpStatusCode.BadRequest, s, b, "report_reason_invalid");
        (s, b) = await h.PostAsync($"{Public}/comments/{id}/report", new { reason = new string('x', 501) }, Bob);
        ExpectError(HttpStatusCode.BadRequest, s, b, "report_reason_invalid");

        (s, b) = await Patch(h, "missing", "y", Alice);
        ExpectError(HttpStatusCode.NotFound, s, b, "comment_not_found");
        (s, b) = await Patch(h, id, "y", Bob);
        ExpectError(HttpStatusCode.Forbidden, s, b, "not_comment_author");
        (s, b) = await Patch(h, id, " ", Alice);
        ExpectError(HttpStatusCode.BadRequest, s, b, "comment_body_invalid");
        h.Time.Advance(TimeSpan.FromMinutes(16));
        (s, b) = await Patch(h, id, "late", Alice);
        ExpectError(HttpStatusCode.Forbidden, s, b, "edit_window_over");
    }

    [Fact]
    public async Task ErrorCodes_OfTheGuestFieldsAndTheRateLimits()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        await Settings(h, new { allowGuests = true, guestRateLimitPerHour = 1 });
        var (s, b) = await Say(h, "post", "x");
        ExpectError(HttpStatusCode.BadRequest, s, b, "author_name_invalid");
        (s, b) = await Say(h, "post", "x", null, new { authorName = "G", authorEmail = "nope" });
        ExpectError(HttpStatusCode.BadRequest, s, b, "author_email_invalid");
        Assert.Equal(HttpStatusCode.Created, (await Say(h, "post", "ok", null, new { authorName = "G" })).Status);
        (s, b) = await Say(h, "post", "again", null, new { authorName = "G" });
        ExpectError(HttpStatusCode.TooManyRequests, s, b, "comment_rate_limited");

        await Settings(h, new { autoApproveUsers = true });
        var id = Str((await Say(h, "post", "target", Alice)).Body, "id");
        Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Post, $"{Public}/comments/{id}/report", new { reason = "r" })).StatusCode);
        (s, b) = await h.PostAsync($"{Public}/comments/{id}/report", new { reason = "r2" });
        ExpectError(HttpStatusCode.TooManyRequests, s, b, "report_rate_limited");
    }

    [Fact]
    public async Task ErrorCodes_OfTheAdminApi_AreInvalidOrTheStatusDefault()
    {
        await using var h = await StartAsync();
        var (s, b) = await h.GetAsync($"{Admin}/comments?status=bogus");
        ExpectError(HttpStatusCode.BadRequest, s, b, "invalid");
        (s, b) = await h.GetAsync($"{Admin}/articles/nope");
        ExpectError(HttpStatusCode.NotFound, s, b, "not_found");
    }

    [Fact]
    public async Task Comments_CarryMineAndEditableUntil()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        await Settings(h, new { autoApproveUsers = true, allowGuests = true, editWindowMinutes = 15 });
        var (created, comment) = await Say(h, "post", "hello", Alice);
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.True(comment.GetProperty("mine").GetBoolean());
        var until = comment.GetProperty("editableUntil").GetDateTimeOffset();
        Assert.Equal(h.Time.GetUtcNow().AddMinutes(15), until);
        Assert.False(comment.TryGetProperty("authorUserId", out _));

        JsonElement Item(JsonElement body) => Assert.Single(body.GetProperty("items").EnumerateArray());
        var own = Item((await h.GetAsync(Comments("post"), Alice)).Body);
        Assert.True(own.GetProperty("mine").GetBoolean());
        Assert.Equal(until, own.GetProperty("editableUntil").GetDateTimeOffset());

        var other = Item((await h.GetAsync(Comments("post"), Bob)).Body);
        Assert.False(other.GetProperty("mine").GetBoolean());
        Assert.Equal(JsonValueKind.Null, other.GetProperty("editableUntil").ValueKind);
        var guest = Item((await h.GetAsync(Comments("post"))).Body);
        Assert.False(guest.GetProperty("mine").GetBoolean());
        Assert.Equal(JsonValueKind.Null, guest.GetProperty("editableUntil").ValueKind);

        // a guest's own comment is never "mine"; the PATCH answer carries the fields too
        var (_, guestComment) = await Say(h, "post", "from a guest", null, new { authorName = "G" });
        Assert.False(guestComment.GetProperty("mine").GetBoolean());
        Assert.Equal(JsonValueKind.Null, guestComment.GetProperty("editableUntil").ValueKind);
        h.Time.Advance(TimeSpan.FromMinutes(20));
        var past = Item((await h.GetAsync(Comments("post"), Alice)).Body);
        Assert.Equal(until, past.GetProperty("editableUntil").GetDateTimeOffset());

        await Settings(h, new { editWindowMinutes = 30 });
        var fresh = Str((await Say(h, "post", "second", Alice)).Body, "id");
        var (edited, patched) = await Patch(h, fresh, "changed", Alice);
        Assert.Equal(HttpStatusCode.OK, edited);
        Assert.True(patched.GetProperty("mine").GetBoolean());
        Assert.Equal(h.Time.GetUtcNow().AddMinutes(30), patched.GetProperty("editableUntil").GetDateTimeOffset());

        await Settings(h, new { editWindowMinutes = 0 });
        var (_, off) = await Say(h, "post", "no editing", Alice);
        Assert.True(off.GetProperty("mine").GetBoolean());
        Assert.Equal(JsonValueKind.Null, off.GetProperty("editableUntil").ValueKind);
    }
}
