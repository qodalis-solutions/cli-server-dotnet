using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;

namespace Qodalis.Server.Tests;

/// <summary>
/// A host that is told no data directory uses <c>QD_DATA_DIR</c> (else <c>&lt;working directory&gt;/qd-data</c>), and its connections, secrets, usage, mounts and
/// settings files live there. The tests of one process run in parallel, so a folder shared by every host leaks the state of one into another (the default SQL connection
/// one host created showed up in the next). The process gets its own root, and every host built through <see cref="AddQd"/> gets a folder of its own under it.
/// </summary>
internal static class TestEnvironment
{
    [ModuleInitializer]
    internal static void IsolateTheDataDirectory()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QD_DATA_DIR"))) return;
        var dir = Path.Combine(Path.GetTempPath(), $"qd-tests-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable("QD_DATA_DIR", dir);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        };
    }

    /// <summary>A data directory no other host of the run uses (under the process's root, removed with it).</summary>
    internal static string NewHostDataDir() =>
        Path.Combine(Environment.GetEnvironmentVariable("QD_DATA_DIR") ?? Path.GetTempPath(), $"host-{Guid.NewGuid():N}");

    /// <summary>
    /// <c>AddQd</c> for the test hosts: the same, with a data directory of the host's own first. Inside this namespace it is chosen over the library's overload; a test that
    /// sets <c>DataDir</c> itself (<c>ConfigureServerPlugins</c>) overrides it.
    /// </summary>
    internal static IMvcBuilder AddQd(this IMvcBuilder builder, Action<QdBuilder>? configure = null) =>
        MvcBuilderExtensions.AddQd(builder, qd =>
        {
            qd.ConfigureServerPlugins(o => o.DataDir = NewHostDataDir());
            configure?.Invoke(qd);
        });
}
