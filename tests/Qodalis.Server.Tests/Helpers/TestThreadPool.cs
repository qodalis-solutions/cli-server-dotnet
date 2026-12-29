using System.Runtime.CompilerServices;

namespace Qodalis.Server.Tests.Helpers;

/// <summary>
/// The thread pool of the test process starts with as many threads as cores (four on a CI runner) and adds about one a second beyond that. The whole suite runs in one process
/// with hundreds of tests in flight (xunit 2.5 starts every class at once: its <c>maxParallelThreads</c> bounds only the work done on its own threads), and the first seconds
/// queue thousands of work items (hosts starting, <c>Task.Run</c> of the job runs and the flow workers) while some of them block a thread on a real socket or file. Measured on four
/// cores with the whole suite: with the default minimum the queue held about 2,000 items for 10 to 20 seconds on 12 threads and every wait with a limit of 10 to 20 seconds
/// (a job run that is waited for, a Redis answer, a flow run) ran out of time in tests that have nothing to do with each other; with the minimum below the queue stayed under 100
/// items and the first 45 seconds finished four times as many work items. The threads are created when there is work, so a quiet run does not hold them.
/// </summary>
internal static class TestThreadPool
{
    [ModuleInitializer]
    internal static void Raise()
    {
        ThreadPool.GetMinThreads(out var worker, out var io);
        ThreadPool.SetMinThreads(Math.Max(worker, 256), Math.Max(io, 256));
    }
}
