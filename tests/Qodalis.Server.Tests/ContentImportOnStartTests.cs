using Qodalis.Server.Plugin.Content;
using static Qodalis.Server.Tests.ContentTestHost;

namespace Qodalis.Server.Tests;

/// <summary>Import on start (jobs with run-on-start, or the timer's first tick at once) and <c>Vary</c> on the public comment list.</summary>
public abstract partial class ContentTests
{
    private static async Task<int> WaitForArticlesAsync(ContentTestHost h, int seconds, int expected = 1)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        var count = 0;
        while (DateTime.UtcNow < until)
        {
            count = (await ArticlesAsync(h)).Count;
            // the import stores its items one by one: wait for all of them, not the first
            if (count >= expected) break;
            await Task.Delay(100);
        }
        return count;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportOnStart_True_ImportsAtOnce_WithAndWithoutTheJobsPlugin(bool jobs)
    {
        await using var h = await StartAsync(jobs: jobs, options: o => o.AddSource("code", "Code", RssUrl).RunImportOnStart());
        Assert.Equal(3, await WaitForArticlesAsync(h, 10, expected: 3));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportOnStart_False_WaitsForTheFirstInterval(bool jobs)
    {
        await using var h = await StartAsync(jobs: jobs, options: o => o.AddSource("code", "Code", RssUrl));
        Assert.Equal(0, await WaitForArticlesAsync(h, 1));
    }

    [Fact]
    public async Task ImportOnStart_IsIgnoredWithoutBackground()
    {
        await using var h = await StartAsync(jobs: false, options: o => { o.Background = false; o.ImportOnStart = true; o.AddSource("code", "Code", RssUrl); });
        Assert.Equal(0, await WaitForArticlesAsync(h, 1));
    }

    [Fact]
    public async Task CommentList_SendsVary_ForAnonymousAndSignedInCallers()
    {
        await using var h = await StartAsync();
        await h.PublishedAsync("Post");
        var anon = await h.SendAsync(HttpMethod.Get, Comments("post"), null, null);
        Assert.Equal("Authorization, Cookie", string.Join(", ", anon.Headers.Vary));
        var signedIn = await h.SendAsync(HttpMethod.Get, Comments("post"), null, Alice);
        Assert.Equal("Authorization, Cookie", string.Join(", ", signedIn.Headers.Vary));
        Assert.True(signedIn.Headers.CacheControl!.Private && signedIn.Headers.CacheControl.NoStore);
    }
}
