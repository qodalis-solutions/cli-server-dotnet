using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Security;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>The flow read step (L8): it takes the file service's path rules where the API is on, and a storage failure shows no internal detail.</summary>
public class FsFlowStepsReviewTests
{
    private static FlowStepContext Ctx(string path, params string[] permissions) => new()
    {
        Config = new JsonObject { ["path"] = path },
        Context = new FlowContext { Run = new FlowRunRef("run1", "corr"), Flow = new FlowRef("f1", "r", 1) },
        IdempotencyKey = "run1:r:1",
        Caller = new QdPrincipal("flow:r", "flow:r", permissions),
        Flow = new FlowRef("f1", "r", 1),
        RunId = "run1",
        NodeId = "r",
    };

    /// <summary>A storage whose every call throws <paramref name="error"/> (a proxy: the interface has dozens of members).</summary>
    public class Failing : DispatchProxy
    {
        public Exception Error { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw Error;
        public static IFileStorageProvider Of(Exception error)
        {
            var proxy = Create<IFileStorageProvider, Failing>();
            ((Failing)(object)proxy).Error = error;
            return proxy;
        }
    }

    [Fact]
    public async Task AStorageFailureShowsNoInternalDetail_ButTheProvidersOwnErrorsStayReadable()
    {
        var secret = new InvalidOperationException("SELECT * FROM QdFiles WHERE Path = '/x' failed at /var/lib/qd-data/files.db");
        var generic = new FilesystemFlowSteps(() => Failing.Of(secret)).Steps.Single(s => s.Type == "filesystem.read");
        var ex = await Assert.ThrowsAsync<FlowStepException>(() => generic.Execute!(Ctx("/x", "files:read"), default));
        Assert.DoesNotContain("QdFiles", ex.Message);
        Assert.DoesNotContain("/var/lib", ex.Message);
        var missing = new FilesystemFlowSteps(() => new InMemoryFileStorageProvider()).Steps.Single(s => s.Type == "filesystem.read");
        var notFound = await Assert.ThrowsAsync<FlowStepException>(() => missing.Execute!(Ctx("/nope.txt", "files:read"), default));
        Assert.Contains("/nope.txt", notFound.Message);
    }

    [Fact]
    public async Task TheReadStepRefusesDotSegments_OnEveryStorage_WhenTheServerWiresIt()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        await h.PutAsync("a.txt", "x");
        var step = h.Services.GetServices<IFlowStepProvider>().OfType<FilesystemFlowSteps>().Single().Steps.Single(s => s.Type == "filesystem.read");
        var ok = await step.Execute!(Ctx(h.P("a.txt"), "files:read"), default);
        Assert.NotNull(ok);
        var ex = await Assert.ThrowsAsync<FlowStepException>(() => step.Execute!(Ctx(h.P("sub/../a.txt"), "files:read"), default));
        Assert.Equal("permission_denied", ex.Code);
    }
}
