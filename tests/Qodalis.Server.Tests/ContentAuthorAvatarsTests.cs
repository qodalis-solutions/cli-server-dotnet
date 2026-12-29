using System.Net;
using System.Text.Json;
using Qodalis.Server.Plugin.Content;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The author avatars hook: comments carry the author's picture, resolved once per list.</summary>
public abstract partial class ContentTests
{
    private static ContentOptions CommenterHeader(ContentOptions o) => o.Commenter((http, _) =>
    {
        var header = http.Request.Headers["X-Commenter"].ToString();
        if (header.Length == 0) return ValueTask.FromResult<ContentCommenter?>(null);
        var parts = header.Split(';');
        return ValueTask.FromResult<ContentCommenter?>(new ContentCommenter(parts[0], parts[1]));
    });

    private static string? AvatarOfAuthor(JsonElement list, string author) =>
        list.GetProperty("items").EnumerateArray().First(c => Str(c, "authorName") == author).GetProperty("authorAvatarUrl").GetString();

    [Fact]
    public async Task AuthorAvatars_AreOnPublicAdminAndPostedComments_GuestsNull_OneCallPerList()
    {
        var calls = new List<string[]>();
        await using var h = await StartAsync(options: o =>
        {
            CommenterHeader(o);
            o.AuthorAvatars((ids, _) =>
            {
                calls.Add([.. ids.OrderBy(i => i)]);
                return ValueTask.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?> { ["u1"] = "/avatars/u1.png", ["u2"] = null });
            });
        });
        await h.PublishedAsync("Pics");
        await Settings(h, new { autoApproveUsers = true, allowGuests = true });

        var (created, posted, _) = await AsCommenter(h, HttpMethod.Post, Comments("pics"), new { body = "one" }, "u1;Ann");
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal("/avatars/u1.png", Str(posted, "authorAvatarUrl"));
        await AsCommenter(h, HttpMethod.Post, Comments("pics"), new { body = "two" }, "u1;Ann");
        await AsCommenter(h, HttpMethod.Post, Comments("pics"), new { body = "three" }, "u2;Bob");
        var (_, guest, _) = await AsCommenter(h, HttpMethod.Post, Comments("pics"), new { body = "four", authorName = "Gus" }, null);
        Assert.Equal(JsonValueKind.Null, guest.GetProperty("authorAvatarUrl").ValueKind);

        calls.Clear();
        var (_, list, _) = await AsCommenter(h, HttpMethod.Get, Comments("pics"), null, null);
        Assert.Equal("/avatars/u1.png", AvatarOfAuthor(list, "Ann"));
        Assert.Null(AvatarOfAuthor(list, "Bob"));
        Assert.Equal(["u1", "u2"], Assert.Single(calls));

        calls.Clear();
        var admin = (await h.GetAsync($"{Admin}/comments")).Body;
        Assert.Equal("/avatars/u1.png", AvatarOfAuthor(admin, "Ann"));
        Assert.Null(AvatarOfAuthor(admin, "Gus"));
        Assert.Single(calls);
    }

    [Fact]
    public async Task AuthorAvatars_IsNotCalled_WhenThePageHasNoAuthorIds()
    {
        var calls = 0;
        await using var h = await StartAsync(options: o => o.AuthorAvatars((_, _) =>
        {
            calls++;
            return ValueTask.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?>());
        }));
        await h.PublishedAsync("Pics");
        await Settings(h, new { allowGuests = true });
        await h.PostAsync(Comments("pics"), new { body = "guest", authorName = "Gus" });
        var admin = (await h.GetAsync($"{Admin}/comments")).Body;
        Assert.Null(AvatarOfAuthor(admin, "Gus"));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task AuthorAvatars_AThrowingHook_AnswersOkWithNulls()
    {
        await using var h = await StartAsync(options: o =>
        {
            CommenterHeader(o);
            o.AuthorAvatars((_, _) => throw new InvalidOperationException("avatar service down"));
        });
        await h.PublishedAsync("Pics");
        await Settings(h, new { autoApproveUsers = true });
        var (created, posted, _) = await AsCommenter(h, HttpMethod.Post, Comments("pics"), new { body = "hi" }, "u1;Ann");
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal(JsonValueKind.Null, posted.GetProperty("authorAvatarUrl").ValueKind);
        var (status, list, _) = await AsCommenter(h, HttpMethod.Get, Comments("pics"), null, null);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null(AvatarOfAuthor(list, "Ann"));
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Admin}/comments")).Status);
    }

    [Fact]
    public async Task AuthorAvatars_WithoutAHook_AnswersNull()
    {
        await using var h = await StartAsync(options: o => CommenterHeader(o));
        await h.PublishedAsync("Pics");
        await Settings(h, new { autoApproveUsers = true });
        await AsCommenter(h, HttpMethod.Post, Comments("pics"), new { body = "hi" }, "u1;Ann");
        var (_, list, _) = await AsCommenter(h, HttpMethod.Get, Comments("pics"), null, null);
        Assert.Null(AvatarOfAuthor(list, "Ann"));
        Assert.Null(AvatarOfAuthor((await h.GetAsync($"{Admin}/comments")).Body, "Ann"));
    }
}
