using System.Runtime.CompilerServices;

namespace Qodalis.Cli.Tests;

/// <summary>
/// Every test host that sets no data directory used <c>&lt;working directory&gt;/qcli-data</c>, shared by all hosts of the run and by every run
/// (a notification, setting or token left by one test or a failed run showed up in the next). The process gets its own directory.
/// </summary>
internal static class TestEnvironment
{
    [ModuleInitializer]
    internal static void IsolateTheDataDirectory()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QCLI_DATA_DIR"))) return;
        var dir = Path.Combine(Path.GetTempPath(), $"qcli-tests-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable("QCLI_DATA_DIR", dir);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        };
    }
}
