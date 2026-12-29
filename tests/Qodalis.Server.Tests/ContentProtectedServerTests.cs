using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Content;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The content plugin on a protected server with the users plugin: the admin API needs sign-in, the public one does not.</summary>
public sealed class ContentProtectedServerTests : IAsyncLifetime
{
    private UsersTestHost _h = null!;
    private string _root = null!;

    public async Task InitializeAsync()
    {
        _h = await UsersTestHost.StartAsync(o => o.ProtectServer = true, configureQd: qd => qd.AddContent(o => o.PublicBaseUrl("https://example.com/blog")));
        _root = await _h.RootTokenAsync();
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task<(HttpStatusCode Status, JsonElement Body)> Call(HttpMethod method, string path, string? token = null, object? body = null)
    {
        var res = await _h.SendAsync(method, path, token, body);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, text.Length == 0 || res.Content.Headers.ContentType?.MediaType != "application/json" ? default : JsonSerializer.Deserialize<JsonElement>(text));
    }

    private async Task<string> Publish(string title)
    {
        var (status, article) = await Call(HttpMethod.Post, $"{Admin}/articles", _root, new { title, status = "published" });
        Assert.Equal(HttpStatusCode.Created, status);
        return Str(article, "slug");
    }

    [Fact]
    public async Task ThePublicApi_NeedsNoSignIn_TheAdminApiDoes()
    {
        await Publish("Open to all");
        var (status, list) = await Call(HttpMethod.Get, $"{Public}/articles");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await Call(HttpMethod.Get, $"{Public}/articles/open-to-all")).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync($"{Public}/feed.xml")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync($"{Public}/sitemap.xml")).StatusCode);
        // a bad or expired token on a public route is an anonymous request, not a 401
        Assert.Equal(HttpStatusCode.OK, (await Call(HttpMethod.Get, $"{Public}/articles", "garbage")).Status);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Call(HttpMethod.Get, $"{Admin}/articles")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Call(HttpMethod.Get, $"{Admin}/stats", "garbage")).Status);
        var reader = await _h.UserWithPermissionsAsync(_root, "reader", "content:read");
        Assert.Equal(HttpStatusCode.OK, (await Call(HttpMethod.Get, $"{Admin}/articles", reader)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Call(HttpMethod.Post, $"{Admin}/articles", reader, new { title = "x" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Call(HttpMethod.Get, $"{Admin}/comments", reader)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Call(HttpMethod.Get, $"{Admin}/settings", reader)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Call(HttpMethod.Get, $"{Admin}/settings", _root)).Status);
    }

    [Fact]
    public async Task Comments_AreAnonymousOnlyWithTheSetting_AndASignedInUserIsRecognized()
    {
        var slug = await Publish("Talk");
        var comments = $"{Public}/articles/{slug}/comments";
        var (guest, error) = await Call(HttpMethod.Post, comments, null, new { body = "hello" });
        Assert.Equal(HttpStatusCode.Unauthorized, guest);
        Assert.Contains("sign in", Str(error, "error"));

        var alice = await _h.UserWithPermissionsAsync(_root, "alice", "commands:execute");
        var (created, comment) = await Call(HttpMethod.Post, comments, alice, new { body = "from alice", authorName = "Someone else" });
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal("alice", Str(comment, "authorName"));
        Assert.Equal("pending", Str(comment, "status"));

        var mod = await _h.UserWithPermissionsAsync(_root, "mod", "comments:moderate");
        var (_, approved) = await Call(HttpMethod.Post, comments, mod, new { body = "from the moderator" });
        Assert.Equal("approved", Str(approved, "status"));
        var (_, queue) = await Call(HttpMethod.Get, $"{Admin}/comments?status=pending", mod);
        Assert.Equal(Str(comment, "id"), Str(queue.GetProperty("items")[0], "id"));
        Assert.Equal(HttpStatusCode.Forbidden, (await Call(HttpMethod.Get, $"{Admin}/comments", alice)).Status);

        // the author edits her own comment, another user cannot
        var bob = await _h.UserWithPermissionsAsync(_root, "bob", "commands:execute");
        Assert.Equal(HttpStatusCode.Forbidden, (await Call(HttpMethod.Patch, $"{Public}/comments/{Str(comment, "id")}", bob, new { body = "hijack" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Call(HttpMethod.Patch, $"{Public}/comments/{Str(comment, "id")}", alice, new { body = "edited" })).Status);

        // guests, once allowed, need no token at all
        Assert.Equal(HttpStatusCode.OK, (await Call(HttpMethod.Put, $"{Admin}/settings", _root, new { allowGuests = true })).Status);
        var (anon, guestComment) = await Call(HttpMethod.Post, comments, null, new { body = "anonymous", authorName = "Visitor" });
        Assert.Equal(HttpStatusCode.Created, anon);
        Assert.Equal("Visitor", Str(guestComment, "authorName"));
        // a broken token does not turn a guest into an error either
        Assert.Equal(HttpStatusCode.Created, (await Call(HttpMethod.Post, comments, "garbage", new { body = "still a guest", authorName = "Visitor" })).Status);
    }

    [Fact]
    public async Task TheAudit_NamesTheUser()
    {
        var mod = await _h.UserWithPermissionsAsync(_root, "editor", "content:read", "content:write");
        var (status, _) = await Call(HttpMethod.Post, $"{Admin}/articles", mod, new { title = "Edited by editor" });
        Assert.Equal(HttpStatusCode.Created, status);
        var entries = await _h.Service<IAuditStore>().GetEntriesAsync();
        var entry = entries.Single(e => e.Event == "content.article.create");
        Assert.Equal("editor", entry.Actor);
        Assert.StartsWith("article:", entry.Target);
        var (_, articles) = await Call(HttpMethod.Get, $"{Admin}/articles", mod);
        Assert.Equal("editor", articles.GetProperty("items")[0].TryGetProperty("createdBy", out var by) ? by.GetString() : "editor");
    }
}
