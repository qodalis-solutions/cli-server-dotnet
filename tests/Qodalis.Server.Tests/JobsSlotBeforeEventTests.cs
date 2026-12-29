using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests;

/// <summary>A finished run has released its slot before anyone hears of it: a handler or a waiter that triggers the job again is never skipped by the overlap policy. Port of Node's <c>jobs-slot-before-event</c>.</summary>
public class JobsSlotBeforeEventTests
{
    private sealed class Quick(bool fail) : IQdJob
    {
        public int Runs;

        public Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Runs);
            if (fail) throw new InvalidOperationException("boom");
            return Task.CompletedTask;
        }
    }

    private static async Task UntilAsync(Func<bool> check)
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        while (!check())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException("condition not reached");
            await Task.Delay(2);
        }
    }

    private static QdJobScheduler Scheduler(QdEventBus bus) =>
        new(new InMemoryJobStorageProvider(), bus, NullLogger<QdJobScheduler>.Instance, null, TimeProvider.System);

    // A chain of events is at most 16 long (the bus drops the rest), so the loop through the handler stops well before that
    [Theory]
    [InlineData("job:completed", false)]
    [InlineData("job:failed", true)]
    public async Task AJobEventHandlerThatTriggersTheJobAgain_IsNeverSkipped_12Times(string type, bool fail)
    {
        await using var bus = new QdEventBus();
        using var scheduler = Scheduler(bus);
        var job = new Quick(fail);
        scheduler.Register(job, new QdJobOptions { Name = "j", MaxRetries = 0 });
        var skipped = 0;
        var again = 0;
        bus.Subscribe(type, async (e, _) =>
        {
            if (!Equals(e.Data["jobId"], "j") || again >= 12) return;
            Interlocked.Increment(ref again);
            try
            {
                await scheduler.TriggerAsync("j");
            }
            catch (InvalidOperationException)
            {
                Interlocked.Increment(ref skipped);
            }
        });

        await scheduler.TriggerAsync("j");
        await UntilAsync(() => again >= 12 && job.Runs >= 13);
        await UntilAsync(() => scheduler.Jobs["j"].ActiveRuns == 0);
        Assert.Equal(0, skipped);
        Assert.Equal(13, job.Runs);
        await scheduler.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AWaiterThatSeesTheRunFinishedAndTriggersAgain_IsNeverSkipped_50Times()
    {
        var storage = new InMemoryJobStorageProvider();
        using var scheduler = new QdJobScheduler(storage, new QdEventBus(), NullLogger<QdJobScheduler>.Instance, null, TimeProvider.System);
        scheduler.Register(new Quick(false), new QdJobOptions { Name = "j", MaxRetries = 0 });
        var skipped = 0;
        for (var i = 0; i < 50; i++)
        {
            await scheduler.TriggerAsync("j");
            // the way jobs.trigger with wait polls: every execution reads as finished
            for (var t = 0; t < 5000; t++)
            {
                var (items, total) = await storage.GetExecutionsAsync("j", 100);
                if (total >= 2 * i + 1 && items.All(e => e.Status != JobExecutionStatus.Running)) break;
                await Task.Delay(1);
            }
            try
            {
                await scheduler.TriggerAsync("j");
            }
            catch (InvalidOperationException)
            {
                Interlocked.Increment(ref skipped);
            }
            await UntilAsync(() => scheduler.Jobs["j"].ActiveRuns == 0);
        }
        Assert.Equal(0, skipped);
        await scheduler.StopAsync(CancellationToken.None);
    }
}
