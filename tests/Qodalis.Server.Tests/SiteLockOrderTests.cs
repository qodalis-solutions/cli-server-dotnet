using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>Creating a page follows the order of CHOICES phase 4: permission, the site lookup (404), then the lock (L11).</summary>
public class SiteLockOrderTests
{
    [Fact]
    public async Task CreatePage_LooksTheSiteUpBeforeItTakesTheLock()
    {
        var service = new SiteService(new SiteServiceOptions { Store = new InMemorySiteStore(), Files = () => null });
        var locked = typeof(SiteService).GetMethod("LockedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(int));
        var release = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        // somebody holds the lock of the missing site's pages
        var holder = (Task<int>)locked.Invoke(service, ["pages:ghost", (Func<Task<int>>)(async () => { entered.SetResult(); await release.Task; return 1; })])!;
        await entered.Task;
        try
        {
            var attempt = service.CreatePageAsync("ghost", JsonNode.Parse("""{ "title": "x" }"""), SiteCaller.System);
            var done = await Task.WhenAny(attempt, Task.Delay(2000));
            Assert.Same(attempt, done);
            var error = await Assert.ThrowsAsync<SiteException>(() => attempt);
            Assert.Equal(404, error.Status);
        }
        finally
        {
            release.SetResult();
            await holder;
        }
    }
}
