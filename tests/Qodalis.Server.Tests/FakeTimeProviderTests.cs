using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

public class FakeTimeProviderTests
{
    [Fact]
    public void TheClock_MovesOnlyWithAdvanceSetAndAutoAdvance()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(time.GetUtcNow(), time.GetUtcNow());
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 5, 0, TimeSpan.Zero), time.GetUtcNow());
        time.AutoAdvance = TimeSpan.FromSeconds(1);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 6, 0, TimeSpan.Zero), time.GetUtcNow() + TimeSpan.FromMinutes(1));
        time.SetUtcNow(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(2027, time.GetUtcNow().Year);
    }

    [Fact]
    public void Timers_FireInDueOrder_WhenAnAdvancePassesThem_AndSeeTheirOwnDueTime()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var fired = new List<(string, int)>();
        using var late = time.CreateTimer(_ => fired.Add(("late", time.GetUtcNow().Second)), null, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
        using var early = time.CreateTimer(_ => fired.Add(("early", time.GetUtcNow().Second)), null, TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);
        time.Advance(TimeSpan.FromSeconds(9));
        Assert.Empty(fired);
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal([("early", 10), ("late", 30)], fired);
        Assert.Equal(0, time.ActiveTimers);
    }

    [Fact]
    public void APeriodicTimer_IsArmedAgain_AndDisposeRemovesIt()
    {
        var time = new FakeTimeProvider();
        var count = 0;
        var timer = time.CreateTimer(_ => count++, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(3, count);
        Assert.Equal(1, time.ActiveTimers);
        timer.Dispose();
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(3, count);
        Assert.Equal(0, time.ActiveTimers);
    }

    [Fact]
    public void ChangeRearmsATimer()
    {
        var time = new FakeTimeProvider();
        var count = 0;
        using var timer = time.CreateTimer(_ => count++, null, TimeSpan.FromSeconds(100), Timeout.InfiniteTimeSpan);
        timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task TaskDelayAndCancellationTokenSource_UseTheFakeClock()
    {
        var time = new FakeTimeProvider();
        var delay = Task.Delay(TimeSpan.FromMinutes(1), time);
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2), time);
        Assert.False(delay.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.False(delay.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        await delay.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(cts.IsCancellationRequested);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(cts.IsCancellationRequested);
    }
}
