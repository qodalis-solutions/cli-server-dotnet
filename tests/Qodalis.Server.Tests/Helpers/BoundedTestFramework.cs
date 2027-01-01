using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestFramework("Qodalis.Server.Tests.Helpers.BoundedTestFramework", "Qodalis.Server.Tests")]

namespace Qodalis.Server.Tests.Helpers;

/// <summary>
/// xunit 2.5 (the version this project is on; the <c>parallelAlgorithm</c> setting came with 2.8, which does not compile against these tests' <c>Assert.Equal</c> calls)
/// starts every test class at once: its <c>maxParallelThreads</c> limits the work on its own threads, but a class that is waiting on a task gives its place up, so the whole suite
/// (about 1,000 classes, each building servers, flow workers and timers) is in flight in the first seconds. On a four-core runner that made every wait with a limit of 10 to 20
/// seconds (a job run, a Redis answer, a flow run) run out of time in tests that have nothing to do with each other. This framework lets only <c>2 x cores</c> classes run
/// at a time, which is what <c>parallelAlgorithm: conservative</c> does in later versions.
/// </summary>
public sealed class BoundedTestFramework(IMessageSink diagnosticMessageSink) : XunitTestFramework(diagnosticMessageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class Executor(AssemblyName assemblyName, ISourceInformationProvider sourceInformationProvider, IMessageSink diagnosticMessageSink)
        : XunitTestFrameworkExecutor(assemblyName, sourceInformationProvider, diagnosticMessageSink)
    {
        protected override async void RunTestCases(IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
        {
            using var runner = new Runner(TestAssembly, TestSharding.Select(testCases, DiagnosticMessageSink), DiagnosticMessageSink, executionMessageSink, executionOptions);
            await runner.RunAsync();
        }
    }

    private sealed class Runner(ITestAssembly testAssembly, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnosticMessageSink, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
        : XunitTestAssemblyRunner(testAssembly, testCases, diagnosticMessageSink, executionMessageSink, executionOptions)
    {
        private static readonly SemaphoreSlim Classes = new(Math.Max(4, Environment.ProcessorCount * 2));

        protected override async Task<RunSummary> RunTestCollectionAsync(IMessageBus messageBus, ITestCollection testCollection, IEnumerable<IXunitTestCase> testCases, CancellationTokenSource cancellationTokenSource)
        {
            await Classes.WaitAsync();
            try
            {
                return await base.RunTestCollectionAsync(messageBus, testCollection, testCases, cancellationTokenSource);
            }
            finally
            {
                Classes.Release();
            }
        }
    }
}
