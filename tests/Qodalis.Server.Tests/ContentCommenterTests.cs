using System.Net;
using Qodalis.Server.Plugin.Content;
using System.Text.Json;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The commenter hook: the host says who comments on the public comment routes.</summary>
public abstract partial class ContentTests
{
    // X-Commenter: "id;name" (no header: signed out; "boom": the hook throws; "id;": an empty name)
    private Task<ContentTestHost> StartWithCommenterAsync() => StartAsync(options: o => o.Commenter((http, _) =>
    {
        var header = http.Request.Headers["X-Commenter"].ToString();
        if (header.Length == 0) return ValueTask.FromResult<ContentCommenter?>(null);
        if (header == "boom") throw new InvalidOperationException("hook failed");
        var parts = header.Split(';');
        return ValueTask.FromResult<ContentCommenter?>(new ContentCommenter(parts[0], parts.Length > 1 ? parts[1] : ""));
    }));

    private static async Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)> AsCommenter(ContentTestHost h, HttpMethod method, string path, object? body, string? commenter, string? qdUser = null)
    {
        var response = await h.SendAsync(method, path, body, qdUser, r => { if (commenter != null) r.Headers.Add("X-Commenter", commenter); });
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text), response);
    }

    [Fact]
    public async Task Commenter_PostsEditsAndDeletes_OwnComments()
    {
        await using var h = await StartWithCommenterAsync();
        await h.PublishedAsync("Post");
        await Settings(h, new { autoApproveUsers = true, editWindowMinutes = 15 });

        var longName = new string('n', 100);
        var (created, comment, _) = await AsCommenter(h, HttpMethod.Post, Comments("post"), new { body = "hi" }, $"u1;  {longName}  ");
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal(new string('n', 80), Str(comment, "authorName"));
        Assert.True(comment.GetProperty("mine").GetBoolean());
        Assert.Equal("approved", Str(comment, "status"));
        var id = Str(comment, "id");

        var (_, mine, listResponse) = await AsCommenter(h, HttpMethod.Get, Comments("post"), null, "u1;Ann");
        Assert.True(mine.GetProperty("items")[0].GetProperty("mine").GetBoolean());
        Assert.True(listResponse.Headers.CacheControl!.Private && listResponse.Headers.CacheControl.NoStore);
        var (_, other, _) = await AsCommenter(h, HttpMethod.Get, Comments("post"), null, "u2;Ben");
        Assert.False(other.GetProperty("items")[0].GetProperty("mine").GetBoolean());
        var (_, anon, anonResponse) = await AsCommenter(h, HttpMethod.Get, Comments("post"), null, null);
        Assert.False(anon.GetProperty("items")[0].GetProperty("mine").GetBoolean());
        Assert.Contains("public", anonResponse.Headers.CacheControl!.ToString());

        var patch = $"{Public}/comments/{id}";
        var (denied, deniedBody, _) = await AsCommenter(h, HttpMethod.Patch, patch, new { body = "x" }, "u2;Ben");
        Assert.Equal(HttpStatusCode.Forbidden, denied);
        Assert.Equal("not_comment_author", Str(deniedBody, "code"));
        Assert.Equal(HttpStatusCode.OK, (await AsCommenter(h, HttpMethod.Patch, patch, new { body = "fixed" }, "u1;Ann")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await AsCommenter(h, HttpMethod.Delete, patch, null, "u2;Ben")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await AsCommenter(h, HttpMethod.Delete, patch, null, "u1;Ann")).Status);
    }

    [Fact]
    public async Task Commenter_SignedOut_FollowsTheGuestRules_AndTheQdPrincipalIsIgnored()
    {
        await using var h = await StartWithCommenterAsync();
        await h.PublishedAsync("Post");
        var (status, error, _) = await AsCommenter(h, HttpMethod.Post, Comments("post"), new { body = "hi" }, null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("sign_in_required", Str(error, "code"));
        // a CLI user is signed out on these routes when the hook says nobody
        Assert.Equal(HttpStatusCode.Unauthorized, (await AsCommenter(h, HttpMethod.Post, Comments("post"), new { body = "hi" }, null, Alice)).Status);
        // with the hook, a CLI moderator is not trusted: the comment waits, the author name comes from the hook
        var (created, comment, _) = await AsCommenter(h, HttpMethod.Post, Comments("post"), new { body = "hi" }, "u1;Ann", Moderator);
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal("pending", Str(comment, "status"));
        Assert.Equal("Ann", Str(comment, "authorName"));
    }

    [Fact]
    public async Task Commenter_ReportsAreDeduplicatedPerHookUser()
    {
        await using var h = await StartWithCommenterAsync();
        await h.PublishedAsync("Post");
        await Settings(h, new { autoApproveUsers = true, reportThreshold = 2 });
        var id = Str((await AsCommenter(h, HttpMethod.Post, Comments("post"), new { body = "hi" }, "u1;Ann")).Body, "id");
        var report = $"{Public}/comments/{id}/report";
        Assert.Equal(HttpStatusCode.NoContent, (await AsCommenter(h, HttpMethod.Post, report, new { reason = "rude" }, "u2;Ben")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await AsCommenter(h, HttpMethod.Post, report, new { reason = "rude" }, "u2;Ben")).Status);
        Assert.Equal(["hi"], await Approved(h, "post"));
        Assert.Equal(HttpStatusCode.NoContent, (await AsCommenter(h, HttpMethod.Post, report, new { reason = "rude" }, "u3;Cy")).Status);
        Assert.Empty(await Approved(h, "post"));
    }

    [Fact]
    public async Task Commenter_HookThrows_Is500_AndAnEmptyNameIs400()
    {
        await using var h = await StartWithCommenterAsync();
        await h.PublishedAsync("Post");
        await Settings(h, new { allowGuests = true });
        var (status, error, _) = await AsCommenter(h, HttpMethod.Post, Comments("post"), new { body = "hi", authorName = "Guest" }, "boom");
        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.Equal("internal_error", Str(error, "code"));
        Assert.Equal(HttpStatusCode.InternalServerError, (await AsCommenter(h, HttpMethod.Get, Comments("post"), null, "boom")).Status);
        var (empty, emptyBody, _) = await AsCommenter(h, HttpMethod.Post, Comments("post"), new { body = "hi" }, "u1;  ");
        Assert.Equal(HttpStatusCode.BadRequest, empty);
        Assert.Equal("invalid", Str(emptyBody, "code"));
    }
}
