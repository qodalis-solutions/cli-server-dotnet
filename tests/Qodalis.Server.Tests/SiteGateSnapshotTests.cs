using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>The gate of a site-only host decides from one snapshot of the routing table: a change made between its reads (a site deleted while a request is on its way) never throws.</summary>
public abstract class SiteGateSnapshotTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    /// <summary>The forwarded-headers options of the host: reading them (the gate does, between its two table reads) runs <see cref="Between"/> once when it is armed.</summary>
    private sealed class HookedOptions : IOptions<ForwardedHeadersOptions>
    {
        public Action? Between;
        private readonly ForwardedHeadersOptions _value = new();

        public ForwardedHeadersOptions Value
        {
            get
            {
                var run = Interlocked.Exchange(ref Between, null);
                run?.Invoke();
                return _value;
            }
        }
    }

    [Fact]
    public async Task A_site_deleted_between_the_reads_of_the_gate_still_gets_its_own_404_not_an_exception()
    {
        var hook = new HookedOptions();
        await Start(qd: c => c.Services.AddSingleton<IOptions<ForwardedHeadersOptions>>(hook));
        var alpha = await A.Site("""{ "name": "Alpha", "pathPrefix": "", "hosts": ["a.example.com"] }""");
        await A.Publish(Id(alpha), [Id(alpha, "homePageId")]);
        Assert.Equal(200, (await A.Put($"/sites/{Id(alpha)}", """{ "isolateHost": true }""")).Status);
        Assert.Equal(404, (await A.Fetch("/qd/admin", "a.example.com")).Status);
        // the next request: while the gate is between its reads the site is deleted (on another thread: the request in flight waits for nothing)
        hook.Between = () => Task.Run(async () => Assert.Equal(204, (await A.Delete($"/sites/{Id(alpha)}")).Status)).GetAwaiter().GetResult();
        var res = await A.Fetch("/qd/admin", "a.example.com");
        Assert.Equal(404, res.Status);
        // the site and its pages are gone by now: the plain word, not the Console and not an exception
        Assert.Contains("Not found", res.Text);
    }
}

public sealed class SiteGateSnapshotMemoryTests() : SiteGateSnapshotTests(SiteStoreKind.Memory);

public sealed class SiteGateSnapshotSqliteTests() : SiteGateSnapshotTests(SiteStoreKind.Sqlite);
