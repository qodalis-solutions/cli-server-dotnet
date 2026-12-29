using Qodalis.Server.Connections;

namespace Qodalis.Server.Tests.Connections;

/// <summary>The sliding-window limit of the test routes: slots, release, the window and the sweep of idle actors.</summary>
public sealed class ActorRateLimitTests
{
    [Fact]
    public void AnActorHasMaxSlotsPerWindow_TheNextIsRefused_AndOthersAreNotAffected()
    {
        var now = 1_000L;
        var limit = new QdActorRateLimit(2, TimeSpan.FromSeconds(10), () => now);
        Assert.NotNull(limit.Reserve("a"));
        Assert.NotNull(limit.Reserve("a"));
        Assert.Null(limit.Reserve("a"));
        Assert.NotNull(limit.Reserve("b"));
        now += 10_001;
        Assert.NotNull(limit.Reserve("a"));
    }

    [Fact]
    public void SlotsTakenInOneMillisecondStayApart_AndAReleasedSlotIsGivenBack()
    {
        var limit = new QdActorRateLimit(2, TimeSpan.FromSeconds(10), () => 5L);
        var first = limit.Reserve("a")!.Value;
        var second = limit.Reserve("a")!.Value;
        Assert.NotEqual(first, second);
        Assert.Null(limit.Reserve("a"));
        limit.Release("a", first);
        Assert.NotNull(limit.Reserve("a"));
    }

    [Fact]
    public void AnActorWithNothingLeftHasNoEntry()
    {
        var now = 0L;
        var limit = new QdActorRateLimit(1, TimeSpan.FromSeconds(1), () => now);
        var slot = limit.Reserve("a")!.Value;
        Assert.Equal(1, limit.Size);
        limit.Release("a", slot);
        Assert.Equal(0, limit.Size);
        limit.Reserve("b");
        now += 2_000;
        limit.Sweep();
        Assert.Equal(0, limit.Size);
    }

    [Fact]
    public void RetryAfterMs_IsZeroWithASlotFree_AndTheTimeUntilTheOldestSlotLeavesTheWindow()
    {
        var now = 1_000L;
        var limit = new QdActorRateLimit(2, TimeSpan.FromSeconds(10), () => now);
        Assert.Equal(0, limit.RetryAfterMs("a"));
        limit.Reserve("a");
        now += 3_000;
        limit.Reserve("a");
        Assert.Equal(7_000, limit.RetryAfterMs("a"));
        now += 6_999;
        Assert.Equal(1, limit.RetryAfterMs("a"));
        now += 1;
        Assert.Equal(0, limit.RetryAfterMs("a"));
        Assert.Equal(0, limit.RetryAfterMs("nobody"));
    }
}
